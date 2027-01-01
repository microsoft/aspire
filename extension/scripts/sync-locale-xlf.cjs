const { createRequire } = require('node:module');

// Use the same XML parser as the pinned XLIFF importer.
const { Builder, parseStringPromise } = createRequire(require.resolve('@vscode/l10n-dev/package.json'))('xml2js');

// A catalog has one <file> section per source: "package" for package.nls.json and "bundle" for the
// vscode.l10n.t strings in l10n/bundle.l10n.json. Unit IDs are only unique within a section.
//   <xliff version="1.2">
//     <file original="package" ...><body><trans-unit id="command.title">...</trans-unit></body></file>
//     <file original="bundle" ...><body><trans-unit id="++CODE++<sha256>">...</trans-unit></body></file>
//   </xliff>
async function readCatalog(xml, name, { mergeDuplicates = false } = {}) {
    const { xliff } = await parseStringPromise(xml.replace(/\r\n/g, '\n'));
    if (xliff?.$?.version !== '1.2' || !Array.isArray(xliff.file) || xliff.file.length === 0) {
        throw new Error(`Expected an XLIFF 1.2 catalog in ${name}.`);
    }

    const files = new Map();
    let merged = false;
    for (const file of xliff.file) {
        const original = file?.$?.original;
        const [parsedBody] = file?.body ?? [];
        if (!original || files.has(original) || file.body?.length !== 1 || parsedBody?.group ||
            (typeof parsedBody !== 'object' && parsedBody !== '')) {
            throw new Error(`Missing, duplicate, or malformed <file original="${original}"> section in ${name}.`);
        }

        const body = parsedBody === '' ? (file.body[0] = {}) : parsedBody;
        const units = new Map();
        for (const unit of body['trans-unit'] ?? []) {
            const id = unit.$?.id;
            if (!id || (units.has(id) && !mergeDuplicates) || unit.source?.length !== 1) {
                throw new Error(`Missing or duplicate translation unit ID or source in ${name} (${original}): ${id}.`);
            }
            if (units.has(id)) {
                units.set(id, mergeDuplicateUnit(units.get(id), unit, `${name} (${original})`));
                merged = true;
            } else {
                units.set(id, unit);
            }
        }
        files.set(original, { file, body, units });
    }

    return { xliff, files, merged };
}

function text(element) {
    return typeof element === 'string' ? element : element?._ ?? '';
}

// Git can merge a OneLoc handback with main cleanly when both added the same unit in different
// places, leaving two copies in one section. Usually one carries OneLoc's translation and the other
// is the untranslated unit the sync seeded on main:
//   <trans-unit id="open"><source>Open</source><target state="translated">Ouvrir</target></trans-unit>
//   <trans-unit id="open"><source>Open</source></trans-unit>
// Keep the translated copy, or either copy if neither is translated. Fail if the English sources or
// the translations differ, because picking one could ship the wrong text or lose a review marker.
function mergeDuplicateUnit(existing, duplicate, location) {
    const id = existing.$.id;
    if (text(existing.source[0]) !== text(duplicate.source[0])) {
        throw new Error(`${location} has duplicate translation unit "${id}" with different English sources.`);
    }

    // OneLoc marks untranslated units with state="new", usually with the English source copied in.
    const translation = unit => {
        const target = unit.target?.[0];
        return target?.$?.state === 'new' || !text(target).trim()
            ? undefined
            : JSON.stringify([text(target), target?.$?.state ?? null]);
    };
    const existingTranslation = translation(existing);
    const duplicateTranslation = translation(duplicate);
    if (existingTranslation !== undefined && duplicateTranslation !== undefined && existingTranslation !== duplicateTranslation) {
        throw new Error(`${location} has duplicate translation unit "${id}" with different translations or states.`);
    }

    const kept = existingTranslation === undefined && duplicateTranslation !== undefined ? duplicate : existing;
    if (translation(kept) === undefined) {
        // Without a translation the runtime should fall back to the current English source. Drop any
        // draft or empty target so the result doesn't depend on copy order; @vscode/l10n-dev also
        // rejects an empty <target/>.
        delete kept.target;
    }

    return kept;
}

