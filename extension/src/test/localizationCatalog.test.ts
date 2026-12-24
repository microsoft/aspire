import * as assert from 'node:assert/strict';
import { existsSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { getL10nFilesFromXlf, getL10nXlf } from '@vscode/l10n-dev';

const extensionRoot = resolve(__dirname, '..', '..');
const { syncLocaleXlf }: {
    syncLocaleXlf(reference: string, locale: string, localeName: string): Promise<string>;
} = require(join(extensionRoot, 'scripts', 'sync-locale-xlf.cjs'));
const { helpers: { restoreCatalogLinkTargets, filterBundleMessages, englishCatalog: fullEnglishCatalog, vscodeLanguageId, readLocaleCatalog, checkCatalogLanguage, importLocale, writeLocaleFiles } }: { helpers: {
    restoreCatalogLinkTargets(
        englishMessages: Record<string, unknown>,
        localizedMessages: Record<string, string>,
        onDropped?: (key: string) => void): Record<string, string>;
    filterBundleMessages(
        bundle: Record<string, unknown>,
        localizedMessages: Record<string, string>,
        onDropped?: (key: string) => void): Record<string, string>;
    englishCatalog(packageNls: Record<string, unknown>, bundle: Record<string, unknown>): string;
    vscodeLanguageId(language: string): string;
    readLocaleCatalog(xml: string): Promise<{ name: string; language: string; messages: Record<string, string> }[]>;
    checkCatalogLanguage(fileName: string, language: string, details: { name: string; language: string }[]): string;
    importLocale(options: {
        packageNls: Record<string, unknown>;
        bundle: Record<string, unknown>;
        xml: string;
        fileName: string;
        language: string;
        warn: (message: string) => void;
    }): Promise<ImportedLocale>;
    writeLocaleFiles(root: string, language: string, imported: ImportedLocale): { packagePath: string; bundlePath: string };
} } = require(join(extensionRoot, 'gulpfile.js'));
interface ImportedLocale { languageId: string; packageMessages: Record<string, string>; bundleMessages: Record<string, string> }
const markdownLink = /\[[^\]\n]*\]\([^)\s]+\)/;
const linkTranslatorNote = "Keep each Markdown link as [link text](target). Translate only the link text; don't translate, reformat, or reorder the targets (command:... or https://...).";

function localeCatalog(units: string): string {
    return `<xliff version="1.2" xmlns="urn:oasis:names:tc:xliff:document:1.2">
  <file original="package" source-language="en" datatype="plaintext" target-language="fr">
    <body>${units}</body>
  </file>
</xliff>`;
}

function englishCatalog(messages: Record<string, string>): string {
    return getL10nXlf(new Map([['package', messages]]));
}

