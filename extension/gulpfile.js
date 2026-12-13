const { execFileSync } = require('child_process');
const gulp = require('gulp');
const path = require('path');
const fs = require('fs');
const { getL10nXlf, getL10nFilesFromXlf } = require('@vscode/l10n-dev');
const { syncLocaleXlf } = require('./scripts/sync-locale-xlf.cjs');
const { restoreCatalogLinkTargets } = require('./scripts/restore-link-targets.cjs');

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
