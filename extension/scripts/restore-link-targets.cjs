// Markdown links in package.nls.json, such as walkthrough step descriptions and viewsWelcome contents:
//   "No running Aspire AppHosts detected on this machine.\n[Refresh](command:aspire-vscode.globalRefreshAppHosts)"
// VS Code has no placeholder substitution for these manifest strings, so the link target has to live in
// the translatable text. Translators sometimes localize it anyway, which leaves a dead link:
//   pl:      [Odśwież](polecenie:aspire-vscode.globalRefreshAppHosts)
//   fr:      [Open dashboard](command\u00a0:aspire-vscode.openDashboard)
//   zh-Hans: [Refresh](command：aspire-vscode.globalRefreshAppHosts)
// Link text stays translated; every broken target is matched back to its English target by identity
// (the command ID or the URL), so links that translators reorder keep their own actions.
const englishLink = /\[([^\]\n]*)\]\(((?:command:|https?:\/\/)[^)\s]+)\)/g;

// Also accept full-width brackets and whitespace between ']' and '(' so a reformatted link is still
// recognized. Candidates that don't resolve to an English target (for example "[F5] (debug)") are
// ordinary prose and stay untouched.
const translatedLink = /[[［]([^\]］\n]*)[\]］]\s*[(（]([^)）\n]*)[)）]/g;

function normalizeTarget(target) {
    return target.replace(/[\s：]/g, match => match === '：' ? ':' : '');
}

function matchesTarget(candidate, target) {
    const normalized = normalizeTarget(candidate);
    if (normalized === target) {
        return true;
    }

    // A translated scheme such as "polecenie:" still ends with ":<command ID>".
    return target.startsWith('command:') && normalized.endsWith(`:${target.slice('command:'.length)}`);
}

/**
 * Returns the translation with each Markdown link target replaced by its English target, or undefined
 * when the English links can't all be found (the caller should then fall back to the English source).
 */
function restoreLinkTargets(source, translation) {
    const remaining = [...source.matchAll(englishLink)].map(match => match[2]);
    if (remaining.length === 0) {
        return translation;
    }

    const restored = translation.replace(translatedLink, (link, text, candidate) => {
        const index = remaining.findIndex(target => matchesTarget(candidate, target));
        if (index === -1) {
            return link;
        }

        const [target] = remaining.splice(index, 1);
        return `[${text}](${target})`;
    });

    return remaining.length === 0 ? restored : undefined;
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

module.exports = { restoreLinkTargets, restoreCatalogLinkTargets };
