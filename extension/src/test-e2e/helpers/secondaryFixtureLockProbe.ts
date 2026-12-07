import { execFile } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { closeSync, openSync, unlinkSync } from 'node:fs';
import * as path from 'node:path';

interface ProcessInfo {
    pid: number;
    ppid: number;
    name: string;
}

type CommandResult = { stdout: string; error: string | undefined };
type Owner = Pick<ProcessInfo, 'pid' | 'name'>;

function runProbe(executable: string, args: string[], timeout: number): Promise<CommandResult> {
    return new Promise(resolve => {
        execFile(executable, args, { timeout, maxBuffer: 256 * 1024, windowsHide: true }, (error, stdout) => {
            resolve({ stdout, error: error ? (error.killed ? 'timeout' : String(error.code ?? error.name)) : undefined });
        });
    });
}

async function findOpenHandles(handle: string, targetPath: string, timeout: number): Promise<{ owners: Owner[]; status: string }> {
    // Handle search is a case-insensitive substring match. Search using the full path, then
    // accept only the directory itself and descendants. Never publish raw Handle output.
    // Example: Code.exe pid: 1234 type: File  4FC: C:\...\workspace\AspireE2E.SecondaryActions
    const { stdout, error } = await runProbe(handle, ['-accepteula', targetPath], timeout);
    const target = path.win32.normalize(targetPath).toLowerCase();
    const owners = new Map<number, Owner>();
    for (const line of stdout.split(/\r?\n/)) {
        const match = /^\s*([A-Za-z0-9_. -]+?)\s+pid:\s*(\d+)\s+type:\s*File\s+[A-F0-9]+:?\s+(.*)$/i.exec(line);
        if (match) {
            const found = path.win32.normalize(match[3].trim()).toLowerCase();
            if (found === target || found.startsWith(`${target}\\`)) {
                const pid = Number(match[2]);
                owners.set(pid, { pid, name: match[1] });
            }
        }
    }

    const noMatches = /^No matching handles found\.?\s*$/mi.test(stdout);
    const status = owners.size > 0 && !error ? 'observed-open-handles'
        : noMatches && (!error || error === '1') ? 'no-matching-handles'
        : `probe-failed:${error ?? 'unexpected-output'}`;
    return { owners: [...owners.values()].slice(0, 16), status };
}

async function snapshotProcesses(): Promise<{ processes: ProcessInfo[]; status: string }> {
    const command = `$ErrorActionPreference = 'Stop'; Get-CimInstance -Query 'SELECT ProcessId, ParentProcessId, Name FROM Win32_Process' | ForEach-Object { '{0}|{1}|{2}' -f $_.ProcessId, $_.ParentProcessId, $_.Name }`;
    const { stdout, error } = await runProbe('powershell.exe', ['-NoProfile', '-NonInteractive', '-Command', command], 3000);
    const processes = stdout.split(/\r?\n/).flatMap(line => {
        const row = /^(\d+)\|(\d+)\|([A-Za-z0-9_. -]+)$/.exec(line);
        return row ? [{ pid: Number(row[1]), ppid: Number(row[2]), name: row[3] }] : [];
    });
    return { processes, status: error || processes.length === 0 ? `probe-failed:${error ?? 'no-processes'}` : 'captured' };
}

function relevantProcessTree(processes: ProcessInfo[], owners: Owner[]): ProcessInfo[] {
    const byPid = new Map(processes.map(process => [process.pid, process]));
    const tree = new Map<number, ProcessInfo>();
    const roots = [process.pid, ...owners.map(owner => owner.pid)];
    for (const root of roots) {
        for (let entry = byPid.get(root); entry && !tree.has(entry.pid) && tree.size < 64; entry = byPid.get(entry.ppid)) {
            tree.set(entry.pid, entry);
        }
    }

    const testDescendants = [process.pid];
    for (const pid of testDescendants) {
        for (const child of processes) {
            if (child.ppid === pid && !testDescendants.includes(child.pid) && testDescendants.length < 64) {
                testDescendants.push(child.pid);
                if (tree.size < 64) {
                    tree.set(child.pid, child);
                }
            }
        }
    }
    return [...tree.values()];
}

export async function probeSecondaryFixtureLock(handle: string, targetPath: string, attempt: number, code: string | undefined, attemptDurationMs: number, elapsedMs: number): Promise<void> {
    const started = new Date().toISOString();
    try {
        // Start both snapshots immediately after the last failed delete. The fixture can still
        // change before either tool observes it, and remaining teardown must still run.
        const [handles, snapshot] = await Promise.all([
            findOpenHandles(handle, targetPath, 3000),
            snapshotProcesses(),
        ]);
        console.log(`Secondary fixture lock probe: ${JSON.stringify({
            started,
            fixture: path.win32.basename(targetPath),
            trigger: 'terminal-retryable-rmdir',
            attempt,
            attemptDurationMs,
            elapsedMs,
            code,
            status: handles.status,
            // An open handle is a lead, not proof that it prevented removal.
            blockingOwner: 'unknown',
            openHandles: handles.owners,
            processSnapshot: snapshot.status,
            processTree: relevantProcessTree(snapshot.processes, handles.owners),
        })}`);
    } catch {
        console.warn(`Secondary fixture lock probe failed unexpectedly (attempt ${attempt}); blocking owner unknown.`);
    }
}

async function preflight(): Promise<void> {
    const handle = process.env.ASPIRE_E2E_HANDLE64;
    if (process.platform !== 'win32' || !handle) {
        throw new Error('Controlled Handle64 search requires Windows and a verified executable.');
    }

    const testFile = path.join(path.dirname(handle), `known-open-${randomUUID()}.txt`);
    const fd = openSync(testFile, 'wx');
    try {
        const { status, owners } = await findOpenHandles(handle, testFile, 10000);
        if (status !== 'observed-open-handles' || !owners.some(owner => owner.pid === process.pid)) {
            throw new Error(`Controlled Handle64 search did not find this Node process (${status}).`);
        }
        console.log('Handle64 controlled search verified the current Node PID on a known open file.');
    } finally {
        closeSync(fd);
        unlinkSync(testFile);
    }
}

if (require.main === module && process.argv[2] === '--preflight') {
    preflight().catch((error: unknown) => {
        console.error(error instanceof Error ? error.message : 'Handle64 controlled search failed.');
        process.exitCode = 1;
    });
}
