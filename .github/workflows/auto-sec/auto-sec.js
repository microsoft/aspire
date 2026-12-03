// Deterministic helpers for the auto-sec agentic workflow (.github/workflows/auto-sec.md).
//
// Two consumers:
//   1. The `approve-dependabot-pr` safe-output job calls `runApprovalJob` through
//      actions/github-script. The agent only *requests* an approval; every gate is
//      re-verified here against live GitHub and registry data before the Aspire bot
//      App submits an APPROVE review, so a confused or prompt-injected agent cannot
//      approve anything the gates reject.
//   2. The agent runs `node auto-sec.js lookup <ecosystem> <name> <version>` to get the
//      publish date (7-day cooldown) and approved-feed availability of a candidate
//      version before proposing it in an auto-sec pull request.
//   3. The pre-agent collection step runs `node auto-sec.js plan` to decide every
//      alert's disposition and target version, so the agent applies a computed plan.

'use strict';

const COOLDOWN_DAYS = 7;
// The single long-lived branch behind the open auto-sec PR (see auto-sec.md safe-outputs).
const AUTO_SEC_BRANCH = 'auto-sec/security-updates';
// Dependabot alerts describe the default branch, so only PRs into it can fix them.
const BASE_BRANCH = 'main';
const DEPENDABOT_LOGIN = 'dependabot[bot]';
const DEFAULT_BOT_LOGIN = 'aspire-repo-bot[bot]';
// At most this many reviews are submitted per run. Requests beyond the limit are still
// evaluated (bounded by MAX_EVALUATED_REQUESTS) so ineligible or already-approved PRs
// at the front of the agent's list cannot starve eligible ones on every run.
const MAX_APPROVALS = 10;
const MAX_EVALUATED_REQUESTS = 100;
// Upper bound on distinct package versions one PR may introduce. Each needs a registry
// lookup for the cooldown gate, so a larger diff is left to a human reviewer.
const MAX_VERSION_CHANGES = 50;

// Package sources that are always acceptable in a lockfile or manifest: the
// repository's dnceng public Azure Artifacts feeds only. Any other source must
// already be present in the file on the PR base, so a bump can never move a
// dependency to a new registry or feed. Sources are compared as keys built by
// `sourceKey`, never as bare hosts, because pkgs.dev.azure.com hosts every
// Azure DevOps organization's feeds.
const APPROVED_SOURCE_PREFIXES = [
    'https://pkgs.dev.azure.com/dnceng/public/_packaging/',
    'https://dnceng.pkgs.visualstudio.com/public/_packaging/',
];

const APPROVED_NPM_REGISTRY = 'https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet-public-npm/npm/registry/';

// Dependency manifests a Dependabot PR may touch and still be auto-approved. Anything
// else (feed configuration, SDK pins, workflow files, source code) disqualifies the PR.
const ALLOWED_MANIFEST_BASENAMES = new Set([
    'package.json',
    'package-lock.json',
    'npm-shrinkwrap.json',
    'yarn.lock',
    'pnpm-lock.yaml',
    'uv.lock',
    'pyproject.toml',
    'directory.packages.props',
]);

// Manifests that can carry executable content (package.json scripts, pyproject.toml
// build hooks, MSBuild targets and properties). Lockfiles are data only and are
// covered by the package-source gate instead.
const VERSION_ONLY_MANIFEST_BASENAMES = new Set([
    'package.json',
    'pyproject.toml',
    'directory.packages.props',
]);

// Characters that can appear inside a version token, such as `4.17.21`,
// `1.0.0-rc.1+build.5`, or `v2.0.0`.
const VERSION_TOKEN_CHAR = /[0-9A-Za-z.+-]/;
const VERSION_TOKEN = /^v?\d+(?:\.\d+)*(?:[-+][0-9A-Za-z.+-]*)?$/;

// package.json maps whose string values are dependency version ranges. A version-only
// edit of package.json may change nothing outside these maps.
const PACKAGE_JSON_DEPENDENCY_MAPS = new Set([
    'dependencies',
    'devDependencies',
    'optionalDependencies',
    'peerDependencies',
    'overrides',
    'resolutions',
]);

// One npm range comparator (https://docs.npmjs.com/cli/v10/using-npm/semver#ranges):
//   4.17.21  ^4.17.21  ~1.2  >=1.0.0  <2  1.x  *  -  ||
const NPM_RANGE_PART = /^(?:\|\||-|\*|[xX]|(?:[\^~]|[<>]=?|=)?v?\d+(?:\.(?:\d+|[xX*]))*(?:[-+][0-9A-Za-z.+-]*)?)$/;