// Returns true when the locale units changed.
function syncUnits(sources, units) {
    let changed = false;
    for (const [id, unit] of units) {
        const source = sources.get(id);
        if (!source) {
            units.delete(id);
            changed = true;
        } else if (text(unit.source[0]) !== text(source.source[0])) {
            const previousSource = text(unit.source[0]);
            unit.source = source.source;
            const target = unit.target?.[0];
            const state = target?.$?.state;
            if (state === 'new' || (target !== undefined && text(target) === previousSource)) {
                // OneLoc handbacks fill untranslated units with <target state="new">English source</target>.
                // Keeping that copy would make the importer ship the old English text, so drop it and
                // let the runtime fall back to the current English source until a translation arrives.
                delete unit.target;
            } else if (text(target) && (!state || ['translated', 'signed-off', 'final'].includes(state))) {
                unit.target[0] = typeof target === 'string'
                    ? { _: target, $: { state: 'needs-review-translation' } }
                    : { ...target, $: { ...target.$, state: 'needs-review-translation' } };
            }
            changed = true;
        }

        // OneLoc reads translator notes from the locale catalogs, not the English reference, so
        // note-only edits must propagate without invalidating an existing translation.
        if (source && JSON.stringify((unit.note ?? []).map(text)) !== JSON.stringify((source.note ?? []).map(text))) {
            if (source.note) {
                unit.note = source.note;
            } else {
                delete unit.note;
            }
            changed = true;
        }
    }

    for (const [id, source] of sources) {
        if (!units.has(id)) {
            // Omit <target> entirely: @vscode/l10n-dev skips absent targets but rejects empty ones.
            units.set(id, source);
            changed = true;
        }
    }

    return changed;
}

async function syncLocaleXlf(reference, locale, localeName) {
    const { files: referenceFiles } = await readCatalog(reference, 'the English reference');
    const { xliff, files, merged } = await readCatalog(locale, localeName, { mergeDuplicates: true });
    if ([...referenceFiles.values()].every(({ units }) => units.size === 0)) {
        throw new Error('The English reference must not be empty.');
    }

    // The importer names its output files after target-language, so every section needs it.
    const targetLanguage = [...files.values()][0].file.$['target-language'];
    if (!targetLanguage || [...files.values()].some(({ file }) => file.$['target-language'] !== targetLanguage)) {
        throw new Error(`Every <file> section in ${localeName} needs the same target-language.`);
    }

    // Sections follow the reference: missing ones are added and removed ones dropped. Order alone
    // isn't a change, so a handback that returns the same sections in another order stays as-is.
    const sameSections = files.size === referenceFiles.size && [...referenceFiles.keys()].every(original => files.has(original));
    let changed = !sameSections || merged;
    const synced = [];
    for (const [original, { file: referenceFile, units: sources }] of referenceFiles) {
        let section = files.get(original);
        if (!section) {
            section = {
                file: {
                    $: { ...referenceFile.$, 'target-language': targetLanguage },
                    body: [{}],
                },
                units: new Map(),
            };
            section.body = section.file.body[0];
            changed = true;
        }

        if (syncUnits(sources, section.units)) {
            changed = true;
        }

        if (section.units.size > 0) {
            section.body['trans-unit'] = [...section.units.values()];
        } else {
            delete section.body['trans-unit'];
        }
        synced.push(section.file);
    }

    if (!changed) {
        return locale;
    }

    xliff.file = synced;
    const bom = locale.startsWith('\uFEFF') ? '\uFEFF' : '';
    const newline = locale.includes('\r\n') ? '\r\n' : '\n';
    const builder = new Builder({ xmldec: { version: '1.0', encoding: 'utf-8' } });
    const xml = builder.buildObject({ xliff }).replace(/\n/g, newline);
    return bom + xml + (locale.endsWith('\n') ? newline : '');
}

module.exports = { syncLocaleXlf };
