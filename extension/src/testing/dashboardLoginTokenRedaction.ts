import type { AspireDebugConsoleOutputEvent } from '../types/extensionApi';

/**
 * Redacts Aspire dashboard login tokens from E2E diagnostics.
 *
 * The dashboard login URL carries a browser token in its `t` query parameter, for example
 *   https://localhost:17410/login?t=0123456789abcdef
 * Aspire inserts a configured token into the URL without escaping it, so the token can contain any character that
 * may appear unescaped in a URL query, including `'` and `)` (https://www.rfc-editor.org/rfc/rfc3986#section-3.4).
 * The token therefore runs until whitespace, one of `"<>\`, which can't appear unescaped in a URL, or `&`, which
 * starts the next query parameter. Ending at `"` and `\` also keeps JSON strings intact:
 *   {"url":"https://localhost:17410/login?t=0123"} becomes {"url":"https://localhost:17410/login?t=<redacted>"}
 * A `'` or `)` right after the token is redacted with it:
 *   [Dashboard](https://localhost:17410/login?t=0123) becomes [Dashboard](https://localhost:17410/login?t=<redacted>
 * scripts/run-e2e.js redacts uploaded artifacts with the same pattern, so text redacted here is left unchanged there.
 */
const dashboardLoginTokenPattern = /([?&]t=)[^"\s<>\\&]+/gi;
const dashboardLoginTokenTerminatorPattern = /["\s<>\\&]/;

export const redactedDashboardLoginToken = '<redacted>';

export function redactDashboardLoginTokens(text: string): string {
    return text.replace(dashboardLoginTokenPattern, `$1${redactedDashboardLoginToken}`);
}

/**
 * Identifies the stream a debug console chunk belongs to. Each source writes its own lines for a debug session
 * and category, so a partial line from one source must only be continued by the next chunk of that source.
 */
export function getDebugConsoleStreamKey(event: Pick<AspireDebugConsoleOutputEvent, 'debugSessionId' | 'source' | 'category'>): string {
    return `${event.debugSessionId}\0${event.source}\0${event.category}`;
}

type TokenScanState = 'text' | 'separator' | 'name' | 'valueStart' | 'value';

/**
 * Redacts dashboard login tokens from a stream of chunks, including tokens split across chunks:
 *   chunk 1: 'Login to the dashboard at https://localhost:17410/login?'
 *   chunk 2: 't=0123'
 *   chunk 3: '456789abcdef\n'
 * becomes 'Login to the dashboard at https://localhost:17410/login?', 't=<redacted>' and '\n'. Joining the redacted
 * chunks gives the same text as redactDashboardLoginTokens on the joined input, however the input is split.
 *
 * Scan state is kept separately for each stream key. A key is forgotten once its stream is back to plain text,
 * so a stream that has ended doesn't stay in memory.
 */
export class DashboardLoginTokenStreamRedactor {
    private readonly _states = new Map<string, TokenScanState>();

    redact(streamKey: string, chunk: string): string {
        let state = this._states.get(streamKey) ?? 'text';
        let output = '';
        for (const character of chunk) {
            if (state === 'valueStart' || state === 'value') {
                if (!dashboardLoginTokenTerminatorPattern.test(character)) {
                    // The marker replaces the whole token, so emit it once, at the token's first character.
                    if (state === 'valueStart') {
                        output += redactedDashboardLoginToken;
                        state = 'value';
                    }

                    continue;
                }

                // A terminator ends the token. '&' also starts the next query parameter, so it is scanned below.
                state = 'text';
            }

            output += character;
            if (character === '?' || character === '&') {
                state = 'separator';
            }
            else if (state === 'separator' && (character === 't' || character === 'T')) {
                state = 'name';
            }
            else if (state === 'name' && character === '=') {
                state = 'valueStart';
            }
            else {
                state = 'text';
            }
        }

        if (state === 'text') {
            this._states.delete(streamKey);
        }
        else {
            this._states.set(streamKey, state);
        }

        return output;
    }
}