// A package.json entry on its own line whose value is a version range, optionally behind an
// npm alias (`"lodash": "npm:lodash@^4.17.21"`). Script commands such as
// `"build": "vite --mode=1"` do not match.
const PACKAGE_JSON_VERSION_LINE = /^\s*"(?:[^"\\]|\\.)+"\s*:\s*"(?:npm:(?:@[^@"\s/]+\/)?[^@"\s]+@)?([^"]*)"\s*,?\s*$/d;

// A quoted PEP 508 requirement string on its own line in a TOML array, with an optional
// extras list and environment marker (https://peps.python.org/pep-0508/):
//   "requests>=2.32.3",   'jinja2[i18n] ~= 3.1.6, < 4; python_version >= "3.9"',
const PYPROJECT_VERSION_LINE = /^\s*(["'])[A-Za-z0-9][A-Za-z0-9._-]*\s*(?:\[[A-Za-z0-9._,\s-]*\])?\s*((?:===|==|~=|>=|<=|!=|>|<)\s*[0-9A-Za-z.*+!-]+(?:\s*,\s*(?:===|==|~=|>=|<=|!=|>|<)\s*[0-9A-Za-z.*+!-]+)*)\s*(?:;(?:(?!\1)[^\n])*)?\1\s*,?\s*$/d;

// A single central package version element on its own line:
//   <PackageVersion Include="System.Text.Json" Version="9.0.5" />
//   <PackageVersion Update="Npgsql.EntityFrameworkCore.PostgreSQL" Version="[9.0.4]" />
const PACKAGES_PROPS_VERSION_LINE = /^\s*<PackageVersion\s+(?:Include|Update)="[^"$%@]+"\s+Version="(\[?[0-9A-Za-z.+-]+\]?)"\s*\/>\s*$/d;

const DEFAULT_PORTS = {
    'http': 80,
    'https': 443,
    'git+http': 80,
    'git+https': 443,
    'ssh': 22,
    'git+ssh': 22,
    'git': 9418,
};

const SUCCESSFUL_CHECK_CONCLUSIONS = new Set(['success', 'skipped', 'neutral']);

// Dependabot branch names look like `dependabot/<package-manager>/<dir>/<pkg>-<version>`.
// Map the package-manager segment to the Dependabot alert ecosystem name.
const BRANCH_ECOSYSTEMS = {
    npm_and_yarn: 'npm',
    pip: 'pip',
    uv: 'pip',
    nuget: 'nuget',
    github_actions: 'actions',
};

function parseVersion(value) {
    if (typeof value !== 'string') {
        return null;
    }

    // Accept `1.2.3`, `v1.2.3`, `1.2`, `1.2.3.4`, `1.2.3-beta.1`, `1.2.3+build`.
    const match = /^v?(\d+)(?:\.(\d+))?(?:\.(\d+))?(?:\.(\d+))?(?:-([0-9A-Za-z.-]+))?(?:\+[0-9A-Za-z.-]+)?$/.exec(value.trim());
    if (!match) {
        return null;
    }

    return {
        // BigInt keeps components above Number.MAX_SAFE_INTEGER distinct.
        parts: [match[1], match[2], match[3], match[4]].map(part => (part === undefined ? 0n : BigInt(part))),
        prerelease: match[5] ?? '',
    };
}

function compareVersions(left, right) {
    const a = parseVersion(left);
    const b = parseVersion(right);
    if (!a || !b) {
        return null;
    }

    for (let i = 0; i < a.parts.length; i++) {
        if (a.parts[i] !== b.parts[i]) {
            return a.parts[i] < b.parts[i] ? -1 : 1;
        }
    }

    // A prerelease sorts before its release (1.0.0-rc.1 < 1.0.0).
    if (a.prerelease === b.prerelease) {
        return 0;
    }
    if (a.prerelease === '') {
        return 1;
    }
    if (b.prerelease === '') {
        return -1;
    }
    return comparePrerelease(a.prerelease, b.prerelease);
}

// SemVer 2.0.0 section 11 (https://semver.org/#spec-item-11): compare dot-separated
// identifiers left to right. Numeric identifiers compare numerically and sort before
// alphanumeric ones, alphanumeric identifiers compare in ASCII order, and a shorter
// identifier list sorts first when all preceding identifiers are equal
// (alpha < alpha.1 < alpha.beta < beta < beta.2 < beta.11 < rc.1).
function comparePrerelease(left, right) {
    const a = left.split('.');
    const b = right.split('.');
    for (let i = 0; i < Math.min(a.length, b.length); i++) {
        const aNumeric = /^\d+$/.test(a[i]);
        const bNumeric = /^\d+$/.test(b[i]);
        if (aNumeric && bNumeric) {
            const aValue = BigInt(a[i]);
            const bValue = BigInt(b[i]);
            if (aValue !== bValue) {
                return aValue < bValue ? -1 : 1;
            }
        } else if (aNumeric !== bNumeric) {
            return aNumeric ? -1 : 1;
        } else if (a[i] !== b[i]) {
            return a[i] < b[i] ? -1 : 1;
        }
    }
    return a.length === b.length ? 0 : (a.length < b.length ? -1 : 1);
}

// A change to the major version is breaking, and for 0.x a change to the minor version
// is too (0.3.x -> 0.4.x). Patch updates within the same 0.x minor (0.0.3 -> 0.0.4)
// are accepted, matching the policy documented in auto-sec.md and the README.
// Unparseable versions and downgrades fail closed and are treated as breaking.
function isBreakingChange(from, to) {
    const a = parseVersion(from);
    const b = parseVersion(to);
    if (!a || !b) {
        return true;
    }

    const [aMajor, aMinor] = a.parts;
    const [bMajor, bMinor] = b.parts;
    if (aMajor !== bMajor) {
        return true;
    }
    if (aMajor === 0n && aMinor !== bMinor) {
        return true;
    }
    return compareVersions(from, to) !== -1;
}

function normalizePackageName(ecosystem, name) {
    const lowered = String(name ?? '').trim().toLowerCase();
    // PEP 503: runs of `-`, `_` and `.` are equivalent in Python package names.
    return ecosystem === 'pip' ? lowered.replace(/[-_.]+/g, '-') : lowered;
}

function ecosystemFromBranch(headRef) {
    const match = /^dependabot\/([^/]+)\//.exec(headRef ?? '');
    return match ? BRANCH_ECOSYSTEMS[match[1]] ?? null : null;
}

function stripTrailingPunctuation(value) {
    return value.replace(/[.,;:)]+$/, '');
}

// Extract `{ name, from, to }` updates from a Dependabot PR. Dependabot writes:
//   title: "Bump lodash from 4.17.20 to 4.17.21 in /playground/app"
//   body (single):  "Bumps [lodash](https://github.com/lodash/lodash) from 4.17.20 to 4.17.21."
//   body (grouped): "Updates `lodash` from 4.17.20 to 4.17.21"
// Grouped titles ("Bump the npm_and_yarn group across 2 directories with 3 updates")
// carry no versions, so the body is authoritative and the title is a fallback.
// Updates are keyed by the full transition: a grouped PR can move the same package to
// the same version from different starting versions in different directories
// (2.0.0 -> 2.0.1 and 1.9.0 -> 2.0.1), and each transition is checked separately.
function parseDependabotUpdates(title, body) {
    const updates = new Map();
    const add = (name, from, to) => {
        const cleanFrom = stripTrailingPunctuation(from);
        const cleanTo = stripTrailingPunctuation(to);
        const key = `${name.toLowerCase()}@${cleanFrom}->${cleanTo}`;
        if (!updates.has(key)) {
            updates.set(key, { name, from: cleanFrom, to: cleanTo });
        }
    };

    for (const match of String(body ?? '').matchAll(/Updates `([^`]+)` from (\S+) to (\S+)/g)) {
        add(match[1], match[2], match[3]);
    }
    for (const match of String(body ?? '').matchAll(/Bumps \[([^\]]+)\]\([^)]*\) from (\S+) to (\S+)/g)) {
        add(match[1], match[2], match[3]);
    }
    if (updates.size === 0) {
        const titleMatch = /^Bump (\S+) from (\S+) to (\S+)/.exec(String(title ?? ''));
        if (titleMatch) {
            add(titleMatch[1], titleMatch[2], titleMatch[3]);
        }
    }

    return [...updates.values()];
}

function basenameOf(path) {
    const index = String(path).lastIndexOf('/');
    return index < 0 ? path : path.slice(index + 1);
}

function isCanonicalRepoPath(path) {
    // APIs and path.resolve normalize aliases such as note-42/../package-lock.json.
    // Such aliases must not authorize a different public manifest path.
    return typeof path === 'string' && !path.startsWith('/') && !path.includes('\\')
        && path.split('/').every(segment => segment !== '' && segment !== '.' && segment !== '..');
}

function isAllowedManifest(path) {
    if (!isCanonicalRepoPath(path) || path.startsWith('.github/')) {
        return false;
    }
    return ALLOWED_MANIFEST_BASENAMES.has(basenameOf(path).toLowerCase());
}

// Reduce a package URL to the identity of the source that serves it, so two URLs from
// the same feed compare equal while feeds on a shared multi-tenant host do not:
//   https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet-public-npm/npm/registry/lodash/-/lodash-4.17.21.tgz
//     -> https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet-public-npm/
//   https://pkgs.dev.azure.com/contoso/_packaging/feed/npm/registry/lodash
//     -> https://pkgs.dev.azure.com/contoso/_packaging/feed/
//   https://pkgs.dev.azure.com/contoso/project/_apis/...   -> https://pkgs.dev.azure.com/contoso/project/
//   https://registry.npmjs.org/lodash/-/lodash-4.17.21.tgz -> https://registry.npmjs.org/
// Azure Artifacts feeds are keyed through `/_packaging/<feed>/`; any other URL on an Azure
// DevOps host is keyed by organization and project; everything else is keyed by host.
// A non-default port is part of the origin (`https://registry.npmjs.org:8443/` is a
// different server than `https://registry.npmjs.org/`); the scheme's default port is
// dropped so `:443` on an https URL compares equal to no port.
function sourceKey(scheme, host, port, path) {
    const loweredScheme = scheme.toLowerCase();
    const portSuffix = port && DEFAULT_PORTS[loweredScheme] !== Number(port) ? `:${Number(port)}` : '';
    const origin = `${loweredScheme}://${host.toLowerCase()}${portSuffix}`;
    const feed = /^(\/(?:[^/?#]+\/){0,2}_packaging\/[^/?#]+\/)/i.exec(path);
    if (feed) {
        return `${origin}${feed[1].toLowerCase()}`;
    }
    if (host.toLowerCase() === 'pkgs.dev.azure.com' || /\.pkgs\.visualstudio\.com$/i.test(host)) {
        const scope = /^(\/(?:[^/?#]+\/){0,2})/.exec(`${path}/`);
        return `${origin}${scope[1].toLowerCase()}`;
    }
    return `${origin}/`;
}

// Every URL scheme npm, yarn, pnpm, uv and NuGet accept for a package location:
//   https://registry.npmjs.org/a/-/a-1.0.0.tgz   git+https://github.com/o/r.git#v1
//   git+ssh://git@github.com/o/r.git             git://github.com/o/r.git
//   ssh://git@github.com/o/r.git
// URI schemes and hosts are case-insensitive (RFC 3986 sections 3.1 and 3.2.2), so
// `HTTPS://Registry.Example.com/` is matched and keyed like its lowercase form.
// Local delivery protocols are sources too, keyed by their target path:
//   "x": "file:../x.tgz"   "x@link:../x"   "x": "portal:../x"   file:///tmp/x.tgz
// JSON and TOML string escapes are decoded first, because the package manager reads
// `https:\/\/evil.example\/x.tgz` or `https\u003a//evil.example/x.tgz` as a plain URL
// (https://www.rfc-editor.org/rfc/rfc8259#section-7, https://toml.io/en/v1.0.0#string).
function extractSources(text) {
    const sources = new Set();
    const decoded = String(text ?? '')
        .replace(/\\u([0-9A-Fa-f]{4})/g, (_, hex) => String.fromCharCode(parseInt(hex, 16)))
        .replace(/\\U([0-9A-Fa-f]{8})/g, (_, hex) => String.fromCodePoint(Math.min(parseInt(hex, 16), 0x10FFFF)))
        .replace(/\\\//g, '/');
    // Each candidate runs through the WHATWG URL parser (https://url.spec.whatwg.org/), the
    // same parser Node and npm use, so userinfo cannot hide the destination:
    //   https://user@registry.npmjs.org@evil.example/x.tgz   -> host evil.example
    //   https://evil.example\@registry.npmjs.org/x.tgz       -> host evil.example
    // http(s) transports parse as special URLs (`\` ends the authority); ssh and git parse
    // as non-special URLs so their explicit ports are kept. A candidate the parser rejects
    // is keyed by its raw text, which is never an approved source.
    for (const match of decoded.matchAll(/\b(https?|git\+https?|git\+ssh|git|ssh):\/\/[^\s"'<>]*/gi)) {
        const scheme = match[1].toLowerCase();
        const transport = scheme.replace(/^git\+/, '');
        const parseScheme = transport === 'http' || transport === 'https' ? transport : 'x-auto-sec';
        let url;
        try {
            url = new URL(`${parseScheme}${match[0].slice(match[1].length)}`);
        } catch {
            sources.add(`unparsed:${match[0]}`);
            continue;
        }
        sources.add(sourceKey(scheme, url.hostname, url.port, url.pathname || '/'));
    }
    for (const match of decoded.matchAll(/(?<![A-Za-z0-9+.-])(file|link|portal):([^\s"'<>,;)]*)/gi)) {
        sources.add(`${match[1].toLowerCase()}:${match[2]}`);
    }
    // uv uses TOML descriptors, not file: URLs:
    //   source = { editable = "../pkg" }  or  [package.source]\ndirectory = "../pkg"
    // Keep the descriptor kind in the identity: an editable source is not interchangeable
    // with a registry, directory, or virtual source at the same path.
    // https://docs.astral.sh/uv/concepts/projects/dependencies/#path
    const tables = [
        ...decoded.matchAll(/^\s*(?:source|["']source["'])\s*=\s*\{([^{}]*)\}/gm),
        ...decoded.matchAll(/^\[package\.(?:source|["']source["'])\]\s*\n([^[]*)/gm),
    ];
    for (const table of tables) {
        for (const match of table[1].matchAll(/(?:^|,|\n)\s*["']?(editable|directory|virtual)["']?\s*=\s*("(?:[^"\\]|\\.)*"|'[^']*')/g)) {
            const local = match[2].slice(1, -1).replace(/\\\\/g, '\\').replace(/\\/g, '/');
            sources.add(`uv-local:${match[1]}:${require('node:path').posix.normalize(local)}`);
        }
    }
    return sources;
}

function isApprovedSource(source) {
    return APPROVED_SOURCE_PREFIXES.some(prefix => source.startsWith(prefix));
}

// Package metadata that names project pages rather than package delivery locations:
//   "funding": "https://github.com/sponsors/x"
//   "funding": { "type": "github", "url": "https://github.com/sponsors/x" }
//   "repository": {                      <- multi-line objects and arrays are dropped
//     "url": "git+https://github.com/o/r.git"     through their closing bracket
//   }
//   [project.urls]                       <- pyproject.toml metadata table
//   Homepage = "https://example.com"
const METADATA_JSON_KEYS = '(?:funding|repository|homepage|bugs|author|contributors|maintainers)';
const METADATA_JSON_INLINE = new RegExp(`"${METADATA_JSON_KEYS}"\\s*:\\s*(?:"(?:[^"\\\\]|\\\\.)*"|\\{[^{}]*\\}|\\[(?:[^\\[\\]{}]|\\{[^{}]*\\})*\\])\\s*,?`, 'g');
const METADATA_JSON_OPEN = new RegExp(`"${METADATA_JSON_KEYS}"\\s*:\\s*[\\[{]\\s*$`);
const METADATA_LOCKFILE_BASENAMES = new Set(['package-lock.json', 'npm-shrinkwrap.json']);
const PACKAGE_JSON_METADATA_KEYS = new Set(['funding', 'repository', 'homepage', 'bugs', 'author', 'contributors', 'maintainers']);
// A v1 package-lock.json nests packages by name under `dependencies`, so a package can be
// named like a metadata key. Its entry carries package fields that metadata never has:
//   "dependencies": {
//     "bugs": { "version": "1.0.0", "resolved": "https://registry.npmjs.org/bugs/-/bugs-1.0.0.tgz" }
//   }
// A metadata-keyed value containing any of these keys is a package and is never dropped.
const PACKAGE_ENTRY_KEY = /"(?:version|resolved|integrity|requires|dependencies|dev|optional|bundled|link)"\s*:/;

// Removes metadata URLs from `text`. A line equal to `segmentBreak` resets the scanner, so
// separately added runs of patch lines are never read as one contiguous JSON fragment.
// A multi-line metadata value is buffered until it closes; one cut off by a segment break or
// the end of the text is kept when `keepUnclosed` is set (the head side, where keeping is
// strict) and dropped otherwise (the base side, where dropping is strict).
function withoutMetadataUrls(text, segmentBreak = null, keepUnclosed = false) {
    const out = [];
    let depth = 0;
    let tomlMetadata = false;
    let pending = null;
    const settle = keep => {
        if (pending) {
            out.push(...(keep ? pending.lines : [pending.prefix]));
            pending = null;
        }
    };
    for (const line of String(text ?? '').split('\n')) {
        if (line === segmentBreak) {
            settle(keepUnclosed);
            depth = 0;
            tomlMetadata = false;
            continue;
        }
        if (depth > 0) {
            // Count brackets outside string literals so a URL containing `}` cannot end
            // (or extend) the metadata object early.
            const structural = line.replace(/"(?:[^"\\]|\\.)*"/g, '');
            depth += (structural.match(/[[{]/g) ?? []).length - (structural.match(/[\]}]/g) ?? []).length;
            depth = Math.max(depth, 0);
            pending.lines.push(line);
            if (depth === 0) {
                settle(pending.lines.some(text => PACKAGE_ENTRY_KEY.test(text)));
            }
            continue;
        }
        const tomlHeader = /^\s*\[\[?\s*([A-Za-z0-9_.-]+)\s*\]\]?\s*$/.exec(line);
        if (tomlHeader) {
            tomlMetadata = /^(?:project|tool\.poetry)\.urls$/i.test(tomlHeader[1]);
            out.push(line);
            continue;
        }
        if (tomlMetadata) {
            continue;
        }
        const stripped = line.replace(METADATA_JSON_INLINE, value => PACKAGE_ENTRY_KEY.test(value) ? value : '');
        const open = METADATA_JSON_OPEN.exec(stripped);
        if (open) {
            pending = { prefix: stripped.slice(0, open.index), lines: [line] };
            depth = 1;
            continue;
        }
        out.push(stripped);
    }
    settle(keepUnclosed);
    return out.join('\n');
}

// Sources present in the head version of a file that are neither approved nor already
// present on the base version. A non-empty result means the PR introduces a new source.
// Metadata URLs on the base never authorize a head source: an existing
// `https://github.com/sponsors/...` funding link must not admit a `resolved` tarball from
// github.com. Metadata is ignored on the head side only where it is unambiguous: in npm
// lockfiles, where each package's `resolved` field is the fetch location and is still
// checked, and in a parseable package.json, where only the top-level metadata fields are
// dropped so a dependency named `bugs` with a URL value still counts. Elsewhere a
// metadata-looking key may be a dependency name whose value is a source, so it counts.
function findNewSources(baseText, headText, path = '', segmentBreak = null) {
    const name = basenameOf(path).toLowerCase();
    const packageJson = text => name === 'package.json' ? packageJsonWithoutMetadata(text) : null;
    const baseSources = extractSources(packageJson(baseText) ?? withoutMetadataUrls(baseText, segmentBreak));
    const headSources = extractSources(packageJson(headText)
        ?? (METADATA_LOCKFILE_BASENAMES.has(name) ? withoutMetadataUrls(headText, segmentBreak, true) : headText));
    return [...headSources]
        .filter(source => !baseSources.has(source) && !isApprovedSource(source))
        .sort();
}

// A full package.json document re-serialized without its top-level metadata fields, or
// null when `text` is not a JSON object (for example, a patch-gate fragment).
function packageJsonWithoutMetadata(text) {
    const parsed = readJson(String(text ?? ''));
    if (parsed === null || typeof parsed !== 'object' || Array.isArray(parsed)) {
        return null;
    }
    return JSON.stringify(Object.fromEntries(Object.entries(parsed).filter(([key]) => !PACKAGE_JSON_METADATA_KEYS.has(key))), null, 1);
}

function isCooldownSatisfied(publishedAt, now, days = COOLDOWN_DAYS) {
    const published = Date.parse(publishedAt ?? '');
    if (Number.isNaN(published)) {
        return false;
    }
    return now.getTime() - published >= days * 24 * 60 * 60 * 1000;
}

// Split an npm package spec into name and version range at the `@` that follows the name.
// The leading `@` of a scoped name is part of the name:
//   lodash@^4.17.20          -> lodash, ^4.17.20
//   @babel/parser@7.29.3     -> @babel/parser, 7.29.3
//   lodash@npm:^4.17.20      -> lodash, npm:^4.17.20 (yarn berry)
function splitNpmSpec(spec) {
    const index = spec.indexOf('@', 1);
    return index < 0 ? { name: spec, range: '' } : { name: spec.slice(0, index), range: spec.slice(index + 1) };
}

// Reduce a range to its version: `^4.17.21`, `~4.17.21`, `>=4.17.21`, `=4.17.21` and
// `v4.17.21` all become `4.17.21`. Compound ranges (`>=1 <2`) keep only the first bound
// when reading existing entries; isVersionOnlyEdit rejects changes to those selectors.
function stripRangeOperators(range) {
    return String(range ?? '').trim().replace(/^npm:/, '').replace(/^[\^~=<>v\s]+/, '').split(/[\s,|]/)[0];
}

// Name targeted by an `overrides` or `resolutions` key. Keys can be a bare name, a spec
// with a range, or a glob path ending in the package:
//   lodash, lodash@^4, **/lodash, parent/lodash, **/@scope/pkg, @scope/pkg@1
function overrideKeyName(key) {
    const segments = key.split('/');
    const last = segments.length >= 2 && segments[segments.length - 2].startsWith('@')
        ? segments.slice(-2).join('/')
        : segments[segments.length - 1];
    return splitNpmSpec(last).name;
}

function readJson(text) {
    try {
        return JSON.parse(text);
    } catch {
        return null;
    }
}

// Every manifest reader below returns the `{ name, version, key }` entries the file
// declares or resolves. A package can appear more than once (a lockfile with a top-level
// and a nested copy, or a dependency plus an override), and every occurrence is returned.
// `key` identifies the occurrence (an install path, a yarn selector, a pnpm dependency
// reference) when the format has one, so a consumer moving between two versions that
// both stay in the file is still seen as a version change.

// package.json pins a range per dependency map; `overrides` nest by package name and
// `resolutions` keys can be glob paths (`**/lodash`), so both are searched recursively.
// A nested override object pins its own package through the `.` key:
//   "overrides": { "parent": { ".": "1.0.0", "lodash": "4.17.21" } }
function packageJsonEntries(text) {
    const json = readJson(text);
    if (!json) {
        return [];
    }
    const entries = [];
    for (const map of ['dependencies', 'devDependencies', 'optionalDependencies', 'peerDependencies']) {
        for (const [key, value] of Object.entries(json[map] ?? {})) {
            if (typeof value === 'string') {
                entries.push({ name: key, version: stripRangeOperators(value), key: `${map}/${key}` });
            }
        }
    }
    const visit = node => {
        for (const [key, value] of Object.entries(node ?? {})) {
            if (typeof value === 'string' && key !== '.') {
                entries.push({ name: overrideKeyName(key), version: stripRangeOperators(value) });
            } else if (value && typeof value === 'object') {
                if (typeof value['.'] === 'string') {
                    entries.push({ name: overrideKeyName(key), version: stripRangeOperators(value['.']) });
                }
                visit(value);
            }
        }
    };
    visit(json.overrides);
    visit(json.resolutions);
    return entries;
}

// package-lock.json / npm-shrinkwrap.json:
//   v2/v3: { "packages": { "node_modules/a/node_modules/lodash": { "version": "4.17.21" } } }
//   v1:    { "dependencies": { "lodash": { "version": "4.17.21", "dependencies": { ... } } } }
function packageLockEntries(text) {
    const json = readJson(text);
    if (!json) {
        return [];
    }
    const entries = [];
    for (const [path, entry] of Object.entries(json.packages ?? {})) {
        const index = path.lastIndexOf('node_modules/');
        if (index >= 0 && typeof entry?.version === 'string') {
            entries.push({ name: path.slice(index + 'node_modules/'.length), version: entry.version, key: path });
        }
    }
    const visit = (dependencies, parent) => {
        for (const [key, entry] of Object.entries(dependencies ?? {})) {
            const path = `${parent}/${key}`;
            if (typeof entry?.version === 'string') {
                entries.push({ name: key, version: entry.version, key: `v1${path}` });
            }
            visit(entry?.dependencies, path);
        }
    };
    visit(json.dependencies, '');
    return entries;
}

// yarn.lock blocks start with an unindented header listing every spec the entry
// resolves, followed by two-space indented fields:
//   classic: "lodash@^4.17.20", lodash@^4.17.21:\n  version "4.17.21"
//   berry:   "lodash@npm:^4.17.20":\n  version: 4.17.21
// Nested `dependencies:` entries are indented further and never bind a version here.
// A header can list several selectors, including aliases of other names; one entry is
// returned per selector, keyed by the selector, so moving `foo@^1.5.0` from the 1.x
// block into an existing 2.x block is visible.
function yarnLockEntries(text) {
    const entries = [];
    let specs = [];
    for (const line of String(text ?? '').split(/\r?\n/)) {
        if (/^\S/.test(line)) {
            specs = !line.startsWith('#') && line.trimEnd().endsWith(':')
                ? [...new Set(line.trimEnd().slice(0, -1).split(',')
                    .map(spec => spec.trim().replace(/^"|"$/g, ''))
                    .filter(spec => splitNpmSpec(spec).name))]
                : [];
            continue;
        }
        const version = specs.length ? /^ {2}version:?\s+"?([^"\s]+)"?\s*$/.exec(line) : null;
        if (version) {
            entries.push(...specs.map(spec => ({ name: splitNpmSpec(spec).name, version: version[1], key: spec })));
        }
    }
    return entries;
}

// pnpm-lock.yaml lists each resolved package as a two-space indented key, with optional
// quotes, an optional leading `/`, and an optional peer suffix:
//   v9:  '@babel/parser@7.29.3':     lodash@4.17.21(react@18.0.0):
//   v6:  /lodash@4.17.21:
//   v5:  /lodash/4.17.21:            /@babel/parser/7.29.3:
// Keys without a version (`importers:` children such as `  .:`) are skipped.
// Each package key appears once per version, so the dependency references that select a
// version are returned too, keyed by the importer or package that holds them:
//   importers:\n  .:\n    dependencies:\n      lodash:\n        specifier: ^4\n        version: 4.17.21
//   snapshots:\n  a@1.0.0:\n    dependencies:\n      lodash: 4.17.21(peer@1.0.0)
// References to non-registry targets (`link:../x`) carry no version and are skipped.
function pnpmLockEntries(text) {
    const entries = [];
    for (const [, rawKey] of String(text ?? '').matchAll(/^ {2}(\S.*?):\s*$/gm)) {
        const key = rawKey.replace(/^'|'$/g, '').replace(/\(.*$/, '');
        const trimmed = key.replace(/^\//, '');
        let { name, range } = splitNpmSpec(trimmed);
        if (!range && key.startsWith('/')) {
            const slash = trimmed.lastIndexOf('/');
            name = trimmed.slice(0, slash);
            range = trimmed.slice(slash + 1);
        }
        if (range && name) {
            entries.push({ name, version: range });
        }
    }
    const unquote = value => value.trim().replace(/^'|'$/g, '');
    let section = '';
    let owner = '';
    let group = '';
    let pending = '';
    for (const line of String(text ?? '').split(/\r?\n/)) {
        const reference = (name, value) => {
            const version = unquote(value).replace(/\(.*$/, '');
            if (name && /^\d/.test(version)) {
                entries.push({ name, version, key: `${section}/${owner}/${group}/${name}` });
            }
        };
        let match;
        if ((match = /^(\S.*?):\s*$/.exec(line))) {
            [section, owner, group, pending] = [match[1], '', '', ''];
        } else if ((match = /^ {2}(\S.*?):\s*$/.exec(line))) {
            [owner, group, pending] = [unquote(match[1]), '', ''];
        } else if ((match = /^ {4}(\w*[dD]ependencies):\s*$/.exec(line))) {
            [group, pending] = [match[1], ''];
        } else if (group && (match = /^ {6}(\S.*?):\s*(\S.*)?$/.exec(line))) {
            pending = '';
            if (match[2]) {
                reference(unquote(match[1]), match[2]);
            } else {
                pending = unquote(match[1]);
            }
        } else if (pending && (match = /^ {8}version:\s*(\S.*)$/.exec(line))) {
            reference(pending, match[1]);
            pending = '';
        } else if (!/^ {8}/.test(line)) {
            [group, pending] = /^ {4}/.test(line) ? ['', ''] : [group, pending];
        }
    }
    return entries;
}

// uv.lock: [[package]]\nname = "jinja2"\nversion = "3.1.6"
function uvLockEntries(text) {
    const entries = [];
    for (const block of String(text ?? '').split(/^\[\[package\]\]\s*$/m).slice(1)) {
        const body = block.split(/^\[/m)[0];
        const name = /^name\s*=\s*"([^"]+)"/m.exec(body);
        const version = /^version\s*=\s*"([^"]+)"/m.exec(body);
        if (name && version) {
            entries.push({ name: name[1], version: version[1] });
        }
    }
    return entries;
}

// Real package name behind an npm alias selector, or the name itself:
//   lodash, ^4                      -> lodash
//   my-lodash, npm:lodash@^4        -> lodash
//   lodash, npm:^4 (yarn berry)     -> lodash
function npmRealName(name, range) {
    const target = String(range ?? '').startsWith('npm:') ? splitNpmSpec(range.slice(4)) : null;
    return target?.range ? target.name : name;
}

// An npm registry tarball path names its package and version:
//   <registry>/lodash/-/lodash-4.17.21.tgz
//   <registry>/@babel/parser/-/parser-7.29.3.tgz   (the scope slash may be %2f)
function isNpmTarballFor(url, names, version) {
    let pathname;
    try {
        pathname = decodeURIComponent(new URL(url).pathname);
    } catch {
        return false;
    }
    return [...names].some(name => pathname.endsWith(`/${name}/-/${name.split('/').pop()}-${version}.tgz`));
}

// PyPI distribution filenames (https://packaging.python.org/en/latest/specifications/binary-distribution-format/,
// https://packaging.python.org/en/latest/specifications/source-distribution-format/):
//   jinja2-3.1.6-py3-none-any.whl     Jinja2-3.1.6.tar.gz     python-dateutil-2.8.2.tar.gz
// Names compare after PEP 503 normalization; the version must match exactly.
function isPythonDistributionFor(url, name, version) {
    let file;
    try {
        file = decodeURIComponent(new URL(url).pathname.split('/').pop());
    } catch {
        return false;
    }
    const normalize = value => value.toLowerCase().replace(/[-_.]+/g, '-');
    let distName;
    let distVersion;
    if (file.endsWith('.whl')) {
        [distName, distVersion] = file.slice(0, -4).split('-');
    } else {
        const stem = file.replace(/\.(?:tar\.gz|tar\.bz2|tgz|zip)$/, '');
        const dash = stem.lastIndexOf('-');
        if (stem === file || dash < 0) {
            return false;
        }
        [distName, distVersion] = [stem.slice(0, dash), stem.slice(dash + 1)];
    }
    return normalize(distName ?? '') === normalize(name) && distVersion === version;
}

// Each artifact a lockfile downloads, with the identity the entry claims for it. `bound`
// is true only when the artifact itself names that package and version, so a lockfile
// cannot keep `lodash@4.17.21` while pointing it at another package's tarball on the same
// registry. Install-time integrity checks then verify the bytes against that artifact.
//   package-lock.json:  "node_modules/lodash": { "version": "4.17.21", "resolved": "<url>" }
//   yarn.lock classic:  lodash@^4:\n  version "4.17.21"\n  resolved "<url>#sha1"
//   yarn.lock berry:    "lodash@npm:^4":\n  version: 4.17.21\n  resolution: "lodash@npm:4.17.21"
//   pnpm-lock.yaml:     lodash@4.17.21:\n    resolution: {integrity: sha512-x, tarball: <url>}
//   uv.lock:            [[package]]\nname = "jinja2"\nversion = "3.1.6"\nsdist = { url = "<url>" }
function lockfileArtifacts(path, text) {
    const basename = basenameOf(path).toLowerCase();
    const artifacts = [];
    // The identity includes the package and version the entry claims, so retargeting an
    // entry while keeping a base artifact (`lodash@4.17.20` -> `4.17.21` still resolving
    // the 4.17.20 tarball) is a new, unbound artifact rather than an existing one.
    const add = (key, claimed, value, bound) => artifacts.push({ key: `${key}\0${claimed}\0${value}`, bound });
    if (METADATA_LOCKFILE_BASENAMES.has(basename)) {
        const json = readJson(text);
        for (const [key, entry] of Object.entries(json?.packages ?? {})) {
            const index = key.lastIndexOf('node_modules/');
            if (index >= 0 && typeof entry?.resolved === 'string' && !entry.link) {
                const name = typeof entry.name === 'string' ? entry.name : key.slice(index + 'node_modules/'.length);
                add(key, `${name}@${entry.version}`, entry.resolved, isNpmTarballFor(entry.resolved, [name], entry.version));
            }
        }
        const visit = (dependencies, parent) => {
            for (const [key, entry] of Object.entries(dependencies ?? {})) {
                const path = `${parent}/${key}`;
                if (typeof entry?.resolved === 'string') {
                    const alias = String(entry.version ?? '').startsWith('npm:') ? splitNpmSpec(entry.version.slice(4)) : null;
                    const name = alias?.name ?? key;
                    const version = alias?.range ?? entry.version;
                    add(`v1${path}`, `${name}@${version}`, entry.resolved, isNpmTarballFor(entry.resolved, [name], version));
                }
                visit(entry?.dependencies, path);
            }
        };
        visit(json?.dependencies, '');
    } else if (basename === 'yarn.lock') {
        let header = '';
        let names = new Set();
        let version = '';
        for (const line of String(text ?? '').split(/\r?\n/)) {
            let match;
            if (/^\S/.test(line)) {
                header = line.startsWith('#') ? '' : line.trimEnd();
                names = new Set(header.replace(/:$/, '').split(',')
                    .map(spec => splitNpmSpec(spec.trim().replace(/^"|"$/g, '')))
                    .filter(spec => spec.name)
                    .map(spec => npmRealName(spec.name, spec.range)));
                version = '';
            } else if ((match = /^ {2}version:?\s+"?([^"\s]+)"?\s*$/.exec(line))) {
                version = match[1];
            } else if ((match = /^ {2}resolved\s+"?([^"\s]+)"?\s*$/.exec(line))) {
                add(header, version, match[1], isNpmTarballFor(match[1].split('#')[0], names, version));
            } else if ((match = /^ {2}resolution:\s+"?([^"\s]+)"?\s*$/.exec(line))) {
                const resolved = splitNpmSpec(match[1]);
                add(header, version, match[1], names.has(resolved.name) && resolved.range === `npm:${version}`);
            }
        }
    } else if (basename === 'pnpm-lock.yaml') {
        let entry = null;
        let resolution = false;
        for (const line of String(text ?? '').split(/\r?\n/)) {
            let match;
            if (/^\S/.test(line)) {
                entry = null;
                resolution = false;
            } else if ((match = /^ {2}(\S.*?):\s*$/.exec(line))) {
                const key = match[1].replace(/^["']|["']$/g, '').replace(/\(.*$/, '').replace(/^\//, '');
                const spec = splitNpmSpec(key);
                const slash = key.lastIndexOf('/');
                entry = spec.range ? spec : slash > 0 ? { name: key.slice(0, slash), range: key.slice(slash + 1) } : null;
                resolution = false;
            } else {
                // pnpm emits either `resolution: {tarball: <url>}` or a block:
                //   resolution:
                //     tarball: <url>
                // https://github.com/pnpm/spec/blob/master/lockfile/9.0.md
                if (/^ {4}(?:resolution|["']resolution["']):/.test(line)) {
                    resolution = true;
                } else if (/^ {0,4}\S/.test(line)) {
                    resolution = false;
                }
                if (/(?:\btarball|["']tarball["'])\s*:/.test(line)) {
                    match = /(?:\btarball|["']tarball["']):\s*(?:"([^"]+)"|'([^']+)'|([^,'}\s]+))/.exec(line);
                    const url = match?.[1] ?? match?.[2] ?? match?.[3] ?? line;
                    add(entry ? `${entry.name}@${entry.range}` : '(unparsed)', '', url,
                        Boolean(resolution && entry && match && isNpmTarballFor(url, [entry.name], entry.range)));
                }
            }
        }
    } else if (basename === 'uv.lock') {
        for (const block of String(text ?? '').split(/^\[\[package\]\]\s*$/m).slice(1)) {
            const body = block.split(/^\[/m)[0];
            const name = /^name\s*=\s*"([^"]+)"/m.exec(body)?.[1] ?? '';
            const version = /^version\s*=\s*"([^"]+)"/m.exec(body)?.[1] ?? '';
            for (const [, url] of body.matchAll(/\burl\s*=\s*"([^"]+)"/g)) {
                add(`${name}@${version}`, '', url, isPythonDistributionFor(url, name, version));
            }
        }
    }
    return artifacts;
}

// Artifacts the head lockfile adds that do not name the package and version their entry
// claims. Artifacts already present in the base are trusted as reviewed.
function unboundLockfileArtifacts(path, baseText, headText) {
    const existing = new Set(lockfileArtifacts(path, baseText).map(artifact => artifact.key));
    return lockfileArtifacts(path, headText).filter(artifact => !artifact.bound && !existing.has(artifact.key));
}

// pyproject.toml PEP 508 requirement strings (https://peps.python.org/pep-0508/):
//   "jinja2>=3.1.6", "jinja2[i18n]==3.1.6; python_version >= '3.9'", "jinja2 ~= 3.1.6, < 4"
// Only the lower or exact bound proves the version, so `<`, `<=` and `!=` are ignored.
function pyprojectEntries(text) {
    const entries = [];
    for (const [, requirement] of String(text ?? '').matchAll(/["']([A-Za-z0-9][A-Za-z0-9._-]*\s*(?:\[[^\]]*\])?\s*(?:===|==|~=|>=|>)[^"']*)["']/g)) {
        const name = /^[A-Za-z0-9][A-Za-z0-9._-]*/.exec(requirement)[0];
        for (const [, version] of requirement.split(';')[0].matchAll(/(?:===|==|~=|>=|>)\s*([^\s,;]+)/g)) {
            entries.push({ name, version });
        }
    }
    return entries;
}

// Directory.Packages.props: <PackageVersion Include="System.Text.Json" Version="9.0.5" />
// Target-framework item groups override an earlier entry with
//   <PackageVersion Update="Npgsql.EntityFrameworkCore.PostgreSQL" Version="9.0.4" />
// so both forms bind a version. The attributes may appear in either order.
function packagesPropsEntries(text) {
    const entries = [];
    for (const [element] of String(text ?? '').replace(/<!--[\s\S]*?-->/g, '').matchAll(/<PackageVersion\b[^>]*>/gi)) {
        const name = xmlAttribute(element, 'Include') ?? xmlAttribute(element, 'Update');
        const version = xmlAttribute(element, 'Version');
        if (name && version) {
            entries.push({ name, version: version.replace(/^\[|\]$/g, '') });
        }
    }
    return entries;
}

const MANIFEST_READERS = {
    'package.json': packageJsonEntries,
    'package-lock.json': packageLockEntries,
    'npm-shrinkwrap.json': packageLockEntries,
    'yarn.lock': yarnLockEntries,
    'pnpm-lock.yaml': pnpmLockEntries,
    'uv.lock': uvLockEntries,
    'pyproject.toml': pyprojectEntries,
    'directory.packages.props': packagesPropsEntries,
};

function manifestReader(path) {
    return MANIFEST_READERS[basenameOf(String(path ?? '')).toLowerCase()] ?? null;
}

function sameVersion(left, right) {
    return left === right || compareVersions(left, right) === 0;
}

/**
 * Every version the manifest at `path` binds to `name`, one per occurrence. Package
 * names compare case-insensitively, with pip names normalized per PEP 503. An
 * unrecognized manifest returns an empty list so callers fail closed.
 */
function manifestPackageVersions(path, text, ecosystem, name) {
    const reader = manifestReader(path);
    if (!reader) {
        return [];
    }
    const wanted = normalizePackageName(ecosystem, name);
    return reader(text)
        .filter(entry => normalizePackageName(ecosystem, entry.name) === wanted)
        .map(entry => entry.version);
}

/**
 * True when the manifest at `path` binds `name` to `version` in one of its own package
 * entries. Each manifest format is parsed so a version is only attributed to the entry
 * that declares it, never to a neighbouring package.
 */
function manifestMentionsVersion(path, text, ecosystem, name, version) {
    return manifestPackageVersions(path, text, ecosystem, name).some(found => sameVersion(found, version));
}

/**
 * Package version changes a PR makes in one manifest, as `{ name, from, to }` entries
 * with one entry per package and target version:
 * - a version bound on head but not on base. `from` lists the base versions it replaces:
 *   those removed by the PR, or, when the PR adds a copy and keeps the old ones, every
 *   base version of the package. It is empty for a package that is new to the file.
 * - a consolidation into a version the base already carries.
 * - a consumer that moves between two versions that both stay in the file, detected
 *   through the occurrence key or, for formats without one, through version counts.
 */
function manifestVersionChanges(path, baseText, headText, ecosystem) {
    const reader = manifestReader(path);
    if (!reader) {
        return [];
    }
    const group = text => {
        const packages = new Map();
        for (const { name, version, key } of reader(text)) {
            const id = normalizePackageName(ecosystem, name);
            if (!packages.has(id)) {
                packages.set(id, { name, counts: new Map(), keys: new Map() });
            }
            const entry = packages.get(id);
            entry.counts.set(version, (entry.counts.get(version) ?? 0) + 1);
            if (key !== undefined) {
                // A key seen twice is ambiguous and cannot pair base and head occurrences.
                entry.keys.set(key, entry.keys.has(key) ? null : version);
            }
        }
        return packages;
    };
    const base = group(baseText);
    const changes = new Map();
    const add = (name, from, to) => {
        const id = `${name}\u0000${to}`;
        if (!changes.has(id)) {
            changes.set(id, { name, from: [], to });
        }
        const change = changes.get(id);
        change.from = [...new Set([...change.from, ...from])];
    };
    for (const [id, { name, counts, keys }] of group(headText)) {
        const baseEntry = base.get(id);
        const baseCounts = baseEntry?.counts ?? new Map();
        const baseVersions = [...baseCounts.keys()];
        const removed = baseVersions.filter(version => !counts.has(version));
        const introduced = [...counts.keys()].filter(version => !baseCounts.has(version));
        // With several removed versions (one fix per installed major), the occurrence
        // key says which one each new version replaces. Attributing every removed
        // version to every target would report 7.29.0 -> 6.28.1 as a breaking change.
        const pairedFrom = new Map(introduced.map(version => [
            version,
            [...keys].filter(([, headVersion]) => headVersion === version)
                .map(([key]) => baseEntry?.keys.get(key))
                .filter(baseVersion => baseVersion && removed.includes(baseVersion)),
        ]));
        // A removed version that no key pairs with a replacement (an unkeyed override or a
        // nested copy that disappeared) may now resolve to any introduced version, so it
        // stays a predecessor of each of them rather than being dropped.
        const unpaired = removed.filter(version => ![...pairedFrom.values()].some(from => from.includes(version)));
        for (const version of introduced) {
            const replaced = pairedFrom.get(version);
            add(name, replaced.length ? [...replaced, ...unpaired] : removed.length ? removed : baseVersions, version);
        }
        // A consolidation into a version the base already carries introduces nothing new:
        // base `foo@1.0.0` + `foo@2.1.0` -> head `foo@2.1.0` still moves the 1.x consumers
        // to 2.1.0, so the surviving versions are the targets of the removed ones.
        if (!introduced.length && removed.length) {
            for (const version of counts.keys()) {
                add(name, removed, version);
            }
        }
        // Both versions can survive while a consumer moves between them: yarn selector
        // `foo@^1.5.0` resolving to 1.x on base and to the 2.x block on head.
        for (const [key, version] of keys) {
            const baseVersion = baseEntry?.keys.get(key);
            if (version !== null && baseVersion && baseVersion !== version) {
                add(name, [baseVersion], version);
            }
        }
        const shrunk = baseVersions.filter(version => counts.has(version) && counts.get(version) < baseCounts.get(version));
        for (const version of counts.keys()) {
            if (shrunk.length && baseCounts.has(version) && counts.get(version) > baseCounts.get(version)) {
                add(name, shrunk, version);
            }
        }
    }
    return [...changes.values()];
}

// A new version is breaking when any base version it replaces crosses a breaking
// boundary: a lockfile that consolidates `foo@1.x` and `foo@2.0` into `foo@2.1` moves
// the `1.x` consumers across a major version. A package new to the manifest has no
// predecessor and is left to the cooldown and source gates.
function isBreakingVersionChange(change) {
    return change.from.some(from => isBreakingChange(from, change.to));
}

/**
 * True when every occurrence of `update.name` in the alert's own manifest
 * (`alert.manifest_path`) is `acceptable` on the PR head, and at least one occurrence is
 * the update's new version. A lockfile can keep an old nested copy (`lodash@4.17.20` under
 * a parent) next to the bumped top-level one, so a single matching occurrence does not
 * prove the fix. Another manifest in the same directory (for example `yarn.lock` next to
 * an alerted `package-lock.json`) never counts, and an alerted manifest the PR leaves
 * unchanged is not in `headContents`, so it is not fixed.
 */
function alertManifestCarries(alert, ecosystem, update, headContents, acceptable) {
    const alertPath = String(alert.manifest_path ?? '').replace(/^\.?\/+/, '');
    const text = Object.hasOwn(headContents ?? {}, alertPath) ? headContents[alertPath] : null;
    if (!alertPath || text === null) {
        return false;
    }
    const versions = manifestPackageVersions(alertPath, text, ecosystem, update.name);
    return versions.some(version => sameVersion(version, update.to)) && versions.every(acceptable);
}

/**
 * True when `headText` differs from `baseText` only by swapping one version token on
 * lines that are dependency-version entries for the manifest at `path`, for example:
 *   package.json              "lodash": "^4.17.20",                       ->  "^4.17.21"
 *   Directory.Packages.props  <PackageVersion Include="X" Version="9.0.4" />  ->  "9.0.5"
 *   pyproject.toml            "requests>=2.31.0",                          ->  ">=2.32.3"
 * Added, removed, or otherwise edited lines fail, and so does a version-looking token
 * swap on any other line (a script argument such as `--mode=1`). For package.json the
 * parsed documents must also be identical outside the dependency maps. This keeps a
 * commit that only claims to be from Dependabot from slipping a script or build hook
 * change into an executable manifest. Missing text on either side fails closed.
 */
function isVersionOnlyEdit(path, baseText, headText) {
    if (typeof baseText !== 'string' || typeof headText !== 'string') {
        return false;
    }
    const baseLines = baseText.split(/\r?\n/);
    const headLines = headText.split(/\r?\n/);
    if (baseLines.length !== headLines.length
        || !baseLines.every((line, index) => line === headLines[index] || isDependencyVersionLineSwap(path, line, headLines[index]))) {
        return false;
    }
    if (basenameOf(path).toLowerCase() === 'pyproject.toml') {
        const arrays = pyprojectArrayKeys(baseLines);
        if (!baseLines.every((line, index) => line === headLines[index] || isPyprojectDependencyArray(arrays[index]))) {
            return false;
        }
    }
    if (basenameOf(path).toLowerCase() === 'package.json' && baseText !== headText) {
        const base = readJson(baseText);
        const head = readJson(headText);
        return base !== null && head !== null
            && jsonDifferencePaths(base, head).every(([section]) => PACKAGE_JSON_DEPENDENCY_MAPS.has(section));
    }
    return true;
}

/**
 * True when `baseLine` -> `headLine` swaps one version token inside the version value of a
 * dependency-version entry for the manifest at `path`. Everything before the version value
 * (the package key, an npm alias target, the PEP 508 name and extras, the NuGet `Include`)
 * must be unchanged, so `"x": "npm:a@1.0.0"` -> `"x": "npm:b@1.0.0"` or a key `"v1"` ->
 * `"v2"` is a package substitution, not a version edit. Unknown manifests fail closed.
 */
function isDependencyVersionLineSwap(path, baseLine, headLine) {
    const versionRange = DEPENDENCY_VERSION_LINE_RULES[basenameOf(path).toLowerCase()];
    const base = versionRange ? versionRange(baseLine) : null;
    const head = versionRange ? versionRange(headLine) : null;
    if (!base || !head || base.start !== head.start || baseLine.slice(0, base.start) !== headLine.slice(0, head.start)) {
        return false;
    }
    const span = versionTokenSwapSpan(baseLine, headLine);
    return span !== null && span.start >= base.start && span.baseEnd <= base.end && span.headEnd <= head.end;
}

/**
 * For each line of a pyproject.toml, the full dotted key of the multi-line array the line
 * sits in, or null. A PEP 508-looking string is a dependency only inside a dependency
 * collection; the same string in `[tool.example] arguments = [...]` is tool configuration.
 * Recognized shape (https://toml.io/en/v1.0.0#array):
 *   [project]
 *   dependencies = [
 *       "flask>=3.0.0",
 *   ]
 * Arrays opened and closed on one line, array-of-tables (`[[x]]`), and anything else the
 * scan does not recognize yield null, so those lines fail closed.
 */
function pyprojectArrayKeys(lines) {
    const unquote = key => key.split('.').map(part => part.trim().replace(/^(["'])(.*)\1$/, '$2')).join('.');
    let table = '';
    let array = null;
    return lines.map(line => {
        const trimmed = line.trim();
        if (array !== null) {
            const current = array;
            if (trimmed.startsWith(']')) {
                array = null;
            }
            return current;
        }
        const header = /^\[\s*([^[\]]+?)\s*\]\s*(?:#.*)?$/.exec(trimmed);
        if (header) {
            table = unquote(header[1]);
            return null;
        }
        if (/^\[\[/.test(trimmed)) {
            table = null;
            return null;
        }
        const opener = /^((?:[A-Za-z0-9_-]+|"[^"]*"|'[^']*')(?:\s*\.\s*(?:[A-Za-z0-9_-]+|"[^"]*"|'[^']*'))*)\s*=\s*\[\s*(?:#.*)?$/.exec(trimmed);
        if (opener && table !== null) {
            array = (table ? `${table}.` : '') + unquote(opener[1]);
        }
        return null;
    });
}

// PEP 621 dependencies and optional dependencies, PEP 735 dependency groups, and the uv
// dependency settings (https://docs.astral.sh/uv/reference/settings/).
function isPyprojectDependencyArray(key) {
    return key === 'project.dependencies'
        || /^project\.optional-dependencies\.[^.]+$/.test(key ?? '')
        || /^dependency-groups\.[^.]+$/.test(key ?? '')
        || ['tool.uv.dev-dependencies', 'tool.uv.constraint-dependencies', 'tool.uv.override-dependencies'].includes(key);
}

// Each rule returns the `[start, end)` index range of the line's version value, or null
// when the line is not a dependency-version entry.
const DEPENDENCY_VERSION_LINE_RULES = {
    'package.json': line => {
        const match = PACKAGE_JSON_VERSION_LINE.exec(line);
        const parts = match ? match[1].trim().split(/\s+/) : [];
        // A single target version cannot authorize edits to a later bound in `>=1 <2`.
        return parts.length === 1 && NPM_RANGE_PART.test(parts[0]) ? groupRange(match, 1) : null;
    },
    'pyproject.toml': line => groupRange(PYPROJECT_VERSION_LINE.exec(line), 2),
    'directory.packages.props': line => groupRange(PACKAGES_PROPS_VERSION_LINE.exec(line), 1),
};

// Index range of a capture group from a regex compiled with the `d` (hasIndices) flag.
function groupRange(match, group) {
    const indices = match?.indices?.[group];
    return indices ? { start: indices[0], end: indices[1] } : null;
}

// JSON paths (as key arrays) whose values differ between two parsed documents.
function jsonDifferencePaths(left, right, prefix = []) {
    const isObject = value => value !== null && typeof value === 'object';
    if (!isObject(left) || !isObject(right) || Array.isArray(left) !== Array.isArray(right)) {
        return Object.is(left, right) ? [] : [prefix];
    }
    const keys = new Set([...Object.keys(left), ...Object.keys(right)]);
    return [...keys].flatMap(key => !(key in left) || !(key in right)
        ? [[...prefix, key]]
        : jsonDifferencePaths(left[key], right[key], [...prefix, key]));
}

// The `{ start, baseEnd, headEnd }` span of the single version token that differs between
// the lines, or null when the lines differ by anything other than one version token.
function versionTokenSwapSpan(baseLine, headLine) {
    let start = 0;
    while (start < baseLine.length && start < headLine.length && baseLine[start] === headLine[start]) {
        start++;
    }
    let baseEnd = baseLine.length;
    let headEnd = headLine.length;
    while (baseEnd > start && headEnd > start && baseLine[baseEnd - 1] === headLine[headEnd - 1]) {
        baseEnd--;
        headEnd--;
    }
    // Widen the differing span to whole tokens so `1.2.3` -> `1.2.10` compares the full
    // versions. The shared suffix is identical on both sides, so widen both ends together.
    while (start > 0 && VERSION_TOKEN_CHAR.test(baseLine[start - 1])) {
        start--;
    }
    while (baseEnd < baseLine.length && VERSION_TOKEN_CHAR.test(baseLine[baseEnd])) {
        baseEnd++;
        headEnd++;
    }
    return VERSION_TOKEN.test(baseLine.slice(start, baseEnd)) && VERSION_TOKEN.test(headLine.slice(start, headEnd))
        ? { start, baseEnd, headEnd }
        : null;
}

function updateMatchesAlert(alert, ecosystem, update) {
    return alert.ecosystem === ecosystem
        && normalizePackageName(ecosystem, alert.package) === normalizePackageName(ecosystem, update.name);
}

/**
 * True when `update` provably fixes `alert`. Grouped Dependabot PRs can update the same
 * package in several directories, so a match on package name alone is not enough: the
 * alert's own manifest must carry the new version on the PR head, and every remaining occurrence of the package there must be at or above the
 * first patched version. `headContents` maps each changed manifest path to its head
 * text. Malware alerts are never counted as fixed (see `evaluateApprovalGates`).
 */
function alertFixedByUpdate(alert, ecosystem, update, headContents) {
    if (alert.malware || !updateMatchesAlert(alert, ecosystem, update)) {
        return false;
    }
    const patched = alert.first_patched_version;
    const comparison = patched ? compareVersions(update.to, patched) : null;
    if (comparison === null || comparison < 0) {
        return false;
    }
    // `first_patched_version` only bounds the range the installed version fell in; an
    // advisory can list disjoint vulnerable ranges, so every occurrence must also sit
    // outside all of them.
    return alertManifestCarries(alert, ecosystem, update, headContents,
        version => (compareVersions(version, patched) ?? -1) >= 0 && !inVulnerableRanges(version, alertVulnerableRanges(alert)));
}

// Both the approval job and the agent's pre-collected alerts.json carry every advisory
// range for the package as `vulnerable_ranges`. An alert with only the installed
// version's `vulnerable_version_range` falls back to that single range.
function alertVulnerableRanges(alert) {
    return alert.vulnerable_ranges ?? (alert.vulnerable_version_range ? [alert.vulnerable_version_range] : []);
}

/**
 * True when `version` falls in any GitHub advisory range, or a range cannot be evaluated
 * (fail closed). Ranges use the advisory database syntax: comma-separated comparator
 * terms that must all hold, for example `< 1.2.5`, `>= 1.3.0, < 1.3.4`, `= 2.0.0`.
 * See https://docs.github.com/rest/dependabot/alerts.
 */
function inVulnerableRanges(version, ranges) {
    return ranges.some(range => {
        const terms = String(range).split(',').map(term => term.trim()).filter(Boolean);
        if (!terms.length) {
            return true;
        }
        return terms.every(term => {
            const match = /^(<=|>=|<|>|=)\s*(\S+)$/.exec(term);
            const comparison = match ? compareVersions(version, match[2]) : null;
            if (comparison === null) {
                return true;
            }
            switch (match[1]) {
                case '<': return comparison < 0;
                case '<=': return comparison <= 0;
                case '>': return comparison > 0;
                case '>=': return comparison >= 0;
                default: return comparison === 0;
            }
        });
    });
}

/**
 * Alert numbers a Dependabot PR covers, so the agent does not duplicate the fix in the
 * auto-sec PR. Non-malware alerts use the same proof as the approval gate
 * (`alertFixedByUpdate`). Malware alerts have no patched version; they are covered only
 * when every occurrence of the flagged package in the alert's own manifest is the PR's new
 * version and that version is outside every vulnerable range (an alert without ranges is
 * never covered this way), and the approval gate still leaves those PRs to a human reviewer. Candidates
 * include `versionChanges` from the manifest diff, so a transitive upgrade that only
 * appears in a regenerated lockfile still counts, and so does a PR that drops the
 * alerted package from the alert's manifest entirely.
 */
function coveredAlerts(alerts, ecosystem, updates, versionChanges, headContents, baseContents) {
    if (!ecosystem) {
        return [];
    }
    const candidates = [...updates, ...versionChanges];
    return (alerts ?? [])
        .filter(alert => alertPackageRemoved(alert, ecosystem, baseContents, headContents)
            || candidates.some(update => alert.malware
                ? updateMatchesAlert(alert, ecosystem, update)
                    && alertManifestCarries(alert, ecosystem, update, headContents, version => sameVersion(version, update.to)
                        && alertVulnerableRanges(alert).length > 0
                        && !inVulnerableRanges(version, alertVulnerableRanges(alert)))
                : alertFixedByUpdate(alert, ecosystem, update, headContents)))
        .map(alert => alert.number)
        .sort((a, b) => a - b);
}

/**
 * True when the PR changes the alert's own manifest and removes every occurrence of the
 * alerted package from it, as when a parent upgrade drops a vulnerable transitive
 * dependency. `manifestVersionChanges` only reports versions present on head, so removals
 * are proven here instead. The base must carry the package; otherwise an empty head
 * result could just mean the manifest format is not parsed. The head manifest must also
 * still exist and parse to at least one package: a deleted, emptied, or malformed file
 * reads as zero occurrences too, and that is not a removal.
 */
function alertPackageRemoved(alert, ecosystem, baseContents, headContents) {
    if (alert.ecosystem !== ecosystem) {
        return false;
    }
    const alertPath = String(alert.manifest_path ?? '').replace(/^\.?\/+/, '');
    if (!alertPath || !Object.hasOwn(headContents ?? {}, alertPath) || !Object.hasOwn(baseContents ?? {}, alertPath)) {
        return false;
    }
    const headText = headContents[alertPath];
    const reader = manifestReader(alertPath);
    if (!reader || typeof headText !== 'string' || !headText.trim()
        || (alertPath.toLowerCase().endsWith('.json') && readJson(headText) === null)
        || reader(headText).length === 0) {
        return false;
    }
    return manifestPackageVersions(alertPath, baseContents[alertPath], ecosystem, alert.package).length > 0
        && manifestPackageVersions(alertPath, headText, ecosystem, alert.package).length === 0;
}

// Reasons the head commit's CI is not green: no check runs, any unfinished or
// unsuccessful check run, or any commit status other than success.
function ciReasons(checkRuns, statuses) {
    const reasons = [];
    if (!checkRuns.length) {
        reasons.push('no-checks');
    }
    if (checkRuns.some(run => run.status !== 'completed' || !SUCCESSFUL_CHECK_CONCLUSIONS.has(run.conclusion))) {
        reasons.push('checks-not-green');
    }
    if (statuses.some(status => status.state !== 'success')) {
        reasons.push('statuses-not-green');
    }
    return reasons;
}

async function fetchCiState(github, owner, repo, sha) {
    const checkRuns = (await github.paginate(github.rest.checks.listForRef, { owner, repo, ref: sha, per_page: 100 }))
        .map(run => ({ name: run.name, status: run.status, conclusion: run.conclusion }));
    // The combined status lists one (latest) status per context, 100 per page at most, so
    // read every page; a failing context on page two must still block approval. The
    // aggregate `state` is `pending` when no statuses exist, so it is only enforced when
    // `total_count` is non-zero.
    const statuses = [];
    let combinedState = null;
    let totalCount = 0;
    for (let page = 1; ; page++) {
        const { data: combined } = await github.rest.repos.getCombinedStatusForRef({ owner, repo, ref: sha, per_page: 100, page });
        const pageStatuses = combined.statuses ?? [];
        statuses.push(...pageStatuses.map(status => ({ context: status.context, state: status.state })));
        combinedState = combined.state ?? combinedState;
        totalCount = Number(combined.total_count ?? statuses.length);
        if (pageStatuses.length === 0 || statuses.length >= totalCount) {
            break;
        }
    }
    if (totalCount > 0 && combinedState !== 'success') {
        statuses.push({ context: 'combined', state: combinedState ?? 'pending' });
    }
    return { checkRuns, statuses };
}

/**
 * Pure gate evaluation for a single approval request.
 *
 * Returns `{ decision, reasons, fixedAlerts }` where decision is `approve` or `skip`.
 * Every reason is a short machine code so the run summary stays free of advisory detail.
 */
function evaluateApprovalGates(input) {
    const reasons = [];
    const { pr, expectedHeadSha, files, alerts, checkRuns, statuses, sourceChanges, headContents, packageInfo, reviews, now } = input;
    const baseContents = input.baseContents ?? {};
    const botLogin = input.botLogin ?? DEFAULT_BOT_LOGIN;

    if (pr.user_login !== DEPENDABOT_LOGIN) {
        reasons.push('not-dependabot');
    }
    if (pr.state !== 'open' || pr.draft) {
        reasons.push('not-open');
    }
    if (!expectedHeadSha || pr.head_sha !== expectedHeadSha) {
        reasons.push('head-sha-mismatch');
    }
    if (pr.base_ref !== BASE_BRANCH) {
        reasons.push('wrong-base-branch');
    }
    if (input.baseIsAncestor !== true) {
        reasons.push('base-not-in-head');
    }

    const ecosystem = ecosystemFromBranch(pr.head_ref);
    if (!ecosystem) {
        reasons.push('unknown-ecosystem');
    } else if (ecosystem === 'actions') {
        // Action pin bumps need a matching update to the repository Actions allow-list,
        // which a bot cannot confirm, so they always stay with a human reviewer.
        reasons.push('actions-allow-list-required');
    }

    if (!files.length) {
        reasons.push('no-files');
    }
    if (files.some(file => !isAllowedManifest(file.filename))) {
        reasons.push('non-manifest-file-changed');
    }
    // The filename check alone cannot prove the content is a version bump: package.json
    // scripts, pyproject.toml build hooks, and MSBuild targets are executable. Dependabot
    // only rewrites version nodes, so require every commit to be a GitHub-verified commit
    // authored by Dependabot; any pushed-on commit leaves the PR to a human reviewer.
    const commits = input.commits ?? [];
    if (!commits.length || commits.some(commit => commit.author_login !== DEPENDABOT_LOGIN || !commit.verified)) {
        reasons.push('non-dependabot-commit');
    }
    // Commit author metadata is caller-controlled and the verified bit only proves some
    // trusted key signed it, so also prove from the content that executable manifests
    // changed nothing but version tokens and that every new lockfile artifact is the
    // package and version its entry names.
    if (files.some(file => VERSION_ONLY_MANIFEST_BASENAMES.has(basenameOf(file.filename).toLowerCase())
        && !isVersionOnlyEdit(file.filename, baseContents[file.filename], headContents[file.filename]))) {
        reasons.push('non-version-manifest-edit');
    }
    if (files.some(file => unboundLockfileArtifacts(file.filename, baseContents[file.filename], headContents[file.filename]).length > 0)) {
        reasons.push('unbound-lockfile-artifact');
    }
    if (sourceChanges.some(change => change.newSources.length > 0)) {
        reasons.push('package-source-changed');
    }
    // `versionChanges` is every package version the diff introduces, including ones the
    // PR body does not list, so the gates below cannot be bypassed by an unlisted bump.
    const versionChanges = input.versionChanges ?? [];
    const tooManyVersionChanges = versionChanges.length > MAX_VERSION_CHANGES;
    if (tooManyVersionChanges) {
        reasons.push('too-many-version-changes');
    }

    const updates = parseDependabotUpdates(pr.title, pr.body);
    if (!updates.length) {
        reasons.push('no-parseable-updates');
    }
    if (updates.some(update => isBreakingChange(update.from, update.to))
        || versionChanges.some(isBreakingVersionChange)) {
        reasons.push('breaking-change');
    }
    const published = (name, version) => packageInfo[`${name}@${version}`]?.published_at;
    if (updates.some(update => !isCooldownSatisfied(published(update.name, update.to), now))
        || (!tooManyVersionChanges && versionChanges.some(change => !isCooldownSatisfied(published(change.name, change.to), now)))) {
        reasons.push('cooldown-not-satisfied');
    }

    // Malware alerts have no patched version, so no version check can prove the update
    // removes the flagged release. Fail closed and leave any PR touching one to a human,
    // including packages changed only by lockfile regeneration or removed outright.
    const touched = [...updates, ...versionChanges];
    if (ecosystem && alerts.some(alert => alert.malware
        && (touched.some(update => updateMatchesAlert(alert, ecosystem, update))
            || alertPackageRemoved(alert, ecosystem, baseContents, headContents)))) {
        reasons.push('malware-requires-review');
    }

    // Lockfile-only changes count too: a regenerated lockfile can upgrade the alerted
    // package transitively without the PR body listing it, or drop it entirely.
    const fixedAlerts = ecosystem
        ? alerts
            .filter(alert => !alert.malware && (
                touched.some(update => alertFixedByUpdate(alert, ecosystem, update, headContents))
                || alertPackageRemoved(alert, ecosystem, baseContents, headContents)))
            .map(alert => alert.number)
            .sort((a, b) => a - b)
        : [];
    if (!fixedAlerts.length) {
        reasons.push('fixes-no-open-alert');
    }

    reasons.push(...ciReasons(checkRuns, statuses));

    if (reviews.some(review => review.user_login === botLogin && review.state === 'APPROVED' && review.commit_id === pr.head_sha)) {
        reasons.push('already-approved');
    }

    return {
        decision: reasons.length === 0 ? 'approve' : 'skip',
        reasons,
        fixedAlerts,
    };
}

function npmPackagePath(name) {
    // Scoped names keep the `@` and encode the slash: @scope/pkg -> @scope%2fpkg.
    return name.startsWith('@') ? `@${encodeURIComponent(name.slice(1))}` : encodeURIComponent(name);
}

async function fetchJson(fetchImpl, url) {
    const response = await fetchImpl(url, { headers: { accept: 'application/json' } });
    if (response.status === 404) {
        return null;
    }
    if (!response.ok) {
        throw new Error(`GET ${url} failed with HTTP ${response.status}`);
    }
    return response.json();
}

function xmlAttribute(element, name) {
    const match = new RegExp(`\\b${name}\\s*=\\s*"([^"]*)"`, 'i').exec(element);
    return match ? match[1] : null;
}

function xmlSection(xml, tag) {
    const match = new RegExp(`<${tag}\\b[^>]*>([\\s\\S]*?)</${tag}>`, 'i').exec(xml);
    return match ? match[1] : '';
}

/**
 * Parse the parts of a NuGet.config that decide where a package restores from:
 *   <packageSources><add key="dotnet-public" value="https://.../index.json" /></packageSources>
 *   <packageSourceMapping><packageSource key="dotnet-public"><package pattern="*" /></packageSource></packageSourceMapping>
 *   <disabledPackageSources><add key="dotnet-public" value="true" /></disabledPackageSources>
 * Returns `{ sources: [{ key, url }], mapping: Map<key, pattern[]> }`.
 */
function parseNuGetConfig(xml) {
    const text = String(xml ?? '').replace(/<!--[\s\S]*?-->/g, '');
    const disabled = new Set();
    for (const [element] of xmlSection(text, 'disabledPackageSources').matchAll(/<add\b[^>]*>/gi)) {
        if ((xmlAttribute(element, 'value') ?? '').toLowerCase() === 'true') {
            disabled.add((xmlAttribute(element, 'key') ?? '').toLowerCase());
        }
    }

    const sources = [];
    for (const [element] of xmlSection(text, 'packageSources').matchAll(/<add\b[^>]*>/gi)) {
        const key = xmlAttribute(element, 'key');
        const url = xmlAttribute(element, 'value');
        if (key && url && !disabled.has(key.toLowerCase())) {
            sources.push({ key, url });
        }
    }

    const mapping = new Map();
    for (const match of xmlSection(text, 'packageSourceMapping').matchAll(/<packageSource\b([^>]*)>([\s\S]*?)<\/packageSource>/gi)) {
        const key = xmlAttribute(match[1], 'key');
        if (key) {
            const patterns = [...match[2].matchAll(/<package\b[^>]*>/gi)].map(([element]) => xmlAttribute(element, 'pattern')).filter(Boolean);
            mapping.set(key.toLowerCase(), patterns);
        }
    }

    return { sources, mapping };
}

// Package source mapping precedence
// (https://learn.microsoft.com/nuget/consume-packages/package-source-mapping#package-pattern-precedence):
// an exact package ID beats every prefix pattern, a longer `prefix*` beats a shorter one,
// and every source that declares the winning pattern is eligible. A trailing `*` is the
// only wildcard, so any other `*` is a literal character. Returns -1 when nothing matches.
function nugetPatternSpecificity(pattern, packageId) {
    const id = packageId.toLowerCase();
    const value = pattern.toLowerCase();
    if (value.endsWith('*')) {
        const prefix = value.slice(0, -1);
        return id.startsWith(prefix) ? prefix.length : -1;
    }
    return value === id ? Number.MAX_SAFE_INTEGER : -1;
}

// The sources NuGet would consult for `packageId`. Without package source mapping every
// enabled source is eligible.
function selectNuGetSources(config, packageId) {
    if (config.mapping.size === 0) {
        return config.sources;
    }

    let best = -1;
    let eligible = new Set();
    for (const [key, patterns] of config.mapping) {
        const specificity = Math.max(-1, ...patterns.map(pattern => nugetPatternSpecificity(pattern, packageId)));
        if (specificity > best) {
            best = specificity;
            eligible = new Set([key]);
        } else if (specificity === best && specificity >= 0) {
            eligible.add(key);
        }
    }
    return best < 0 ? [] : config.sources.filter(source => eligible.has(source.key.toLowerCase()));
}

// Resolve the flat-container base URL from a NuGet v3 service index, e.g.
//   { "resources": [{ "@id": "https://.../nuget/v3/flat2/", "@type": "PackageBaseAddress/3.0.0" }] }
async function getPackageBaseAddress(fetchImpl, serviceIndexUrl) {
    const index = await fetchJson(fetchImpl, serviceIndexUrl);
    const resource = (index?.resources ?? []).find(entry => String(entry?.['@type'] ?? '').startsWith('PackageBaseAddress/'));
    const address = resource?.['@id'];
    return typeof address === 'string' ? (address.endsWith('/') ? address : `${address}/`) : null;
}

async function isNuGetVersionAvailable(fetchImpl, nugetConfigText, id, normalizedVersion) {
    // Only the repository's own dnceng feeds count; a mapped source outside them can never
    // make a version "available" for an auto-sec bump.
    const sources = selectNuGetSources(parseNuGetConfig(nugetConfigText), id)
        .filter(source => APPROVED_SOURCE_PREFIXES.some(prefix => source.url.toLowerCase().startsWith(prefix)));
    for (const source of sources) {
        const baseAddress = await getPackageBaseAddress(fetchImpl, source.url);
        if (!baseAddress) {
            continue;
        }
        const versions = await fetchJson(fetchImpl, `${baseAddress}${id}/index.json`);
        if ((versions?.versions ?? []).some(entry => entry.toLowerCase() === normalizedVersion)) {
            return true;
        }
    }
    return false;
}

/**
 * Look up publish date and approved-feed availability for one package version.
 * Returns `{ ecosystem, name, version, published_at, cooldown_satisfied, available_on_approved_feed }`.
 *
 * NuGet availability follows the repository NuGet.config (`nugetConfigText`): only the
 * sources its package source mapping assigns to the package are probed. When no config
 * text is supplied, `available_on_approved_feed` is `null` (unknown). The approval gate
 * passes `checkAvailability: false`, since it needs only the publish date; availability
 * is then `null`.
 */
async function lookupPackageVersion(ecosystem, name, version, { fetchImpl = fetch, now = new Date(), nugetConfigText = null, checkAvailability = true } = {}) {
    let publishedAt = null;
    let available = null;

    switch (ecosystem) {
        case 'npm': {
            const packument = await fetchJson(fetchImpl, `https://registry.npmjs.org/${npmPackagePath(name)}`);
            publishedAt = packument?.time?.[version] ?? null;
            if (checkAvailability) {
                const mirror = await fetchJson(fetchImpl, `${APPROVED_NPM_REGISTRY}${npmPackagePath(name)}`);
                available = Boolean(mirror?.versions?.[version]);
            }
            break;
        }
        case 'pip': {
            // The repository's uv.lock files resolve from PyPI, so PyPI is the approved source.
            const release = await fetchJson(fetchImpl, `https://pypi.org/pypi/${encodeURIComponent(name)}/${encodeURIComponent(version)}/json`);
            // Files can be uploaded to a release later, and uv may pick a newer wheel, so the
            // cooldown runs from the newest upload so every installable file has aged.
            const uploads = (release?.urls ?? []).map(file => file.upload_time_iso_8601).filter(Boolean)
                .sort((a, b) => Date.parse(a) - Date.parse(b));
            publishedAt = uploads.at(-1) ?? null;
            available = checkAvailability ? release !== null : null;
            break;
        }
        case 'nuget': {
            const id = name.toLowerCase();
            const normalizedVersion = version.toLowerCase();
            const leaf = await fetchJson(fetchImpl, `https://api.nuget.org/v3/registration5-gz-semver2/${id}/${normalizedVersion}.json`);
            // Unlisting a version rewrites `published` to the 1900-01-01 sentinel, which would
            // look past any cooldown, so an unlisted version has no usable publish date:
            //   { "listed": false, "published": "1900-01-01T00:00:00+00:00" }
            // https://learn.microsoft.com/nuget/api/registration-base-url-resource#registration-leaf
            const published = leaf?.published ?? null;
            const unlisted = leaf?.listed === false || (published !== null && new Date(published).getUTCFullYear() <= 1900);
            publishedAt = unlisted ? null : published;
            available = checkAvailability && nugetConfigText ? await isNuGetVersionAvailable(fetchImpl, nugetConfigText, id, normalizedVersion) : null;
            break;
        }
        default:
            throw new Error(`Unsupported ecosystem '${ecosystem}'. Expected npm, pip, or nuget.`);
    }

    return {
        ecosystem,
        name,
        version,
        published_at: publishedAt,
        cooldown_satisfied: isCooldownSatisfied(publishedAt, now),
        available_on_approved_feed: available,
    };
}

/**
 * Every installable release of one package with its publish date, for the fix planner.
 * Returns `[{ version, published_at }]`; an unknown package returns an empty list. The
 * dates follow `lookupPackageVersion`, so a planned target passes the same cooldown gate
 * the publication scrub applies later.
 */
async function listPackageReleases(ecosystem, name, { fetchImpl = fetch } = {}) {
    switch (ecosystem) {
        case 'npm': {
            const packument = await fetchJson(fetchImpl, `https://registry.npmjs.org/${npmPackagePath(name)}`);
            return Object.entries(packument?.versions ?? {})
                // A deprecated release is never a safe upgrade target.
                .filter(([, release]) => !release?.deprecated)
                .map(([version]) => ({ version, published_at: packument.time?.[version] ?? null }));
        }
        case 'pip': {
            const project = await fetchJson(fetchImpl, `https://pypi.org/pypi/${encodeURIComponent(name)}/json`);
            return Object.entries(project?.releases ?? {}).flatMap(([version, files]) => {
                // A release whose files are all yanked is not installable. The cooldown runs
                // from the newest upload of every file, yanked or not, exactly as
                // `lookupPackageVersion` computes it, so publication accepts the planned target.
                const uploads = files.map(file => file.upload_time_iso_8601).filter(Boolean)
                    .sort((a, b) => Date.parse(a) - Date.parse(b));
                return files.some(file => !file.yanked) ? [{ version, published_at: uploads.at(-1) ?? null }] : [];
            });
        }
        default:
            throw new Error(`Unsupported ecosystem '${ecosystem}'. Expected npm or pip.`);
    }
}

/**
 * The lowest release that replaces the vulnerable installed version `from`, or the reason
 * none exists. A target must be a stable release newer than `from` and outside every
 * advisory range (which also places it at or above the patched version of the range
 * `from` is in), non-breaking relative to `from`, and past the cooldown. A first patched
 * version is deliberately not a separate floor: it belongs to one advisory range, and
 * applying it to every installed major would wrongly force 6.x consumers onto 7.x.
 * Reasons: `no-safe-version` (no fixed release exists), `breaking-upgrade-required`
 * (only a major bump, or a 0.x minor bump, fixes it), `no-version-past-cooldown`.
 */
function selectFixTarget(from, { ranges, releases, now }) {
    const fixed = releases.filter(release => {
        const parsed = parseVersion(release.version);
        return parsed !== null && parsed.prerelease === ''
            && (compareVersions(release.version, from) ?? -1) > 0
            && !inVulnerableRanges(release.version, ranges);
    });
    if (!fixed.length) {
        return { reason: 'no-safe-version' };
    }
    const nonBreaking = fixed.filter(release => !isBreakingChange(from, release.version));
    if (!nonBreaking.length) {
        return { reason: 'breaking-upgrade-required' };
    }
    const aged = nonBreaking.filter(release => isCooldownSatisfied(release.published_at, now))
        .sort((a, b) => compareVersions(a.version, b.version));
    return aged.length ? { to: aged[0].version } : { reason: 'no-version-past-cooldown' };
}

// Lockfiles the agent has a documented update procedure for, by ecosystem. A manifest
// outside this set is reported as unsupported instead of being left to the agent.
const PLANNABLE_MANIFESTS = {
    npm: new Set(['package-lock.json', 'npm-shrinkwrap.json', 'yarn.lock', 'pnpm-lock.yaml']),
    pip: new Set(['uv.lock']),
};

/**
 * Decide every open alert's disposition before the agent starts, so the agent applies a
 * computed plan instead of re-deriving versions and cooldowns for hundreds of alerts.
 *
 * Dispositions: `dependabot-pr` (an open Dependabot PR covers it), `fix` (the plan lists
 * the exact `from -> to` change), `blocked` (with a reason code the run summary accepts),
 * and `agent` (the planner cannot decide, for example NuGet or an unreadable manifest, so
 * the agent follows the ecosystem rules). Alerts are grouped by package and manifest, and
 * the group's advisory ranges are merged so one target satisfies every alert in it.
 *
 * `readManifest(path)` returns the manifest text or null. `listReleases` returns the
 * registry releases for one package.
 */
async function planAlerts({ alerts, codeScanning, prs, readManifest, listReleases, now = new Date(), concurrency = 6 }) {
    const covered = new Map();
    for (const pr of prs) {
        for (const number of pr.covered_alerts ?? []) {
            covered.set(number, pr.number);
        }
    }

    const entries = [];
    const groups = new Map();
    // Covered alerts need no fix, but their advisories still mark versions vulnerable, so
    // their ranges constrain the target chosen for an uncovered alert on the same package.
    const coveredRanges = new Map();
    const groupKey = alert => JSON.stringify([alert.ecosystem, alert.manifest_path, normalizePackageName(alert.ecosystem, alert.package)]);
    for (const alert of alerts) {
        const entry = { source: 'dependabot', number: alert.number, ecosystem: alert.ecosystem, package: alert.package, manifest_path: alert.manifest_path };
        entries.push(entry);
        if (covered.has(alert.number)) {
            entry.disposition = 'dependabot-pr';
            entry.pr_number = covered.get(alert.number);
            const key = groupKey(alert);
            coveredRanges.set(key, [...(coveredRanges.get(key) ?? []), ...alertVulnerableRanges(alert)]);
        } else if (alert.ecosystem === 'actions') {
            Object.assign(entry, { disposition: 'blocked', reason: 'actions-pin-requires-maintainer' });
        } else if (alert.ecosystem === 'nuget') {
            Object.assign(entry, { disposition: 'agent', note: 'nuget-rules' });
        } else if (!PLANNABLE_MANIFESTS[alert.ecosystem]?.has(basenameOf(String(alert.manifest_path ?? '')).toLowerCase())) {
            // A package.json alert has no installed version to compare, so the agent reads it.
            const reason = alert.ecosystem === 'npm' && basenameOf(String(alert.manifest_path ?? '')).toLowerCase() === 'package.json'
                ? null : 'unsupported-ecosystem';
            Object.assign(entry, reason ? { disposition: 'blocked', reason } : { disposition: 'agent', note: 'no-lockfile' });
        } else {
            const key = groupKey(alert);
            if (!groups.has(key)) {
                groups.set(key, { key, ecosystem: alert.ecosystem, package: alert.package, manifest_path: alert.manifest_path, alerts: [] });
            }
            groups.get(key).alerts.push({ alert, entry });
        }
    }
    for (const alert of codeScanning?.version_alerts ?? []) {
        // Pinned action versions must change together with the repository Actions allow-list.
        entries.push({ source: 'code-scanning', number: alert.number, ecosystem: 'actions', package: null, manifest_path: alert.path ?? null, disposition: 'blocked', reason: 'actions-pin-requires-maintainer' });
    }

    const releaseCache = new Map();
    const loadReleases = (ecosystem, name) => {
        const key = JSON.stringify([ecosystem, normalizePackageName(ecosystem, name)]);
        if (!releaseCache.has(key)) {
            releaseCache.set(key, listReleases(ecosystem, name).then(releases => ({ releases }), () => ({ releases: null })));
        }
        return releaseCache.get(key);
    };

    const fixes = [];
    const queue = [...groups.values()];
    const planGroup = async group => {
        const text = readManifest(group.manifest_path);
        const ranges = [...new Set([...group.alerts.flatMap(({ alert }) => alertVulnerableRanges(alert)), ...(coveredRanges.get(group.key) ?? [])])];
        const installed = text === null ? [] : [...new Set(manifestPackageVersions(group.manifest_path, text, group.ecosystem, group.package))];
        const vulnerable = installed.filter(version => parseVersion(version) !== null && inVulnerableRanges(version, ranges));
        const decide = (disposition, extra) => group.alerts.forEach(({ entry }) => Object.assign(entry, { disposition }, extra));
        if (!vulnerable.length) {
            decide('agent', { note: text === null ? 'manifest-unreadable' : 'no-vulnerable-version-in-manifest' });
            return;
        }
        const { releases } = await loadReleases(group.ecosystem, group.package);
        if (releases === null) {
            decide('agent', { note: 'registry-lookup-failed' });
            return;
        }
        const results = vulnerable.sort((a, b) => compareVersions(a, b) ?? 0)
            .map(from => ({ from, ...selectFixTarget(from, { ranges, releases, now }) }));
        const failed = results.find(result => !result.to);
        if (failed) {
            decide('blocked', { reason: failed.reason });
            return;
        }
        // Publication pairs each new version with the version it replaced through the
        // lockfile's occurrence key. A format without keys (uv.lock) cannot tell which
        // installed copy became which target, so a multi-major plan would be rejected as
        // a breaking change; leave it to the agent rather than publish an unapprovable plan.
        const reader = results.length > 1 ? manifestReader(group.manifest_path) : null;
        if (reader && reader(text).some(entry => normalizePackageName(group.ecosystem, entry.name) === normalizePackageName(group.ecosystem, group.package) && entry.key === undefined)) {
            decide('agent', { note: 'multiple-versions-unpairable' });
            return;
        }
        const numbers = group.alerts.map(({ alert }) => alert.number).sort((a, b) => a - b);
        decide('fix');
        for (const { from, to } of results) {
            fixes.push({ ecosystem: group.ecosystem, manifest_path: group.manifest_path, package: group.package, from, to, alerts: numbers });
        }
    };
    await Promise.all(Array.from({ length: Math.min(concurrency, queue.length) }, async () => {
        while (queue.length) {
            const group = queue.shift();
            try {
                await planGroup(group);
            } catch {
                // An unparsable manifest or unexpected registry payload must not fail
                // collection; the agent evaluates this group with the ecosystem rules.
                group.alerts.forEach(({ entry }) => Object.assign(entry, { disposition: 'agent', note: 'plan-error' }));
            }
        }
    }));

    fixes.sort((a, b) => a.manifest_path.localeCompare(b.manifest_path) || a.package.localeCompare(b.package) || (compareVersions(a.from, b.from) ?? 0));
    entries.sort((a, b) => a.source.localeCompare(b.source) || a.number - b.number);
    const counts = { alerts: entries.length, 'dependabot-pr': 0, fix: 0, agent: 0, blocked: {} };
    for (const entry of entries) {
        if (entry.disposition === 'blocked') {
            counts.blocked[entry.reason] = (counts.blocked[entry.reason] ?? 0) + 1;
        } else {
            counts[entry.disposition]++;
        }
    }
    return { counts, fixes, alerts: entries };
}

function readApprovalRequests(agentOutput) {
    const items = Array.isArray(agentOutput?.items) ? agentOutput.items : [];
    const seen = new Set();
    const requests = [];
    for (const item of items) {
        if (item?.type !== 'approve_dependabot_pr') {
            continue;
        }
        const prNumber = Number(item.pr_number);
        const headSha = String(item.head_sha ?? '').trim().toLowerCase();
        if (!Number.isInteger(prNumber) || prNumber <= 0 || !/^[0-9a-f]{40}$/.test(headSha) || seen.has(prNumber)) {
            continue;
        }
        seen.add(prNumber);
        requests.push({ prNumber, headSha });
    }
    return requests.slice(0, MAX_EVALUATED_REQUESTS);
}

async function getFileText(github, owner, repo, path, ref) {
    const response = await github.rest.repos.getContent({ owner, repo, path, ref, mediaType: { format: 'raw' } });
    if (typeof response.data !== 'string') {
        throw new Error('Invalid manifest contents');
    }
    return response.data;
}

function normalizeAlert(alert) {
    const ecosystem = alert.dependency?.package?.ecosystem ?? '';
    const name = alert.dependency?.package?.name ?? '';
    // Keep every range the advisory lists for this package, not just the one matching
    // the installed version, so a target in a later vulnerable interval is rejected.
    const ranges = [
        alert.security_vulnerability?.vulnerable_version_range,
        ...(alert.security_advisory?.vulnerabilities ?? [])
            .filter(vulnerability => vulnerability.package?.ecosystem === ecosystem
                && normalizePackageName(ecosystem, vulnerability.package?.name ?? '') === normalizePackageName(ecosystem, name))
            .map(vulnerability => vulnerability.vulnerable_version_range),
    ].filter(range => typeof range === 'string' && range.trim());
    return {
        number: alert.number,
        ecosystem,
        package: name,
        manifest_path: alert.dependency?.manifest_path ?? '',
        first_patched_version: alert.security_vulnerability?.first_patched_version?.identifier ?? null,
        vulnerable_ranges: [...new Set(ranges)],
        malware: false,
    };
}

// Only an ancestor base makes headContents a proof of the merge result. Otherwise a
// vulnerable occurrence introduced on main can survive a merge despite a patched head.
// Compare immutable SHAs rather than refs that can move during the request.
// https://docs.github.com/rest/commits/commits#compare-two-commits
async function baseIsAncestorOfHead(github, owner, repo, baseSha, headSha) {
    if (!/^[0-9a-f]{40}$/.test(baseSha ?? '') || !/^[0-9a-f]{40}$/.test(headSha ?? '')) {
        return false;
    }
    const { data } = await github.rest.repos.compareCommitsWithBasehead({ owner, repo, basehead: `${baseSha}...${headSha}` });
    return ['ahead', 'identical'].includes(data.status) && data.merge_base_commit?.sha === baseSha;
}

async function collectGateInput(github, owner, repo, request, { fetchImpl, now, botLogin, lookupCache = new Map() }) {
    const { data: pull } = await github.rest.pulls.get({ owner, repo, pull_number: request.prNumber });
    const pr = {
        number: pull.number,
        state: pull.state,
        draft: Boolean(pull.draft),
        user_login: pull.user?.login ?? '',
        head_sha: pull.head?.sha ?? '',
        head_ref: pull.head?.ref ?? '',
        base_sha: pull.base?.sha ?? '',
        base_ref: pull.base?.ref ?? '',
        title: pull.title ?? '',
        body: pull.body ?? '',
    };
    const baseIsAncestor = await baseIsAncestorOfHead(github, owner, repo, pr.base_sha, pr.head_sha);

    const files = (await github.paginate(github.rest.pulls.listFiles, { owner, repo, pull_number: pr.number, per_page: 100 }))
        .map(file => ({ filename: file.filename, status: file.status, previous_filename: file.previous_filename }));
    const commits = (await github.paginate(github.rest.pulls.listCommits, { owner, repo, pull_number: pr.number, per_page: 100 }))
        .map(commit => ({ author_login: commit.author?.login ?? '', verified: commit.commit?.verification?.verified === true }));

    // Compare full base/head file contents instead of the PR patch: GitHub omits the
    // patch for large lockfiles, and a missing patch must not hide a registry change.
    // The head text also proves which manifests an update actually touched.
    const sourceChanges = [];
    const headContents = {};
    const baseContents = {};
    const versionChangesByKey = new Map();
    const ecosystem = ecosystemFromBranch(pr.head_ref);
    for (const file of files.filter(entry => isAllowedManifest(entry.filename))) {
        // REST file metadata identifies which side is absent and the original path
        // of a rename: { filename: "new/yarn.lock", status: "renamed",
        // previous_filename: "old/yarn.lock" }. A 404 on an expected side is not
        // evidence of absence; losing its old versions would hide major upgrades.
        // https://docs.github.com/rest/pulls/pulls#list-pull-requests-files
        if (!['added', 'removed', 'modified', 'renamed', 'changed', 'copied'].includes(file.status)
            || (file.status === 'renamed' && (typeof file.previous_filename !== 'string'
                || !isCanonicalRepoPath(file.previous_filename) || !isAllowedManifest(file.previous_filename)
                || basenameOf(file.previous_filename) !== basenameOf(file.filename)))) {
            throw new Error('Invalid manifest file status');
        }
        const basePath = file.status === 'renamed' ? file.previous_filename : file.filename;
        const baseText = file.status === 'added' ? '' : await getFileText(github, owner, repo, basePath, pr.base_sha);
        const headText = file.status === 'removed' ? '' : await getFileText(github, owner, repo, file.filename, pr.head_sha);
        headContents[file.filename] = headText;
        baseContents[file.filename] = baseText;
        sourceChanges.push({ filename: file.filename, newSources: findNewSources(baseText, headText, file.filename) });
        if (ecosystem && ecosystem !== 'actions') {
            for (const change of manifestVersionChanges(file.filename, baseText, headText, ecosystem)) {
                const key = `${normalizePackageName(ecosystem, change.name)}@${change.to}`;
                const existing = versionChangesByKey.get(key);
                if (existing) {
                    existing.from = [...new Set([...existing.from, ...change.from])];
                } else {
                    versionChangesByKey.set(key, { ...change, from: [...change.from] });
                }
            }
        }
    }
    const versionChanges = [...versionChangesByKey.values()];

    const alerts = (await github.paginate('GET /repos/{owner}/{repo}/dependabot/alerts', { owner, repo, state: 'open', per_page: 100 }))
        .map(normalizeAlert);
    const malware = await github.paginate('GET /repos/{owner}/{repo}/dependabot/alerts', { owner, repo, state: 'open', classification: 'malware', per_page: 100 });
    const malwareNumbers = new Set(malware.map(alert => alert.number));
    for (const alert of alerts) {
        alert.malware = malwareNumbers.has(alert.number);
    }

    const { checkRuns, statuses } = await fetchCiState(github, owner, repo, pr.head_sha);

    const reviews = (await github.paginate(github.rest.pulls.listReviews, { owner, repo, pull_number: pr.number, per_page: 100 }))
        .map(review => ({ user_login: review.user?.login ?? '', state: review.state, commit_id: review.commit_id }));

    const packageInfo = {};
    if (ecosystem && ecosystem !== 'actions') {
        const targets = parseDependabotUpdates(pr.title, pr.body).map(update => ({ name: update.name, to: update.to }));
        // Past the cap the gate already fails, so skip one registry request per change.
        if (versionChanges.length <= MAX_VERSION_CHANGES) {
            targets.push(...versionChanges);
        }
        for (const { name, to } of targets) {
            const key = `${name}@${to}`;
            if (key in packageInfo) {
                continue;
            }
            const cacheKey = `${ecosystem}:${normalizePackageName(ecosystem, name)}@${to}`;
            try {
                if (!lookupCache.has(cacheKey)) {
                    lookupCache.set(cacheKey, await lookupPackageVersion(ecosystem, name, to, { fetchImpl, now, checkAvailability: false }));
                }
                packageInfo[key] = lookupCache.get(cacheKey);
            } catch {
                // A failed lookup leaves the entry missing, which fails the cooldown gate closed.
            }
        }
    }

    return { pr, baseIsAncestor, expectedHeadSha: request.headSha, files, commits, alerts, checkRuns, statuses, sourceChanges, headContents, baseContents, versionChanges, packageInfo, reviews, now, botLogin };
}

/**
 * Entry point for the `approve-dependabot-pr` safe-output job (actions/github-script).
 * Reads approval requests from the agent output, re-verifies all gates, and approves
 * only the PRs that pass. Staged mode logs decisions without submitting reviews.
 *
 * `github` performs all reads with the job's GITHUB_TOKEN (which carries
 * `security-events: read` for Dependabot alerts); `approver` is an Octokit client for
 * the Aspire bot App and is used only to submit the APPROVE review.
 */
async function runApprovalJob(options) {
    try {
        return await executeApprovalJob(options);
    } catch {
        // Input parsing, file I/O, and summary transport can echo private text too.
        options.core.setFailed('Auto-sec approval failed: gate-evaluation-failed.');
        return [];
    }
}

async function executeApprovalJob({ github, approver = github, context, core, fs = require('node:fs'), env = process.env, fetchImpl = fetch, now = new Date() }) {
    const outputPath = env.GH_AW_AGENT_OUTPUT;
    if (!outputPath || !fs.existsSync(outputPath)) {
        core.info('No agent output found; nothing to approve.');
        return [];
    }

    const requests = readApprovalRequests(JSON.parse(fs.readFileSync(outputPath, 'utf8')));
    const staged = env.GH_AW_SAFE_OUTPUTS_STAGED === 'true';
    const botLogin = env.AUTO_SEC_BOT_LOGIN || DEFAULT_BOT_LOGIN;
    const { owner, repo } = context.repo;
    const results = [];
    const lookupCache = new Map();
    let approvalAttempts = 0;

    for (const request of requests) {
        let result;
        if (approvalAttempts >= MAX_APPROVALS) {
            results.push({ pr: request.prNumber, decision: 'skip', reasons: ['approval-limit-reached'], fixedAlerts: [] });
            core.info(`#${request.prNumber}: skip approval-limit-reached`);
            continue;
        }
        let failureReason = 'gate-evaluation-failed';
        try {
            const input = await collectGateInput(github, owner, repo, request, { fetchImpl, now, botLogin, lookupCache });
            result = { pr: request.prNumber, ...evaluateApprovalGates(input) };
            if (result.decision === 'approve' && !staged) {
                // The gates take many requests; Dependabot can rebase meanwhile, and an
                // approval on the older commit could still count for the new head, or the PR can
                // be retargeted away from the branch its alerts describe.
                const { data: live } = await github.rest.pulls.get({ owner, repo, pull_number: request.prNumber });
                // It can also be closed or converted to draft; an approval submitted then would
                // still count once the PR is reopened or marked ready.
                if (live.head?.sha !== request.headSha) {
                    result = { ...result, decision: 'skip', reasons: ['head-sha-mismatch'] };
                } else if (live.state !== 'open' || live.draft) {
                    result = { ...result, decision: 'skip', reasons: ['not-open'] };
                } else if (live.base?.ref !== BASE_BRANCH) {
                    result = { ...result, decision: 'skip', reasons: ['wrong-base-branch'] };
                } else if (live.base?.sha !== input.pr.base_sha) {
                    // A moved base invalidates the contents used for the alert proof, even
                    // if it happens to remain an ancestor. Re-evaluate on the next run.
                    result = { ...result, decision: 'skip', reasons: ['base-sha-mismatch'] };
                } else {
                    // CI was read before the registry lookups; a re-run or late status can turn
                    // the same SHA pending or red in the meantime, so read it again right before
                    // the review is submitted.
                    const liveCi = await fetchCiState(github, owner, repo, request.headSha);
                    const ci = ciReasons(liveCi.checkRuns, liveCi.statuses);
                    if (ci.length > 0) {
                        result = { ...result, decision: 'skip', reasons: ci };
                    } else if (!await baseIsAncestorOfHead(github, owner, repo, live.base.sha, request.headSha)) {
                        result = { ...result, decision: 'skip', reasons: ['base-not-in-head'] };
                    }
                }
            }
            if (result.decision === 'approve') {
                // Reserve the attempt before submission: a transport failure can follow a
                // successful remote review, so it must still consume the submission quota.
                approvalAttempts++;
            }
            if (result.decision === 'approve' && !staged) {
                failureReason = 'approval-submission-failed';
                await approver.rest.pulls.createReview({
                    owner,
                    repo,
                    pull_number: request.prNumber,
                    commit_id: request.headSha,
                    event: 'APPROVE',
                    body: 'Automated dependency review: this update passed the auto-sec checks (package sources unchanged, checks green, non-breaking, and past the 7-day cooldown).',
                });
            }
        } catch {
            result = { pr: request.prNumber, decision: 'skip', reasons: [failureReason], fixedAlerts: [] };
            core.setFailed(`Auto-sec approval failed: ${failureReason}.`);
        }

        results.push(result);
        core.info(`#${result.pr}: ${result.decision}${staged ? ' (staged)' : ''} ${publicReasons(result.reasons).join(',')}`);
    }

    const approved = results.filter(result => result.decision === 'approve').length;
    await core.summary
        .addHeading('auto-sec Dependabot approvals', 3)
        .addRaw(`Requests: ${results.length}. Approved: ${approved}${staged ? ' (staged)' : ''}. Skipped: ${results.length - approved}.\n\n`)
        .addRaw(results.map(result => `- #${result.pr}: ${result.decision}${result.reasons.length ? ` (${publicReasons(result.reasons).join(', ')})` : ''}`).join('\n'))
        .write();

    return results;
}

// The run log and job summary are public. Reasons that would reveal which PR touches an
// alert class the workflow keeps private are reported under a generic code.
const PUBLIC_REASON_CODES = new Map([['malware-requires-review', 'human-review-required']]);

function publicReasons(reasons) {
    return [...new Set(reasons.map(reason => PUBLIC_REASON_CODES.get(reason) ?? reason))];
}

/**
 * Runs in the safe_outputs job before the push handler. gh-aw's push-to-pull-request-branch
 * needs `target: "*"` on a scheduled run and only filters by label and title prefix, so a
 * mislabeled PR on another branch would otherwise be pushable. Every requested push must
 * name an open bot-authored PR whose head is AUTO_SEC_BRANCH in this repository; any
 * other request fails the step, which stops the job before the handler pushes anything.
 */
async function runPushTargetGate({ github, context, core, fs = require('node:fs'), env = process.env }) {
    const outputPath = env.GH_AW_AGENT_OUTPUT;
    const agentOutput = outputPath && fs.existsSync(outputPath) ? JSON.parse(fs.readFileSync(outputPath, 'utf8')) : {};
    const items = (Array.isArray(agentOutput?.items) ? agentOutput.items : []).filter(item => item?.type === 'push_to_pull_request_branch');
    const { owner, repo } = context.repo;
    const fullName = `${owner}/${repo}`.toLowerCase();
    const botLogin = env.AUTO_SEC_BOT_LOGIN || DEFAULT_BOT_LOGIN;
    const violations = [];

    for (const item of items) {
        const prNumber = Number(item.pull_request_number);
        if (!Number.isInteger(prNumber) || prNumber <= 0) {
            violations.push({ pr: null, reason: 'missing-pull-request-number' });
            continue;
        }
        const { data: pr } = await github.rest.pulls.get({ owner, repo, pull_number: prNumber });
        if (pr.state !== 'open') {
            violations.push({ pr: prNumber, reason: 'not-open' });
        } else if (pr.head?.ref !== AUTO_SEC_BRANCH) {
            violations.push({ pr: prNumber, reason: 'wrong-head-branch' });
        } else if (String(pr.head?.repo?.full_name ?? '').toLowerCase() !== fullName) {
            violations.push({ pr: prNumber, reason: 'wrong-head-repository' });
        } else if (pr.base?.ref !== BASE_BRANCH) {
            violations.push({ pr: prNumber, reason: 'wrong-base-branch' });
        } else if (pr.user?.login !== botLogin) {
            // A matching branch name does not establish ownership of its existing diff.
            violations.push({ pr: prNumber, reason: 'wrong-author' });
        }
    }

    if (violations.length > 0) {
        core.setFailed(`auto-sec pushes may only target the open ${AUTO_SEC_BRANCH} pull request: ${violations.map(v => `${v.pr === null ? 'unknown' : `#${v.pr}`} ${v.reason}`).join('; ')}`);
    } else {
        core.info(`Push target gate passed for ${items.length} request(s).`);
    }
    return { requests: items.length, violations };
}

/**
 * Prevents the create handler from recreating a live or unowned branch. A stale ref
 * is reusable only when it still names the exact head of a closed bot-authored PR.
 */
async function runCreateTargetGate({ github, context, core, fs = require('node:fs'), env = process.env }) {
    const outputPath = env.GH_AW_AGENT_OUTPUT;
    const output = outputPath && fs.existsSync(outputPath) ? JSON.parse(fs.readFileSync(outputPath, 'utf8')) : {};
    const items = (Array.isArray(output?.items) ? output.items : []).filter(item => item?.type === 'create_pull_request');
    const { owner, repo } = context.repo;
    const fullName = `${owner}/${repo}`.toLowerCase();
    const botLogin = env.AUTO_SEC_BOT_LOGIN || DEFAULT_BOT_LOGIN;
    const violations = [];
    for (const item of items) {
        if (item.branch !== AUTO_SEC_BRANCH) {
            violations.push('wrong-head-branch');
            continue;
        }
        try {
            // Do not filter by author, label, or base: any open PR using this branch
            // must block deletion, including a mislabeled or unexpectedly owned PR.
            const open = await github.paginate(github.rest.pulls.list, { owner, repo, state: 'open', head: `${owner}:${AUTO_SEC_BRANCH}`, per_page: 100 });
            if (open.length > 0) {
                violations.push('open-pull-request-exists');
                continue;
            }
            let branch;
            try {
                ({ data: branch } = await github.rest.repos.getBranch({ owner, repo, branch: AUTO_SEC_BRANCH }));
            } catch (error) {
                if (error?.status === 404) {
                    continue;
                }
                throw error;
            }
            const closed = await github.paginate(github.rest.pulls.list, { owner, repo, state: 'closed', head: `${owner}:${AUTO_SEC_BRANCH}`, per_page: 100 });
            if (branch.protected || !/^[0-9a-f]{40}$/.test(branch.commit?.sha ?? '')
                || !closed.some(pr => pr.state === 'closed' && pr.head?.ref === AUTO_SEC_BRANCH
                    && pr.head?.sha === branch.commit.sha
                    && String(pr.head?.repo?.full_name ?? '').toLowerCase() === fullName
                    && pr.base?.ref === BASE_BRANCH && pr.user?.login === botLogin
                    && pr.title?.startsWith('[auto-sec]') && pr.labels?.some(label => label.name === 'auto-sec'))) {
                violations.push('untrusted-existing-branch');
            }
        } catch {
            violations.push('gate-evaluation-failed');
        }
    }
    if (violations.length > 0) {
        core.setFailed(`auto-sec create target gate failed: ${[...new Set(violations)].join('; ')}`);
    } else {
        core.info(`Create target gate passed for ${items.length} request(s).`);
    }
    return { requests: items.length, violations };
}

// Split a `git format-patch` file into per-file diffs. Commit headers and messages before
// the first `diff --git` line are skipped:
//   diff --git a/extension/package.json b/extension/package.json
//   index 1111111..2222222 100644
//   --- a/extension/package.json
//   +++ b/extension/package.json
//   @@ -10,7 +10,7 @@
//      "dependencies": {
//   -    "lodash": "^4.17.20",
//   +    "lodash": "^4.17.21",
// Hunk bodies are consumed by the line counts in their `@@` header, so a hunk can never
// swallow the next `diff --git` header. Each file diff records its `index <old>..<new>`
// blob IDs, its hunks (for rebuilding the patched file), and its change blocks (runs of
// removed then added lines between context lines).
function parsePatchFileDiffs(patchText) {
    const diffs = [];
    let current = null;
    const lines = String(patchText ?? '').split('\n').map(line => line.replace(/\r$/, ''));
    for (let index = 0; index < lines.length; index++) {
        const line = lines[index];
        if (/^From [0-9a-f]{40} Mon Sep 17 00:00:00 2001$/.test(line)) {
            current = null;
            continue;
        }
        if (line.startsWith('diff --git ')) {
            const paths = /^diff --git a\/(\S+) b\/(\S+)$/.exec(line);
            current = { oldPath: paths?.[1] ?? null, newPath: paths?.[2] ?? null, parseable: Boolean(paths), metadata: [], oldBlob: null, headers: new Set(), hunks: [], blocks: [] };
            diffs.push(current);
            continue;
        }
        if (!current) {
            continue;
        }
        const hunk = /^@@ -(\d+)(?:,(\d+))? \+\d+(?:,(\d+))? @@(?: (.*))?$/.exec(line);
        if (!hunk) {
            const blobs = /^index ([0-9a-f]{7,40})\.\.([0-9a-f]{7,40})(?: (?:100644|100755))?$/.exec(line);
            const header = blobs ? 'index' : line === `--- a/${current.oldPath}` ? 'old' : line === `+++ b/${current.newPath}` ? 'new' : null;
            if (header && (current.headers.has(header) || current.hunks.length > 0)) {
                current.metadata.push(line);
            } else if (blobs) {
                current.oldBlob = blobs[1];
            } else if (!header && line !== '' && line !== '-- '
                && !/^\d+\.\d+\.\d+(?:\.windows\.\d+| \(Apple Git-\d+\))?$/.test(line)) {
                // Reject opaque text between hunks and in diff metadata, not just known
                // advisory words: format-patch transport is itself a public carrier.
                current.metadata.push(line);
            }
            if (header) {
                current.headers.add(header);
            }
            continue;
        }
        let oldRemaining = hunk[2] === undefined ? 1 : Number(hunk[2]);
        let newRemaining = hunk[3] === undefined ? 1 : Number(hunk[3]);
        const parsedHunk = { oldStart: Number(hunk[1]), oldCount: oldRemaining, heading: hunk[4] ?? '', lines: [] };
        current.hunks.push(parsedHunk);
        let block = null;
        while ((oldRemaining > 0 || newRemaining > 0) && index + 1 < lines.length) {
            const body = lines[index + 1];
            const marker = body[0];
            if (marker === '\\') {
                // Reconstruction assumes newline-terminated lines. Never discard Git's
                // EOF marker and validate content different from what the handler applies.
                current.parseable = false;
                break;
            }
            if (marker === ' ' || body === '') {
                block = null;
                parsedHunk.lines.push({ marker: ' ', text: body.slice(1) });
                oldRemaining--;
                newRemaining--;
            } else if (marker === '-' || marker === '+') {
                if (!block || (marker === '-' && block.added.length > 0)) {
                    block = { removed: [], added: [] };
                    current.blocks.push(block);
                }
                (marker === '-' ? block.removed : block.added).push(body.slice(1));
                parsedHunk.lines.push({ marker, text: body.slice(1) });
                marker === '-' ? oldRemaining-- : newRemaining--;
            } else {
                break;
            }
            index++;
        }
        if (oldRemaining !== 0 || newRemaining !== 0) {
            current.parseable = false;
        }
    }
    for (const diff of diffs) {
        diff.parseable &&= diff.headers.size === 3 && diff.hunks.length > 0;
    }
    return diffs;
}

// Applies parsed hunks to `baseText` at their stated line numbers, requiring every context
// and removed line to match exactly. Returns the patched text, or null when it does not apply.
function applyHunks(baseText, hunks) {
    const base = baseText.split('\n');
    const out = [];
    let position = 0;
    for (const hunk of hunks) {
        // `@@ -N,0` names the line after which the insertion happens.
        const start = hunk.oldCount === 0 ? hunk.oldStart : hunk.oldStart - 1;
        if (start < position || start > base.length) {
            return null;
        }
        out.push(...base.slice(position, start));
        position = start;
        for (const { marker, text } of hunk.lines) {
            if (marker === '+') {
                out.push(text);
                continue;
            }
            if (base[position] !== text) {
                return null;
            }
            if (marker === ' ') {
                out.push(text);
            }
            position++;
        }
    }
    out.push(...base.slice(position));
    return out.join('\n');
}

// Git's object ID for a blob, used to match the `index <old>..<new>` line of a patch to the
// exact file content it was generated from. This is git's identity scheme, not a security
// hash: https://git-scm.com/book/en/v2/Git-Internals-Git-Objects
function gitBlobId(text) {
    const body = Buffer.from(text, 'utf8');
    return require('node:crypto').createHash('sha1').update(`blob ${body.length}\0`).update(body).digest('hex');
}

/**
 * Checks the contents of an agent patch before the create or push handler applies it.
 * The handler's file allowlist admits executable manifests, so each changed package.json,
 * pyproject.toml, or Directory.Packages.props is rebuilt in full: the base is the candidate
 * from `readBaseTexts(path)` whose git blob ID matches the diff's `index` line, the hunks
 * must apply to it exactly, and `isVersionOnlyEdit` must accept the result (which, for
 * package.json, also requires the parsed documents to differ only inside dependency maps,
 * so `"preinstall": "1.0.0"` -> `"1.0.1"` fails). No file may add a package source that is
 * neither approved nor already referenced, outside package metadata, by the lines it
 * replaces or by the exact base the diff names (see `findNewSources`). No added line may contain advisory
 * text, and comment-capable lockfiles may not gain comments. Every other file must also
 * rebuild in full, and every new lockfile artifact must name the package and version its
 * entry claims (see `unboundLockfileArtifacts`). Each rebuilt file's original base and
 * final head are recorded in `rebuiltFiles`. Returns `{ path, reason }` violations.
 */
function checkPatchContents(patchText, readBaseTexts = () => [], rebuiltFiles = new Map()) {
    const violations = [];
    // A later commit in the same patch applies on top of the file an earlier one produced.
    const rebuilt = new Map();
    for (const diff of parsePatchFileDiffs(patchText)) {
        const path = diff.newPath ?? diff.oldPath ?? '(unknown)';
        if (!diff.parseable || diff.oldPath !== diff.newPath || !isCanonicalRepoPath(path)) {
            violations.push({ path, reason: 'unsupported-file-diff' });
            continue;
        }
        if (diff.metadata.length > 0) {
            violations.push({ path, reason: 'unsupported-file-diff' });
            continue;
        }
        const candidates = [...(rebuilt.get(path) ?? []), ...(readBaseTexts(path, diff.oldBlob) ?? [])].filter(text => typeof text === 'string');
        // Only the exact file the diff was generated from (its `index` blob ID) may authorize
        // anything: a stale auto-sec branch copy must not vouch for a patch based on main.
        const base = diff.oldBlob ? candidates.find(text => gitBlobId(text).startsWith(diff.oldBlob)) : undefined;
        const normalizedBase = base?.replace(/\r\n/g, '\n');
        // Git may append a function/context label after `@@`. It must come from the
        // trusted base, not arbitrary prose that never appears in the hunk body.
        if (diff.hunks.some(hunk => hunk.heading && !normalizedBase?.split('\n').some(line => line.includes(hunk.heading)))) {
            violations.push({ path, reason: 'unsupported-file-diff' });
            continue;
        }
        const head = normalizedBase === undefined ? null : applyHunks(normalizedBase, diff.hunks);
        if (VERSION_ONLY_MANIFEST_BASENAMES.has(basenameOf(path).toLowerCase())
            && (head === null || !isVersionOnlyEdit(path, normalizedBase, head))) {
            violations.push({ path, reason: 'non-version-manifest-edit' });
        } else if (head === null) {
            // Lockfile artifacts and introduced versions can only be proven from the full file.
            violations.push({ path, reason: 'unreconstructable-file-diff' });
        } else {
            rebuilt.set(path, [head, ...(rebuilt.get(path) ?? [])]);
            if (unboundLockfileArtifacts(path, normalizedBase, head).length > 0) {
                violations.push({ path, reason: 'unbound-lockfile-artifact' });
            }
            // The first diff of a path names the file the whole patch series started from.
            rebuiltFiles.set(path, { base: rebuiltFiles.get(path)?.base ?? normalizedBase, head });
        }
        // Each block's added lines are contiguous in the new file; the break line keeps the
        // metadata scanner from reading separate blocks (or files) as one JSON fragment.
        // Without a matching base, only the lines the diff replaces can vouch for a source.
        const segmentBreak = '\0';
        const removed = diff.blocks.map(block => block.removed.join('\n')).join(`\n${segmentBreak}\n`);
        const added = diff.blocks.map(block => block.added.join('\n')).join(`\n${segmentBreak}\n`);
        if (findNewSources([...(normalizedBase === undefined ? [] : [normalizedBase]), removed].join(`\n${segmentBreak}\n`), added, path, segmentBreak).length > 0) {
            violations.push({ path, reason: 'new-package-source' });
        }
        // The patch becomes public, so no added line may carry advisory text, and lockfiles,
        // which skip the version-only check, may not gain comments to carry free text.
        const addedLines = diff.blocks.flatMap(block => block.added);
        if (addedLines.some(line => PUBLIC_FORBIDDEN_TOKEN.test(line))) {
            violations.push({ path, reason: 'forbidden-public-text' });
        }
        if (COMMENT_LOCKFILE_BASENAMES.has(basenameOf(path).toLowerCase()) && addedLines.some(hasLockfileComment)) {
            violations.push({ path, reason: 'lockfile-comment' });
        }
        if (isLockfile(path)
            && !addedLines.some(line => PUBLIC_FORBIDDEN_TOKEN.test(line))
            && !addedLines.some(hasLockfileComment)
            && (addedLines.some(line => !isPublicLockfileLine(path, line))
                || (METADATA_LOCKFILE_BASENAMES.has(basenameOf(path).toLowerCase())
                    && head !== null && !isPublicJsonLockfileChanges(normalizedBase, head))
                || (['yarn.lock', 'pnpm-lock.yaml'].includes(basenameOf(path).toLowerCase())
                    && head !== null && !isPublicYamlLockfileChanges(path, normalizedBase, head)))) {
            violations.push({ path, reason: 'unsupported-lockfile-text' });
        }
    }
    if (violations.length === 0) {
        violations.push(...checkLockfileMetadataTransitions(rebuiltFiles));
    }
    return violations;
}

// Compare final reconstructed files, not intermediate commits in a patch series.
// A package-wide transition cannot authorize rewriting an unchanged installed copy's
// checksum. New/re-keyed entries at an already installed version must preserve metadata.
function checkLockfileMetadataTransitions(rebuiltFiles) {
    const directory = require('node:path').posix.dirname;
    const transitions = [...rebuiltFiles].flatMap(([path, { base, head }]) => {
        const ecosystem = PATH_ECOSYSTEMS.get(basenameOf(path).toLowerCase());
        return ecosystem ? manifestVersionChanges(path, base, head, ecosystem)
            .filter(change => !change.from.length || change.from.some(version => !sameVersion(version, change.to)))
            .map(change => ({ ...change, path, ecosystem })) : [];
    });
    if (!transitions.length) {
        return [{ path: '(patch)', reason: 'no-version-transitions' }];
    }
    const violations = [];
    for (const [path, { base, head }] of rebuiltFiles) {
        if (!isLockfile(path)) {
            continue;
        }
        const ecosystem = PATH_ECOSYSTEMS.get(basenameOf(path).toLowerCase());
        const before = lockfileMetadataRecords(path, base);
        const after = lockfileMetadataRecords(path, head);
        const sameIdentity = (a, b) => normalizePackageName(ecosystem, a.name) === normalizePackageName(ecosystem, b.name);
        const targetTransition = entry => transitions.some(change => change.path === path
            && sameIdentity(change, entry) && sameVersion(change.to, entry.version));
        const sameMetadata = (a, b) => jsonDifferencePaths(a, b).length === 0;
        for (const record of after) {
            const oldOccurrences = before.filter(entry => entry.key === record.key);
            const newOccurrences = after.filter(entry => entry.key === record.key);
            const previous = oldOccurrences[0];
            const ambiguous = oldOccurrences.length > 1 || newOccurrences.length > 1;
            let bound = previous && sameMetadata(previous.metadata, record.metadata);
            if (ambiguous) {
                // Duplicate selectors/tables have no unique owning transition. Preserve
                // their complete multiset rather than borrowing another copy's metadata.
                const sameRecord = candidate => sameMetadata(candidate.metadata, record.metadata)
                    && candidate.entries.length === record.entries.length
                    && candidate.entries.every(entry => record.entries.some(other =>
                        sameIdentity(entry, other) && sameVersion(entry.version, other.version)));
                bound = oldOccurrences.filter(sameRecord).length === newOccurrences.filter(sameRecord).length;
            }
            if (!bound && !ambiguous && record.entries.length) {
                bound = record.entries.every(entry => {
                    const old = previous?.entries.find(candidate => sameIdentity(candidate, entry));
                    if (old) {
                        return !sameVersion(old.version, entry.version) && targetTransition(entry);
                    }
                    const existing = before.filter(candidate => candidate.entries.some(oldEntry =>
                        sameIdentity(oldEntry, entry) && sameVersion(oldEntry.version, entry.version)));
                    return existing.length
                        ? existing.some(candidate => sameMetadata(candidate.metadata, record.metadata))
                        : targetTransition(entry);
                });
            }
            if (record.json && record.entries.length && record.metadata.name !== previous?.metadata.name
                && (previous?.metadata.name !== undefined || record.metadata.name !== record.entries[0].name)) {
                bound = false;
            }
            if (jsonDifferencePaths(previous?.references ?? {}, record.references ?? {}).length > 0) {
                bound &&= Object.entries(record.references).every(([key, ref]) => {
                    if (sameMetadata(previous?.references?.[key], ref)) {
                        return true;
                    }
                    return typeof ref.selector === 'string' && !/\s|\|\|/.test(ref.selector)
                        && isPublicLockfileVersion(ref.selector)
                        && after.some(candidate => candidate.entries.some(entry => sameIdentity(entry, ref)
                            && sameVersion(entry.version, stripRangeOperators(ref.selector))
                            && transitions.some(change => sameIdentity(change, entry) && sameVersion(change.to, entry.version)
                                && directory(change.path) === directory(path))));
                });
            }
            if (!bound || (record.referenceText !== previous?.referenceText
                && !pnpmReferencesBound(record.referenceText, previous?.referenceText ?? '', after, targetTransition))) {
                violations.push({ path, reason: 'unbound-lockfile-metadata' });
                break;
            }
        }
    }
    return violations;
}

function lockfileMetadataRecords(path, text) {
    const name = basenameOf(path).toLowerCase();
    const records = [];
    if (METADATA_LOCKFILE_BASENAMES.has(name)) {
        const json = readJson(text) ?? {};
        const { packages, dependencies, requires, lockfileVersion, ...rootMetadata } = json;
        if (lockfileVersion !== undefined && ![1, 2, 3].includes(lockfileVersion)) {
            rootMetadata.lockfileVersion = lockfileVersion;
        }
        records.push({ key: '(root)', metadata: rootMetadata, entries: [] });
        const versions = new Map(packageLockEntries(text).map(entry => [entry.key, entry]));
        for (const [key, value] of Object.entries(json.packages ?? {})) {
            const metadata = { ...value };
            const references = {};
            if (key === '') {
                // The workspace root is a consumer, not a downloaded package. Its
                // dependency selectors can regenerate without changing project identity.
                for (const group of ['dependencies', 'devDependencies', 'optionalDependencies', 'peerDependencies']) {
                    for (const [name, selector] of Object.entries(metadata[group] ?? {})) {
                        references[`${group}/${name}`] = { name, selector };
                    }
                    delete metadata[group];
                }
            } else {
                delete metadata.version;
            }
            records.push({ key, metadata, references, json: true, entries: versions.has(key) ? [versions.get(key)] : [] });
        }
        const visit = (dependencies, parent) => {
            for (const [key, value] of Object.entries(dependencies ?? {})) {
                const id = `${parent}/${key}`;
                const { version, dependencies: children, ...metadata } = value;
                records.push({ key: `v1${id}`, metadata, json: true, entries: versions.has(`v1${id}`) ? [versions.get(`v1${id}`)] : [] });
                visit(children, id);
            }
        };
        visit(json.dependencies, '');
        return records;
    }
    // Yarn selectors, pnpm installation/peer keys, and uv package tables own their
    // complete metadata block. Unsupported regeneration on an unchanged owner fails
    // closed; an unrelated manifest bump cannot authorize it.
    const lines = String(text ?? '').split(/\r?\n/);
    let section = '';
    let block = [];
    let key = '(root)';
    const flush = () => {
        if (!block.length) {
            return;
        }
        const content = block.join('\n');
        const entries = manifestReader(path)(name === 'pnpm-lock.yaml' ? `${section}:\n${content}` : content)
            .filter(entry => name !== 'pnpm-lock.yaml' || entry.key === undefined);
        let inReferences = false;
        const references = [];
        const metadata = block.filter((line, index) => {
            if (name === 'pnpm-lock.yaml') {
                if (/^ {4}(?:dependencies|devDependencies|optionalDependencies):\s*$/.test(line)) {
                    inReferences = true;
                } else if (line.trim() && !/^ {6}/.test(line)) {
                    inReferences = false;
                }
                if (inReferences) {
                    references.push(line);
                    return false;
                }
            }
            return !(entries.length && (index === 0 || (name === 'yarn.lock'
                ? /^ {2}version:?\s/.test(line) : name === 'uv.lock' && /^version\s*=/.test(line))));
        }).filter(line => line.trim()).join('\n');
        const identity = name === 'uv.lock' && entries.length ? `${entries[0].name}/${entries[0].version}` : key;
        records.push({ key: `${section}/${identity}`, entries, metadata, referenceText: references.join('\n') });
    };
    for (const line of lines) {
        const root = name === 'pnpm-lock.yaml' && /^(\S.*?):\s*$/.exec(line);
        const start = name === 'uv.lock' ? /^\[\[package\]\]\s*$/.test(line)
            : name === 'pnpm-lock.yaml' ? /^ {2}\S.*?:\s*$/.test(line) : /^\S.*:\s*$/.test(line);
        if (root || start) {
            flush();
            block = [];
            if (root) {
                section = root[1];
                key = '(root)';
            } else {
                key = line;
            }
        }
        block.push(line);
    }
    flush();
    return records;
}

// pnpm consumer data has either scalar references or an importer selector/version pair:
//   dependencies:\n      lodash: 4.17.21
//   dependencies:\n      lodash:\n        specifier: ^4.17.21\n        version: 4.17.21
// Do not let a dependency-group wrapper hide arbitrary artifact fields.
function pnpmReferencesBound(head, base, records, targetTransition) {
    const parse = text => {
        const refs = new Map();
        let group = '';
        let pending = '';
        const unquote = value => value.trim().replace(/^['"]|['"]$/g, '');
        for (const line of text.split('\n').filter(line => line.trim())) {
            let match;
            if ((match = /^ {4}(dependencies|devDependencies|optionalDependencies):\s*$/.exec(line))) {
                group = match[1];
            } else if (group && (match = /^ {6}(\S.*?):\s*(\S.*)?$/.exec(line))) {
                const name = unquote(match[1]);
                if (!PUBLIC_PACKAGE_NAME.test(name)) {
                    return null;
                }
                pending = `${group}/${name}`;
                if (refs.has(pending)) {
                    return null;
                }
                refs.set(pending, { name, ...(match[2] ? { version: unquote(match[2]) } : {}) });
            } else if (pending && (match = /^ {8}(specifier|version):\s*(\S.*)$/.exec(line))) {
                if (refs.get(pending)[match[1]] !== undefined) {
                    return null;
                }
                refs.get(pending)[match[1]] = unquote(match[2]);
            } else {
                return null;
            }
        }
        return refs;
    };
    const before = parse(base);
    const after = parse(head);
    return before !== null && after !== null && [...after].every(([key, ref]) => {
        if (jsonDifferencePaths(before.get(key), ref).length === 0) {
            return true;
        }
        const version = ref.version?.replace(/\(.*$/, '');
        return version && records.some(record => record.entries.some(entry => entry.name === ref.name
            && sameVersion(entry.version, version) && targetTransition(entry)))
            && (ref.specifier === undefined || isPublicLockfileVersion(ref.specifier));
    });
}

// Lockfiles whose formats allow `#` comments: yarn.lock (https://classic.yarnpkg.com/lang/en/docs/yarn-lock/),
// pnpm-lock.yaml (YAML), and uv.lock (TOML). JSON lockfiles have no comment syntax.
const COMMENT_LOCKFILE_BASENAMES = new Set(['yarn.lock', 'pnpm-lock.yaml', 'uv.lock']);

function isLockfile(path) {
    const name = basenameOf(path).toLowerCase();
    return METADATA_LOCKFILE_BASENAMES.has(name) || COMMENT_LOCKFILE_BASENAMES.has(name);
}

function isPublicLockfileVersion(value) {
    if (typeof value !== 'string' || value.length > 4096) {
        return false;
    }
    const alias = value.startsWith('npm:') ? splitNpmSpec(value.slice(4)) : null;
    const range = alias?.range && PUBLIC_PACKAGE_NAME.test(alias.name) ? alias.range : value.replace(/^npm:/, '');
    return range.split(/\s*\|\|\s*|\s+-\s+|\s+/).every(part => part === '*'
        || /^(?:[~^=]|[<>]=?)?v?\d+(?:\.(?:\d+|[xX*])){0,2}(?:-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)?(?:\+[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)?$/.test(part));
}

function publicLockfileUrl(value) {
    try {
        const url = new URL(value);
        return url.protocol === 'https:' && !url.username && !url.password && !url.search
            && (!url.hash || /^#[0-9a-f]+$/i.test(url.hash))
            && !/\s/.test(decodeURIComponent(url.pathname));
    } catch {
        return false;
    }
}

function publicLockfileScalar(key, raw) {
    let value = raw.trim();
    if (value.startsWith('"')) {
        try {
            value = JSON.parse(value);
        } catch {
            return false;
        }
    } else if (/^'[^']*'$/.test(value)) {
        value = value.slice(1, -1);
    }
    if (typeof value !== 'string') {
        return false;
    }
    switch (key) {
        case 'name': return PUBLIC_PACKAGE_NAME.test(value);
        case 'url': case 'resolved': case 'tarball': case 'registry': return publicLockfileUrl(value);
        case 'hash': return /^sha(?:256|384|512):[0-9a-f]+$/.test(value);
        case 'integrity': return /^(?:sha(?:1|256|384|512)-[A-Za-z0-9+/]+={0,2})(?: sha(?:1|256|384|512)-[A-Za-z0-9+/]+={0,2})*$/.test(value);
        case 'checksum': return /^(?:\d+\/)?[0-9a-f]{16,}$/.test(value);
        case 'size': case 'revision': case 'cacheKey': return /^\d{1,16}$/.test(value);
        case 'upload-time': return /^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d+)?Z$/.test(value);
        case 'editable': case 'directory': case 'virtual': return value === '.' || /^(?:\.{1,2}\/)*[\w.@+-]+(?:\/[\w.@+-]+)*$/.test(value);
        case 'linkType': return value === 'hard' || value === 'soft';
        case 'languageName': return value === 'node';
        case 'resolution': {
            const spec = splitNpmSpec(value);
            return PUBLIC_PACKAGE_NAME.test(spec.name) && isPublicLockfileVersion(spec.range);
        }
        case 'version': case 'specifier': case 'requires-python': {
            // pnpm appends nested peer identities, e.g. 4.0.0(foo@1.0.0(bar@2.0.0)).
            const parts = value.split(/[()]/).filter(Boolean);
            return parts.length > 0 && parts.every(part => {
                const spec = splitNpmSpec(part);
                return spec.range ? PUBLIC_PACKAGE_NAME.test(spec.name) && isPublicLockfileVersion(spec.range) : isPublicLockfileVersion(part);
            });
        }
        default: return false;
    }
}

// Typed YAML/TOML additions only. For example:
//   resolution: {integrity: sha512-...}  or  tarball: https://.../foo-1.0.0.tgz
//   { url = "https://.../foo.whl", hash = "sha256:...", size = 123 },
// Unknown keys, multiline strings, markers, and alternate scalar encodings fail closed;
// expanding this subset requires an explicit validator, not a generic word deny-list.
function isPublicLockfileLine(path, line) {
    const name = basenameOf(path).toLowerCase();
    if (METADATA_LOCKFILE_BASENAMES.has(name)) {
        return isPublicJsonLockfileLine(line);
    }
    const text = line.trim();
    if (/^[\]},]*$/.test(text)) {
        return true;
    }
    const toml = name === 'uv.lock';
    if (toml && /^\[\[package\]\]$|^\[package\.(?:metadata|optional-dependencies|dev-dependencies|source)\]$/.test(text)) {
        return true;
    }
    const containers = toml ? ['dependencies', 'wheels', 'requires-dist']
        : ['dependencies', 'optionalDependencies', 'peerDependencies', 'packages', 'snapshots', 'importers', 'settings', 'overrides', '__metadata', 'resolution', 'engines'];
    if (containers.some(key => text === `${key}:` || text === `${key} = [`)) {
        return true;
    }
    const inline = /^(?:(\w+)\s*[:=]\s*)?\{(.*)\},?$/.exec(text);
    if (inline) {
        const allowed = toml ? new Set(['name', 'version', 'url', 'hash', 'size', 'upload-time', 'registry', 'editable', 'directory', 'virtual'])
            : new Set(['integrity', 'tarball', 'node']);
        if (inline[1] && !(toml ? ['source', 'sdist'] : ['resolution', 'engines']).includes(inline[1])) {
            return false;
        }
        return inline[2].split(',').every(field => {
            const pair = /^([\w-]+)\s*[:=]\s*(.+)$/.exec(field.trim());
            return Boolean(pair && allowed.has(pair[1]) && publicLockfileScalar(pair[1] === 'node' ? 'version' : pair[1], pair[2]));
        });
    }
    const scalar = toml ? /^([\w-]+)\s*=\s*(.+)$/.exec(text) : /^(["']?[\w.@/+-]+["']?)\s*:?\s+(.+)$/.exec(text);
    if (scalar) {
        const key = scalar[1].replace(/^["']|["']$/g, '').replace(/:$/, '');
        if (publicLockfileScalar(key, scalar[2])) {
            return true;
        }
        return !toml && PUBLIC_PACKAGE_NAME.test(key)
            && isPublicLockfileVersion(scalar[2].replace(/^["']|["']$/g, ''));
    }
    if (!toml && text.endsWith(':')) {
        const selectors = text.slice(0, -1).split(',').map(value => value.trim().replace(/^["']|["']$/g, ''));
        return selectors.every(value => {
            const spec = splitNpmSpec(value.replace(/^\//, '').replace(/\(.*$/, ''));
            return spec.range ? PUBLIC_PACKAGE_NAME.test(spec.name) && isPublicLockfileVersion(spec.range)
                : PUBLIC_PACKAGE_NAME.test(value) || value === '.';
        });
    }
    return false;
}

// A scalar such as `note: 1.2.3` is lexically indistinguishable from a dependency
// reference. Authorize changed fields by their reconstructed indentation path:
//   packages -> lodash@4.17.21 -> resolution -> integrity
//   importers -> . -> dependencies -> lodash -> specifier/version
// Yarn classic uses `version "4.17.21"`; Berry uses `version: 4.17.21`.
// This is a closed subset, not a general YAML parser. Unchanged legacy fields can
// remain, but new/edited unknown fields, duplicate keys, and unsupported encodings
// fail closed. See https://github.com/pnpm/spec/blob/master/lockfile/9.0.md and
// https://classic.yarnpkg.com/lang/en/docs/yarn-lock/.
function isPublicYamlLockfileChanges(path, baseText, headText) {
    const yarn = basenameOf(path).toLowerCase() === 'yarn.lock';
    const groups = ['dependencies', 'devDependencies', 'optionalDependencies', 'peerDependencies'];
    const fields = {
        yarnPackage: {
            version: 'version', resolved: 'resolved', integrity: 'integrity', resolution: 'resolution',
            checksum: 'checksum', languageName: 'languageName', linkType: 'linkType',
        },
        package: { resolution: 'artifact', engines: 'engines' },
        snapshot: { resolution: 'artifact' },
        artifact: { integrity: 'integrity', tarball: 'tarball' },
        dependency: { specifier: 'version', version: 'version' },
        metadata: { version: 'version', cacheKey: 'cacheKey' },
    };
    const entryKey = key => {
        const spec = splitNpmSpec(key.replace(/^\//, '').replace(/\(.*$/, ''));
        return PUBLIC_PACKAGE_NAME.test(spec.name) && isPublicLockfileVersion(spec.range);
    };
    const childKind = (kind, key) => {
        if (kind === 'root') {
            if (yarn) {
                return key === '__metadata' ? 'metadata' : isPublicLockfileLine(path, `${key}:`) && key.includes('@') ? 'yarnPackage' : null;
            }
            return ['packages', 'snapshots', 'importers'].includes(key) ? key : key === 'lockfileVersion' ? 'version' : null;
        }
        if (kind === 'packages' || kind === 'snapshots') {
            return entryKey(key) ? kind === 'packages' ? 'package' : 'snapshot' : null;
        }
        if (kind === 'importers') {
            return key === '.' || isCanonicalRepoPath(key) ? 'importer' : null;
        }
        if (groups.includes(key) && ['yarnPackage', 'package', 'snapshot', 'importer'].includes(kind)) {
            return kind === 'importer' ? 'importerDependencies' : 'versions';
        }
        if (kind === 'versions' || kind === 'importerDependencies') {
            return PUBLIC_PACKAGE_NAME.test(key) ? kind === 'versions' ? 'version' : 'dependency' : null;
        }
        if (kind === 'engines') {
            return ['node', 'npm', 'yarn', 'pnpm', 'bun', 'deno'].includes(key) ? 'version' : null;
        }
        return fields[kind] && Object.hasOwn(fields[kind], key) ? fields[kind][key] : null;
    };
    const containerKinds = new Set(['yarnPackage', 'metadata', 'packages', 'snapshots', 'importers', 'package', 'snapshot',
        'importer', 'versions', 'importerDependencies', 'dependency', 'artifact', 'engines']);
    const validValue = (kind, value) => {
        if (value === '') {
            return containerKinds.has(kind);
        }
        const inline = /^\{(.+)\}$/.exec(value);
        if (inline) {
            const keys = new Set();
            return ['artifact', 'engines'].includes(kind) && inline[1].split(',').every(field => {
                const pair = /^([\w-]+):\s*(.+)$/.exec(field.trim());
                const child = pair && childKind(kind, pair[1]);
                if (!pair || child === null || keys.has(pair[1])) {
                    return false;
                }
                keys.add(pair[1]);
                return publicLockfileScalar(child, pair[2]);
            });
        }
        return !containerKinds.has(kind) && kind !== null && publicLockfileScalar(kind, value);
    };
    const parse = text => {
        const entries = [];
        const stack = [{ indent: -2, keys: [], kind: 'root' }];
        for (const line of text.split('\n')) {
            if (!line.trim() || line.trimStart().startsWith('#')) {
                continue;
            }
            const indent = /^ */.exec(line)[0].length;
            const text = line.slice(indent);
            const scalar = /^(["']?[\w.@/+-]+["']?)\s*:?\s+(.+)$/.exec(text);
            const container = text.endsWith(':');
            const rawKey = container ? text.slice(0, -1) : scalar?.[1];
            const key = rawKey?.replace(/^["']|["']$/g, '');
            while (stack.length > 1 && stack.at(-1).indent >= indent) {
                stack.pop();
            }
            const parent = stack.at(-1);
            const kind = key === undefined || indent !== parent.indent + 2 ? null : childKind(parent.kind, key);
            const keys = [...parent.keys, key ?? text];
            entries.push({ location: JSON.stringify(keys), signature: JSON.stringify([keys, line]),
                valid: kind !== null && validValue(kind, container ? '' : scalar[2]) });
            // Even an unknown container keeps its children in an unknown location;
            // they must not borrow the last recognized dependency map.
            if (container) {
                stack.push({ indent, keys, kind });
            }
        }
        return entries;
    };
    const before = parse(baseText);
    const after = parse(headText);
    const remaining = new Map();
    const locations = new Map();
    for (const entry of before) {
        remaining.set(entry.signature, (remaining.get(entry.signature) ?? 0) + 1);
    }
    for (const entry of after) {
        locations.set(entry.location, (locations.get(entry.location) ?? 0) + 1);
    }
    return after.every(entry => {
        const count = remaining.get(entry.signature) ?? 0;
        if (count > 0) {
            remaining.set(entry.signature, count - 1);
            return true;
        }
        return entry.valid && locations.get(entry.location) === 1;
    });
}

// Changed npm lockfile subtrees must occupy schema-defined locations. For example,
//   {"packages": {"": {"dependencies": {"lodash": "^4.17.21"}}}}
// permits a package/version pair, but {"alert-42": "1.2.3"} at the root does not.
// Unchanged pre-existing metadata is not reclassified; new or edited metadata must
// satisfy this closed subset of the npm v1/v2/v3 structure.
// https://docs.npmjs.com/cli/v11/configuring-npm/package-lock-json
function isPublicJsonLockfileChanges(baseText, headText) {
    const base = readJson(baseText);
    const head = readJson(headText);
    const object = value => value !== null && typeof value === 'object' && !Array.isArray(value);
    if (!object(base) || !object(head)) {
        return false;
    }
    // JSON.parse keeps only the last duplicate property. An earlier value could then
    // carry unchecked text in the public patch while the parsed document looks safe.
    // Tokenize strings atomically so braces and colons inside values are not structure.
    const tokens = headText.match(/"(?:\\.|[^"\\])*"|[{}[\]:]/g) ?? [];
    const objects = [];
    for (let index = 0; index < tokens.length; index++) {
        const token = tokens[index];
        if (token === '{' || token === '[') {
            objects.push(token === '{' ? new Set() : null);
        } else if (token === '}' || token === ']') {
            objects.pop();
        } else if (token.startsWith('"') && tokens[index + 1] === ':') {
            const keys = objects.at(-1);
            const key = JSON.parse(token);
            if (!keys || keys.has(key)) {
                return false;
            }
            keys.add(key);
        }
    }
    const fields = {
        root: { name: 'name', version: 'version', lockfileVersion: 'lockfileVersion', requires: 'boolean', packages: 'packages', dependencies: 'legacyDependencies' },
        package: {
            name: 'name', version: 'version', resolved: 'resolved', integrity: 'integrity',
            dependencies: 'versions', devDependencies: 'versions', optionalDependencies: 'versions', peerDependencies: 'versions',
            engines: 'engines', peerDependenciesMeta: 'peerMetadata',
            dev: 'boolean', optional: 'boolean', devOptional: 'boolean', peer: 'boolean',
            hasInstallScript: 'boolean', hasShrinkwrap: 'boolean', inBundle: 'boolean', link: 'boolean', bundled: 'boolean',
        },
        peerEntry: { optional: 'boolean' },
    };
    const childKind = (kind, key) => {
        switch (kind) {
            case 'packages': return key === '' || /^(?:node_modules\/(?:@[A-Za-z0-9][\w.-]*\/)?[A-Za-z0-9][\w.+-]*\/?)+$/.test(key) ? 'package' : null;
            case 'legacyDependencies': return PUBLIC_PACKAGE_NAME.test(key) ? 'legacyPackage' : null;
            case 'versions': return PUBLIC_PACKAGE_NAME.test(key) ? 'version' : null;
            case 'engines': return ['node', 'npm', 'yarn', 'pnpm', 'bun', 'deno'].includes(key) ? 'version' : null;
            case 'peerMetadata': return PUBLIC_PACKAGE_NAME.test(key) ? 'peerEntry' : null;
            case 'legacyPackage':
                if (key === 'requires') {
                    return 'versions';
                }
                if (key === 'dependencies') {
                    return 'legacyDependencies';
                }
                kind = 'package';
                break;
        }
        return fields[kind] && Object.hasOwn(fields[kind], key) ? fields[kind][key] : null;
    };
    const valid = (kind, value) => {
        if (kind === 'boolean') {
            return typeof value === 'boolean';
        }
        if (kind === 'lockfileVersion') {
            return [1, 2, 3].includes(value);
        }
        if (kind === 'version') {
            return isPublicLockfileVersion(value);
        }
        if (['name', 'resolved', 'integrity'].includes(kind)) {
            return typeof value === 'string' && isPublicJsonLockfileLine(JSON.stringify({ [kind]: value }).slice(1, -1));
        }
        return kind !== null && object(value)
            && Object.entries(value).every(([key, child]) => valid(childKind(kind, key), child));
    };
    return jsonDifferencePaths(base, head).every(keys => {
        let kind = 'root';
        let value = head;
        for (const key of keys) {
            if (!object(value)) {
                return false;
            }
            if (!Object.hasOwn(value, key)) {
                // Removed values add no public text.
                return true;
            }
            kind = childKind(kind, key);
            value = value[key];
        }
        return valid(kind, value);
    });
}

// This is a lexical filter; isPublicJsonLockfileChanges authorizes field locations.
// npm's pretty-printed lockfiles contain structural lines and typed dependency data:
//   "node_modules/lodash": {    "version": "4.17.21",    "integrity": "sha512-<base64>"
// Do not accept arbitrary metadata ("note": "alert 42: prototype pollution") merely
// because it avoids the advisory token deny-list. Compact/multiline scalar encodings
// and new free-text metadata are intentionally unsupported rather than guessed.
// https://docs.npmjs.com/cli/v11/configuring-npm/package-lock-json
function isPublicJsonLockfileLine(line) {
    const text = line.trim();
    if (/^[{}\[\],]*$/.test(text)) {
        return true;
    }
    const container = /^"([^"\\]+)":\s*\{$/.exec(text);
    if (container) {
        return ['packages', 'dependencies', 'devDependencies', 'optionalDependencies', 'peerDependencies', 'requires', 'engines', 'peerDependenciesMeta'].includes(container[1])
            || /^(?:node_modules\/(?:@[A-Za-z0-9][\w.-]*\/)?[A-Za-z0-9][\w.+-]*\/?)+$/.test(container[1])
            || container[1] === '';
    }
    let entry;
    try {
        entry = JSON.parse(`{${text.replace(/,$/, '')}}`);
    } catch {
        return false;
    }
    const entries = Object.entries(entry);
    if (entries.length !== 1) {
        return false;
    }
    const [key, value] = entries[0];
    if (typeof value === 'boolean') {
        return ['requires', 'dev', 'optional', 'devOptional', 'peer', 'hasInstallScript', 'hasShrinkwrap', 'inBundle', 'link', 'bundled'].includes(key);
    }
    if (typeof value === 'number') {
        return key === 'lockfileVersion' && [1, 2, 3].includes(value);
    }
    if (typeof value !== 'string') {
        return false;
    }
    if (key === 'name') {
        return PUBLIC_PACKAGE_NAME.test(value);
    }
    if (key === 'integrity') {
        return /^(?:sha(?:1|256|384|512)-[A-Za-z0-9+/]+={0,2})(?: sha(?:1|256|384|512)-[A-Za-z0-9+/]+={0,2})*$/.test(value);
    }
    if (key === 'resolved') {
        try {
            const url = new URL(value);
            return url.protocol === 'https:' && !url.username && !url.password && !url.search
                && (!url.hash || /^#[0-9a-f]+$/i.test(url.hash))
                && !/\s/.test(decodeURIComponent(url.pathname));
        } catch {
            return false;
        }
    }
    // Dependency maps contain package-name keys and version selectors; words, nested
    // metadata, arrays, and unrecognized numeric/boolean fields cannot carry prose.
    return PUBLIC_PACKAGE_NAME.test(key) && isPublicLockfileVersion(value);
}

// True when the line has a `#` comment outside quoted strings, for example
//   # note        or   version = "1.0.0" # note
// while `resolved "https://x/y.tgz#sha1"` (a quoted `#`) is not a comment.
function hasLockfileComment(line) {
    return /(?:^|\s)#/.test(line.replace(/"(?:[^"\\]|\\.)*"|'[^']*'/g, '""'));
}

// The ecosystem a manifest or lockfile resolves from, keyed by basename.
const PATH_ECOSYSTEMS = new Map([
    ['package.json', 'npm'],
    ['package-lock.json', 'npm'],
    ['npm-shrinkwrap.json', 'npm'],
    ['yarn.lock', 'npm'],
    ['pnpm-lock.yaml', 'npm'],
    ['pyproject.toml', 'pip'],
    ['uv.lock', 'pip'],
    ['directory.packages.props', 'nuget'],
]);

/**
 * Re-derives every package version an agent patch introduces (base vs rebuilt head of each
 * file, via `manifestVersionChanges`) and enforces the policy the prompt states: no breaking
 * change, a publish date past the 7-day cooldown, and, for NuGet, availability through the
 * repository NuGet.config package source mapping. A failed lookup fails closed. Returns
 * `{ path, reason }` violations.
 */
async function checkPatchVersionPolicy(rebuiltFiles, { fetchImpl = fetch, now = new Date(), nugetConfigText = null } = {}) {
    const violations = [];
    const changes = [];
    for (const [path, { base, head }] of rebuiltFiles) {
        const ecosystem = PATH_ECOSYSTEMS.get(basenameOf(path).toLowerCase());
        if (ecosystem) {
            changes.push(...manifestVersionChanges(path, base, head, ecosystem).map(change => ({ path, ecosystem, change })));
        }
    }
    if (changes.length > MAX_VERSION_CHANGES) {
        return [{ path: '(patch)', reason: 'too-many-version-changes' }];
    }
    const lookups = new Map();
    for (const { path, ecosystem, change } of changes) {
        if (isBreakingVersionChange(change)) {
            violations.push({ path, reason: 'breaking-change' });
        }
        const key = `${ecosystem}:${normalizePackageName(ecosystem, change.name)}@${change.to}`;
        if (!lookups.has(key)) {
            lookups.set(key, await lookupPackageVersion(ecosystem, change.name, change.to, { fetchImpl, now, nugetConfigText, checkAvailability: ecosystem === 'nuget' })
                .catch(() => null));
        }
        const info = lookups.get(key);
        if (!info?.cooldown_satisfied) {
            violations.push({ path, reason: 'cooldown-not-satisfied' });
        }
        if (ecosystem === 'nuget' && info?.available_on_approved_feed !== true) {
            violations.push({ path, reason: 'nuget-not-on-approved-feed' });
        }
    }
    return violations;
}

/**
 * Runs in the safe_outputs job before the create and push handlers. Both outputs use the
 * `am` patch transport, so the `aw-*.patch` files under `patchDir` are exactly what the
 * handlers apply; a bundle file would bypass this check and fails the step instead. A
 * create patch is based on the checked-out workspace and a push patch on the auto-sec
 * branch, so both versions of each changed file are base candidates.
 */
async function runPatchContentGate({ core, github = null, context = null, fs = require('node:fs'), patchDir = '/tmp/gh-aw', workspace = process.env.GITHUB_WORKSPACE, fetchImpl = fetch, now = new Date() }) {
    const path = require('node:path');
    const names = fs.existsSync(patchDir) ? fs.readdirSync(patchDir).filter(name => /^aw-.*\.(?:patch|bundle)$/.test(name)).sort() : [];
    const patches = new Map(names.filter(name => name.endsWith('.patch')).map(name => [name, fs.readFileSync(path.join(patchDir, name), 'utf8')]));
    const readBaseTexts = await createPatchBaseReader({ patches, github, context, fs, workspace });
    const violations = [];
    const rebuiltPatches = [];
    for (const name of names) {
        if (name.endsWith('.bundle')) {
            violations.push({ path: name, reason: 'bundle-transport' });
            continue;
        }
        // Independent artifacts may start from different blobs of the same path. Never
        // let the later artifact overwrite an earlier one's version-policy evidence.
        const rebuiltFiles = new Map();
        violations.push(...checkPatchContents(patches.get(name), readBaseTexts, rebuiltFiles));
        rebuiltPatches.push(rebuiltFiles);
    }
    // The handlers push before any human review and same-repository PR CI installs the
    // result, so the version policy the prompt states is re-checked here from the rebuilt
    // files instead of trusting the agent's lookups.
    if (violations.length === 0) {
        const nugetConfig = workspace ? path.resolve(workspace, 'NuGet.config') : null;
        const nugetConfigText = nugetConfig && fs.existsSync(nugetConfig) ? fs.readFileSync(nugetConfig, 'utf8') : null;
        for (const rebuiltFiles of rebuiltPatches) {
            violations.push(...await checkPatchVersionPolicy(rebuiltFiles, { fetchImpl, now, nugetConfigText }));
        }
    }
    if (violations.length > 0) {
        core.setFailed(`auto-sec patch content gate failed: ${violations.map(v => `${v.path} ${v.reason}`).join('; ')}`);
    } else {
        core.info(`Patch content gate passed for ${names.length} patch file(s).`);
    }
    return { patches: names.length, violations };
}

async function createPatchBaseReader({ patches, github, context, fs, workspace }) {
    const path = require('node:path');
    const branchTexts = new Map();
    if (github && context) {
        const changed = new Set([...patches.values()].flatMap(text => parsePatchFileDiffs(text).map(diff => diff.oldPath)
            .filter(file => isAllowedManifest(file) && PUBLIC_MANIFEST_PATH.test(file))));
        for (const file of changed) {
            try {
                const { data } = await github.rest.repos.getContent({ ...context.repo, path: file, ref: AUTO_SEC_BRANCH });
                if (typeof data?.content === 'string') {
                    branchTexts.set(file, Buffer.from(data.content, 'base64').toString('utf8'));
                }
            } catch (error) {
                // No auto-sec branch yet, or the file is not on it.
                if (error?.status !== 404) {
                    throw error;
                }
            }
        }
    }
    return file => {
        if (!isAllowedManifest(file) || !PUBLIC_MANIFEST_PATH.test(file)) {
            return [];
        }
        const full = workspace ? path.resolve(workspace, file) : null;
        const local = full && full.startsWith(path.resolve(workspace) + path.sep) && fs.existsSync(full) ? fs.readFileSync(full, 'utf8') : undefined;
        return [local, branchTexts.get(file)];
    };
}

// The agent sees malware flags, advisory ranges, and alert numbers, but everything it
// publishes must name packages and versions only. The prompt asks for fixed text; these
// templates enforce it, so free text from a confused or prompt-injected run never reaches
// a public PR title, body, or commit.
const PUBLIC_PR_TITLE = 'Automated dependency updates';
const PUBLIC_PR_BODY_HEAD = [
    'This is an automated pull request created by the auto-sec workflow.',
    '',
    'It updates the following dependencies to newer, non-breaking versions that have',
    'been published for at least 7 days and resolve from the existing package sources:',
    '',
    '| Package | Manifest | From | To |',
    '| --- | --- | --- | --- |',
];
const PUBLIC_PR_BODY_TAIL = [
    '',
    'This table records the initial update batch. Subsequent automated updates are',
    'listed in the commit history; review the full branch diff for the current changes.',
    '',
    'No package sources or feeds were changed. Please review the lockfile diffs and',
    'CI results before merging.',
];
const PUBLIC_COMMIT_SUBJECT = 'Update dependencies';
const PUBLIC_COMMIT_IDENTITY = 'github-actions[bot] <github-actions[bot]@users.noreply.github.com>';
const MAX_PUBLIC_ROWS = 200;
// npm (`@scope/name`), PyPI, and NuGet (`Microsoft.Extensions.AI`) package names.
const PUBLIC_PACKAGE_NAME = /^(?:@[A-Za-z0-9][\w.-]*\/)?[A-Za-z0-9][\w.+-]{0,213}$/;
// A version or simple range such as `4.17.21`, `^4.17.21`, `>=1.2.3`, or `9.0.0-rc.1`.
const PUBLIC_VERSION = /^(?:[~^=]|[<>]=?)?v?[0-9][0-9A-Za-z.+_-]{0,63}$/;
const PUBLIC_MANIFEST_PATH = /^[\w.@+-]+(?:\/[\w.@+-]+)*\/?$/;
// Defense in depth for tokens the templates could still carry inside a name-shaped cell.
const PUBLIC_FORBIDDEN_TOKEN = /\b(?:GHSA|CVE|vulnerab\w*|exploit\w*|malware|malicious|advisory)\b/i;

// gh-aw sanitization wraps `@mentions` (which scoped npm names look like) in backticks, so
// one pair of surrounding backticks is accepted on any cell.
function publicCell(text) {
    const trimmed = String(text).trim();
    return /^`[^`]*`$/.test(trimmed) ? trimmed.slice(1, -1) : trimmed;
}

// Parses one `<name> <from> -> <to>` commit body line or one
// `| <name> | <manifest> | <from> | <to> |` PR body table row. Returns null when it does
// not match exactly.
function parsePublicUpdate(text, kind) {
    if (kind === 'commit') {
        const match = /^(\S+) (\S+) -> (\S+)$/.exec(text);
        if (!match) {
            return null;
        }
        const [, name, from, to] = match;
        return PUBLIC_PACKAGE_NAME.test(name) && PUBLIC_VERSION.test(from) && PUBLIC_VERSION.test(to) && !PUBLIC_FORBIDDEN_TOKEN.test(text) ? { name, from, to } : null;
    }
    const match = /^\|([^|]*)\|([^|]*)\|([^|]*)\|([^|]*)\|$/.exec(text);
    if (!match) {
        return null;
    }
    const [name, manifest, from, to] = match.slice(1).map(publicCell);
    return PUBLIC_PACKAGE_NAME.test(name) && PUBLIC_MANIFEST_PATH.test(manifest) && isCanonicalRepoPath(manifest) && PUBLIC_VERSION.test(from) && PUBLIC_VERSION.test(to) && !PUBLIC_FORBIDDEN_TOKEN.test(text) ? { name, manifest, from, to } : null;
}

function publicLines(text) {
    return String(text ?? '').replace(/\r\n/g, '\n').trim().split('\n').map(line => line.trimEnd());
}

// A commit message must be `Update dependencies`, followed by a blank line and
// at least one `<name> <from> -> <to>` line. Reconstruction verifies the complete set.
function checkPublicCommitMessage(text) {
    const [subject, ...rest] = publicLines(text);
    if (subject !== PUBLIC_COMMIT_SUBJECT) {
        return false;
    }
    if (rest.length === 0) {
        return false;
    }
    const [separator, ...updates] = rest;
    return separator === '' && updates.length > 0 && updates.length <= MAX_PUBLIC_ROWS && updates.every(line => parsePublicUpdate(line, 'commit') !== null);
}

// Returns the table rows of a PR body that matches the fixed template, or null.
function parsePublicPrBody(text) {
    const lines = publicLines(text);
    const head = lines.slice(0, PUBLIC_PR_BODY_HEAD.length);
    const tail = lines.slice(lines.length - PUBLIC_PR_BODY_TAIL.length);
    const rows = lines.slice(PUBLIC_PR_BODY_HEAD.length, lines.length - PUBLIC_PR_BODY_TAIL.length);
    if (head.join('\n') !== PUBLIC_PR_BODY_HEAD.join('\n') || tail.join('\n') !== PUBLIC_PR_BODY_TAIL.join('\n')) {
        return null;
    }
    if (rows.length === 0 || rows.length > MAX_PUBLIC_ROWS) {
        return null;
    }
    const updates = rows.map(row => parsePublicUpdate(row, 'table'));
    return updates.every(Boolean) ? updates : null;
}

// Splits a `git format-patch` (`am` transport) file into its commit headers and messages.
// Each commit starts with an mbox separator and ends its message at the `---` line before
// the diffstat:
//   From 1234567890abcdef1234567890abcdef12345678 Mon Sep 17 00:00:00 2001
//   From: "github-actions[bot]" <github-actions[bot]@users.noreply.github.com>
//   Date: Sat, 3 Oct 2026 09:00:00 +0000
//   Subject: [PATCH 1/2] Update dependencies
//
//   lodash 4.17.20 -> 4.17.21
//   ---
//    extension/package-lock.json | 4 ++--
// Header continuation lines start with whitespace (RFC 5322 folding).
function parsePatchCommits(patchText) {
    const commits = [];
    let current = null;
    let inHeaders = false;
    for (const line of String(patchText ?? '').split('\n').map(text => text.replace(/\r$/, ''))) {
        if (/^From [0-9a-f]{40} Mon Sep 17 00:00:00 2001$/.test(line)) {
            current = { headers: [], message: [], diffstat: [], patch: [line], closed: false, inDiff: false };
            commits.push(current);
            inHeaders = true;
            continue;
        }
        if (!current) {
            continue;
        }
        current.patch.push(line);
        if (current.closed) {
            if (line.startsWith('diff --git ')) {
                current.inDiff = true;
            } else if (!current.inDiff) {
                current.diffstat.push(line);
            }
            continue;
        }
        if (inHeaders) {
            if (line === '') {
                inHeaders = false;
            } else if (/^\s/.test(line) && current.headers.length > 0) {
                current.headers[current.headers.length - 1] += ` ${line.trim()}`;
            } else {
                current.headers.push(line);
            }
            continue;
        }
        if (line === '---') {
            current.closed = true;
            continue;
        }
        current.message.push(line);
    }
    return commits;
}

function publicVersionValue(version) {
    return version.replace(/^[~^=<>v]+/, '');
}

function matchesPublicUpdate(row, updates) {
    return updates.some(update => (!row.manifest || row.manifest === update.manifest)
        && normalizePackageName(update.ecosystem, row.name) === normalizePackageName(update.ecosystem, update.name)
        && sameVersion(publicVersionValue(row.to), update.to)
        && update.from.some(from => sameVersion(publicVersionValue(row.from), from)));
}

function isCompletePublicCommitSummary(rows, updates) {
    // One package/target can replace several installed versions. Commit rows have
    // no manifest column, so cover every prior-version tuple and deduplicate only
    // identical tuples, including those repeated across manifests.
    const expected = updates.flatMap(update => update.from.map(from => ({ ...update, from: [from] })));
    return expected.length > 0 && rows.length > 0 && updates.every(update => update.from.length > 0)
        && rows.every(row => matchesPublicUpdate(row, updates))
        && expected.every(update => rows.some(row => matchesPublicUpdate(row, [update])))
        && rows.every((row, index) => {
            const update = updates.find(change => matchesPublicUpdate(row, [change]));
            return !rows.slice(0, index).some(other =>
                normalizePackageName(update.ecosystem, row.name) === normalizePackageName(update.ecosystem, other.name)
                && sameVersion(publicVersionValue(row.from), publicVersionValue(other.from))
                && sameVersion(publicVersionValue(row.to), publicVersionValue(other.to)));
        });
}

function checkPatchCommits(patchText, updates = null, readBaseTexts) {
    const reasons = [];
    const commits = parsePatchCommits(patchText);
    if (commits.length === 0) {
        reasons.push('missing-commit-headers');
    }
    const paths = new Set(parsePatchFileDiffs(patchText).map(diff => diff.newPath).filter(Boolean));
    // Only structural diffstat text and actual changed paths may sit between the commit
    // message separator and first diff. Git can shorten long paths to `.../package.json`.
    const publicDiffstat = line => {
        const text = line.trim();
        if (text === '' || /^\d+ files? changed(?:, \d+ insertions?\(\+\))?(?:, \d+ deletions?\(-\))?$/.test(text)) {
            return true;
        }
        const stat = /^(.+?)\s+\|\s+\d+(?:\s+[+-]+)?$/.exec(text);
        return Boolean(stat && (paths.has(stat[1]) || (stat[1].startsWith('.../') && [...paths].some(path => path.endsWith(stat[1].slice(3))))));
    };
    if (commits.length > 0 && (!/^From [0-9a-f]{40} Mon Sep 17 00:00:00 2001(?:\r?\n|$)/.test(String(patchText))
        || commits.some(commit => commit.diffstat.some(line => !publicDiffstat(line))))) {
        reasons.push('unsupported-patch-text');
    }
    const previousHeads = new Map();
    for (const commit of commits) {
        const commitUpdates = [];
        if (updates) {
            const rebuilt = new Map();
            checkPatchContents(commit.patch.join('\n'),
                (path, blob) => previousHeads.has(path) ? [previousHeads.get(path)] : readBaseTexts(path, blob), rebuilt);
            for (const [manifest, { base, head }] of rebuilt) {
                previousHeads.set(manifest, head);
                const ecosystem = PATH_ECOSYSTEMS.get(basenameOf(manifest).toLowerCase());
                if (ecosystem) {
                    commitUpdates.push(...manifestVersionChanges(manifest, base, head, ecosystem).map(change => ({ manifest, ecosystem, ...change })));
                }
            }
        }
        const headers = new Map();
        let unknownHeader = false;
        for (const header of commit.headers) {
            const match = /^([A-Za-z-]+): (.*)$/.exec(header);
            if (!match || headers.has(match[1].toLowerCase())) {
                unknownHeader = true;
                continue;
            }
            headers.set(match[1].toLowerCase(), match[2]);
        }
        // `git format-patch` writes only these headers for an ASCII commit; MIME headers mean
        // non-ASCII text, which the templates never contain.
        if (unknownHeader || [...headers.keys()].some(name => !['from', 'date', 'subject', 'x-gh-aw-base-commit'].includes(name))) {
            reasons.push('unexpected-commit-header');
            continue;
        }
        // gh-aw v1.2.2 embeds this transport annotation after the mbox separator.
        // Its value is a SHA only, never a free-text extension header.
        // https://github.com/github/gh-aw/blob/v1.2.2/actions/setup/js/generate_git_patch.cjs
        if (headers.has('x-gh-aw-base-commit') && !/^[0-9a-f]{40}$/.test(headers.get('x-gh-aw-base-commit'))) {
            reasons.push('invalid-base-commit');
        }
        const identity = String(headers.get('from') ?? '').replace(/^"([^"]*)"/, '$1');
        if (identity !== PUBLIC_COMMIT_IDENTITY) {
            reasons.push('unexpected-commit-author');
        }
        const date = headers.get('date') ?? '';
        // git format-patch uses RFC 2822 dates, e.g. Sat, 3 Oct 2026 09:00:00 +0000.
        // A recognized Date header must not become a free-text field.
        // https://www.rfc-editor.org/rfc/rfc2822#section-3.3
        if (!/^(?:Mon|Tue|Wed|Thu|Fri|Sat|Sun), (?:0?[1-9]|[12]\d|3[01]) (?:Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec) \d{4} \d\d:\d\d:\d\d [+-]\d{4}$/.test(date)
            || !Number.isFinite(Date.parse(date))) {
            reasons.push('unexpected-commit-date');
        }
        const subject = String(headers.get('subject') ?? '').replace(/^\[PATCH(?: \d+\/\d+)?\] /, '');
        // The blank line between subject and body is the header terminator, so restore it.
        const message = [subject, '', ...commit.message].join('\n');
        if (!checkPublicCommitMessage(message)) {
            reasons.push('non-template-commit-message');
        } else if (updates) {
            const rows = publicLines(message).slice(2).map(line => parsePublicUpdate(line, 'commit'));
            // Keep final-state binding too: an intermediate version absent from the
            // final reconstructed files has not passed the artifact's version policy.
            if (!rows.every(row => matchesPublicUpdate(row, updates) && matchesPublicUpdate(row, commitUpdates))) {
                reasons.push('commit-row-not-in-patch');
            } else if (!isCompletePublicCommitSummary(rows, commitUpdates)) {
                reasons.push('incomplete-or-duplicate-summary');
            }
        }
    }
    return reasons;
}

/**
 * Checks every agent-authored string the create and push handlers publish: the PR title and
 * body, the push `message`, and each commit's author and message in the `am` patches. Every
 * PR body row must also name a package and target version that the patches add, so the
 * table cannot carry anything but the upgrade it describes. Returns `{ source, reason }`
 * violations.
 */
function checkPublicText(items, patches, readBaseTexts = () => []) {
    const violations = [];
    const updates = [];
    for (const [artifact, text] of patches) {
        const rebuiltFiles = new Map();
        checkPatchContents(text, readBaseTexts, rebuiltFiles);
        for (const [manifest, { base, head }] of rebuiltFiles) {
            const ecosystem = PATH_ECOSYSTEMS.get(basenameOf(manifest).toLowerCase());
            if (ecosystem) {
                updates.push(...manifestVersionChanges(manifest, base, head, ecosystem).map(change => ({ artifact, manifest, ecosystem, ...change })));
            }
        }
    }
    for (const item of items) {
        if (item?.type === 'create_pull_request') {
            const title = String(item.title ?? '').trim();
            if (title !== PUBLIC_PR_TITLE && title !== `[auto-sec] ${PUBLIC_PR_TITLE}`) {
                violations.push({ source: 'create_pull_request.title', reason: 'non-template-text' });
            }
            const rows = parsePublicPrBody(item.body);
            if (rows === null) {
                violations.push({ source: 'create_pull_request.body', reason: 'non-template-text' });
            } else if (!rows.every(row => matchesPublicUpdate(row, updates))) {
                violations.push({ source: 'create_pull_request.body', reason: 'row-not-in-patch' });
            } else if (updates.some(update => !rows.some(row => matchesPublicUpdate(row, [update])))
                || rows.some((row, index) => rows.slice(0, index).some(other => {
                    const ecosystem = PATH_ECOSYSTEMS.get(basenameOf(row.manifest).toLowerCase());
                    // One row per manifest/package/target, even if a lockfile replaces
                    // several installed versions or repeats the package in multiple hunks.
                    return row.manifest === other.manifest
                        && normalizePackageName(ecosystem, row.name) === normalizePackageName(ecosystem, other.name)
                        && sameVersion(publicVersionValue(row.to), publicVersionValue(other.to));
                }))) {
                violations.push({ source: 'create_pull_request.body', reason: 'incomplete-or-duplicate-summary' });
            }
        } else if (item?.type === 'push_to_pull_request_branch') {
            if (!checkPublicCommitMessage(item.message)) {
                violations.push({ source: 'push_to_pull_request_branch.message', reason: 'non-template-text' });
            } else if (!publicLines(item.message).slice(2).every(line => matchesPublicUpdate(parsePublicUpdate(line, 'commit'), updates))) {
                violations.push({ source: 'push_to_pull_request_branch.message', reason: 'row-not-in-patch' });
            } else if (!isCompletePublicCommitSummary(publicLines(item.message).slice(2).map(line => parsePublicUpdate(line, 'commit')), updates)) {
                violations.push({ source: 'push_to_pull_request_branch.message', reason: 'incomplete-or-duplicate-summary' });
            }
        }
    }
    for (const [name, text] of patches) {
        violations.push(...checkPatchCommits(text, updates.filter(update => update.artifact === name), readBaseTexts).map(reason => ({ source: name, reason })));
    }
    return violations;
}

/**
 * Runs in the safe_outputs job before the create and push handlers and fails the job when
 * any published string does not match its fixed template (see `checkPublicText`). The
 * failure message names only the field and reason, never the rejected text.
 */
async function runPublicTextGate({ core, github = null, context = null, fs = require('node:fs'), env = process.env, patchDir = '/tmp/gh-aw', workspace = env.GITHUB_WORKSPACE, readBaseTexts = null }) {
    const path = require('node:path');
    const outputPath = env.GH_AW_AGENT_OUTPUT;
    const agentOutput = outputPath && fs.existsSync(outputPath) ? JSON.parse(fs.readFileSync(outputPath, 'utf8')) : {};
    const items = (Array.isArray(agentOutput?.items) ? agentOutput.items : []).filter(item => ['create_pull_request', 'push_to_pull_request_branch'].includes(item?.type));
    const names = fs.existsSync(patchDir) ? fs.readdirSync(patchDir).filter(name => /^aw-.*\.patch$/.test(name)).sort() : [];
    const patches = new Map(names.map(name => [name, fs.readFileSync(path.join(patchDir, name), 'utf8')]));
    const bases = readBaseTexts ?? await createPatchBaseReader({ patches, github, context, fs, workspace });
    const violations = checkPublicText(items, patches, bases);
    if (violations.length > 0) {
        core.setFailed(`auto-sec public text gate failed: ${violations.map(v => `${v.source} ${v.reason}`).join('; ')}`);
    } else {
        core.info(`Public text gate passed for ${items.length} output(s) and ${names.length} patch file(s).`);
    }
    return { outputs: items.length, patches: names.length, violations };
}

// The blocked reason codes the prompt defines. The run summary is public, so the noop
// report may carry only these codes and counts.
const PUBLIC_BLOCKED_REASONS = new Set([
    'actions-pin-requires-maintainer',
    'auto-sec-pr-conflict',
    'breaking-upgrade-required',
    'no-safe-version',
    'no-version-past-cooldown',
    'nuget-not-mirrored',
    'nuget-version-managed',
    'source-build-required',
    'unsupported-ecosystem',
    'update-failed',
]);

// A noop report is counts only, for example:
//   alerts=12 dependabot-pr=3 auto-sec-pr=6 blocked=3 (nuget-not-mirrored=1, breaking-upgrade-required=2) code-findings-out-of-scope=344
// The parenthesized breakdown is omitted when nothing is blocked.
function parsePublicNoopMessage(text) {
    const match = /^alerts=(\d{1,6}) dependabot-pr=(\d{1,6}) auto-sec-pr=(\d{1,6}) blocked=(\d{1,6})(?: \(([a-z-]+=\d{1,6}(?:, [a-z-]+=\d{1,6})*)\))? code-findings-out-of-scope=(\d{1,6})$/.exec(String(text ?? ''));
    if (!match || match[0] !== text) {
        return null;
    }
    const [, alerts, dependabot, autoSec, blockedText, breakdown, codeFindings] = match;
    const blocked = Number(blockedText);
    const reasons = breakdown ? breakdown.split(', ').map(pair => pair.split('=')) : [];
    const valid = [alerts, dependabot, autoSec, blockedText, codeFindings, ...reasons.map(([, count]) => count)]
        .every(count => String(Number(count)) === count)
        && Number(alerts) === Number(dependabot) + Number(autoSec) + blocked
        && (blocked > 0) === (reasons.length > 0)
        && reasons.every(([code, count]) => PUBLIC_BLOCKED_REASONS.has(code) && Number(count) > 0)
        && new Set(reasons.map(([code]) => code)).size === reasons.length
        && reasons.reduce((total, [, count]) => total + Number(count), 0) === blocked;
    return valid ? { alerts: Number(alerts), codeFindings: Number(codeFindings) } : null;
}

function checkPublicNoopMessage(text) {
    return parsePublicNoopMessage(text) !== null;
}

function isValidCollectedReportCounts(counts) {
    return counts && ['alerts', 'codeFindings'].every(field =>
        Number.isSafeInteger(counts[field]) && counts[field] >= 0 && counts[field] <= 999999);
}

function collectReportCounts(alerts, codeScanning) {
    if (!Array.isArray(alerts) || !Array.isArray(codeScanning?.version_alerts)
        || !Array.isArray(codeScanning?.other_rule_counts)
        || !codeScanning.other_rule_counts.every(item => Number.isSafeInteger(item?.count) && item.count >= 0)) {
        throw new Error('Invalid collected report data');
    }
    const counts = {
        alerts: alerts.length + codeScanning.version_alerts.length,
        codeFindings: codeScanning.other_rule_counts.reduce((total, item) => total + item.count, 0),
    };
    if (!isValidCollectedReportCounts(counts)) {
        throw new Error('Invalid collected report counts');
    }
    return counts;
}

// Safe-output types whose agent-authored text the conclusion job would publish in issues
// (`report_missing_tool`, `report_missing_data`, `report_incomplete`) have no fixed template, so only
// these types survive the scrub.
const PUBLIC_OUTPUT_TYPES = new Set(['create_pull_request', 'push_to_pull_request_branch', 'approve_dependabot_pr', 'noop']);

function isPublicPrNumber(value) {
    return (typeof value === 'number' && Number.isSafeInteger(value) && value > 0 && value <= 9999999999)
        || (typeof value === 'string' && /^[1-9]\d{0,9}$/.test(value));
}

function projectPublicOutput(item) {
    const output = { type: item.type };
    const fields = item.type === 'create_pull_request' ? ['branch', 'title', 'body']
        : item.type === 'push_to_pull_request_branch' ? ['pull_request_number', 'message']
            : item.type === 'approve_dependabot_pr' ? ['pr_number', 'head_sha'] : ['message'];
    for (const field of fields) {
        output[field] = item[field];
    }
    let valid = fields.every(field => field === 'pull_request_number' || field === 'pr_number'
        ? isPublicPrNumber(output[field]) : typeof output[field] === 'string');
    if (item.type === 'approve_dependabot_pr') {
        valid &&= /^[0-9a-f]{40}$/.test(output.head_sha);
    } else if (item.type === 'create_pull_request' || item.type === 'push_to_pull_request_branch') {
        // gh-aw v1.2.2 adds transport fields such as head_repo, base_branch, and
        // base_commit. Keep the fields needed to apply the checked patch, but not
        // unchecked tool arguments or local checkout paths such as repo_cwd.
        const metadata = {
            branch: value => value === AUTO_SEC_BRANCH,
            repo: value => value === 'microsoft/aspire',
            head_repo: value => value === 'microsoft/aspire',
            base: value => value === 'main',
            base_branch: value => value === 'main',
            base_commit: value => typeof value === 'string' && /^[0-9a-f]{40}$/.test(value),
            diff_size: value => typeof value === 'number' && Number.isSafeInteger(value) && value >= 0,
        };
        for (const [field, validate] of Object.entries(metadata)) {
            if (Object.hasOwn(item, field)) {
                valid &&= validate(item[field]);
                output[field] = item[field];
            }
        }
    }
    return { output, valid };
}

/**
 * Checks the raw safe-output items before they leave the agent job: every item must be a
 * template-checked type, retained fields must be validated primitives, a `noop` must be
 * counts only, its totals must match trusted collection and its dispositions must
 * sum to its alert total, and PR text and patches must pass `checkPublicText`. Unknown properties
 * are dropped from every retained type before publication.
 * Patch contents must also pass reconstruction and content policy plus
 * `checkPatchUploadSafety`, since patches are uploaded before the safe_outputs job's
 * content gate runs. Returns the items to keep and
 * `{ source, reason }` violations.
 */
function checkAgentOutputs(lines, patches, readBaseTexts, collectedCounts) {
    const violations = [];
    const kept = [];
    for (const [index, line] of lines.entries()) {
        let item;
        try {
            item = JSON.parse(line);
        } catch {
            violations.push({ source: `line ${index + 1}`, reason: 'malformed-output' });
            continue;
        }
        if (!PUBLIC_OUTPUT_TYPES.has(item?.type)) {
            continue;
        }
        const projected = projectPublicOutput(item);
        if (!projected.valid) {
            violations.push({ source: item.type, reason: 'invalid-inputs' });
            continue;
        }
        item = projected.output;
        if (item.type === 'noop') {
            const report = parsePublicNoopMessage(item.message);
            if (!report) {
                violations.push({ source: 'noop.message', reason: 'non-template-text' });
            } else if (!isValidCollectedReportCounts(collectedCounts)
                || report.alerts !== collectedCounts.alerts || report.codeFindings !== collectedCounts.codeFindings) {
                violations.push({ source: 'noop.message', reason: 'collected-counts-mismatch' });
            }
        }
        kept.push(item);
    }
    violations.push(...checkPublicText(kept, patches, readBaseTexts));
    if (kept.filter(item => ['create_pull_request', 'push_to_pull_request_branch'].includes(item.type)).length > 1) {
        violations.push({ source: 'code-writing-outputs', reason: 'conflicting-requests' });
    }
    if (kept.filter(item => item.type === 'noop').length > 1) {
        violations.push({ source: 'noop.message', reason: 'duplicate-report' });
    }
    for (const [name, text] of patches) {
        // Handler-time rejection is too late: the agent artifact is already public then.
        // Enforce reconstruction, manifest, source, and artifact policy before upload too.
        const reasons = new Set([
            ...checkPatchContents(text, readBaseTexts).map(violation => violation.reason),
            ...checkPatchUploadSafety(text),
        ]);
        violations.push(...[...reasons].map(reason => ({ source: name, reason })));
    }
    return { kept, violations };
}

/**
 * Runs the publication content checks against a local working-tree patch and returns the
 * exact summary rows accepted by the later scrub. This does not replace the scrub: it gives
 * the agent a deterministic fail-fast check before it commits and emits safe output.
 */
function preflightPatch(patchText, readBaseTexts = () => []) {
    const rebuiltFiles = new Map();
    const violations = [
        ...checkPatchContents(patchText, readBaseTexts, rebuiltFiles),
        ...checkPatchUploadSafety(patchText).map(reason => ({ path: '(patch)', reason })),
    ];
    const updates = [];
    for (const [manifest, { base, head }] of rebuiltFiles) {
        const ecosystem = PATH_ECOSYSTEMS.get(basenameOf(manifest).toLowerCase());
        if (ecosystem) {
            updates.push(...manifestVersionChanges(manifest, base, head, ecosystem)
                .map(change => ({ manifest, ecosystem, ...change })));
        }
    }
    if (updates.some(update => update.from.length === 0)) {
        violations.push({ path: '(patch)', reason: 'unrepresentable-summary' });
    }
    // Publication rejects the whole patch past this budget, so report it while the agent
    // can still unstage incidental lockfile updates.
    if (updates.length > MAX_VERSION_CHANGES) {
        violations.push({ path: '(patch)', reason: 'too-many-version-changes' });
    }
    if (violations.length > 0) {
        return { ok: false, violations };
    }

    const commitRowData = [];
    for (const update of updates) {
        for (const from of update.from) {
            const duplicate = commitRowData.some(existing =>
                normalizePackageName(update.ecosystem, existing.name) === normalizePackageName(update.ecosystem, update.name)
                && sameVersion(existing.from, from) && sameVersion(existing.to, update.to));
            if (!duplicate) {
                commitRowData.push({ name: update.name, from, to: update.to });
            }
        }
    }
    if (!isCompletePublicCommitSummary(commitRowData, updates)) {
        return { ok: false, violations: [{ path: '(patch)', reason: 'unrepresentable-summary' }] };
    }
    const commitRows = commitRowData.map(row => `${row.name} ${row.from} -> ${row.to}`);
    const prRows = updates.map(update => ({
        package: update.name,
        manifest: update.manifest,
        from: update.from[0],
        to: update.to,
    }));
    const prTableRows = prRows.map(row =>
        `| ${row.package.startsWith('@') ? `\`${row.package}\`` : row.package} | ${row.manifest} | ${row.from} | ${row.to} |`);
    const commitMessage = `${PUBLIC_COMMIT_SUBJECT}\n\n${commitRows.join('\n')}\n`;
    const prBody = [...PUBLIC_PR_BODY_HEAD, ...prTableRows, ...PUBLIC_PR_BODY_TAIL].join('\n');
    // The completeness check above covers tuples only. Publication also enforces the serialized
    // grammar (for example an npm alias version such as `alias lodash@4.17.20` is not a valid
    // row) and the row limit, so apply the same parsers to the exact text the agent will publish.
    const commitRowsValid = checkPublicCommitMessage(commitMessage)
        && publicLines(commitMessage).slice(2).every(line => {
            const row = parsePublicUpdate(line, 'commit');
            return row !== null && matchesPublicUpdate(row, updates);
        });
    const prBodyRows = parsePublicPrBody(prBody);
    if (!commitRowsValid || prBodyRows === null || !prBodyRows.every(row => matchesPublicUpdate(row, updates))) {
        return { ok: false, violations: [{ path: '(patch)', reason: 'unrepresentable-summary' }] };
    }
    return {
        ok: true,
        violations: [],
        commit_message: commitMessage,
        commit_rows: commitRows,
        pr_rows: prRows,
        pr_table_rows: prTableRows,
    };
}

function preflightWorkingTree(cwd = process.cwd(), execFileSync = require('node:child_process').execFileSync) {
    const options = { cwd, encoding: 'utf8', windowsHide: true, maxBuffer: 64 * 1024 * 1024 };
    // Validate exactly what the next commit will contain. The collector's private
    // `.auto-sec` inputs are intentionally untracked and must not affect preflight.
    const patch = execFileSync('git', ['--no-pager', '--no-replace-objects', 'diff', '--cached', '--full-index', '--no-ext-diff', 'HEAD', '--'], options);
    return preflightPatch(patch, path => {
        try {
            return [execFileSync('git', ['--no-pager', '--no-replace-objects', 'show', '--no-textconv', `HEAD:${path}`], options)];
        } catch {
            return [];
        }
    });
}

// The manifest and lockfile basenames the create/push `allowed-files` lists permit.
const UPLOADABLE_PATCH_BASENAMES = new Set([
    'package.json',
    'package-lock.json',
    'npm-shrinkwrap.json',
    'yarn.lock',
    'pnpm-lock.yaml',
    'uv.lock',
    'pyproject.toml',
    'Directory.Packages.props',
]);

/**
 * Base-free checks on an agent patch before the agent job uploads it in the public `agent`
 * artifact. The full content gate needs the original files and runs later in the
 * safe_outputs job, so without this a patch the handlers would reject (for example one
 * adding `.auto-sec/alerts.json`, or advisory text in any line) would still be published
 * in the artifact. Every file diff must be an in-place edit of an allowed manifest or
 * lockfile, no line anywhere in the patch may carry advisory text, and lockfiles may not
 * gain comments. Returns reason codes.
 */
function checkPatchUploadSafety(patchText) {
    const reasons = new Set();
    for (const diff of parsePatchFileDiffs(patchText)) {
        if (!diff.parseable || diff.oldPath !== diff.newPath || diff.metadata.length > 0
            || String(diff.newPath).startsWith('.github/')
            || !isCanonicalRepoPath(diff.newPath)
            || !UPLOADABLE_PATCH_BASENAMES.has(basenameOf(diff.newPath ?? ''))) {
            reasons.add('disallowed-patch-file');
        }
        if (COMMENT_LOCKFILE_BASENAMES.has(basenameOf(diff.newPath ?? '').toLowerCase())
            && diff.blocks.some(block => block.added.some(hasLockfileComment))) {
            reasons.add('lockfile-comment');
        }
        if (isLockfile(diff.newPath ?? '')
            && !diff.blocks.some(block => block.added.some(line => PUBLIC_FORBIDDEN_TOKEN.test(line)))
            && !diff.blocks.some(block => block.added.some(hasLockfileComment))
            && diff.blocks.some(block => block.added.some(line => !isPublicLockfileLine(diff.newPath, line)))) {
            reasons.add('unsupported-lockfile-text');
        }
    }
    // Context lines, diffstat lines, and any text between hunks are uploaded too, so the
    // whole patch is scanned rather than only the added lines.
    if (String(patchText ?? '').split('\n').some(line => PUBLIC_FORBIDDEN_TOKEN.test(line))) {
        reasons.add('forbidden-public-text');
    }
    return [...reasons];
}

/**
 * Runs in the agent job right after the built-in secret redaction, before the step
 * summaries, the safe-output ingestion, and the `agent` artifact upload. It deletes the
 * agent transcript, drops free-text output types, and validates the rest. When anything
 * is off-template, it empties the safe outputs and deletes the patches so no downstream
 * job, artifact, or summary carries the text, then fails the job naming only the field
 * and reason. Publication is authorized only after every filesystem operation succeeds;
 * generated downstream steps must check both this step's outcome and publication_ready.
 */
async function runAgentOutputScrub({ core, github = null, context = null, fs = require('node:fs'), env = process.env, workDir = '/tmp/gh-aw', readBaseTexts = null }) {
    try {
        return await scrubAgentOutputs({ core, github, context, fs, env, workDir, readBaseTexts });
    } catch (error) {
        // File, Git, and API errors can include private paths or data. Report a fixed reason;
        // do not authorize publication even if some earlier cleanup operations succeeded.
        // Node's `code` and `syscall` come from fixed sets (for example `EACCES rmdir`) and
        // carry no path or data, so they are kept to make failures diagnosable.
        // https://nodejs.org/api/errors.html#class-systemerror
        const detail = [
            /^E[A-Z0-9]{1,30}$/.test(error?.code ?? '') ? error.code : null,
            /^[a-z_]{1,30}$/.test(error?.syscall ?? '') ? error.syscall : null,
        ].filter(Boolean).join(' ');
        const violations = [{ source: 'filesystem', reason: 'io-error' }];
        core.setFailed(`auto-sec agent output scrub failed: filesystem io-error${detail ? ` (${detail})` : ''}`);
        return { kept: 0, dropped: 0, violations };
    }
}

async function scrubAgentOutputs({ core, github, context, fs, env, workDir, readBaseTexts }) {
    const path = require('node:path');
    const outputPath = env.GH_AW_SAFE_OUTPUTS;
    const hasOutput = outputPath && fs.existsSync(outputPath);
    const lines = hasOutput
        ? fs.readFileSync(outputPath, 'utf8').split('\n').filter(line => line.trim() !== '')
        : [];
    const entries = fs.existsSync(workDir) ? fs.readdirSync(workDir) : [];
    const artifactNames = entries.filter(name => /^aw-.*\.(?:patch|bundle)$/.test(name)).sort();
    // The agent can overwrite every framework file in this directory, including
    // telemetry consumed by later summaries. Retain only patch candidates and the
    // raw output being validated, rather than maintaining a transcript denylist.
    for (const name of entries) {
        const filename = path.join(workDir, name);
        if (!artifactNames.includes(name) && (!outputPath || path.resolve(filename) !== path.resolve(outputPath))) {
            fs.rmSync(filename, { recursive: true, force: true });
        }
    }
    const reject = violations => {
        if (hasOutput) {
            fs.mkdirSync(path.dirname(outputPath), { recursive: true });
            fs.writeFileSync(outputPath, '');
        }
        for (const name of artifactNames) {
            fs.rmSync(path.join(workDir, name), { force: true });
        }
        core.setFailed(`auto-sec agent output scrub failed: ${violations.map(v => `${v.source} ${v.reason}`).join('; ')}`);
        return { kept: 0, dropped: lines.length, violations };
    };
    // am transport has two canonical names (default and repo-scoped). Neither opaque
    // bundles nor agent-chosen filenames may become public artifact carriers.
    // https://github.com/github/gh-aw/blob/v1.2.2/actions/setup/js/git_patch_utils.cjs
    const allowedArtifacts = new Set(['aw-auto-sec-security-updates.patch', 'aw-microsoft-aspire-auto-sec-security-updates.patch']);
    if (artifactNames.some(name => !allowedArtifacts.has(name) || !fs.lstatSync(path.join(workDir, name)).isFile())) {
        return reject([{ source: 'patch-artifacts', reason: 'unsupported-artifact' }]);
    }
    const patchNames = artifactNames.filter(name => name.endsWith('.patch'));
    const patches = new Map(patchNames.map(name => [name, fs.readFileSync(path.join(workDir, name), 'utf8')]));
    // An agent can write arbitrary git blobs, so the patch's index alone is not authority.
    // Bind bases to the immutable workflow checkout or the bot-owned branch obtained with
    // the read-only GitHub client, never the agent's working tree or an arbitrary blob.
    const branchBases = readBaseTexts ? null : await createPatchBaseReader({ patches, github, context, fs, workspace: null });
    const snapshots = new Map();
    const bases = readBaseTexts ?? ((file, blob) => {
        if (!isAllowedManifest(file) || !PUBLIC_MANIFEST_PATH.test(file) || !/^[0-9a-f]{7,40}$/.test(blob ?? '')) {
            return [];
        }
        const branch = branchBases(file);
        if (branch.some(text => typeof text === 'string' && gitBlobId(text).startsWith(blob))) {
            return branch;
        }
        if (!/^[0-9a-f]{40}$/.test(env.GITHUB_SHA ?? '')) {
            throw new Error('Missing trusted base commit');
        }
        if (!snapshots.has(file)) {
            snapshots.set(file, require('node:child_process').execFileSync('git', ['--no-pager', '--no-replace-objects', 'show', '--no-textconv', `${env.GITHUB_SHA}:${file}`], {
                cwd: env.GITHUB_WORKSPACE,
                encoding: 'utf8',
                stdio: ['ignore', 'pipe', 'pipe'],
                windowsHide: true,
                timeout: 10000,
                maxBuffer: 32 * 1024 * 1024,
            }));
        }
        return [...branch, snapshots.get(file)];
    });
    // Collection happens before the agent starts. Keep this snapshot alongside the
    // trusted gate module, outside the writable checkout and framework mounts.
    const counts = JSON.parse(fs.readFileSync(path.join(env.RUNNER_TEMP, 'auto-sec-gate', 'collected-counts.json'), 'utf8'));
    if (!isValidCollectedReportCounts(counts)) {
        return reject([{ source: 'collected-counts', reason: 'invalid-snapshot' }]);
    }
    const { kept, violations } = checkAgentOutputs(lines, patches, bases, counts);
    if (violations.length > 0) {
        return reject(violations);
    }
    // The handler can use the embedded base SHA for its checkout/fallback, not just
    // for display. Bind both transport fields to trusted refs before publication;
    // never fetch a commit selected by the agent to establish its own authority.
    const requestedBases = new Set([
        ...kept.map(item => item.base_commit).filter(Boolean),
        ...[...patches.values()].flatMap(text => parsePatchCommits(text).flatMap(commit => commit.headers
            .map(header => /^X-GH-AW-Base-Commit: ([0-9a-f]{40})$/i.exec(header)?.[1]).filter(Boolean))),
    ]);
    const trustedBases = new Set(/^[0-9a-f]{40}$/.test(env.GITHUB_SHA ?? '') ? [env.GITHUB_SHA] : []);
    if ([...requestedBases].some(sha => !trustedBases.has(sha)) && github && context) {
        try {
            const { data } = await github.rest.repos.getBranch({ ...context.repo, branch: AUTO_SEC_BRANCH });
            if (/^[0-9a-f]{40}$/.test(data?.commit?.sha ?? '')) {
                trustedBases.add(data.commit.sha);
            }
        } catch (error) {
            if (error?.status !== 404) {
                throw error;
            }
        }
    }
    if ([...requestedBases].some(sha => !trustedBases.has(sha))) {
        return reject([{ source: 'patch-transport', reason: 'untrusted-base-commit' }]);
    }
    if (hasOutput) {
        fs.mkdirSync(path.dirname(outputPath), { recursive: true });
        fs.writeFileSync(outputPath, kept.map(item => JSON.stringify(item)).join('\n') + (kept.length > 0 ? '\n' : ''));
    }
    core.info('Agent-written telemetry and framework files withheld; only validated outputs and patches remain.');
    core.info(`Agent output scrub kept ${kept.length} of ${lines.length} output(s).`);
    core.setOutput('publication_ready', 'true');
    return { kept: kept.length, dropped: lines.length - kept.length, violations };
}

// Runs from the pre-agent collection step, after alerts.json, code-scanning.json, and
// dependabot-prs.json are written. The manifests are read from the checkout the agent
// starts from, so planned `from` versions match what the agent edits.
async function writePlan({ fs = require('node:fs'), path = require('node:path'), cwd = process.cwd(), fetchImpl = fetch, now = new Date(), env = process.env } = {}) {
    const readJsonFile = name => JSON.parse(fs.readFileSync(path.join(cwd, '.auto-sec', name), 'utf8'));
    const readManifest = manifestPath => {
        // The path comes from an alert; never read outside the checkout.
        const resolved = path.resolve(cwd, String(manifestPath ?? ''));
        const relative = path.relative(cwd, resolved);
        if (!manifestPath || relative.startsWith('..') || path.isAbsolute(relative) || !fs.existsSync(resolved)) {
            return null;
        }
        return fs.readFileSync(resolved, 'utf8');
    };
    const plan = await planAlerts({
        alerts: readJsonFile('alerts.json'),
        codeScanning: readJsonFile('code-scanning.json'),
        prs: readJsonFile('dependabot-prs.json'),
        readManifest,
        listReleases: (ecosystem, name) => listPackageReleases(ecosystem, name, { fetchImpl }),
        now,
    });
    fs.writeFileSync(path.join(cwd, '.auto-sec', 'plan.json'), JSON.stringify(plan, null, 2));
    if (env.GITHUB_STEP_SUMMARY) {
        fs.appendFileSync(env.GITHUB_STEP_SUMMARY, formatPlanSummary(plan));
    }
    return plan;
}

// Counts only: the job summary is public, so it never names packages, alerts, or advisories.
function formatPlanSummary(plan) {
    const blocked = Object.entries(plan.counts.blocked ?? {});
    const rows = [
        ['Covered by a Dependabot PR', plan.counts['dependabot-pr']],
        ['Planned auto-sec fix', plan.counts.fix],
        ['Left to the agent', plan.counts.agent],
        ...blocked.map(([reason, count]) => [`Blocked: ${PUBLIC_BLOCKED_REASONS.has(reason) ? reason : 'other'}`, count]),
    ];
    return [
        '### auto-sec plan (before the agent runs)',
        '',
        `Alerts: ${plan.counts.alerts}. Planned package changes: ${plan.fixes.length}.`,
        '',
        '| Disposition | Alerts |',
        '| --- | ---: |',
        ...rows.map(([label, count]) => `| ${label} | ${count} |`),
        '',
        '',
    ].join('\n');
}

async function main(argv) {
    const [command, ecosystem, name, version] = argv;
    if (command === 'plan' && !ecosystem && !name && !version) {
        await writePlan();
        return;
    }
    if (command === 'preflight' && !ecosystem && !name && !version) {
        const result = preflightWorkingTree();
        console.log(JSON.stringify(result, null, 2));
        if (!result.ok) {
            process.exitCode = 1;
        }
        return;
    }
    if (command !== 'lookup' || !ecosystem || !name || !version) {
        console.error('Usage: node auto-sec.js lookup <npm|pip|nuget> <package> <version>');
        console.error('   or: node auto-sec.js preflight');
        console.error('   or: node auto-sec.js plan');
        process.exitCode = 2;
        return;
    }
    // The agent runs this CLI from its checkout, so the repository NuGet.config sits three
    // directories above this file and decides which feeds a NuGet package restores from.
    const nugetConfigPath = require('node:path').resolve(__dirname, '..', '..', '..', 'NuGet.config');
    const nugetConfigText = ecosystem === 'nuget' ? require('node:fs').readFileSync(nugetConfigPath, 'utf8') : null;
    console.log(JSON.stringify(await lookupPackageVersion(ecosystem, name, version, { nugetConfigText })));
}

if (require.main === module) {
    main(process.argv.slice(2)).catch(error => {
        console.error(error.message);
        process.exitCode = 1;
    });
}

module.exports = {
    APPROVED_SOURCE_PREFIXES,
    AUTO_SEC_BRANCH,
    COOLDOWN_DAYS,
    MAX_APPROVALS,
    DEFAULT_BOT_LOGIN,
    MAX_VERSION_CHANGES,
    compareVersions,
    coveredAlerts,
    ecosystemFromBranch,
    evaluateApprovalGates,
    extractSources,
    findNewSources,
    inVulnerableRanges,
    isAllowedManifest,
    isVersionOnlyEdit,
    isPublicJsonLockfileLine,
    isPublicLockfileLine,
    unboundLockfileArtifacts,
    isBreakingChange,
    isCooldownSatisfied,
    lookupPackageVersion,
    listPackageReleases,
    planAlerts,
    selectFixTarget,
    writePlan,
    formatPlanSummary,
    manifestMentionsVersion,
    manifestPackageVersions,
    manifestVersionChanges,
    normalizePackageName,
    parseDependabotUpdates,
    parseNuGetConfig,
    preflightPatch,
    preflightWorkingTree,
    readApprovalRequests,
    runAgentOutputScrub,
    runApprovalJob,
    runPatchContentGate,
    runPublicTextGate,
    runPushTargetGate,
    runCreateTargetGate,
    checkAgentOutputs,
    checkPatchContents,
    checkPatchUploadSafety,
    checkPatchVersionPolicy,
    checkPublicNoopMessage,
    collectReportCounts,
    checkPublicText,
    selectNuGetSources,
};
