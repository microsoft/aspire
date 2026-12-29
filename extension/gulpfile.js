const { execFileSync } = require('child_process');
const gulp = require('gulp');
const path = require('path');
const fs = require('fs');
const { getL10nXlf, getL10nFilesFromXlf } = require('@vscode/l10n-dev');
const { syncLocaleXlf } = require('./scripts/sync-locale-xlf.cjs');

/*
Language Set Docs:
https://ceapex.visualstudio.com/CEINTL/_git/SoftwareLocalization?path=/src/OneBranchPackages/Localization.Languages/Localization.Languages.props&version=GBmain&line=43&lineEnd=44&lineStartColumn=1&lineEndColumn=93&lineStyle=plain&_a=contents
<!--Visual Studio languages set -->
<VS_Main_Languages>cs;de;es;fr;it;ja;ko;pl;pt-BR;ru;tr;zh-Hans;zh-Hant</VS_Main_Languages>
*/
const languages = ['cs', 'de', 'es', 'fr', 'it', 'ja', 'ko', 'pl', 'pt-BR', 'ru', 'tr', 'zh-Hans', 'zh-Hant'];

const rootDir = __dirname
const l10nDir = path.join(rootDir, 'l10n')
const xlfDir = path.join(rootDir, 'loc', 'xlf')

