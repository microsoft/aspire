// Markdown links in package.nls.json, such as walkthrough step descriptions and viewsWelcome contents:
//   "No running Aspire AppHosts detected on this machine.\n[Refresh](command:aspire-vscode.globalRefreshAppHosts)"
// VS Code has no placeholder substitution for these manifest strings, so the link target has to live in
// the translatable text. Translators sometimes localize it anyway, which leaves a dead link:
//   pl:      [Odśwież](polecenie:aspire-vscode.globalRefreshAppHosts)
//   fr:      [Open dashboard](command\u00a0:aspire-vscode.openDashboard)
//   zh-Hans: [Refresh](command：aspire-vscode.globalRefreshAppHosts)
// Link text stays translated; every target is copied back from the English source by position.
const englishLink = /\[([^\]\n]*)\]\(([^)\s]+)\)/g;

// Also accept full-width brackets and whitespace between ']' and '(' so a reformatted link is still
// recognized and rewritten instead of silently surviving as plain text.
const translatedLink = /[[［]([^\]］\n]*)[\]］]\s*[(（]([^)）\n]*)[)）]/g;

/**
 * Returns the translation with each Markdown link target replaced by the matching English target, or
 * undefined when the links can't be paired up (the caller should then fall back to the English source).
 */
function restoreLinkTargets(source, translation) {
    const targets = [...source.matchAll(englishLink)].map(match => match[2]);
    if (targets.length === 0) {
        return translation;
    }

    if ([...translation.matchAll(translatedLink)].length !== targets.length) {
        return undefined;
    }

    let index = 0;
    return translation.replace(translatedLink, (_, text) => `[${text}](${targets[index++]})`);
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
