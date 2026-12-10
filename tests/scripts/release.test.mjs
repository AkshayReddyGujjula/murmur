// Release tooling checks: scripts/release-key.mjs (folder locked before the key is written, links
// refused, optional passphrase) and scripts/release-lib.mjs verifyRelease (what publish-release.mjs
// requires). Uses throwaway keys and folders under the temp directory only; never the real key.
import { spawnSync } from 'node:child_process';
import { generateKeyPairSync, sign } from 'node:crypto';
import { cpSync, existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, symlinkSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { buildRecordName, buildStateChange, loadReleaseKey, sha256, verifyRelease } from '../../scripts/release-lib.mjs';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..', '..');
const work = mkdtempSync(join(tmpdir(), 'murmur-release-test-'));
const system32 = join(process.env.SystemRoot || 'C:\\Windows', 'System32');
let checks = 0;
function check(condition, name) {
  if (!condition) throw new Error(name);
  checks++;
}
function throws(action, pattern, name) {
  try { action(); } catch (error) {
    check(pattern.test(error.message), `${name} (message: ${error.message})`);
    return;
  }
  throw new Error(`${name} (did not throw)`);
}
function releaseKey(keyPath, extraEnv = {}) {
  return spawnSync(process.execPath, [join(root, 'scripts', 'release-key.mjs')],
    { encoding: 'utf8', windowsHide: true, env: { ...process.env, MURMUR_RELEASE_KEY: keyPath, MURMUR_RELEASE_KEY_PASSPHRASE: '', ...extraEnv } });
}
function acl(path) {
  const script = "$a=Get-Acl -LiteralPath $env:P; [pscustomobject]@{ p=$a.AreAccessRulesProtected; r=@($a.Access | ForEach-Object { $_.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value }) } | ConvertTo-Json -Compress";
  const out = spawnSync(join(system32, 'WindowsPowerShell', 'v1.0', 'powershell.exe'), ['-NoProfile', '-NonInteractive', '-Command', script],
    { encoding: 'utf8', windowsHide: true, env: { ...process.env, P: path } });
  const parsed = JSON.parse(out.stdout);
  return { protected: parsed.p, sids: [].concat(parsed.r) };
}

try {
  // ---- release-key.mjs ----
  const user = (spawnSync(join(system32, 'whoami.exe'), ['/user', '/fo', 'csv', '/nh'], { encoding: 'utf8', windowsHide: true }).stdout.match(/"(S-1-[0-9-]+)"\s*$/m) || [])[1];
  check(user, 'current user SID');
  const keyPath = join(work, 'key', 'release.pem');
  let result = releaseKey(keyPath);
  check(result.status === 0 && /ModulusBase64 = "/.test(result.stdout), `release-key succeeds (${result.stderr})`);
  const folderAcl = acl(dirname(keyPath));
  check(folderAcl.protected && folderAcl.sids.every(sid => sid === user || sid === 'S-1-5-18') && folderAcl.sids.includes(user),
    `key folder locked to the user and SYSTEM, nothing inherited (${JSON.stringify(folderAcl)})`);
  const fileAcl = acl(keyPath);
  check(fileAcl.sids.every(sid => sid === user || sid === 'S-1-5-18'), `key file only readable by the user and SYSTEM (${JSON.stringify(fileAcl)})`);
  const firstKey = readFileSync(keyPath);
  result = releaseKey(keyPath);
  check(result.status !== 0 && /Refusing to overwrite/.test(result.stderr) && readFileSync(keyPath).equals(firstKey), 'existing key never overwritten');

  const real = join(work, 'real-folder');
  mkdirSync(real);
  const linked = join(work, 'linked-folder');
  symlinkSync(real, linked, 'junction');
  result = releaseKey(join(linked, 'release.pem'));
  check(result.status !== 0 && /is a link/.test(result.stderr) && !/ModulusBase64/.test(result.stdout), 'a linked key folder is refused, no public key printed');
  check(!existsSync(join(real, 'release.pem')), 'no key written through the link');

  const encryptedPath = join(work, 'encrypted', 'release.pem');
  result = releaseKey(encryptedPath, { MURMUR_RELEASE_KEY_PASSPHRASE: 'correct horse' });
  check(result.status === 0 && readFileSync(encryptedPath, 'utf8').includes('ENCRYPTED PRIVATE KEY'), 'optional passphrase encrypts the key');
  throws(() => loadReleaseKey(encryptedPath, ''), /MURMUR_RELEASE_KEY_PASSPHRASE/, 'encrypted key needs the passphrase');
  throws(() => loadReleaseKey(encryptedPath, 'wrong'), /./, 'wrong passphrase refused');
  check(sign('sha256', Buffer.from('x'), loadReleaseKey(encryptedPath, 'correct horse')).length === 384, 'encrypted key signs with the passphrase');

  // ---- verifyRelease (publish-release.mjs) ----
  const privateKey = loadReleaseKey(keyPath, '');
  const jwk = privateKey.export({ format: 'jwk' });
  const key = { modulus: Buffer.from(jwk.n, 'base64url').toString('base64'), exponent: Buffer.from(jwk.e, 'base64url').toString('base64') };
  const otherJwk = generateKeyPairSync('rsa', { modulusLength: 3072 }).publicKey.export({ format: 'jwk' });
  const otherModulus = Buffer.from(otherJwk.n, 'base64url').toString('base64');
  const versionText = '0.2.0\r\n';
  const head = 'a'.repeat(40);
  const csc = join(process.env.WINDIR || 'C:\\Windows', 'Microsoft.NET', 'Framework64', 'v4.0.30319', 'csc.exe');

  let fixtures = 0;
  function exe(resourceText, modulus) {
    const id = `${fixtures++}`;
    const folder = join(work, `exe-${id}`);
    mkdirSync(folder);
    writeFileSync(join(folder, 'VERSION'), resourceText);
    writeFileSync(join(folder, 'Program.cs'), `namespace Murmur.App.Update { internal static class ReleaseKey {
      internal const string ModulusBase64 = "${modulus}"; internal const string ExponentBase64 = "AQAB"; } }
      static class P { static int Main() { return Murmur.App.Update.ReleaseKey.ModulusBase64.Length; } }`);
    const out = join(folder, 'Murmur.exe');
    const compiled = spawnSync(csc, ['/nologo', '/target:winexe', '/platform:x64', `/out:${out}`, `/resource:${join(folder, 'VERSION')},Murmur.VERSION`, join(folder, 'Program.cs')],
      { encoding: 'utf8', windowsHide: true });
    if (compiled.status !== 0) throw new Error(`fixture compile failed: ${compiled.stdout}`);
    return readFileSync(out);
  }
  const good = exe(versionText, key.modulus);

  // A complete, consistent release folder for `setup`; `zipped` is the exe placed in the zip.
  function stage(name, setup, { zipped = setup, record = {} } = {}) {
    const release = join(work, `release-${name}`);
    mkdirSync(release);
    writeFileSync(join(release, 'Murmur-Setup.exe'), setup);
    writeFileSync(join(release, 'Murmur-Setup.exe.sha256'), `${sha256(setup)}  Murmur-Setup.exe\n`);
    const staging = join(release, 'staging');
    mkdirSync(staging);
    writeFileSync(join(staging, 'Murmur.exe'), zipped);
    const zip = join(release, 'Murmur-0.2.0-windows-x64.zip');
    const zipped_ = spawnSync(join(system32, 'WindowsPowerShell', 'v1.0', 'powershell.exe'), ['-NoProfile', '-NonInteractive', '-Command',
      "Compress-Archive -LiteralPath $env:SRC -DestinationPath $env:ZIP -Force"], { windowsHide: true, env: { ...process.env, SRC: join(staging, 'Murmur.exe'), ZIP: zip } });
    if (zipped_.status !== 0) throw new Error('zip failed');
    rmSync(staging, { recursive: true });
    writeFileSync(zip + '.sha256', `${sha256(readFileSync(zip))}  Murmur-0.2.0-windows-x64.zip\n`);
    const manifest = Buffer.from(JSON.stringify({ product: 'Murmur', version: '0.2.0', file: 'Murmur-Setup.exe', size: setup.length, sha256: sha256(setup) }), 'utf8');
    writeFileSync(join(release, 'Murmur-update.json'), manifest);
    writeFileSync(join(release, 'Murmur-update.json.sig'), sign('sha256', manifest, privateKey).toString('base64') + '\n');
    writeFileSync(join(release, buildRecordName), JSON.stringify({ commit: head, dirty: false, version: '0.2.0', setupSha256: sha256(setup), ...record }));
    return release;
  }
  const verifyIn = (release, overrides = {}) => verifyRelease({ release, versionText, head, key, ...overrides });

  const ok = stage('ok', good);
  check(verifyIn(ok).manifest.sha256 === sha256(good), 'a consistent, fresh, signed release passes');
  throws(() => verifyIn(stage('zip', good, { zipped: Buffer.concat([good, Buffer.from([0])]) })), /zip/, 'zip with a different Murmur.exe refused');
  throws(() => verifyIn(stage('rc', exe('0.2.0-rc.1\r\n', key.modulus))), /Murmur\.VERSION/, 'embedded VERSION must equal VERSION exactly (no substring match)');
  throws(() => verifyIn(stage('nover', exe('', key.modulus))), /Murmur\.VERSION/, 'empty VERSION resource refused');
  throws(() => verifyIn(stage('otherkey', exe(versionText, otherModulus))), /public key compiled/, 'exe built with another release key refused');
  throws(() => verifyIn(stage('stale', good, { record: { commit: 'b'.repeat(40) } })), /not HEAD/, 'package built from another commit refused');
  throws(() => verifyIn(stage('dirty', good, { record: { dirty: true } })), /uncommitted/, 'package built from a dirty tree refused');
  throws(() => verifyIn(stage('record', good, { record: { setupSha256: '0'.repeat(64) } })), /build record/, 'build record for another exe refused');
  const norecord = stage('norecord', good);
  rmSync(join(norecord, buildRecordName));
  throws(() => verifyIn(norecord), /Murmur-build\.json/, 'missing build record refused');
  throws(() => verifyIn(ok, { key: { ...key, exponent: 'AQAC' } }), /AQAB/, 'exponent other than AQAB refused');
  throws(() => verifyIn(ok, { key: { ...key, modulus: otherModulus } }), /public key compiled/, 'ReleaseKey.cs changed after the build refused');
  const resigned = join(work, 'release-resigned');
  cpSync(ok, resigned, { recursive: true });
  writeFileSync(join(resigned, 'Murmur-update.json.sig'), sign('sha256', Buffer.from('other'), privateKey).toString('base64'));
  throws(() => verifyIn(resigned), /does not verify/, 'bad signature refused');

  // ---- package.mjs / publish-release.mjs source-state guards (regressions) ----
  const clean = { commit: 'a'.repeat(40), status: '' };
  check(buildStateChange(clean, { ...clean }) === null, 'unchanged source state packages');
  check(/HEAD moved/.test(buildStateChange(clean, { commit: 'b'.repeat(40), status: '' })), 'a commit during the build is refused');
  check(/working tree changed/.test(buildStateChange(clean, { commit: clean.commit, status: ' M src/App/Program.cs\n' })), 'an edit during the build is refused');
  check(/working tree changed/.test(buildStateChange(clean, { commit: clean.commit, status: null })), 'unreadable status after the build is refused');
  const packageSource = readFileSync(join(root, 'scripts', 'package.mjs'), 'utf8');
  check(packageSource.indexOf("'build.mjs'), 'build'") < packageSource.indexOf('buildStateChange(before, sourceState())'), 'package.mjs re-checks the source state after building');
  const publishSource = readFileSync(join(root, 'scripts', 'publish-release.mjs'), 'utf8');
  const fetchAt = publishSource.indexOf("['fetch', '--quiet', '--no-tags', 'origin']");
  check(fetchAt > 0 && fetchAt < publishSource.indexOf("['branch', '-r', '--contains', head]"), 'publish-release fetches origin before the HEAD-is-pushed check');

  console.log(`PASS: release-key ACL/link/passphrase and publish-release consistency checks (${checks} checks).`);
} catch (error) {
  console.error(`FAIL: ${error.message}`);
  process.exitCode = 1;
} finally {
  rmSync(work, { recursive: true, force: true });
}
