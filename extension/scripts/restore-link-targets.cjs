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
// recognized. Targets can't contain brackets or parentheses, so a link nested inside bracketed prose
// such as "[F5] (or click [Debug](command:...))" is still found on its own. Candidates that don't
// resolve to an English target (for example "[F5] (debug)") are ordinary prose and stay untouched.
const translatedLink = /[[［]([^\[\]\n]*?)[\]］]\s*[(（]([^()（）[\]\n]*)[)）]/g;

// A translated link to one of our commands or to a web page, which must correspond to an English link.
function looksLikeLink(candidate) {
    const normalized = candidate.replace(/[\s：]/g, match => match === '：' ? ':' : '');
    return /^https?:\/\//.test(normalized) || /^[\p{L}\p{M}-]+:aspire-vscode\./u.test(normalized);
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
 * when the translated links don't correspond one-to-one with the English links (the caller should then
 * fall back to the English source).
 */
function restoreLinkTargets(source, translation) {
    const targets = [...source.matchAll(englishLink)].map(match => match[2]);
    if (targets.length === 0) {
        return translation;
    }

    const remaining = [...targets];
    let extraLink = false;
    const restored = translation.replace(translatedLink, (link, text, candidate) => {
        if (!targets.some(target => matchesTarget(candidate, target))) {
            // A stale translation can still carry a link that the English source no longer has.
            extraLink ||= looksLikeLink(candidate);
            return link;
        }

        const index = remaining.findIndex(target => matchesTarget(candidate, target));
        // VS Code ignores links with an empty label, so they can't stand in for an English link.
        if (index === -1 || text.trim() === '') {
            extraLink = true;
            return link;
        }

        const [target] = remaining.splice(index, 1);
        return `[${text}](${target})`;
    });

    return remaining.length === 0 && !extraLink ? restored : undefined;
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