// Markdown links in package.nls.json, such as walkthrough step descriptions and viewsWelcome contents:
//   "No running Aspire AppHosts were found on this machine.\n[Refresh](command:aspire-vscode.globalRefreshAppHosts)"
// VS Code has no placeholder substitution for these manifest strings, so the link target has to live in
// the translatable text. Translators sometimes localize it anyway, which leaves a dead link:
//   pl:      [Odśwież](polecenie:aspire-vscode.globalRefreshAppHosts)
//   fr:      [Open dashboard](command\u00a0:aspire-vscode.openDashboard)
//   zh-Hans: [Refresh](command：aspire-vscode.globalRefreshAppHosts)
// Link text stays translated; every broken target is matched back to its English target by identity
// (the command ID or the URL), so links that translators reorder keep their own actions.
//
// VS Code renders links in these strings with parseLinkedText, which uses this regex (copied from VS Code
// 1.131). It decides whether a repaired translation is kept:
// https://github.com/microsoft/vscode/blob/main/src/vs/base/common/linkedText.ts
const vscodeLink = /\[([^\]]+)\]\(((?:https?:\/\/|command:|file:)[^\)\s]+)(?: (["'])(.+?)(\3))?\)/gi;

// Candidates for repair: also accept full-width brackets, and whitespace between ']' and '('. A label
// can contain a balanced "［F5］" but no other bracket, so a candidate never starts in earlier bracketed
// prose such as "［F5］を押すか、[...](command:...)" and swallows the next link's label. Targets
// can't contain brackets or parentheses, so a link nested inside bracketed prose such as
// "[F5] (or click [Debug](command:...))" is still found on its own. Candidates whose target isn't one
// of the English targets (for example "[F5] (debug)") are left as they are.
const candidateLink = /[[［]((?:[^[\]［］\n]|［[^[\]［］\n]*］)*?)[\]］]\s*[(（]([^()（）[\]\n]*)[)）]/g;

// VS Code parses each line separately, so a label split across lines renders no link. A label that is
// only whitespace still renders a blank button that runs its command, so it's reported as a blank
// target that never matches an English one.
function renderedTargets(text) {
	return text.split('\n')
		.flatMap(line => [...line.matchAll(vscodeLink)])
		.map(match => match[1].trim() === '' ? `blank:${match[2]}` : match[2])
		.sort();
}

function matchesTarget(candidate, target) {
	const normalized = candidate.replace(/[\s：]/g, match => match === '：' ? ':' : '');
	if (normalized === target) {
		return true;
	}

	// A translated or reformatted scheme ("polecenie:", "command\u00a0:", "command：") followed by the
	// exact command ID.
	return target.startsWith('command:')
		&& /^\s*[\p{L}\p{M}-]+\s*[:：]/u.test(candidate)
		&& normalized.slice(normalized.indexOf(':') + 1) === target.slice('command:'.length);
}

/**
 * Returns the translation with each Markdown link target replaced by its English target, or undefined
 * when the links VS Code would render don't match the English links exactly (the caller should then
 * fall back to the English source).
 */
function restoreLinkTargets(source, translation) {
	const targets = renderedTargets(source);
	if (targets.length === 0) {
		return translation;
	}

	const remaining = [...targets];
	let duplicate = false;
	const restored = translation.replace(candidateLink, (link, text, candidate) => {
		if (!targets.some(target => matchesTarget(candidate, target))) {
			return link;
		}

		const index = remaining.findIndex(target => matchesTarget(candidate, target));
		if (index === -1) {
			duplicate = true;
			return link;
		}

		const [target] = remaining.splice(index, 1);
		return `[${text}](${target})`;
	});

	// Rejects missing, extra, stale, and empty-label links, and anything else VS Code wouldn't render.
	return !duplicate && JSON.stringify(renderedTargets(restored)) === JSON.stringify(targets) ? restored : undefined;
}

/**
 * Repairs every message in a localized package.nls catalog against the English package.nls.json.
 * Messages whose links can't be repaired are dropped so VS Code falls back to the English source.
 */
function restoreCatalogLinkTargets(englishMessages, localizedMessages, onDropped) {
	const result = {};
	for (const [key, translation] of Object.entries(localizedMessages)) {
		const english = englishMessages[key];
		const source = typeof english === 'string' ? english : english?.message;
		const restored = typeof source === 'string' ? restoreLinkTargets(source, translation) : translation;
		if (restored === undefined) {
			onDropped?.(key);
		} else {
			result[key] = restored;
		}
	}

	return result;
}

// VS Code looks up localized files by its display language ID, which differs from the OneLoc
// target-language for Chinese. @vscode/l10n-dev lowercases target-language (zh-Hans -> zh-hans), but
// VS Code reads l10n/bundle.l10n.zh-cn.json and package.nls.zh-cn.json (then package.nls.zh.json):
// https://github.com/microsoft/vscode/blob/main/src/vs/workbench/api/common/extHostLocalizationService.ts
// https://github.com/microsoft/vscode/blob/main/src/vs/platform/extensionManagement/common/extensionsScannerService.ts
const vscodeLanguageIds = { 'zh-hans': 'zh-cn', 'zh-hant': 'zh-tw' };

function vscodeLanguageId(language) {
	return vscodeLanguageIds[language] ?? language;
}

function readJson(filePath) {
	return JSON.parse(fs.readFileSync(filePath, 'utf8'));
}

// Builds the English OneLoc catalog: one <file> section for package.nls.json (manifest strings, keyed by
// their package.nls IDs) and one for l10n/bundle.l10n.json (vscode.l10n.t strings, keyed by message or
// "message/comment", which @vscode/l10n-dev turns into ++CODE++<sha256> unit IDs).
function englishCatalog(packageNls, bundle) {
	return getL10nXlf(new Map([['package', packageNls], ['bundle', bundle]]));
}

// Export localizations from TypeScript source files to bundle.l10n.json and generate XLF
const exportL10n = async () => {
	fs.mkdirSync(l10nDir, { recursive: true });
	console.log('Exporting l10n strings from source files...');
	const l10nDevCli = path.join(path.dirname(require.resolve('@vscode/l10n-dev/package.json')), 'dist', 'cli.js');
	execFileSync(process.execPath, [l10nDevCli, 'export', '--outDir', l10nDir, './src'], {
		cwd: rootDir,
		stdio: 'inherit'
	});

	const reference = englishCatalog(
		readJson(path.join(rootDir, 'package.nls.json')),
		readJson(path.join(l10nDir, 'bundle.l10n.json')));
	for (const language of languages) {
		const localePath = path.join(xlfDir, `aspire-vscode.${language}.xlf`);
		const current = fs.readFileSync(localePath, 'utf8');
		const updated = await syncLocaleXlf(reference, current, localePath);
		if (updated !== current) {
			fs.writeFileSync(localePath, updated);
			console.log(`  Synced: ${path.basename(localePath)}`);
		}
	}

	// Arcade seeds the OneLoc neutral .xlf from a locale. Keep the reference outside its .xlf scan.
	fs.writeFileSync(path.join(rootDir, 'loc', 'aspire-vscode.xliff'), reference);
	console.log('L10n export complete!');
};

/**
 * Drops runtime translations whose key isn't in the current extraction. The key is the English message
 * (plus "/comment"), so these are translations of text the extension no longer asks for.
 */
function filterBundleMessages(bundle, localizedMessages, onDropped) {
	const result = {};
	for (const [key, translation] of Object.entries(localizedMessages)) {
		if (Object.hasOwn(bundle, key)) {
			result[key] = translation;
		} else {
			onDropped?.(key);
		}
	}

	return result;
}

// Runtime keys contain the English source text. A catalog checked out with CRLF line endings would put
// "\r\n" into multi-line keys, which then never match the "\n" keys in bundle.l10n.json.
function readLocaleCatalog(xml) {
	return getL10nFilesFromXlf(xml.replace(/\r\n/g, '\n'));
}

// The file name decides which locale a catalog is written as. A handback whose target-language disagrees
// with its file name would otherwise overwrite another locale's catalogs, so fail instead of guessing.
function checkCatalogLanguage(fileName, language, details) {
	const expected = vscodeLanguageId(language.toLowerCase());
	for (const detail of details) {
		const actual = vscodeLanguageId((detail.language ?? '').toLowerCase());
		if (actual !== expected) {
			// l10n-dev already maps the bundle section's language (zh-Hans becomes zh-cn) but not the package
			// section's, so report both as VS Code locale IDs.
			throw new Error(`${fileName}: <file original="${detail.name}"> targets VS Code locale "${actual}", expected "${expected}".`);
		}
	}
	return expected;
}

// Placeholders are what code substitutes at runtime: {0}, {name}, and manifest tokens such as
// ${workspaceFolder}. A translation that drops, adds, or renames one would show a raw token or lose a
// value, so it's dropped and VS Code shows the English text instead.
//   English: "Run {0} in {1}"      French: "Exécuter {0} dans {1}"   -> kept
//   English: "Run {0} in {1}"      French: "Exécuter {1}"            -> dropped
//   English: "${workspaceFolder}"  French: "{workspaceFolder}"       -> dropped; only ${…} is expanded
const placeholder = /\$?\{[^{}\s]+\}/g;

function placeholdersMatch(source, translation) {
	const tokens = text => (text.match(placeholder) ?? []).sort().join('\n');
	return tokens(source) === tokens(translation);
}

function englishText(entry) {
	return typeof entry === 'string' ? entry : entry?.message;
}

function keepMatchingPlaceholders(englishMessages, localizedMessages, onDropped) {
	const result = {};
	for (const [key, translation] of Object.entries(localizedMessages)) {
		const source = englishText(englishMessages[key]);
		if (typeof source === 'string' && !placeholdersMatch(source, translation)) {
			onDropped?.(key);
		} else {
			result[key] = translation;
		}
	}
	return result;
}

// Manifest strings cannot interpolate schema values. Translating an input name or enum value
// (for example 'run' -> 'uruchom') can make the described configuration or tool input invalid.
// Check each handback and use English for just the affected description without blocking the handback.
const requiredSchemaLiterals = {
	'extension.debug.step': { do: 1 },
	'languageModelTool.aspireAppHostStart.modelDescription': {
		run: 1, debug: 1, isolated: 2, launchProfile: 1, true: 1, false: 1, 'launchSettings.json': 1,
	},
	'languageModelTool.aspireAppHostStart.mode.description': { run: 1, debug: 1 },
};
const valueLiterals = new Set(['do', 'run', 'debug', 'isolated', 'launchProfile']);

function keepSchemaLiterals(messages, onDropped) {
	const result = { ...messages };
	for (const [key, literals] of Object.entries(requiredSchemaLiterals)) {
		const translation = result[key];
		if (translation === undefined) {
			continue;
		}
		// Locales can use different quote characters, or no quotes at all (for example Czech).
		// If the translation uses quotes, require value references to be quoted, so an incidental
		// "debug" in prose cannot hide a translated 'debug' enum value.
		const quotes = `['"“”„‘’«»「」『』]`;
		const usesQuotedValues = /'[^'\n]{1,80}'|"[^"\n]{1,80}"|„[^“”\n]{1,80}[“”]|“[^”\n]{1,80}”|‘[^’\n]{1,80}’|«[^»\n]{1,80}»|「[^」\n]{1,80}」|『[^』\n]{1,80}』/u.test(translation);
		const missing = Object.entries(literals).filter(([literal, count]) => {
			const escaped = literal.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
			// Unquoted "do" can also be a Portuguese preposition. Only accept it at the
			// end of the step description, as in the existing Czech and Russian translations.
			const pattern = key === 'extension.debug.step' && !usesQuotedValues
				? /(?<![A-Za-z0-9_.$/:+\-])do[.!?]?\s*$/gu
				: usesQuotedValues && valueLiterals.has(literal)
					? new RegExp(`${quotes}\\s*${escaped}\\s*${quotes}`, 'gu')
					: new RegExp(`(?<![A-Za-z0-9_.$/:+\\-])${escaped}(?![A-Za-z0-9_$/:+\\-]|\\.[A-Za-z0-9_])`, 'gu');
			return [...translation.matchAll(pattern)].length < count;
		}).map(([literal]) => literal);
		if (missing.length > 0) {
			delete result[key];
			onDropped(key, missing);
		}
	}
	return result;
}

/**
 * Turns one locale XLF into the package.nls and bundle.l10n contents VS Code reads. Nothing is written;
 * writeLocaleFiles does that. Problems that only affect one string drop that string with a warning, so a
 * handback is never rejected for them.
 */
async function importLocale({ packageNls, bundle, xml, fileName, language, warn }) {
	const details = await readLocaleCatalog(xml);
	const languageId = checkCatalogLanguage(fileName, language, details);
	const messagesByName = new Map(details.map(detail => [detail.name, detail.messages]));
	const unexpected = [...messagesByName.keys()].filter(name => name !== 'package' && name !== 'bundle');
	if (unexpected.length > 0) {
		throw new Error(`Unexpected <file> sections in ${fileName}: ${unexpected.join(', ')}.`);
	}

	// Translators can localize command IDs and URLs inside Markdown links, which breaks them.
	const repaired = restoreCatalogLinkTargets(packageNls, messagesByName.get('package') ?? {}, key =>
		warn(`Using English for ${key}: its translated links don't match the source.`));
	const matchingPlaceholders = keepMatchingPlaceholders(packageNls, repaired, key =>
		warn(`Using English for ${key}: its translated placeholders don't match the source.`));
	const packageMessages = keepSchemaLiterals(matchingPlaceholders, (key, missing) =>
		warn(`Using English for ${key}: its translation changes required schema values (${missing.join(', ')}).`));
	const current = filterBundleMessages(bundle, messagesByName.get('bundle') ?? {}, key =>
		warn(`Skipping runtime translation with no matching vscode.l10n.t call: ${JSON.stringify(key)}`));
	const bundleMessages = keepMatchingPlaceholders(bundle, current, key =>
		warn(`Using English for ${JSON.stringify(key)}: its translated placeholders don't match the source.`));

	return { languageId, packageMessages, bundleMessages };
}

// Always writes both files, so a locale with no translations yet gets an empty catalog instead of a stale
// one from an earlier build. Earlier builds wrote zh-hans and zh-hant files, which VS Code never reads;
// those are removed so a local VSIX doesn't ship them.
function writeLocaleFiles(root, language, { languageId, packageMessages, bundleMessages }) {
	const l10n = path.join(root, 'l10n');
	fs.mkdirSync(l10n, { recursive: true });
	if (languageId !== language.toLowerCase()) {
		fs.rmSync(path.join(root, `package.nls.${language.toLowerCase()}.json`), { force: true });
		fs.rmSync(path.join(l10n, `bundle.l10n.${language.toLowerCase()}.json`), { force: true });
	}
	const packagePath = path.join(root, `package.nls.${languageId}.json`);
	const bundlePath = path.join(l10n, `bundle.l10n.${languageId}.json`);
	fs.writeFileSync(packagePath, JSON.stringify(packageMessages, null, 2));
	fs.writeFileSync(bundlePath, JSON.stringify(bundleMessages, null, 2));
	return { packagePath, bundlePath };
}

// Import translations from the locale XLF files and generate package.nls.<lang>.json and
// l10n/bundle.l10n.<lang>.json.
const importL10n = async (done) => {
	try {
		const packageNls = readJson(path.join(rootDir, 'package.nls.json'));
		const bundle = readJson(path.join(l10nDir, 'bundle.l10n.json'));

		for (const language of languages) {
			const xlfPath = path.join(xlfDir, `aspire-vscode.${language}.xlf`);
			console.log(`Importing translations for ${language}...`);
			const result = await importLocale({
				packageNls,
				bundle,
				xml: fs.readFileSync(xlfPath, 'utf8'),
				fileName: path.basename(xlfPath),
				language,
				warn: message => console.warn(`  ${message}`),
			});
			const { packagePath, bundlePath } = writeLocaleFiles(rootDir, language, result);
			console.log(`  Written: ${path.basename(packagePath)} (${Object.keys(result.packageMessages).length}), ${path.basename(bundlePath)} (${Object.keys(result.bundleMessages).length})`);
		}

		console.log('L10n import complete!');
		done();
	} catch (error) {
		console.error('Error importing translations:', error);
		done(error);
	}
};

const prepareLocFiles = gulp.series(exportL10n);
const generateAllLocalizationFiles = gulp.series(importL10n);

module.exports.prepare = prepareLocFiles;
module.exports.localizationBundle = generateAllLocalizationFiles;
// An object rather than a function, so gulp doesn't register it as a task. Used by the unit tests.
module.exports.helpers = { restoreCatalogLinkTargets, filterBundleMessages, englishCatalog, vscodeLanguageId, readLocaleCatalog, checkCatalogLanguage, importLocale, writeLocaleFiles };
