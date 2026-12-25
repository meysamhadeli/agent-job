import { spawn } from 'node:child_process';
import { createRequire } from 'node:module';
import http from 'node:http';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const webDir = path.resolve(root, '..', 'AgentJob.Web');
const isWindows = process.platform === 'win32';
const npm = isWindows ? 'npm.cmd' : 'npm';
const viteUrl = 'http://localhost:5173';

const vite = spawn(npm, ['run', 'dev'], {
  cwd: webDir,
  stdio: 'inherit',
  shell: isWindows,
});

function waitFor(url, timeoutMs = 60000) {
  const deadline = Date.now() + timeoutMs;
  return new Promise((resolve, reject) => {
    const attempt = () => {
      const request = http.get(url, { timeout: 1000 }, (response) => {
        response.resume();
        resolve();
      });
      request.on('timeout', () => request.destroy());
      request.on('error', () => {
        if (Date.now() > deadline) reject(new Error(`Renderer dev server did not start at ${url}`));
        else setTimeout(attempt, 300);
      });
    };
    attempt();
  });
}

let electron;
const cleanup = () => {
  if (electron && !electron.killed) electron.kill();
  if (!vite.killed) vite.kill();
};

try {
  await waitFor(viteUrl);
  const require = createRequire(import.meta.url);
  const electronPath = require('electron');
  electron = spawn(electronPath, ['.'], {
    cwd: root,
    stdio: 'inherit',
    env: { ...process.env, VITE_DEV_SERVER_URL: viteUrl },
  });
  electron.on('exit', (code) => {
    cleanup();
    process.exit(code ?? 0);
  });
} catch (error) {
  console.error(error);
  cleanup();
  process.exit(1);
}

process.on('SIGINT', () => {
  cleanup();
  process.exit(0);
});
process.on('SIGTERM', () => {
  cleanup();
  process.exit(0);
});
