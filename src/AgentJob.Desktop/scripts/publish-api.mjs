import { existsSync, mkdirSync, rmSync } from 'node:fs';
import path from 'node:path';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const project = path.resolve(root, '..', 'AgentJob.Api', 'AgentJob.Api.csproj');
const output = path.join(root, 'build', 'api');

if (!existsSync(project)) {
  console.error(`API project not found: ${project}`);
  process.exit(1);
}

rmSync(output, { recursive: true, force: true });
mkdirSync(output, { recursive: true });

console.log('Publishing AgentJob.Api for win-x64...');
const publish = spawnSync(
  'dotnet',
  [
    'publish',
    project,
    '-c',
    'Release',
    '-r',
    'win-x64',
    '--self-contained',
    'true',
    '-o',
    output,
    '--nologo',
    '-v:minimal',
  ],
  { stdio: 'inherit' },
);

if (publish.status !== 0) process.exit(publish.status ?? 1);
console.log(`API published to ${output}`);
