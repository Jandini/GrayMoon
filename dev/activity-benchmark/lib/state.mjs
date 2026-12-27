// The state of the machine, the window and the sources around a run. What is wrong with it makes a run fail, or a cell stay without a verdict.
import { spawnSync } from 'node:child_process';
import { cpus } from 'node:os';

const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));

export function powershell(command) {
    const r = spawnSync('pwsh', ['-NoProfile', '-NonInteractive', '-Command', command], { encoding: 'utf8' });
    if (r.status !== 0) throw new Error('pwsh: ' + r.stderr);
    return r.stdout.trim();
}

/** Seconds of all processors together since the start of the machine. */
export function processorTime() {
    return cpus().reduce((s, c) => { const all = Object.values(c.times).reduce((a, b) => a + b, 0); return { busy: s.busy + (all - c.times.idle) / 1000, all: s.all + all / 1000 }; }, { busy: 0, all: 0 });
}

/** The share of the processors in use between two readings, without `own` seconds. null when they do not fit: more than 1% below nothing is no small difference of two clocks. */
export function loadBetween(from, to, own = 0) {
    const share = (to.busy - from.busy - own) / (to.all - from.all);
    return share >= -0.01 ? Math.round(Math.max(0, share) * 1000) / 1000 : null;
}

export async function machineLoad(ms) { const from = processorTime(); await sleep(ms); return loadBetween(from, processorTime()); }

const MONITOR = `Add-Type -Namespace Gm -Name Monitor -MemberDefinition '[DllImport("user32.dll")] public static extern IntPtr SetThreadDpiAwarenessContext(IntPtr c); [DllImport("user32.dll")] public static extern IntPtr MonitorFromPoint(long p, uint f); [DllImport("shcore.dll")] public static extern int GetDpiForMonitor(IntPtr m, int t, out uint x, out uint y);'
        [void][Gm.Monitor]::SetThreadDpiAwarenessContext([IntPtr](-4)); $x = [uint32]0; $y = [uint32]0; $known = [Gm.Monitor]::GetDpiForMonitor([Gm.Monitor]::MonitorFromPoint(0, 1), 0, [ref]$x, [ref]$y) -eq 0`;

/** The lock screen is a program of the session of the person. The page itself does not learn of it. `scaling` is that of the main screen: the harness gives Edge its own. */
export function machineState() {
    return JSON.parse(powershell(`$b = @(Get-CimInstance Win32_Battery); $s = (Get-Process -Id $PID).SessionId; ${MONITOR}
        [ordered]@{ onMains = ($b.Count -eq 0) -or ($b[0].BatteryStatus -ne 1); locked = @(Get-Process | Where-Object { $_.Name -eq 'LogonUI' -and $_.SessionId -eq $s }).Count -gt 0
            screens = @(Get-CimInstance Win32_VideoController | Where-Object CurrentHorizontalResolution | ForEach-Object { "$($_.CurrentHorizontalResolution)x$($_.CurrentVerticalResolution) at $($_.CurrentRefreshRate) Hz" }); scaling = $known ? $x / 96 : $null } | ConvertTo-Json`));
}

export const machineProblem = state => !state.onMains ? 'The machine runs on battery.' : state.locked ? 'The screen is locked.' : null;

const screenText = s => `${s.screens.join(', ') || 'no screen'}, scaling ${s.scaling === null ? 'not known' : s.scaling * 100 + '%'}`;

/** The screen has to stay the one of the start: the window manager and Edge can behave differently on another one. */
export const screenProblem = (now, expected) => screenText(now) === screenText(expected) ? null : `The screen changed during the measurement: ${screenText(expected)} at the start, now ${screenText(now)}.`;

/** What makes a run useless. `now` is what the page and the browser say after a step. */
export function problemOf(now, step, width, height) {
    if (now.contextsLost) return `The graphics context was lost (${now.contextsLost}) before the end of ${step}.`;
    if (now.visibility !== 'visible' || now.hidden || now.windowState === 'minimized') return `The page was not visible all the time before the end of ${step}.`;
    if (now.resized || now.width !== width || now.height !== height)
        return `The window was moved or resized from outside before the end of ${step}: the page area is ${now.width} x ${now.height}, the window is at ${now.left}, ${now.top}.`;
    return null;
}

/** The revision, and the files that differ from it: of the renderer, and of everything else that a run uses. */
export function gitState(folder, renderer, others) {
    const git = (...args) => { const r = spawnSync('git', ['-C', folder, ...args], { encoding: 'utf8' }); if (r.status !== 0) throw new Error('git: ' + r.stderr); return r.stdout; };
    const changes = paths => git('status', '--porcelain', '--untracked-files=all', '--', ...paths).split('\n').filter(Boolean);
    return { revision: git('rev-parse', 'HEAD').trim(), rendererChanges: changes([renderer]), harnessChanges: changes(others) };
}
