// Inspect Git objects, including partial commits, without printing their contents.
import { createHash } from 'node:crypto';
import { spawnSync } from 'node:child_process';
import { lstatSync, readFileSync } from 'node:fs';
import { hostname, userInfo } from 'node:os';

const maxBuffer = 96 * 1024 * 1024;
const utf8 = new TextDecoder('utf-8', { fatal: true });
const id = /^[a-f0-9]{40}$/;
const zero = '0'.repeat(40);
const seen = new Set();
const texts = [];
let images = 0;
let findings = 0;

function git(args, input) {
  const result = spawnSync('git', ['--no-replace-objects', ...args], { input, maxBuffer });
  if (result.status !== 0) throw new Error('Git could not read the requested objects.');
  return result.stdout;
}

function report(label, rule, line = 0) {
  findings++;
  if (findings <= 50) console.error(JSON.stringify(label) + (line ? ':' + line : '') + ' [' + rule + ']');
}

// These are literal negative cases in the URL parser tests, not directory exclusions.
const examples = new Map([
  ['tests/RepoTracker.Core.Tests/SourceRulesTests.cs', ['https://user:' + 'secret' + '@GitHub.com/repo?token=' + 'secret']],
  ['tests/PortableMigration.Tests.ps1', ['\\\\' + 'network\\app.exe']],
  ['installer/RepoTracker.iss', ['GetFileAttributesW' + '@kernel32.dll']],
  ['tests/RepoTracker.IntegrationTests/RemoteTests.cs', [
    'https://user:' + 'secret@example.com/repo', 'https://example.com/repo?token=' + 'secret',
    'https://user:' + 'TOP_SECRET@example.com/repo?token=' + 'SECRET',
  ]],
]);
const rules = [
  ['home path', /(?:[A-Z]:)?\/(?:Users|home|Documents and Settings)\/[^/\s"'<>$%]+/i],
  ['private address', /(?<![\d.])(?:10\.\d{1,3}|192\.168|172\.(?:1[6-9]|2\d|3[01])|100\.(?:6[4-9]|[7-9]\d|1[01]\d|12[0-7])|169\.254)\.\d{1,3}\.\d{1,3}(?![\d.])/],
  ['internal host', /\b[\w.-]+\.(?:internal|corp|lan|ts\.net)\b|:\/\/[\w.-]+\.local\b/i],
  ['credentials in URL', /[a-z][a-z\d+.-]*:\/\/[^/\s@"'<>]+:[^/\s@"'<>]+@|[?&](?:access_token|token|key|sig|password|api[_-]?key)=[^&#\s"']+/i],
  ['credential', /(?:\b(?:password|passwd|secret|client[_-]?secret|api[_-]?key|access[_-]?token|auth[_-]?token|token|accountkey)\b["']?\s*[:=]\s*["']?[\w+./=-]{4,}|authorization\s*:\s*(?:basic|bearer)\s+\S+|-----BEGIN [A-Z ]*PRIVATE KEY-----)/i],
  ['personal email', /[\w.%+-]+@[\w.-]+\.[a-z]{2,}\b/i],
  ['phone number', /(?<!\d)(?:\+?86[- ]?)?1[3-9]\d{9}(?!\d)/],
  ['machine identifier', /\bS-1-5-21-\d+-\d+-\d+-\d+|\b(?:[a-f\d]{2}[:-]){5}[a-f\d]{2}\b/i],
  ['private notes', /用户(?:本轮)?(?:明确)?(?:回复|同意|确认|追加|选择)?“|本项目维护者(?:本机)|PID\s+\d{3,}|[0-9]+ 个仓库[和、][0-9]+ 个分组/],
];
const localNames = [hostname(), userInfo().username].filter(s => s.length >= 4 && !/^(runneradmin|runner|root|user|admin|administrator)$/i.test(s))
  .map(s => new RegExp('(?<![\\w-])' + s.replace(/[.*+?^$()|[\]\\]/g, '\\$&') + '(?![\\w-])', 'i'));

function classify(line, path) {
  for (const sample of examples.get(path) ?? []) line = line.replaceAll(sample, '');
  line = line.replace(/\bvar token = (?:entry\.Cancellation|active)!\.Token;/g, '');
  if (/(?:^|[\s"'=(])\\{2,4}[\w.-]+\\+[\w$.-]+/.test(line)) return 'network share';
  line = line.replace(/\b(?:git@(?:github\.com|gitlab\.com)|[\w.+-]+@(?:[\w.-]+\.)?example\.(?:com|invalid|org)|[\w.+-]+@users\.noreply\.github\.com|noreply@github\.com)\b(?![.-])/gi, '')
    .replace(/\\{1,2}/g, '/');
  if (localNames.some(pattern => pattern.test(line))) return 'local identity';
  if (line.toLowerCase().includes(process.cwd().replaceAll('\\', '/').toLowerCase() + '/')) return 'checkout path';
  for (const [drivePath] of line.matchAll(/(?<![a-z])[a-z]:\/(?!\/)[^\/:"' <>;,{}]*/gi)) {
    if (/^(?:[ce]:\/Projects|C:\/(?:BuildScratch|绝对路径)|E:\/RepoTrackerProfiles)$/i.test(drivePath)) continue;
    if (path.endsWith('/penpot-prototype.js') && /^(?:E:\/(?:Notes|Worktrees|Downloads)|D:\/Archive)$/.test(drivePath)) continue;
    if (path.startsWith('tests/') && /^(?:E:\/(?:App\.(?:exe|dll)|Different|Other|Repos?|Tests|bad|fixtures?|git|new|old|profiles?|root|另一配置|应用|用户)?|P:\/Jvaqbjf|R:\/Ercb(?:fvgbel)?)$/i.test(drivePath)) continue;
    return 'absolute path';
  }
  return rules.find(([, pattern]) => pattern.test(line))?.[0];
}

const denied = /(?:^|\/)(?:\.env(?!\.example$)(?:\..*)?|\.local|\.aws|\.ssh|\.codex|\.artifacts|publish|(?:id_rsa|id_ed25519)[^/]*|state\.json(?:\..*)?|(?:secrets|credentials|appsettings\.Development)\.json|[^/]+\.(?:pem|key|pfx|p12|snk|kdbx|bundle|log|bak|dmp|trx|binlog|local\.json|user\.json|publishsettings|pubxml\.user))(?:\/|$)/i;

function checkPath(path) {
  if (denied.test(path) || classify(path, '') || /[\x00-\x1f\x7f]|(?:gh[pousr]_|github_pat_|glpat-|sk-)[\w-]{16,}/.test(path)) {
    report('<redacted path>', 'private or unsafe filename');
    return false;
  }
  return true;
}

function scanText(label, text, path = '') {
  const lines = text.split(/\r\n?|\n/);
  for (const [i, line] of lines.entries()) {
    const rule = classify(line, path);
    if (rule) report(label, rule, i + 1);
  }
  texts.push({ label, text: lines.join('\n') + '\n', lines: lines.length });
}

function scanFile(path, bytes, rev = '') {
  if (!checkPath(path)) return;
  const label = rev + path;
  if ((path.endsWith('.png') && bytes.subarray(0, 8).toString('hex') === '89504e470d0a1a0a') ||
      (path.endsWith('.ico') && bytes.subarray(0, 4).toString('hex') === '00000100')) {
    images++;
    return;
  }
  if (bytes.includes(0)) return report(label, 'unexpected binary or encoding');
  let text;
  try { text = utf8.decode(bytes); } catch { return report(label, 'not UTF-8'); }
  scanText(label, text, path);
}

function scanTree(revision) {
  const files = revision ? ['ls-tree', '-rz', revision] : ['ls-files', '--stage', '-z'];
  const entries = [];
  for (const row of utf8.decode(git(files)).split('\0').filter(Boolean)) {
    const match = /^100(?:644|755) (?:blob )?([a-f0-9]{40})(?: 0)?\t(.+)$/s.exec(row);
    if (!match) throw new Error('Unmerged entry, symlink or submodule requires review.');
    const [, sha, path] = match;
    if (seen.has(row)) continue;
    seen.add(row);
    entries.push({ sha, path });
  }
  if (!entries.length) return;
  const batch = git(['cat-file', '--batch'], entries.map(e => e.sha + '\n').join(''));
  let offset = 0;
  for (const { sha, path } of entries) {
    const end = batch.indexOf(10, offset);
    const [actual, type, size] = batch.toString('ascii', offset, end).split(' ');
    if (actual !== sha || type !== 'blob' || !/^\d+$/.test(size)) throw new Error('Invalid Git object.');
    scanFile(path, batch.subarray(end + 1, end + 1 + Number(size)), revision ? revision.slice(0, 8) + ':' : '');
    offset = end + 2 + Number(size);
  }
  if (offset !== batch.length) throw new Error('Incomplete Git object stream.');
}

function scanRange(base, tip) {
  if (!id.test(tip) || !id.test(base) || git(['rev-parse', '--is-shallow-repository']).toString().trim() !== 'false')
    throw new Error('A full clone and valid object IDs are required.');
  if (git(['cat-file', '-t', tip]).toString().trim() === 'tag')
    scanText('tag', utf8.decode(git(['cat-file', 'tag', tip])));
  const range = base === zero ? tip : base + '..' + tip;
  for (const rev of git(['rev-list', range]).toString().trim().split('\n').filter(Boolean)) {
    scanText(rev.slice(0, 8) + ':commit', utf8.decode(git(['cat-file', 'commit', rev])));
    scanTree(rev);
  }
}

function scanSecrets() {
  if (!texts.length) return;
  let exe = 'gitleaks';
  if (process.platform === 'win32') {
    exe = '.local/privacy-tools/gitleaks.exe';
    const digest = createHash('sha256').update(readFileSync(exe)).digest('hex');
    if (digest !== '17157e2ee8b76fc8b1d8bee607a250e34b8a8023c8bc81822d4b5ee4d78fcb7c')
      throw new Error('Unexpected Gitleaks executable.');
  }
  const input = texts.map(entry => entry.text).join('');
  const result = spawnSync(exe, ['stdin', '--no-banner', '--redact=100', '--report-format=json', '--report-path=-'],
    { input, maxBuffer });
  if (![0, 1].includes(result.status)) throw new Error('Gitleaks unavailable or failed.');
  const matches = JSON.parse(result.stdout.toString());
  if (!Array.isArray(matches) || (result.status && !matches.length)) throw new Error('Invalid scan result.');
  for (const match of matches) {
    let line = match.StartLine, mapped = false;
    for (const entry of texts) {
      if (line <= entry.lines) { report(entry.label, 'Gitleaks', line); mapped = true; break; }
      line -= entry.lines;
    }
    if (!mapped) throw new Error('Unmapped finding.');
  }
}

function main([mode, a, b]) {
  if (mode === '--worktree') {
    const files = git(['ls-files', '--cached', '--others', '--exclude-standard', '-z']);
    for (const path of utf8.decode(files).split('\0').filter(Boolean)) {
      const stat = lstatSync(path, { throwIfNoEntry: false });
      if (!stat) continue; // tracked deletion
      if (!stat.isFile()) throw new Error('Unexpected file type.');
      scanFile(path, readFileSync(path));
    }
  } else if (mode === '--staged') {
    scanTree();
    for (const name of ['GIT_AUTHOR_IDENT', 'GIT_COMMITTER_IDENT'])
      scanText(name, utf8.decode(git(['var', name])));
  } else if (mode === '--message') {
    scanText('commit message', utf8.decode(readFileSync(a)));
  } else if (mode === '--range') {
    scanRange(a, b);
  } else if (mode === '--push') {
    for (const row of readFileSync(0, 'utf8').split(/\r?\n/).filter(Boolean)) {
      const [, tip, ref, base] = row.split(' ');
      if (tip === zero) continue;
      if (!checkPath(ref)) continue;
      scanRange(base, tip);
    }
  } else {
    throw new Error('Expected --worktree, --staged, --message FILE, --range BASE TIP or --push.');
  }
  scanSecrets();
  console.log('Privacy audit: %d text objects, %d images (manual review), %d findings.', texts.length, images, findings);
  if (findings) process.exitCode = 1;
}

try { main(process.argv.slice(2)); }
catch (error) {
  // Git errors, decoder errors and scan output can include private data.
  console.error('Privacy audit incomplete. Check tools, Git objects and input. ' + (error.constructor === Error && !error.code ? error.message : ''));
  process.exitCode = 2;
}