suite('VS Code localization catalogs', () => {
    test('falls back only for tool descriptions with translated schema values', async () => {
        const modelKey = 'languageModelTool.aspireAppHostStart.modelDescription';
        const modeKey = 'languageModelTool.aspireAppHostStart.mode.description';
        const packageNls = {
            [modelKey]: "'run' 'debug' 'isolated' 'isolated' 'launchProfile' true false launchSettings.json",
            [modeKey]: "'run' 'debug'",
            other: 'Other',
        };
        const xml = localeCatalog(`
      <trans-unit id="${modelKey}">
        <source xml:lang="en">${packageNls[modelKey]}</source>
        <target state="translated">'run' 'debug' 'isolated' 'izolowane' 'launchProfile' true false launchSettings.json</target>
      </trans-unit>
      <trans-unit id="${modeKey}">
        <source xml:lang="en">${packageNls[modeKey]}</source>
        <target state="translated">Tryby 'run' i 'debug'</target>
      </trans-unit>
      <trans-unit id="other">
        <source xml:lang="en">Other</source>
        <target state="translated">Inne</target>
      </trans-unit>
    `);
        const warnings: string[] = [];
        const options = { packageNls, bundle: {}, fileName: 'aspire-vscode.fr.xlf', language: 'fr', warn: (message: string) => warnings.push(message) };
        const imported = await importLocale({ ...options, xml });
        assert.deepStrictEqual(imported.packageMessages, { [modeKey]: "Tryby 'run' i 'debug'", other: 'Inne' });
        assert.deepStrictEqual(warnings, [
            `Using English for ${modelKey}: its translation changes required schema values (isolated).`,
        ]);

        warnings.length = 0;
        const corrected = await importLocale({ ...options, xml: xml.replace("'izolowane'", "'isolated'").replace("Tryby 'run' i 'debug'", "Tryby 'uruchom' i 'debuguj'") });
        assert.deepStrictEqual(corrected.packageMessages, {
            [modelKey]: "'run' 'debug' 'isolated' 'isolated' 'launchProfile' true false launchSettings.json",
            other: 'Inne',
        });
        assert.deepStrictEqual(warnings, [
            `Using English for ${modeKey}: its translation changes required schema values (run, debug).`,
        ]);

        warnings.length = 0;
        const misleading = await importLocale({ ...options, xml: xml
            .replace("'izolowane'", "'isolated'")
            .replace('launchSettings.json</target>', 'launchSettings.json.bak</target>')
            .replace("Tryby 'run' i 'debug'", "Tryby '--run' i 'debuguj', także debug")
        });
        assert.deepStrictEqual(misleading.packageMessages, { other: 'Inne' });
        assert.deepStrictEqual(warnings, [
            `Using English for ${modelKey}: its translation changes required schema values (launchSettings.json).`,
            `Using English for ${modeKey}: its translation changes required schema values (run, debug).`,
        ]);

        for (const badMode of ["Tryby '--run' i '--debug'", "Tryby 'run' i 'debugga', także debug"]) {
            warnings.length = 0;
            const result = await importLocale({ ...options, xml: xml
                .replace("'izolowane'", "'isolated'")
                .replace("Tryby 'run' i 'debug'", badMode) });
            assert.deepStrictEqual(result.packageMessages, {
                [modelKey]: "'run' 'debug' 'isolated' 'isolated' 'launchProfile' true false launchSettings.json",
                other: 'Inne',
            });
            assert.deepStrictEqual(warnings, [
                `Using English for ${modeKey}: its translation changes required schema values (${badMode.includes('--run') ? 'run, debug' : 'debug'}).`,
            ]);
        }

        for (const validMode of ['Režim run nebo debug', 'Modi „run“ und „debug“', 'Modes « run » et « debug »']) {
            warnings.length = 0;
            const result = await importLocale({ ...options, xml: xml
                .replace("'izolowane'", "'isolated'")
                .replace("Tryby 'run' i 'debug'", validMode) });
            assert.equal(result.packageMessages[modeKey], validMode);
            assert.deepStrictEqual(warnings, []);
        }
    });

    test('preserves the do command in localized pipeline-step guidance', async () => {
        const key = 'extension.debug.step';
        const packageNls = { [key]: "The pipeline step name to execute when command is 'do'" };
        const xml = localeCatalog(`
      <trans-unit id="${key}">
        <source xml:lang="en">${packageNls[key]}</source>
        <target state="translated">Nazwa kroku, gdy polecenie to „wykonaj”</target>
      </trans-unit>
    `);
        const warnings: string[] = [];
        const options = { packageNls, bundle: {}, fileName: 'aspire-vscode.fr.xlf', language: 'fr', warn: (message: string) => warnings.push(message) };
        const imported = await importLocale({ ...options, xml });
        assert.deepStrictEqual(imported.packageMessages, {});
        assert.deepStrictEqual(warnings, [
            `Using English for ${key}: its translation changes required schema values (do).`,
        ]);

        warnings.length = 0;
        const corrected = await importLocale({ ...options, xml: xml.replace('wykonaj', 'do') });
        assert.deepStrictEqual(corrected.packageMessages, { [key]: 'Nazwa kroku, gdy polecenie to „do”' });
        assert.deepStrictEqual(warnings, []);

        const cases = [
            { translation: 'Název kroku, pokud je příkaz do.', accepted: true },
            { translation: 'Имя шага, если выбрана команда do.', accepted: true },
            { translation: 'O nome da etapa do pipeline quando o comando for executar.', accepted: false },
            { translation: 'Název kroku, pokud je příkaz do.extra', accepted: false },
        ];
        for (const { translation, accepted } of cases) {
            warnings.length = 0;
            const result = await importLocale({ ...options, xml: xml.replace('Nazwa kroku, gdy polecenie to „wykonaj”', translation) });
            assert.deepStrictEqual(result.packageMessages, accepted ? { [key]: translation } : {});
            assert.equal(warnings.length, accepted ? 0 : 1);
        }
    });

    test('extracts literal command names as arguments rather than translatable text', () => {
        const bundle: Record<string, unknown> = JSON.parse(readFileSync(join(extensionRoot, 'l10n', 'bundle.l10n.json'), 'utf8'));
        const expected = [
            "The default launch profile '{0}' is an {2} profile, so {3} does not return the file-based app {1}; launching it with {4} without debugger attach. Breakpoints will not be hit for this resource.",
            'Launch profiles are only supported for the {0} command.',
        ];
        for (const message of expected) {
            const match = Object.values(bundle).find(value =>
                typeof value === 'object' && value !== null && 'message' in value && value.message === message);
            assert.ok(match, `Expected extracted runtime message: ${message}`);
        }
    });

    test('syncs changed and new sources without shipping empty translations', async () => {
        const reference = englishCatalog({ changed: 'New <label>\n{0}', same: 'A & B', added: 'Brand new' });
        const locale = localeCatalog(`
      <trans-unit id="changed">
        <source xml:lang="en">Old label</source>
        <target state="translated">Ancien libelle : {0}</target>
      </trans-unit>
      <trans-unit id="same">
        <source xml:lang="en">A &#38; B</source>
        <target state="final">A et B</target>
      </trans-unit>
      <trans-unit id="obsolete">
        <source xml:lang="en">Removed</source>
        <target state="translated">Supprime</target>
      </trans-unit>
    `);

        const updated = await syncLocaleXlf(reference, locale, 'fr');

        assert.match(updated, /<trans-unit id="changed">\s*<source xml:lang="en">New &lt;label&gt;\n\{0\}<\/source>\s*<target state="needs-review-translation">Ancien libelle : \{0\}<\/target>/);
        assert.match(updated, /<trans-unit id="same">\s*<source xml:lang="en">A &amp; B<\/source>\s*<target state="final">A et B<\/target>/);
        assert.match(updated, /<trans-unit id="added">\s*<source xml:lang="en">Brand new<\/source>\s*<\/trans-unit>/);
        assert.deepStrictEqual(await getL10nFilesFromXlf(updated), [{
            name: 'package',
            language: 'fr',
            messages: { changed: 'Ancien libelle : {0}', same: 'A et B' },
        }]);
        assert.equal(await syncLocaleXlf(reference, updated, 'fr'), updated);
    });

    test('syncs translator notes without invalidating unchanged translations', async () => {
        const reference = getL10nXlf(new Map([['package', {
            noted: { message: 'Start', comment: ['Button label. "Start" is an action.'] },
            reworded: { message: 'Run {0}', comment: ['{0} is the AppHost name.'] },
            cleared: 'Stop',
        }]]));
        const locale = localeCatalog(`
      <trans-unit id="noted">
        <source xml:lang="en">Start</source>
        <target state="final">Démarrer</target>
      </trans-unit>
      <trans-unit id="reworded">
        <source xml:lang="en">Launch {0}</source>
        <target state="translated">Lancer {0}</target>
        <note>Old note.</note>
      </trans-unit>
      <trans-unit id="cleared">
        <source xml:lang="en">Stop</source>
        <target state="final">Arrêter</target>
        <note>Obsolete note.</note>
      </trans-unit>
    `);

        const updated = await syncLocaleXlf(reference, locale, 'fr');

        assert.match(updated, /<trans-unit id="noted">\s*<source xml:lang="en">Start<\/source>\s*<target state="final">Démarrer<\/target>\s*<note>Button label\. "Start" is an action\.<\/note>/);
        assert.match(updated, /<trans-unit id="reworded">\s*<source xml:lang="en">Run \{0\}<\/source>\s*<target state="needs-review-translation">Lancer \{0\}<\/target>\s*<note>\{0\} is the AppHost name\.<\/note>/);
        assert.match(updated, /<trans-unit id="cleared">\s*<source xml:lang="en">Stop<\/source>\s*<target state="final">Arrêter<\/target>\s*<\/trans-unit>/);
        assert.equal(await syncLocaleXlf(reference, updated, 'fr'), updated);
    });

    test('drops stale untranslated English when the source changes', async () => {
        const reference = englishCatalog({ handback: 'Open the dashboard' });
        const locale = localeCatalog(`
      <trans-unit id="handback">
        <source xml:lang="en">Open dashboard</source>
        <target state="new">Open dashboard</target>
      </trans-unit>
    `);

        const updated = await syncLocaleXlf(reference, locale, 'fr');

        assert.match(updated, /<trans-unit id="handback">\s*<source xml:lang="en">Open the dashboard<\/source>\s*<\/trans-unit>/);
        assert.deepStrictEqual(await getL10nFilesFromXlf(updated), [{ name: 'package', language: 'fr', messages: {} }]);
    });

    test('keeps the translated copy of a unit a stale handback duplicates', async () => {
        const reference = englishCatalog({ added: 'Open', other: 'Close' });
        const translated = `
      <trans-unit id="added">
        <source xml:lang="en">Open</source>
        <target state="translated">Ouvrir</target>
      </trans-unit>`;
        const untranslatedCopies = [`
      <trans-unit id="added">
        <source xml:lang="en">Open</source>
      </trans-unit>`, `
      <trans-unit id="added">
        <source xml:lang="en">Open</source>
        <target>   </target>
      </trans-unit>`, `
      <trans-unit id="added">
        <source xml:lang="en">Open</source>
        <target state="new">Open</target>
      </trans-unit>`];
        for (const untranslated of untranslatedCopies) {
            for (const units of [translated + untranslated, untranslated + translated]) {
                const locale = localeCatalog(`${units}
      <trans-unit id="other">
        <source xml:lang="en">Close</source>
      </trans-unit>
    `);

                const updated = await syncLocaleXlf(reference, locale, 'fr');

                assert.equal(updated.match(/<trans-unit id="added">/g)?.length, 1);
                assert.match(updated, /<trans-unit id="added">\s*<source xml:lang="en">Open<\/source>\s*<target state="translated">Ouvrir<\/target>\s*<\/trans-unit>/);
                assert.match(updated, /<trans-unit id="other">\s*<source xml:lang="en">Close<\/source>\s*<\/trans-unit>/);
                assert.deepStrictEqual(await getL10nFilesFromXlf(updated), [{ name: 'package', language: 'fr', messages: { added: 'Ouvrir' } }]);
                assert.equal(await syncLocaleXlf(reference, updated, 'fr'), updated);
            }
        }
    });

    test('collapses identical duplicate units', async () => {
        const reference = englishCatalog({ added: 'Open' });
        const unit = `
      <trans-unit id="added">
        <source xml:lang="en">Open</source>
        <target state="final">Ouvrir</target>
      </trans-unit>`;

        const updated = await syncLocaleXlf(reference, localeCatalog(unit + unit), 'fr');

        assert.equal(updated.match(/<trans-unit id="added">/g)?.length, 1);
        assert.deepStrictEqual(await getL10nFilesFromXlf(updated), [{ name: 'package', language: 'fr', messages: { added: 'Ouvrir' } }]);
    });

    test('falls back to English when neither duplicate is translated, in any order', async () => {
        const reference = englishCatalog({ added: 'Open' });
        const unit = (target: string) => `
      <trans-unit id="added">
        <source xml:lang="en">Open</source>${target}
      </trans-unit>`;
        const copies = ['', '<target />', '<target>   </target>', '<target state="new">Ouvrir (draft)</target>'].map(unit);

        for (const first of copies) {
            for (const second of copies) {
                const updated = await syncLocaleXlf(reference, localeCatalog(first + second), 'fr');
                assert.match(updated, /<trans-unit id="added">\s*<source xml:lang="en">Open<\/source>\s*<\/trans-unit>/);
                assert.deepStrictEqual(await getL10nFilesFromXlf(updated), [{ name: 'package', language: 'fr', messages: {} }]);
                assert.equal(await syncLocaleXlf(reference, updated, 'fr'), updated);
            }
        }
    });

    test('rejects duplicate units it cannot merge safely', async () => {
        const reference = englishCatalog({ added: 'Open' });
        const unit = (source: string, target = '') => `
      <trans-unit id="added">
        <source xml:lang="en">${source}</source>${target}
      </trans-unit>`;

        await assert.rejects(
            syncLocaleXlf(reference, localeCatalog(unit('Open') + unit('Open the file')), 'fr'),
            /fr \(package\) has duplicate translation unit "added" with different English sources\./);
        await assert.rejects(
            syncLocaleXlf(reference, localeCatalog(unit('Open', '<target state="translated">Ouvrir</target>') + unit('Open', '<target state="translated">Ouvre</target>')), 'fr'),
            /fr \(package\) has duplicate translation unit "added" with different translations or states\./);
        await assert.rejects(
            syncLocaleXlf(reference, localeCatalog(unit('Open', '<target state="translated">Ouvrir</target>') + unit('Open', '<target state="final">Ouvrir</target>')), 'fr'),
            /fr \(package\) has duplicate translation unit "added" with different translations or states\./);
    });

    test('rejects duplicate units in the English reference', async () => {
        const reference = englishCatalog({ added: 'Open' }).replace(/(<trans-unit id="added">[\s\S]*?<\/trans-unit>)/, '$1$1');
        await assert.rejects(
            syncLocaleXlf(reference, localeCatalog(''), 'fr'),
            /Missing or duplicate translation unit ID or source in the English reference \(package\): added\./);
    });

    test('seeds an empty locale without inventing a translation', async () => {
        const updated = await syncLocaleXlf(englishCatalog({ added: 'English' }), localeCatalog(''), 'fr');
        assert.match(updated, /<trans-unit id="added">\s*<source xml:lang="en">English<\/source>\s*<\/trans-unit>/);
        assert.deepStrictEqual(await getL10nFilesFromXlf(updated), [{ name: 'package', language: 'fr', messages: {} }]);
    });

    test('adds the runtime bundle section to a locale and round-trips commented, escaped, and placeholder strings', async () => {
        // vscode.l10n.t({ message, args, comment }) is exported to bundle.l10n.json under "message/comment".
        const commentedKey = 'Stop <{0}> & "{1}"/{0} is the resource name. {1} is the AppHost name.';
        const bundle = {
            'Restart': 'Restart',
            [commentedKey]: { message: 'Stop <{0}> & "{1}"', comment: ['{0} is the resource name. {1} is the AppHost name.'] },
        };
        const reference = fullEnglishCatalog({ manifest: 'Open' }, bundle);
        const locale = localeCatalog(`
      <trans-unit id="manifest">
        <source xml:lang="en">Open</source>
        <target state="final">Ouvrir</target>
      </trans-unit>
    `);

        const synced = await syncLocaleXlf(reference, locale, 'fr');

        assert.match(synced, /<file original="bundle" source-language="en" datatype="plaintext" target-language="fr">/);
        assert.match(synced, /<source xml:lang="en">Stop &lt;\{0\}&gt; &amp; "\{1\}"<\/source>\s*<note>\{0\} is the resource name\. \{1\} is the AppHost name\.<\/note>/);
        assert.equal(await syncLocaleXlf(reference, synced, 'fr'), synced);

        // Simulate a OneLoc handback that translates the commented runtime string.
        const translated = synced.replace(
            /(<source xml:lang="en">Stop &lt;\{0\}&gt; &amp; "\{1\}"<\/source>)/,
            '$1<target state="translated">Arrêter &lt;{0}&gt; &amp; « {1} »</target>');
        const files = await getL10nFilesFromXlf(translated);
        assert.deepStrictEqual(files.map(file => file.name), ['bundle', 'package']);
        const bundleMessages = files.find(file => file.name === 'bundle')!.messages;
        assert.deepStrictEqual(bundleMessages, { [commentedKey]: 'Arrêter <{0}> & « {1} »' });
        assert.deepStrictEqual(files.find(file => file.name === 'package')!.messages, { manifest: 'Ouvrir' });

        const dropped: string[] = [];
        assert.deepStrictEqual(
            filterBundleMessages(bundle, { ...bundleMessages, 'Removed message': 'Message supprimé' }, key => dropped.push(key)),
            bundleMessages);
        assert.deepStrictEqual(dropped, ['Removed message']);
    });

    test('a changed runtime message or comment gets a new unit instead of keeping the old translation', async () => {
        const before = fullEnglishCatalog({ manifest: 'Open' }, { 'Start/Button label.': { message: 'Start', comment: ['Button label.'] } });
        const seeded = await syncLocaleXlf(before, localeCatalog(''), 'fr');
        const translated = seeded.replace(/(<source xml:lang="en">Start<\/source>)/, '$1<target state="final">Démarrer</target>');

        const after = fullEnglishCatalog({ manifest: 'Open' }, { 'Start/Action that starts a resource.': { message: 'Start', comment: ['Action that starts a resource.'] } });
        const synced = await syncLocaleXlf(after, translated, 'fr');

        assert.doesNotMatch(synced, /Démarrer/);
        assert.deepStrictEqual(await getL10nFilesFromXlf(synced), [{ name: 'bundle', language: 'fr', messages: {} }, { name: 'package', language: 'fr', messages: {} }]);
    });

    test('keeps a current handback whose sections come back in another order', async () => {
        const reference = fullEnglishCatalog({ manifest: 'Open' }, { Start: 'Start' });
        const synced = await syncLocaleXlf(reference, localeCatalog(''), 'fr');
        const sections = [...synced.matchAll(/ *<file [\s\S]*?<\/file>\n?/g)].map(match => match[0]);
        assert.equal(sections.length, 2);
        const reordered = synced.replace(sections.join(''), [...sections].reverse().join(''));
        assert.notEqual(reordered, synced);

        assert.equal(await syncLocaleXlf(reference, reordered, 'fr'), reordered);
    });

    test('drops locale sections that are no longer in the reference', async () => {
        const withBundle = await syncLocaleXlf(fullEnglishCatalog({ manifest: 'Open' }, { Start: 'Start' }), localeCatalog(''), 'fr');
        const synced = await syncLocaleXlf(englishCatalog({ manifest: 'Open' }), withBundle, 'fr');
        assert.doesNotMatch(synced, /original="bundle"/);
        assert.match(synced, /<file original="package"[^>]*target-language="fr">/);
    });

    test('imports multi-line runtime translations from a CRLF catalog', async () => {
        const bundle = { 'First line\nSecond line': 'First line\nSecond line' };
        const synced = await syncLocaleXlf(fullEnglishCatalog({ manifest: 'Open' }, bundle), localeCatalog('').replace(/\n/g, '\r\n'), 'fr');
        const translated = synced.replace(/(<source xml:lang="en">First line\r\nSecond line<\/source>)/, '$1<target state="translated">Première ligne\r\nDeuxième ligne</target>');
        assert.notEqual(translated, synced);

        const bundleMessages = (await readLocaleCatalog(translated)).find(file => file.name === 'bundle')!.messages;
        assert.deepStrictEqual(filterBundleMessages(bundle, bundleMessages), { 'First line\nSecond line': 'Première ligne\nDeuxième ligne' });
    });

    test('imports a handback into the files VS Code reads, keeping only usable translations', async () => {
        const packageNls = {
            welcome: { message: 'No AppHosts.\n[Refresh](command:aspire-vscode.refreshAppHosts)', comment: [linkTranslatorNote] },
            run: 'Run {0}',
            path: "Use '${workspaceFolder}' for the folder.",
            cwd: 'Default: ${workspaceFolder}',
        };
        const runKey = 'Stop {0}/{0} is the resource name.';
        const bundle = { Start: 'Start', [runKey]: { message: 'Stop {0}', comment: ['{0} is the resource name.'] }, 'Open {0} in {1}': 'Open {0} in {1}' };
        const seeded = await syncLocaleXlf(fullEnglishCatalog(packageNls, bundle), localeCatalog('').replace(/target-language="fr"/g, 'target-language="zh-Hans"'), 'zh-Hans');
        const target = (source: string, text: string) => {
            const escaped = source.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
            const pattern = new RegExp(`(<source xml:lang="en">${escaped}</source>)`);
            assert.match(translated, pattern);
            translated = translated.replace(pattern, `$1<target state="translated">${text}</target>`);
        };
        let translated = seeded;
        target('No AppHosts.\n[Refresh](command:aspire-vscode.refreshAppHosts)', '没有 AppHost。\n[刷新](命令:aspire-vscode.refreshAppHosts)');
        target('Run {0}', '运行 {1}');
        target("Use '${workspaceFolder}' for the folder.", "使用 '${workspaceFolder}' 作为文件夹。");
        target('Default: ${workspaceFolder}', '默认值：{workspaceFolder}');
        target('Start', '启动');
        target('Stop {0}', '停止 {0}');
        target('Open {0} in {1}', '打开 {0}');

        const warnings: string[] = [];
        const imported = await importLocale({ packageNls, bundle, xml: translated, fileName: 'aspire-vscode.zh-Hans.xlf', language: 'zh-Hans', warn: message => warnings.push(message) });

        assert.deepStrictEqual(imported, {
            languageId: 'zh-cn',
            packageMessages: {
                welcome: '没有 AppHost。\n[刷新](command:aspire-vscode.refreshAppHosts)',
                path: "使用 '${workspaceFolder}' 作为文件夹。",
            },
            bundleMessages: { Start: '启动', [runKey]: '停止 {0}' },
        });
        assert.deepStrictEqual(warnings, [
            "Using English for cwd: its translated placeholders don't match the source.",
            "Using English for run: its translated placeholders don't match the source.",
            `Using English for ${JSON.stringify('Open {0} in {1}')}: its translated placeholders don't match the source.`,
        ]);

        await assert.rejects(
            importLocale({ packageNls, bundle, xml: translated, fileName: 'aspire-vscode.zh-Hant.xlf', language: 'zh-Hant', warn: () => { } }),
            /aspire-vscode\.zh-Hant\.xlf: <file original="(package|bundle)"> targets VS Code locale "zh-cn", expected "zh-tw"\./);

        const root = mkdtempSync(join(tmpdir(), 'aspire-l10n-import-'));
        try {
            mkdirSync(join(root, 'l10n'));
            writeFileSync(join(root, 'package.nls.zh-hans.json'), '{}');
            writeFileSync(join(root, 'l10n', 'bundle.l10n.zh-hans.json'), '{}');

            writeLocaleFiles(root, 'zh-Hans', imported);

            assert.deepStrictEqual(readdirSync(root).filter(name => name.startsWith('package.nls.')), ['package.nls.zh-cn.json']);
            assert.deepStrictEqual(readdirSync(join(root, 'l10n')), ['bundle.l10n.zh-cn.json']);
            assert.deepStrictEqual(JSON.parse(readFileSync(join(root, 'package.nls.zh-cn.json'), 'utf8')), imported.packageMessages);
            assert.deepStrictEqual(JSON.parse(readFileSync(join(root, 'l10n', 'bundle.l10n.zh-cn.json'), 'utf8')), imported.bundleMessages);

            writeLocaleFiles(root, 'zh-Hans', { ...imported, bundleMessages: {} });
            assert.deepStrictEqual(JSON.parse(readFileSync(join(root, 'l10n', 'bundle.l10n.zh-cn.json'), 'utf8')), {});
            assert.equal(existsSync(join(root, 'package.nls.zh-hans.json')), false);
        } finally {
            rmSync(root, { recursive: true, force: true });
        }
    });

    test('names localized files after the VS Code display language', () => {
        // @vscode/l10n-dev lowercases the XLIFF target-language; VS Code uses zh-cn and zh-tw for Chinese.
        assert.deepStrictEqual(
            ['de', 'pt-br', 'zh-hans', 'zh-hant'].map(vscodeLanguageId),
            ['de', 'pt-br', 'zh-cn', 'zh-tw']);
    });

    test('rejects a catalog whose target-language disagrees with its file name', () => {
        assert.strictEqual(checkCatalogLanguage('aspire-vscode.zh-Hans.xlf', 'zh-Hans', [{ name: 'package', language: 'zh-hans' }, { name: 'bundle', language: 'zh-Hans' }]), 'zh-cn');
        assert.throws(
            () => checkCatalogLanguage('aspire-vscode.fr.xlf', 'fr', [{ name: 'package', language: 'fr' }, { name: 'bundle', language: 'de' }]),
            /aspire-vscode\.fr\.xlf: <file original="bundle"> targets VS Code locale "de", expected "fr"\./);
    });

    test('every checked-in OneLoc locale is current with the English reference', async () => {
        const locDir = join(extensionRoot, 'loc');
        const localeDir = join(locDir, 'xlf');
        const packageNls = JSON.parse(readFileSync(join(extensionRoot, 'package.nls.json'), 'utf8')) as Record<string, unknown>;
        const bundle = JSON.parse(readFileSync(join(extensionRoot, 'l10n', 'bundle.l10n.json'), 'utf8')) as Record<string, unknown>;
        const reference = readFileSync(join(locDir, 'aspire-vscode.xliff'), 'utf8');
        assert.equal(reference.replace(/\r\n/g, '\n'), fullEnglishCatalog(packageNls, bundle).replace(/\r\n/g, '\n'));

        const files = readdirSync(localeDir).filter(file => file.endsWith('.xlf')).sort();
        assert.deepStrictEqual(files, [
            'cs', 'de', 'es', 'fr', 'it', 'ja', 'ko', 'pl', 'pt-BR', 'ru', 'tr', 'zh-Hans', 'zh-Hant',
        ].map(language => `aspire-vscode.${language}.xlf`));
        for (const file of files) {
            const locale = readFileSync(join(localeDir, file), 'utf8');
            assert.ok(await syncLocaleXlf(reference, locale, file) === locale, `${file} is out of sync; run "yarn run localize".`);
        }
    });

    test('restores translated Markdown link targets from the English source', () => {
        const packageNls = JSON.parse(readFileSync(join(extensionRoot, 'package.nls.json'), 'utf8')) as Record<string, unknown>;
        const dropped: string[] = [];

        // Real OneLoc handback translations that broke the links.
        const restored = restoreCatalogLinkTargets(packageNls, {
            'views.appHosts.globalWelcome': 'Na tym komputerze nie wykryto uruchomionych hostów aplikacji środowiska Aspire.\n[Odśwież](polecenie:aspire-vscode.globalRefreshAppHosts)',
            'walkthrough.getStarted.runApp.description': 'Uruchom lub debuguj hosta aplikacji i pozwól środowisku Aspire uruchomić każdy zasób we właściwej kolejności.\n\n[Uruchom hosta aplikacji](polecenie:aspire-vscode.runAppHostCommand)\n\n[Debuguj hosta aplikacji](polecenie:aspire-vscode.debugAppHostCommand)',
            'walkthrough.getStarted.nextSteps.description': 'Dodaj integracje, przygotuj aplikację do wdrożenia produkcyjnego lub dowiedz się więcej z dokumentacji środowiska Aspire.\n\n[Dodaj integrację](polecenie:aspire-vscode.add)\n\n[Otwórz dokumentację środowiska Aspire](https://aspire.dev/docs/)',
            'walkthrough.getStarted.dashboard.description': 'Suivez les ressources, les points de terminaison, les journaux, les traces et les métriques à partir d’un tableau de bord.\n\n[Open dashboard](command\u00a0:aspire-vscode.openDashboard)',
            'views.appHosts.genericErrorWelcome': 'Aspire 面板当前无法加载 AppHost 数据。有关详细信息，请参阅 Aspire 扩展输出。\n[Refresh](command：aspire-vscode.globalRefreshAppHosts)',
            'views.appHosts.errorWelcome': 'Aspire 面板目前無法載入 AppHost 資料。\n[重新整理](command：aspire-vscode.globalRefreshAppHosts)',
            'views.appHosts.loading': 'Wyszukiwanie hostów aplikacji...',
        }, key => dropped.push(key));

        assert.deepStrictEqual(restored, {
            'views.appHosts.globalWelcome': 'Na tym komputerze nie wykryto uruchomionych hostów aplikacji środowiska Aspire.\n[Odśwież](command:aspire-vscode.globalRefreshAppHosts)',
            'walkthrough.getStarted.runApp.description': 'Uruchom lub debuguj hosta aplikacji i pozwól środowisku Aspire uruchomić każdy zasób we właściwej kolejności.\n\n[Uruchom hosta aplikacji](command:aspire-vscode.runAppHostCommand)\n\n[Debuguj hosta aplikacji](command:aspire-vscode.debugAppHostCommand)',
            'walkthrough.getStarted.nextSteps.description': 'Dodaj integracje, przygotuj aplikację do wdrożenia produkcyjnego lub dowiedz się więcej z dokumentacji środowiska Aspire.\n\n[Dodaj integrację](command:aspire-vscode.add)\n\n[Otwórz dokumentację środowiska Aspire](https://aspire.dev/docs/)',
            'walkthrough.getStarted.dashboard.description': 'Suivez les ressources, les points de terminaison, les journaux, les traces et les métriques à partir d’un tableau de bord.\n\n[Open dashboard](command:aspire-vscode.openDashboard)',
            'views.appHosts.genericErrorWelcome': 'Aspire 面板当前无法加载 AppHost 数据。有关详细信息，请参阅 Aspire 扩展输出。\n[Refresh](command:aspire-vscode.globalRefreshAppHosts)',
            'views.appHosts.loading': 'Wyszukiwanie hostów aplikacji...',
        });
        // errorWelcome has two English links but only one translated link, so it falls back to English.
        assert.deepStrictEqual(dropped, ['views.appHosts.errorWelcome']);
    });

    test('keeps reordered links on their own targets and ignores bracketed prose', () => {
        const packageNls = JSON.parse(readFileSync(join(extensionRoot, 'package.nls.json'), 'utf8')) as Record<string, unknown>;
        const restored = restoreCatalogLinkTargets(packageNls, {
            'walkthrough.getStarted.runApp.description': 'Appuyez sur [F5] (débogage).\n\n[Déboguer](commande :aspire-vscode.debugAppHostCommand)\n\n[Exécuter](command:aspire-vscode.runAppHostCommand)',
        });

        assert.deepStrictEqual(restored, {
            'walkthrough.getStarted.runApp.description': 'Appuyez sur [F5] (débogage).\n\n[Déboguer](command:aspire-vscode.debugAppHostCommand)\n\n[Exécuter](command:aspire-vscode.runAppHostCommand)',
        });
    });

    test('falls back to English when translated links do not match the English links one-to-one', () => {
        const packageNls = JSON.parse(readFileSync(join(extensionRoot, 'package.nls.json'), 'utf8')) as Record<string, unknown>;
        const dropped: string[] = [];
        const restored = restoreCatalogLinkTargets(packageNls, {
            'walkthrough.getStarted.runApp.description': 'Appuyez sur [F5] (ou cliquez sur [Déboguer](commande:aspire-vscode.debugAppHostCommand)) et [Exécuter](command:aspire-vscode.runAppHostCommand).',
            'views.appHosts.globalWelcome': 'Aucun AppHost.\n[Actualiser](commande:aspire-vscode.globalRefreshAppHosts)\n[Actualiser](commande:aspire-vscode.globalRefreshAppHosts)',
            'views.appHosts.genericErrorWelcome': 'Erreur.\n[](commande:aspire-vscode.globalRefreshAppHosts)',
            'views.appHosts.welcome': 'Aucun AppHost.\n[Configurer](voir la documentation:aspire-vscode.createWithAspire)',
            'walkthrough.getStarted.dashboard.description': 'Suivez le tableau de bord.\n\n[Ouvrir](commande:aspire-vscode.openDashboard)\n\n[Mettre à jour](command:aspire-vscode.updateSelf)',
            'walkthrough.getStarted.installCli.description': '[CLI をインストール［F5］](コマンド：aspire-vscode.installCli)',
            'walkthrough.getStarted.createProject.description': 'Appuyez sur [F5] (macOS : Fn+F5).\n[Créer](commande:aspire-vscode.new)',
            'views.appHosts.errorWelcome': '[実行［F5］ (更新)](command:aspire-vscode.updateSelf)\n[更新](command:aspire-vscode.globalRefreshAppHosts)',
            'walkthrough.getStarted.nextSteps.description': '[Ajouter](command:aspire-vscode.add)\n[Docs](https://aspire.dev/docs/)\n[Ancienne option](command:example.removed)',
        }, key => dropped.push(key));

        assert.deepStrictEqual(restored, {
            'walkthrough.getStarted.runApp.description': 'Appuyez sur [F5] (ou cliquez sur [Déboguer](command:aspire-vscode.debugAppHostCommand)) et [Exécuter](command:aspire-vscode.runAppHostCommand).',
            'walkthrough.getStarted.installCli.description': '[CLI をインストール［F5］](command:aspire-vscode.installCli)',
            'walkthrough.getStarted.createProject.description': 'Appuyez sur [F5] (macOS : Fn+F5).\n[Créer](command:aspire-vscode.new)',
            'views.appHosts.errorWelcome': '[実行［F5］ (更新)](command:aspire-vscode.updateSelf)\n[更新](command:aspire-vscode.globalRefreshAppHosts)',
        });
        assert.deepStrictEqual(dropped, [
            'views.appHosts.globalWelcome',
            'views.appHosts.genericErrorWelcome',
            'views.appHosts.welcome',
            'walkthrough.getStarted.dashboard.description',
            'walkthrough.getStarted.nextSteps.description',
        ]);

        // Bracketed prose before a valid link stays prose.
        const japanese = '［F5］を押すか、[ダッシュボードを開く](command:aspire-vscode.openDashboard)';
        assert.deepStrictEqual(restoreCatalogLinkTargets(packageNls, {
            'walkthrough.getStarted.dashboard.description': japanese,
        }), { 'walkthrough.getStarted.dashboard.description': japanese });

        // An extra link that VS Code renders (here with a tooltip), a label split across lines, a blank
        // label, and an extra blank link next to valid ones all fall back to English.
        assert.deepStrictEqual(restoreCatalogLinkTargets(packageNls, {
            'walkthrough.getStarted.runApp.description': '[Exécuter](command:aspire-vscode.runAppHostCommand)\n[Déboguer](command:aspire-vscode.debugAppHostCommand)\n[Ancienne option](command:example.removed "Ancienne option (retirée)")',
            'views.appHosts.globalWelcome': 'Aucun AppHost.\n[Actualiser la liste\ndes AppHosts](commande:aspire-vscode.globalRefreshAppHosts)',
            'views.appHosts.genericErrorWelcome': 'Erreur.\n[ ](commande:aspire-vscode.globalRefreshAppHosts)',
            'views.appHosts.errorWelcome': 'Mettez à jour.\n[Mettre à jour](command:aspire-vscode.updateSelf)\n[Actualiser](command:aspire-vscode.globalRefreshAppHosts)\n[ ](command:aspire-vscode.updateSelf)',
        }), {});
    });

    test('every package.nls Markdown link has a translator note', () => {
        const packageNls = JSON.parse(readFileSync(join(extensionRoot, 'package.nls.json'), 'utf8')) as Record<string, string | { message: string; comment: string[] }>;
        const linked = Object.entries(packageNls).filter(([, value]) => markdownLink.test(typeof value === 'string' ? value : value.message));
        assert.ok(linked.length > 0);
        for (const [key, value] of linked) {
            assert.ok(typeof value !== 'string' && value.comment.includes(linkTranslatorNote), `${key} needs the Markdown link translator note.`);
        }
    });
});
