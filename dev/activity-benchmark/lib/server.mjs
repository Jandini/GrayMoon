// Static files on 127.0.0.1 for the benchmark page. The isolation headers give performance.now() its fine resolution (5 us, not 100 us).
import { createServer } from 'node:http';
import { readFile } from 'node:fs/promises';
import { extname, join, normalize, sep } from 'node:path';

const TYPES = { '.html': 'text/html; charset=utf-8', '.js': 'text/javascript; charset=utf-8', '.css': 'text/css; charset=utf-8', '.json': 'application/json', '.woff2': 'font/woff2' };

/** roots: { '/page/': folder, ... }. `answer`, when given, is asked first: what it returns for an address is sent as JSON, undefined is left to the files. */
export function startServer(roots, answer = () => undefined) {
    const server = createServer(async (request, response) => {
        const headers = { 'Cross-Origin-Opener-Policy': 'same-origin', 'Cross-Origin-Embedder-Policy': 'require-corp', 'Cache-Control': 'no-store' };
        const url = new URL(request.url, 'http://127.0.0.1'), path = decodeURIComponent(url.pathname), made = answer(url);
        if (made !== undefined) { const body = JSON.stringify(made); response.writeHead(200, { ...headers, 'Content-Type': TYPES['.json'], 'Content-Length': Buffer.byteLength(body) }); response.end(body); return; }
        const prefix = Object.keys(roots).find(p => path.startsWith(p));
        const file = prefix && normalize(join(roots[prefix], path.slice(prefix.length)));
        if (!file || !file.startsWith(normalize(roots[prefix]) + sep)) { response.writeHead(404, headers); response.end(); return; }
        try {
            const body = await readFile(file);
            response.writeHead(200, { ...headers, 'Content-Type': TYPES[extname(file)] ?? 'application/octet-stream', 'Content-Length': body.length });
            response.end(body);
        } catch { response.writeHead(404, headers); response.end(); }
    });
    return new Promise((resolve, reject) => {
        server.on('error', reject);
        server.listen(0, '127.0.0.1', () => resolve({ port: server.address().port, close: () => { server.closeAllConnections(); server.close(); } }));
    });
}
