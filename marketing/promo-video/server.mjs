// Serves the promo animation and saves what it records (video, frame sheets) into ./out.
// Local use only: it listens on 127.0.0.1.
import { createServer } from 'node:http';
import { readFile, writeFile, mkdir } from 'node:fs/promises';
import { extname, join, basename, dirname } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = dirname(fileURLToPath(import.meta.url));
const out = join(root, 'out');
const port = Number(process.env.PORT ?? 5410);
const types = { '.html': 'text/html; charset=utf-8', '.js': 'text/javascript', '.png': 'image/png', '.css': 'text/css', '.mp4': 'video/mp4', '.webm': 'video/webm' };

createServer(async (req, res) => {
  const url = new URL(req.url, `http://${req.headers.host}`);
  try {
    if (req.method === 'POST' && url.pathname === '/save') {
      // Only a plain file name, so nothing can be written outside ./out.
      const name = basename(url.searchParams.get('name') ?? '');
      if (!/^[\w.-]+\.(mp4|webm|png)$/.test(name)) { res.writeHead(400).end('bad name'); return; }
      const chunks = [];
      for await (const chunk of req) chunks.push(chunk);
      await mkdir(out, { recursive: true });
      const body = Buffer.concat(chunks);
      await writeFile(join(out, name), body);
      console.log(`saved out/${name} (${(body.length / 1048576).toFixed(1)} MB)`);
      res.writeHead(200, { 'content-type': 'text/plain' }).end(`saved ${name}`);
      return;
    }
    const inOut = url.pathname.startsWith('/out/');
    const file = url.pathname === '/' ? 'index.html' : basename(url.pathname);
    const body = await readFile(join(inOut ? out : root, file));
    res.writeHead(200, { 'content-type': types[extname(file)] ?? 'application/octet-stream', 'cache-control': 'no-store' }).end(body);
  } catch {
    res.writeHead(404).end('not found');
  }
}).listen(port, '127.0.0.1', () => console.log(`promo video on http://localhost:${port}`));
