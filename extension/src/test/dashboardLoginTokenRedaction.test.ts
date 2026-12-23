import * as assert from 'assert';
import { DashboardLoginTokenStreamRedactor, redactDashboardLoginTokens } from '../testing/dashboardLoginTokenRedaction';

suite('Dashboard login token redaction', () => {
    const samples = [
        'Login to the dashboard at https://localhost:17410/login?t=0123456789abcdef\nNext line\n',
        'a?t=x&t=y b',
        '??t=1 ?tt=2 ?t= 3 ?T=4&t=5\r\nend',
        '\u001b[34mhttps://localhost:17410/login?t=0123\u001b[0m"quoted"',
        'https://localhost:17410/login?t=0123456789abcdef',
        'plain text without a token\n',
        "https://localhost:17410/login?t=)secret-token ?t=abc)def'ghi&x=1\n",
        '{"url":"https://localhost:17410/login?t=0123"} [Dashboard](https://localhost:17410/login?t=4567)\n',
    ];

    test('redacts every token in whole text', () => {
        assert.strictEqual(
            redactDashboardLoginTokens('a https://localhost:17410/login?t=0123&x=1 b?T=4567 c?t= d'),
            'a https://localhost:17410/login?t=<redacted>&x=1 b?T=<redacted> c?t= d');
    });

    test('redacts quotes and parentheses inside a configured token', () => {
        assert.strictEqual(
            redactDashboardLoginTokens("https://localhost:17410/login?t=)secret-token ?t=abc)def'ghi&x=1"),
            'https://localhost:17410/login?t=<redacted> ?t=<redacted>&x=1');
    });

    test('keeps JSON strings intact and redacts a parenthesis that follows the token', () => {
        assert.strictEqual(
            redactDashboardLoginTokens('{"url":"https://localhost:17410/login?t=0123"} [Dashboard](https://localhost:17410/login?t=4567)'),
            '{"url":"https://localhost:17410/login?t=<redacted>"} [Dashboard](https://localhost:17410/login?t=<redacted>');
    });

    test('redacts a stream the same way however it is split into chunks', () => {
        for (const sample of samples) {
            const expected = redactDashboardLoginTokens(sample);
            for (let first = 0; first <= sample.length; first++) {
                for (let second = first; second <= sample.length; second++) {
                    const chunks = [sample.slice(0, first), sample.slice(first, second), sample.slice(second)];
                    const redactor = new DashboardLoginTokenStreamRedactor();
                    const actual = chunks.map(chunk => redactor.redact('stream', chunk)).join('');
                    assert.strictEqual(actual, expected, `Chunks: ${JSON.stringify(chunks)}`);
                }
            }
        }
    });

    test('emits the marker once for a token spread over several chunks', () => {
        const redactor = new DashboardLoginTokenStreamRedactor();

        assert.deepStrictEqual(
            ['Login: https://localhost:17410/login?', 't=01', '23', '45\nNext line\n'].map(chunk => redactor.redact('stream', chunk)),
            ['Login: https://localhost:17410/login?', 't=<redacted>', '', '\nNext line\n']);
    });

    test('keeps scan state separately for each stream', () => {
        const redactor = new DashboardLoginTokenStreamRedactor();

        assert.deepStrictEqual(
            [
                redactor.redact('appHost', 'Login: https://localhost:17410/login?t='),
                redactor.redact('cli', 'AppHost started\n'),
                redactor.redact('appHost', '0123456789abcdef\n'),
            ],
            ['Login: https://localhost:17410/login?t=', 'AppHost started\n', '<redacted>\n']);
    });

    test('leaves redacted text unchanged', () => {
        const redacted = 'https://localhost:17410/login?t=<redacted>\n';

        assert.strictEqual(redactDashboardLoginTokens(redacted), redacted);
        assert.strictEqual(new DashboardLoginTokenStreamRedactor().redact('stream', redacted), redacted);
    });
});
