import * as assert from 'node:assert/strict';
import { readdirSync, readFileSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { getL10nFilesFromXlf, getL10nXlf } from '@vscode/l10n-dev';

const extensionRoot = resolve(__dirname, '..', '..');
const { syncLocaleXlf }: {
    syncLocaleXlf(reference: string, locale: string, localeName: string): Promise<string>;
} = require(join(extensionRoot, 'scripts', 'sync-locale-xlf.cjs'));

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

    test('seeds an empty locale without inventing a translation', async () => {
        const updated = await syncLocaleXlf(englishCatalog({ added: 'English' }), localeCatalog(''), 'fr');
        assert.match(updated, /<trans-unit id="added">\s*<source xml:lang="en">English<\/source>\s*<\/trans-unit>/);
        assert.deepStrictEqual(await getL10nFilesFromXlf(updated), [{ name: 'package', language: 'fr', messages: {} }]);
    });

    test('every checked-in OneLoc locale is current with the English reference', async () => {
        const locDir = join(extensionRoot, 'loc');
        const localeDir = join(locDir, 'xlf');
        const packageNls = JSON.parse(readFileSync(join(extensionRoot, 'package.nls.json'), 'utf8')) as Record<string, string>;
        const reference = readFileSync(join(locDir, 'aspire-vscode.xliff'), 'utf8');
        assert.equal(reference.replace(/\r\n/g, '\n'), englishCatalog(packageNls).replace(/\r\n/g, '\n'));

        const files = readdirSync(localeDir).filter(file => file.endsWith('.xlf')).sort();
        assert.deepStrictEqual(files, [
            'cs', 'de', 'es', 'fr', 'it', 'ja', 'ko', 'pl', 'pt-BR', 'ru', 'tr', 'zh-Hans', 'zh-Hant',
        ].map(language => `aspire-vscode.${language}.xlf`));
        for (const file of files) {
            const locale = readFileSync(join(localeDir, file), 'utf8');
            assert.ok(await syncLocaleXlf(reference, locale, file) === locale, `${file} is out of sync; run "yarn run localize".`);
        }
    });
});
