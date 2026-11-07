// Keeps the voice agent worker running on this PC, for the "Frontly voice agent" scheduled task that
// scripts/autostart.ps1 sets up to start at log-on:
//
//   node scripts/run-worker.ts
//
// Starts the worker, and starts it again 10 seconds after it ever exits. Everything it prints goes to
// logs/worker.log, which moves to worker.log.1 at a restart once it is over 10 MB. Its own process id is
// in logs/worker.pid, for `autostart.ps1 -Stop`; ending this process ends the worker with it.
//
// Node rather than PowerShell: Windows PowerShell takes up to a minute to start inside a scheduled task
// on this PC. Dev mode, not `start`: in production mode the worker takes no new calls while the machine
// is over 70% CPU, which a desktop in use reaches often enough to leave callers in silence.

import { spawn } from 'node:child_process';
import { appendFileSync, mkdirSync, renameSync, statSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { createInterface } from 'node:readline';
import { setTimeout as sleep } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';

const agentDir = fileURLToPath(new URL('..', import.meta.url));
const logDir = join(agentDir, 'logs');
const logFile = join(logDir, 'worker.log');

mkdirSync(logDir, { recursive: true });
writeFileSync(join(logDir, 'worker.pid'), String(process.pid));

// sv-SE formats local time as 2026-11-07 20:15:27.
const note = (line: string) => appendFileSync(logFile, `[${new Date().toLocaleString('sv-SE')}] ${line}\n`);

function rotate() {
  try {
    if (statSync(logFile).size > 10 * 1024 * 1024) renameSync(logFile, `${logFile}.1`);
  } catch {
    // No log yet.
  }
}

for (;;) {
  rotate();
  note('starting the worker');
  const worker = spawn(process.execPath, ['src/main.ts', 'dev'], {
    cwd: agentDir, // main.ts reads .env.local from the current folder.
    stdio: ['ignore', 'pipe', 'pipe'],
    // Debug output from dev mode is too much to keep for every call.
    env: { ...process.env, LOG_LEVEL: process.env.LOG_LEVEL || 'info' },
    windowsHide: true,
  });
  // The agents logger always colours its output; the colour codes would only clutter the file.
  for (const stream of [worker.stdout, worker.stderr]) {
    createInterface({ input: stream, crlfDelay: Infinity }).on('line', (line) =>
      appendFileSync(logFile, `${line.replace(/\x1b\[[0-9;]*m/g, '')}\n`),
    );
  }
  const ended = await new Promise<string>((resolve) => {
    worker.once('exit', (code, signal) => resolve(`code ${code ?? signal}`));
    worker.once('error', (error) => resolve(error.message));
  });
  note(`the worker exited (${ended}); starting it again in 10 seconds`);
  await sleep(10_000);
}
