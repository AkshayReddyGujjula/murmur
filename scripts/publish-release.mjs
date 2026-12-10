// Publishes the packaged release to GitHub as tag v<VERSION>.
//
//   node scripts/package.mjs              (signed; needs MURMUR_RELEASE_KEY or the default key path)
//   node scripts/publish-release.mjs      (dry run: prints what it would do)
//   node scripts/publish-release.mjs --yes
//
// The orchestrator must ask the user before running it with --yes: it creates a public release.
// It refuses when the working tree is dirty, when the tag already exists (locally or on origin),
// when HEAD is not on origin, or when the packaged files are not one consistent, fresh build
// (scripts/release-lib.mjs verifyRelease): the manifest, checksums and zip must all describe the
// same Murmur-Setup.exe, built by package.mjs from a clean tree at HEAD, with VERSION and the
// ReleaseKey.cs public key (exponent AQAB) compiled in, and the signature must verify against that
// key. It never pushes branches: the only thing it creates on GitHub is the release, whose tag gh
// creates at the HEAD commit (--target).
import { spawnSync } from 'node:child_process';
import { readFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { releaseKeyConstants, verifyRelease } from './release-lib.mjs';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const args = process.argv.slice(2);
if (args.some(arg => arg !== '--yes')) throw new Error('Usage: node scripts/publish-release.mjs [--yes]');
const confirmed = args.includes('--yes');

function run(exe, list, allowFailure = false) {
  const result = spawnSync(exe, list, { cwd: root, encoding: 'utf8', windowsHide: true });
  if (result.error) throw result.error;
  if (result.status !== 0 && !allowFailure) throw new Error(`${exe} ${list.join(' ')} failed: ${(result.stderr || result.stdout).trim()}`);
  return result;
}
function fail(message) { console.error(`Refusing to publish: ${message}`); process.exit(1); }

const versionText = readFileSync(join(root, 'VERSION'), 'utf8');
const version = versionText.trim();
if (!/^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$/.test(version)) fail('VERSION is not a release version.');
const tag = `v${version}`;
const prerelease = version.includes('-');

if (run('git', ['status', '--porcelain']).stdout.trim()) fail('the working tree has uncommitted changes.');
const head = run('git', ['rev-parse', 'HEAD']).stdout.trim();
if (run('git', ['rev-parse', '-q', '--verify', `refs/tags/${tag}`], true).status === 0) fail(`tag ${tag} already exists locally.`);
const remoteTag = run('git', ['ls-remote', '--tags', 'origin', `refs/tags/${tag}`], true);
if (remoteTag.status !== 0) fail('could not reach origin to check tags.');
if (remoteTag.stdout.trim()) fail(`tag ${tag} already exists on origin.`);
// Remote-tracking refs can be stale (or ahead of a force-pushed origin): refresh them first.
if (run('git', ['fetch', '--quiet', '--no-tags', 'origin'], true).status !== 0) fail('could not fetch origin to check that HEAD is pushed.');
if (!run('git', ['branch', '-r', '--contains', head], true).stdout.trim())
  fail(`HEAD ${head.slice(0, 12)} is not on origin. Push the branch yourself first (this script never pushes branches).`);

let checked;
try {
  checked = verifyRelease({ release: join(root, 'release'), versionText, head, key: releaseKeyConstants(root) });
} catch (error) {
  fail(error.message);
}
const { manifest, files } = checked;

const ghArgs = ['release', 'create', tag, ...files, '--target', head, '--title', `Murmur ${version}`, '--generate-notes',
  prerelease ? '--prerelease' : '--latest'];
console.log(`Release ${tag} (${prerelease ? 'prerelease' : 'stable, marked latest'}) at ${head}`);
for (const file of files) console.log(`  ${file.split(/[\\/]/).pop()}  ${readFileSync(file).length} bytes`);
console.log(`Signature verified against the embedded public key. Manifest sha256 ${manifest.sha256}.`);
if (!confirmed) {
  console.log(`\nDry run. Nothing was created. To publish: node scripts/publish-release.mjs --yes\n  gh ${ghArgs.map(a => (a.includes(' ') ? `"${a}"` : a)).join(' ')}`);
  process.exit(0);
}
run('gh', ['--version']);
const created = spawnSync('gh', ghArgs, { cwd: root, stdio: 'inherit', windowsHide: true });
if (created.error) throw created.error;
if (created.status !== 0) process.exit(created.status || 1);
console.log(`Published ${tag}. Installed copies will offer it on their next check.`);
