import assert from 'node:assert/strict';
import { execFileSync, spawnSync } from 'node:child_process';
import { copyFileSync, mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import test from 'node:test';

const script = resolve('tools/privacy.mjs');
const env = Object.fromEntries(Object.entries(process.env).filter(([key]) => !key.startsWith('GIT_')));
env.GIT_CONFIG_NOSYSTEM = '1';
env.GIT_CONFIG_GLOBAL = process.platform === 'win32' ? 'NUL' : '/dev/null';

test('audit Git objects and never print matched values', t => {
  const cwd = mkdtempSync(join(tmpdir(), 'privacy-test-'));
  t.after(() => rmSync(cwd, { recursive: true, force: true }));
  if (process.platform === 'win32') {
    const dir = '.local/privacy-tools';
    mkdirSync(join(cwd, dir), { recursive: true });
    copyFileSync(join(dir, 'gitleaks.exe'), join(cwd, dir, 'gitleaks.exe'));
  }
  const git = (...args) => execFileSync('git', args, { cwd, env, encoding: 'utf8' }).trim();
  const put = (path, value) => writeFileSync(join(cwd, path), value);
  const audit = (args, input) => spawnSync(process.execPath, [script, ...args], { cwd, env, input, encoding: 'utf8' });
  git('init', '-q');
  git('config', 'user.name', 'Contributor');
  git('config', 'user.email', 'contributor@users.noreply.github.com');
  const file = '记录.txt';
  put(file, 'SDK 10.0.201\n');
  git('add', file);
  const commit = () => git('commit-tree', git('write-tree'), '-m', 'fixture');
  const base = commit();
  const address = ['100', '68', '30', '17'].join('.');
  const personal = ['tester', 'invalid.test'].join('@');
  const secret = ['ghp', 'A1b2C3d4'.repeat(4) + 'QwEr'].join('_');
  const bad = [address, personal, secret, ['C:', 'Users', 'private-test', 'profile'].join('/'),
    'https://user:' + 'hidden' + '@host.invalid', 'password' + '=sample-value'];
  put(file, bad.join('\n'));
  assert.equal(audit(['--staged']).status, 0, 'an unstaged edit must not change the index');
  const result = audit(['--worktree']);
  assert.equal(result.status, 1);
  for (const rule of ['private address', 'personal email', 'Gitleaks', 'absolute path', 'credentials in URL', 'credential'])
    assert.ok(result.stderr.includes('[' + rule + ']'), rule);
  for (const value of bad) assert.ok(!result.stderr.includes(value) && !result.stdout.includes(value));
  git('add', file);
  const unsafe = git('commit-tree', git('write-tree'), '-p', base, '-m', 'temporary change');
  put(file, 'clean\n');
  assert.equal(audit(['--staged']).status, 1, 'a worktree fix must not mask a staged secret');
  git('add', file);
  const tip = git('commit-tree', git('write-tree'), '-p', unsafe, '-m', 'removed');
  assert.equal(audit(['--push'], 'HEAD ' + tip + ' refs/heads/main ' + base + '\n').status, 1);
  assert.equal(audit(['--range', unsafe, tip]).status, 0);
  put('message', personal);
  assert.equal(audit(['--message', 'message']).status, 1);
  put('message', 'safe');
  put('.env.local', 'local data');
  git('add', '-f', '.env.local');
  assert.equal(audit(['--staged']).status, 1);
  assert.equal(audit(['--range', 'missing', tip]).status, 2);
});
