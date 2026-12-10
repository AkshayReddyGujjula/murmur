// Publishes the packaged release to GitHub as tag v<VERSION>.
//
//   node scripts/package.mjs              (signed; needs MURMUR_RELEASE_KEY or the default key path)
//   node scripts/publish-release.mjs      (dry run: prints what it would do)
//   node scripts/publish-release.mjs --yes
//
// The orchestrator must ask the user before running it with --yes: it creates a public release.
// It refuses when the working tree is dirty, when the tag already exists (locally or on origin),
// when HEAD is not on origin, or when Murmur-update.json's signature doesn't verify against the
// public key embedded in src/App/Update/ReleaseKey.cs. It never pushes branches: the only thing
// it creates on GitHub is the release, whose tag gh creates at the HEAD commit (--target).
import { spawnSync } from 'node:child_process';
import { createHash, createPublicKey, verify } from 'node:crypto';
import { existsSync, readFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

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

const version = readFileSync(join(root, 'VERSION'), 'utf8').trim();
if (!/^\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$/.test(version)) fail('VERSION is not a release version.');
const tag = `v${version}`;
const prerelease = version.includes('-');

if (run('git', ['status', '--porcelain']).stdout.trim()) fail('the working tree has uncommitted changes.');
const head = run('git', ['rev-parse', 'HEAD']).stdout.trim();
if (run('git', ['rev-parse', '-q', '--verify', `refs/tags/${tag}`], true).status === 0) fail(`tag ${tag} already exists locally.`);
const remoteTag = run('git', ['ls-remote', '--tags', 'origin', `refs/tags/${tag}`], true);
if (remoteTag.status !== 0) fail('could not reach origin to check tags.');
if (remoteTag.stdout.trim()) fail(`tag ${tag} already exists on origin.`);
if (!run('git', ['branch', '-r', '--contains', head], true).stdout.trim())
  fail(`HEAD ${head.slice(0, 12)} is not on origin. Push the branch yourself first (this script never pushes branches).`);

const release = join(root, 'release');
const files = ['Murmur-Setup.exe', 'Murmur-Setup.exe.sha256', `Murmur-${version}-windows-x64.zip`, `Murmur-${version}-windows-x64.zip.sha256`,
  'Murmur-update.json', 'Murmur-update.json.sig'].map(name => join(release, name));
for (const file of files) if (!existsSync(file)) fail(`missing ${file}. Run node scripts/package.mjs first.`);

// The manifest must describe exactly this Murmur-Setup.exe and this VERSION.
const sha256 = file => createHash('sha256').update(readFileSync(file)).digest('hex');
const setup = files[0];
const manifestBytes = readFileSync(join(release, 'Murmur-update.json'));
const manifest = JSON.parse(manifestBytes.toString('utf8'));
if (manifest.product !== 'Murmur' || manifest.version !== version || manifest.file !== 'Murmur-Setup.exe'
  || manifest.size !== readFileSync(setup).length || manifest.sha256 !== sha256(setup))
  fail('Murmur-update.json does not match VERSION and Murmur-Setup.exe. Re-run node scripts/package.mjs.');
if (!readFileSync(setup).includes(Buffer.from(version, 'utf8'))) fail('Murmur-Setup.exe does not appear to embed this VERSION.');
for (const name of ['Murmur-Setup.exe', `Murmur-${version}-windows-x64.zip`]) {
  const listed = readFileSync(join(release, `${name}.sha256`), 'utf8').split(/\s+/)[0];
  if (listed !== sha256(join(release, name))) fail(`${name}.sha256 does not match ${name}.`);
}

// Verify the signature with the public key the app embeds.
const keySource = readFileSync(join(root, 'src', 'App', 'Update', 'ReleaseKey.cs'), 'utf8');
const constant = name => (keySource.match(new RegExp(`${name}\\s*=\\s*"([^"]*)"`)) || [])[1] || '';
const modulus = constant('ModulusBase64'), exponent = constant('ExponentBase64');
if (!modulus || !exponent) fail('src/App/Update/ReleaseKey.cs still has the placeholder key. Run node scripts/release-key.mjs and paste the public key.');
const toUrl = value => Buffer.from(value, 'base64').toString('base64url');
const publicKey = createPublicKey({ key: { kty: 'RSA', n: toUrl(modulus), e: toUrl(exponent) }, format: 'jwk' });
if (publicKey.asymmetricKeyDetails.modulusLength < 3072) fail('the embedded public key is shorter than 3072 bits.');
const signature = Buffer.from(readFileSync(join(release, 'Murmur-update.json.sig'), 'utf8').trim(), 'base64');
if (!verify('sha256', manifestBytes, publicKey, signature)) fail('Murmur-update.json.sig does not verify against the embedded public key.');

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
