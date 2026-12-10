// Shared by package.mjs and publish-release.mjs (and tests/scripts/release.test.mjs).
import { spawnSync } from 'node:child_process';
import { createHash, createPrivateKey, createPublicKey, verify } from 'node:crypto';
import { existsSync, readFileSync } from 'node:fs';
import { join } from 'node:path';

export const sha256 = bytes => createHash('sha256').update(bytes).digest('hex');

// package.mjs records HEAD and `git status --porcelain` before and after the build: a commit, checkout
// or edit during the build would make the recorded commit/clean state describe different sources.
export function buildStateChange(before, after) {
  if (before.commit !== after.commit)
    return `HEAD moved during the build (${String(before.commit).slice(0, 12)} -> ${String(after.commit).slice(0, 12)}).`;
  if (before.status !== after.status) return 'the working tree changed during the build.';
  return null;
}

// The release private key: unencrypted PKCS#8 by default, or passphrase-encrypted when
// release-key.mjs ran with MURMUR_RELEASE_KEY_PASSPHRASE (then the same variable must be set here).
export function loadReleaseKey(path, passphrase = process.env.MURMUR_RELEASE_KEY_PASSPHRASE) {
  const pem = readFileSync(path);
  const encrypted = pem.includes('ENCRYPTED PRIVATE KEY');
  if (encrypted && !passphrase) throw new Error(`The release key at ${path} is encrypted. Set MURMUR_RELEASE_KEY_PASSPHRASE.`);
  return createPrivateKey(encrypted ? { key: pem, format: 'pem', passphrase } : { key: pem, format: 'pem' });
}

// ModulusBase64 / ExponentBase64 from src/App/Update/ReleaseKey.cs.
export function releaseKeyConstants(root) {
  const source = readFileSync(join(root, 'src', 'App', 'Update', 'ReleaseKey.cs'), 'utf8');
  const constant = name => (source.match(new RegExp(`${name}\\s*=\\s*"([^"]*)"`)) || [])[1] || '';
  return { modulus: constant('ModulusBase64'), exponent: constant('ExponentBase64') };
}

// Reads an exe's metadata without running it: the raw Murmur.VERSION resource (base64) and the
// ReleaseKey constants compiled into it, via the CLR's reflection-only loader in Windows PowerShell.
export function inspectExe(path) {
  const script = "$ErrorActionPreference='Stop'; $a=[Reflection.Assembly]::ReflectionOnlyLoad([IO.File]::ReadAllBytes($env:MURMUR_INSPECT_EXE));" +
    " $s=$a.GetManifestResourceStream('Murmur.VERSION'); $m=New-Object IO.MemoryStream; if ($s) { $s.CopyTo($m) };" +
    " $t=$a.GetType('Murmur.App.Update.ReleaseKey',$false); $f=[Reflection.BindingFlags]'NonPublic,Static';" +
    " $mod=''; $exp=''; if ($t) { $mod=$t.GetField('ModulusBase64',$f).GetRawConstantValue(); $exp=$t.GetField('ExponentBase64',$f).GetRawConstantValue() };" +
    " [pscustomobject]@{ hasVersion=[bool]$s; version=[Convert]::ToBase64String($m.ToArray()); modulus=$mod; exponent=$exp } | ConvertTo-Json -Compress";
  const result = spawnSync('powershell.exe', ['-NoProfile', '-NonInteractive', '-Command', script],
    { encoding: 'utf8', windowsHide: true, env: { ...process.env, MURMUR_INSPECT_EXE: path } });
  if (result.error) throw result.error;
  if (result.status !== 0) throw new Error(`could not read ${path} as a .NET executable: ${(result.stderr || result.stdout).trim()}`);
  const info = JSON.parse(result.stdout);
  return { version: info.hasVersion ? Buffer.from(info.version, 'base64') : null, modulus: info.modulus, exponent: info.exponent };
}

// SHA-256 of Murmur.exe inside the release zip.
export function zippedExeSha256(zip) {
  const script = "$ErrorActionPreference='Stop'; Add-Type -AssemblyName System.IO.Compression.FileSystem;" +
    " $z=[IO.Compression.ZipFile]::OpenRead($env:MURMUR_INSPECT_ZIP); try { $e=@($z.Entries | Where-Object { $_.FullName -ceq 'Murmur.exe' });" +
    " if ($e.Count -ne 1) { throw 'the zip must contain exactly one Murmur.exe' }; $s=$e[0].Open(); try { $h=[Security.Cryptography.SHA256]::Create().ComputeHash($s) } finally { $s.Dispose() };" +
    " -join ($h | ForEach-Object { $_.ToString('x2') }) } finally { $z.Dispose() }";
  const result = spawnSync('powershell.exe', ['-NoProfile', '-NonInteractive', '-Command', script],
    { encoding: 'utf8', windowsHide: true, env: { ...process.env, MURMUR_INSPECT_ZIP: zip } });
  if (result.error) throw result.error;
  if (result.status !== 0) throw new Error(`could not read Murmur.exe from ${zip}: ${(result.stderr || result.stdout).trim()}`);
  return result.stdout.trim();
}

