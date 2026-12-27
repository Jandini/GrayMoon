// Starts one Edge process with its own profile folder and talks to it over the DevTools protocol. Ends only that process.
import { spawn, spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, readFileSync, rmSync } from 'node:fs';
import { join } from 'node:path';

const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));

class Connection {
    #socket; #next = 1; #calls = new Map(); #listeners = [];
    static open(url) {
        return new Promise((resolve, reject) => {
            const connection = new Connection();
            const socket = connection.#socket = new WebSocket(url);
            socket.onopen = () => resolve(connection);
            socket.onerror = () => reject(new Error('No DevTools connection to ' + url));
            socket.onclose = () => { for (const call of connection.#calls.values()) call.reject(new Error('The browser closed the connection.')); connection.#calls.clear(); };
            socket.onmessage = message => connection.#receive(JSON.parse(message.data));
        });
    }
    #receive(message) {
        if (message.id) {
            const call = this.#calls.get(message.id);
            this.#calls.delete(message.id);
            if (!call) return;
            if (message.error) call.reject(new Error(call.method + ': ' + message.error.message)); else call.resolve(message.result);
            return;
        }
        for (const listener of [...this.#listeners]) if (listener.method === message.method && (!listener.session || listener.session === message.sessionId)) listener.handler(message.params);
    }
    send(method, params = {}, session, timeout = 180000) {
        const id = this.#next++;
        return new Promise((resolve, reject) => {
            const timer = setTimeout(() => { this.#calls.delete(id); reject(new Error(method + ' did not answer within ' + timeout / 1000 + ' s.')); }, timeout);
            this.#calls.set(id, { method, resolve: v => { clearTimeout(timer); resolve(v); }, reject: e => { clearTimeout(timer); reject(e); } });
            this.#socket.send(JSON.stringify({ id, method, params, sessionId: session }));
        });
    }
    on(method, handler, session) {
        const listener = { method, handler, session };
        this.#listeners.push(listener);
        return () => { this.#listeners = this.#listeners.filter(l => l !== listener); };
    }
    close() { this.#socket.close(); }
}

const processes = async browser => (await browser.send('SystemInfo.getProcessInfo')).processInfo.map(p => ({ ...p, type: p.type.toLowerCase() }));
export { processes };

/** Processor seconds of this browser and of this program. */
export const ownTime = async browser => (await processes(browser)).reduce((s, p) => s + p.cpuTime, 0) + (process.cpuUsage().user + process.cpuUsage().system) / 1e6;

/** `headless`: without a window, on the same graphics card; `software`: without the graphics card, never for a measurement. startUrl must be a http page: for about:blank Edge ignores --app and opens its news page instead, which works in the background. */
export async function startBrowser({ executable, profile, startUrl, scale, uncapped, width, height, headless = false, software = false }) {
    if (existsSync(profile)) throw new Error('The profile folder exists already: ' + profile);
    mkdirSync(profile, { recursive: true });
    const flags = [
        '--user-data-dir=' + profile, '--remote-debugging-port=0', '--no-first-run', '--no-default-browser-check', '--disable-sync', '--disable-extensions',
        '--disable-component-update', '--disable-background-networking', '--disable-default-apps', '--disable-search-engine-choice-screen',
        '--force-device-scale-factor=' + scale, '--window-position=0,0', `--window-size=${width},${height}`,
        // A window that another one covers must keep its frame rate.
        '--disable-backgrounding-occluded-windows', '--disable-renderer-backgrounding', '--disable-background-timer-throttling', '--disable-features=CalculateNativeWinOcclusion,msEdgeFirstRunExperience',
        '--js-flags=--expose-gc'
    ];
    if (uncapped) flags.push('--disable-frame-rate-limit', '--disable-gpu-vsync');
    if (headless) flags.push('--headless=new');
    if (software) flags.push('--disable-gpu', '--use-angle=swiftshader', '--enable-unsafe-swiftshader');
    const child = spawn(executable, [...flags, '--app=' + startUrl], { stdio: 'ignore', windowsHide: false });
    const exited = new Promise(resolve => child.once('exit', resolve));
    let connection = null;

    async function stop() {
        if (connection) { await connection.send('Browser.close', {}, undefined, 5000).catch(() => { }); connection.close(); }
        const gone = await Promise.race([exited.then(() => true), sleep(8000).then(() => false)]);
        if (!gone && child.exitCode === null) spawnSync('taskkill', ['/PID', String(child.pid), '/T', '/F'], { stdio: 'ignore' });
        for (let i = 0; i < 20; i++) { try { rmSync(profile, { recursive: true, force: true }); return; } catch { await sleep(250); } }
        console.warn('The profile folder is still in use and was left: ' + profile);
    }

    try {
        const portFile = join(profile, 'DevToolsActivePort');
        let address = null;
        for (let i = 0; i < 150 && !address; i++) {
            await sleep(100);
            if (child.exitCode !== null) throw new Error('Edge ended at once with code ' + child.exitCode + '.');
            if (existsSync(portFile)) { const [port, path] = readFileSync(portFile, 'utf8').split('\n'); if (path) address = `ws://127.0.0.1:${port.trim()}${path.trim()}`; }
        }
        if (!address) throw new Error('Edge did not open its DevTools port.');
        connection = await Connection.open(address);
        let target = null;
        for (let i = 0; i < 50 && !target; i++) { target = (await connection.send('Target.getTargets')).targetInfos.find(t => t.type === 'page' && t.url === startUrl); if (!target) await sleep(100); }
        if (!target) throw new Error('Edge did not open ' + startUrl);
        const { sessionId } = await connection.send('Target.attachToTarget', { targetId: target.targetId, flatten: true });
        const page = {
            send: (method, params, timeout) => connection.send(method, params, sessionId, timeout),
            on: (method, handler) => connection.on(method, handler, sessionId),
            async evaluate(expression, timeout) {
                const answer = await connection.send('Runtime.evaluate', { expression, awaitPromise: true, returnByValue: true }, sessionId, timeout);
                if (answer.exceptionDetails) throw new Error('Page: ' + (answer.exceptionDetails.exception?.description ?? answer.exceptionDetails.text));
                return answer.result.value;
            }
        };
        await page.send('Page.enable');
        await page.send('Emulation.setFocusEmulationEnabled', { enabled: true });
        const size = () => sizeWindow(connection, page, target.targetId, width, height);
        await size();
        // The page is made to believe it has the focus and then is always 'visible', also in a minimized window. So the window itself is asked.
        const windowState = async () => (await connection.send('Browser.getWindowForTarget', { targetId: target.targetId })).bounds.windowState;
        return { pid: child.pid, browser: connection, page, size, windowState, stop };
    } catch (error) { await stop(); throw error; }
}

/**
 * The page area gets the exact size; the frame of the window comes on top of that. At a pixel ratio of 1.5 a window that is moved by one pixel can also grow by
 * one, and visualViewport shows the part of a pixel that innerWidth rounds away.
 */
async function sizeWindow(connection, page, targetId, width, height) {
    const { windowId } = await connection.send('Browser.getWindowForTarget', { targetId });
    let same = 0, outer;
    for (let i = 0; i < 20; i++) {
        const inner = await page.evaluate('[visualViewport.width, visualViewport.height]');
        if (inner[0] === width && inner[1] === height) { if (++same === 3) return; await sleep(300); continue; } // Edge may still change its title bar
        same = 0;
        const { bounds } = await connection.send('Browser.getWindowBounds', { windowId });
        outer = { width: Math.round(bounds.width + width - inner[0]), height: Math.round(bounds.height + height - inner[1]) };
        await connection.send('Browser.setWindowBounds', { windowId, bounds: { left: 0, top: 0, ...outer } });
        await sleep(300);
    }
    const inner = await page.evaluate('[innerWidth, innerHeight]');
    throw new Error(`The page area is ${inner.join(' x ')} and cannot become ${width} x ${height} on this screen.`);
}
