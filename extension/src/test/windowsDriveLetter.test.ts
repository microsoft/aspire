import * as assert from 'assert';
import { normalizeCliSpawnPaths, uppercaseWindowsDriveLetter } from '../utils/paths/windowsDriveLetter';

suite('windows drive letter normalization tests', () => {
    test('uppercases a lowercase Windows drive letter', () => {
        assert.strictEqual(uppercaseWindowsDriveLetter('c:\\Users\\runneradmin\\app', 'win32'), 'C:\\Users\\runneradmin\\app');
        assert.strictEqual(uppercaseWindowsDriveLetter('d:/work/app', 'win32'), 'D:/work/app');
        assert.strictEqual(uppercaseWindowsDriveLetter('c:', 'win32'), 'C:');
    });

    test('leaves already uppercase, relative, UNC and non-drive paths unchanged', () => {
        for (const value of ['C:\\work', 'work\\app', 'cc:\\work', '\\\\server\\share\\app', 'c', '']) {
            assert.strictEqual(uppercaseWindowsDriveLetter(value, 'win32'), value);
        }
    });

    test('does not change paths on platforms where the drive letter does not exist', () => {
        for (const platform of ['linux', 'darwin'] as const) {
            assert.strictEqual(uppercaseWindowsDriveLetter('c:\\work', platform), 'c:\\work');
        }
    });

    test('normalizes the working directory and only the value that follows --apphost', () => {
        const normalized = normalizeCliSpawnPaths('c:\\work\\app', ['run', '--apphost', 'c:\\work\\app\\app.csproj', '--log', 'c:\\logs'], 'win32');

        assert.deepStrictEqual(normalized, {
            workingDirectory: 'C:\\work\\app',
            args: ['run', '--apphost', 'C:\\work\\app\\app.csproj', '--log', 'c:\\logs'],
        });
    });

    test('leaves arguments forwarded to the AppHost after -- unchanged', () => {
        const normalized = normalizeCliSpawnPaths('c:\\work', ['run', '--apphost', 'c:\\a.csproj', '--', '--apphost', 'c:\\input\\data.json'], 'win32');

        assert.deepStrictEqual(normalized.args, ['run', '--apphost', 'C:\\a.csproj', '--', '--apphost', 'c:\\input\\data.json']);
    });

    test('keeps missing arguments undefined and an unrelated platform untouched', () => {
        assert.deepStrictEqual(normalizeCliSpawnPaths('c:\\work', undefined, 'win32'), { workingDirectory: 'C:\\work', args: undefined });
        assert.deepStrictEqual(normalizeCliSpawnPaths('c:\\work', ['--apphost', 'c:\\a.csproj'], 'linux'), { workingDirectory: 'c:\\work', args: ['--apphost', 'c:\\a.csproj'] });
    });
});