export const buildRecordName = 'Murmur-build.json';

// Everything publish-release.mjs checks about the packaged files. Throws Error(reason) on the
// first problem; returns { manifest, files } when the release is consistent.
//   release: folder with the packaged files     versionText: VERSION's exact contents
//   head:    the commit being published         key: { modulus, exponent } from ReleaseKey.cs
export function verifyRelease({ release, versionText, head, key }) {
  const version = versionText.trim();
  const files = ['Murmur-Setup.exe', 'Murmur-Setup.exe.sha256', `Murmur-${version}-windows-x64.zip`, `Murmur-${version}-windows-x64.zip.sha256`,
    'Murmur-update.json', 'Murmur-update.json.sig'].map(name => join(release, name));
  for (const file of files) if (!existsSync(file)) throw new Error(`missing ${file}. Run node scripts/package.mjs first.`);
  const [setup, , zip] = files;
  const setupBytes = readFileSync(setup);

  // The manifest must describe exactly this Murmur-Setup.exe and this VERSION.
  const manifestBytes = readFileSync(join(release, 'Murmur-update.json'));
  const manifest = JSON.parse(manifestBytes.toString('utf8'));
  if (manifest.product !== 'Murmur' || manifest.version !== version || manifest.file !== 'Murmur-Setup.exe'
    || manifest.size !== setupBytes.length || manifest.sha256 !== sha256(setupBytes))
    throw new Error('Murmur-update.json does not match VERSION and Murmur-Setup.exe. Re-run node scripts/package.mjs.');
  for (const name of ['Murmur-Setup.exe', `Murmur-${version}-windows-x64.zip`]) {
    const listed = readFileSync(join(release, `${name}.sha256`), 'utf8').split(/\s+/)[0];
    if (listed !== sha256(readFileSync(join(release, name)))) throw new Error(`${name}.sha256 does not match ${name}.`);
  }
  if (zippedExeSha256(zip) !== sha256(setupBytes)) throw new Error('Murmur.exe in the zip is not the same build as Murmur-Setup.exe.');

  // The build: from this commit, of a clean tree, and this exact exe.
  const recordPath = join(release, buildRecordName);
  if (!existsSync(recordPath)) throw new Error(`missing ${recordPath}. Re-run node scripts/package.mjs.`);
  const record = JSON.parse(readFileSync(recordPath, 'utf8'));
  if (record.dirty !== false) throw new Error('the package was built from a working tree with uncommitted changes. Commit, then re-run node scripts/package.mjs.');
  if (record.commit !== head) throw new Error(`the package was built from ${String(record.commit).slice(0, 12)}, not HEAD ${head.slice(0, 12)}. Re-run node scripts/package.mjs.`);
  if (record.version !== version || record.setupSha256 !== sha256(setupBytes)) throw new Error('the build record does not match Murmur-Setup.exe. Re-run node scripts/package.mjs.');

  // What is compiled into the exe: VERSION and the release public key.
  if (!key.modulus || !key.exponent) throw new Error('src/App/Update/ReleaseKey.cs still has the placeholder key. Run node scripts/release-key.mjs and paste the public key.');
  if (key.exponent !== 'AQAB') throw new Error('the release key exponent in ReleaseKey.cs is not AQAB (65537).');
  const embedded = inspectExe(setup);
  if (!embedded.version || !embedded.version.equals(Buffer.from(versionText, 'utf8')))
    throw new Error('the Murmur.VERSION resource in Murmur-Setup.exe is not exactly VERSION.');
  if (embedded.modulus !== key.modulus || embedded.exponent !== key.exponent)
    throw new Error('the release public key compiled into Murmur-Setup.exe is not the one in ReleaseKey.cs.');

  // The signature must verify with that key.
  const toUrl = value => Buffer.from(value, 'base64').toString('base64url');
  const publicKey = createPublicKey({ key: { kty: 'RSA', n: toUrl(key.modulus), e: toUrl(key.exponent) }, format: 'jwk' });
  if (publicKey.asymmetricKeyDetails.modulusLength < 3072) throw new Error('the embedded public key is shorter than 3072 bits.');
  const signature = Buffer.from(readFileSync(join(release, 'Murmur-update.json.sig'), 'utf8').trim(), 'base64');
  if (!verify('sha256', manifestBytes, publicKey, signature)) throw new Error('Murmur-update.json.sig does not verify against the embedded public key.');
  return { manifest, files };
}
