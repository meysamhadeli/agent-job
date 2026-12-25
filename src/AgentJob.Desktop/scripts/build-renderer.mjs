import { cpSync, existsSync, mkdirSync, rmSync } from 'node:fs';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const webDir = path.resolve(root, '..', 'AgentJob.Web');
const webDist = path.join(webDir, 'dist');
const target = path.join(root, 'build', 'renderer');

if (!existsSync(path.join(webDir, 'node_modules'))) {
  console.log('Installing renderer dependencies...');
  const install = spawnSync('npm', ['install'], { cwd: webDir, stdio: 'inherit', shell: process.platform === 'win32' });
  if (install.status !== 0) process.exit(install.status ?? 1);
}

const build = spawnSync('npm', ['run', 'build'], { cwd: webDir, stdio: 'inherit', shell: process.platform === 'win32' });
if (build.status !== 0) process.exit(build.status ?? 1);

rmSync(target, { recursive: true, force: true });
mkdirSync(target, { recursive: true });
cpSync(webDist, target, { recursive: true });
console.log(`Renderer copied to ${target}`);
