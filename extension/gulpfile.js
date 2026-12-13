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

// Export localizations from TypeScript source files to bundle.l10n.json and generate XLF
const exportL10n = async () => {
	fs.mkdirSync(l10nDir, { recursive: true });
	console.log('Exporting l10n strings from source files...');
	const l10nDevCli = path.join(path.dirname(require.resolve('@vscode/l10n-dev/package.json')), 'dist', 'cli.js');
	execFileSync(process.execPath, [l10nDevCli, 'export', '--outDir', l10nDir, './src'], {
		cwd: rootDir,
		stdio: 'inherit'
	});

	// Generate from package.nls.json only (not the bundle) to keep the existing IDs.
	const packageNls = JSON.parse(fs.readFileSync(path.join(rootDir, 'package.nls.json'), 'utf8'));
	const reference = getL10nXlf(new Map([['package', packageNls]]));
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

// Import translations from XLF files and generate localized package.nls.*.json files
const importL10n = async (done) => {
	try {
		const packageNlsPath = path.join(rootDir, 'package.nls.json');
		if (!fs.existsSync(packageNlsPath)) {
			console.log('No package.nls.json found. Run the prepare task first.');
			return done();
		}
		const packageNls = JSON.parse(fs.readFileSync(packageNlsPath, 'utf8'));

		// For each language, import from XLF if it exists
		for (const language of languages) {
			const xlfPath = path.join(xlfDir, `aspire-vscode.${language}.xlf`);
			if (fs.existsSync(xlfPath)) {
				console.log(`Importing translations for ${language}...`);

				// Read the XLF file
				const xlfContents = fs.readFileSync(xlfPath, 'utf8');

				// Parse XLF and get localized data
				const l10nDetails = await getL10nFilesFromXlf(xlfContents);

				// Write out the localized files
				for (const detail of l10nDetails) {
					const fileName = detail.name === 'package'
						? `package.nls.${detail.language}.json`
						: `${detail.name}.l10n.${detail.language}.json`;

					const outPath = detail.name === 'package'
						? path.join(rootDir, fileName)
						: path.join(l10nDir, fileName);

					// Translators can localize command IDs and URLs inside Markdown links, which breaks them.
					const messages = detail.name === 'package'
						? restoreCatalogLinkTargets(packageNls, detail.messages, key =>
							console.warn(`  Using English for ${key}: its translated links don't match the source.`))
						: detail.messages;

					fs.writeFileSync(outPath, JSON.stringify(messages, null, 2));
					console.log(`  Written: ${fileName}`);
				}
			}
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
module.exports.helpers = { restoreCatalogLinkTargets };
