// Generates Murmur's update-signing key pair ONCE (RSA-3072).
//
//   node scripts/release-key.mjs
//
// The private key is written outside the repository, by default to
// D:\Murmur\release-key\murmur-release-private.pem (override with MURMUR_RELEASE_KEY). It refuses to
// overwrite an existing key. BEFORE writing the key it locks the key's folder to the current user and
// SYSTEM (icacls: inheritance removed, so e.g. "Authenticated Users" from D:\ no longer applies) and
// reads the ACL back; it refuses a folder that is a link. It then writes the key and checks the
// file's ACL too. If any step fails the key is deleted and no public key is printed.
//
// Optional: set MURMUR_RELEASE_KEY_PASSPHRASE to write a passphrase-encrypted PKCS#8 key
// (AES-256-CBC). package.mjs then needs the same variable. Trade-off: the encrypted key is safe in
// backups and against processes running as other users, but a passphrase kept in an environment
// variable is readable by your own processes, and a lost passphrase means a lost key. The default
// stays unencrypted, protected by the folder ACL only.
//
// It prints the public key's modulus and exponent (base64) to paste into
// src/App/Update/ReleaseKey.cs. Back the private key up somewhere safe: losing it means installed
// copies can no longer verify future updates.
import { generateKeyPairSync } from 'node:crypto';
import { spawnSync } from 'node:child_process';
import { existsSync, lstatSync, mkdirSync, rmSync, writeFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';

const SYSTEM = 'S-1-5-18';
const FULL_CONTROL = 0x1F01FF;
// Absolute paths: a shell's PATH may put other tools named whoami/icacls first.
const system32 = join(process.env.SystemRoot || 'C:\\Windows', 'System32');
const WHOAMI = join(system32, 'whoami.exe'), ICACLS = join(system32, 'icacls.exe');
const POWERSHELL = join(system32, 'WindowsPowerShell', 'v1.0', 'powershell.exe');

function abort(message) {
  console.error(`release-key: ${message}`);
  process.exit(1);
}

function run(exe, args, env = process.env) {
  const result = spawnSync(exe, args, { encoding: 'utf8', windowsHide: true, env });
  if (result.error) throw result.error;
  if (result.status !== 0) throw new Error(`${exe} ${args.join(' ')} failed: ${(result.stderr || result.stdout).trim()}`);
  return result.stdout;
}

function currentUserSid() {
  const sid = (run(WHOAMI, ['/user', '/fo', 'csv', '/nh']).trim().match(/"(S-1-[0-9-]+)"\s*$/) || [])[1];
  if (!sid) throw new Error('could not read the current user SID.');
  return sid;
}

// { protected, rules: [{ sid, rights, allow }] } read back with Get-Acl (SIDs, not names).
function readAcl(path) {
  const script = "$ErrorActionPreference='Stop'; $a=Get-Acl -LiteralPath $env:MURMUR_ACL_PATH;" +
    " [pscustomobject]@{ protected=$a.AreAccessRulesProtected; rules=@($a.Access | ForEach-Object { [pscustomobject]@{" +
    " sid=$_.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value; rights=[int]$_.FileSystemRights;" +
    " allow=($_.AccessControlType -eq 'Allow') } }) } | ConvertTo-Json -Compress -Depth 4";
  const acl = JSON.parse(run(POWERSHELL, ['-NoProfile', '-NonInteractive', '-Command', script], { ...process.env, MURMUR_ACL_PATH: path }));
  return { protected: acl.protected === true, rules: [].concat(acl.rules || []) };
}

// Only Allow rules for the user and SYSTEM, the user with full control; the folder must not
// inherit anything from its parent.
function checkAcl(path, userSid, mustBeProtected) {
  const acl = readAcl(path);
  if (mustBeProtected && !acl.protected) throw new Error(`${path} still inherits permissions from its parent.`);
  for (const rule of acl.rules)
    if (!rule.allow || (rule.sid !== userSid && rule.sid !== SYSTEM)) throw new Error(`${path} still grants access to ${rule.sid}.`);
  if (!acl.rules.some(rule => rule.sid === userSid && (rule.rights & FULL_CONTROL) === FULL_CONTROL))
    throw new Error(`${path} does not give the current user full control.`);
}

const target = resolve(process.env.MURMUR_RELEASE_KEY || 'D:\\Murmur\\release-key\\murmur-release-private.pem');
const folder = dirname(target);
const passphrase = process.env.MURMUR_RELEASE_KEY_PASSPHRASE || '';
if (process.platform !== 'win32') abort('run this on Windows (the key folder is locked with icacls).');
if (existsSync(target)) abort(`a release key already exists at ${target}. Refusing to overwrite it.`);

let written = false;
try {
  mkdirSync(folder, { recursive: true });
  if (lstatSync(folder).isSymbolicLink()) throw new Error(`${folder} is a link (junction or symlink). Use a real folder.`);
  const user = currentUserSid();
  run(ICACLS, [folder, '/reset']);
  run(ICACLS, [folder, '/inheritance:r', '/grant:r', `*${user}:(OI)(CI)F`, `*${SYSTEM}:(OI)(CI)F`]);
  checkAcl(folder, user, true);

  const { privateKey, publicKey } = generateKeyPairSync('rsa', { modulusLength: 3072, publicExponent: 0x10001 });
  const pem = privateKey.export(passphrase
    ? { type: 'pkcs8', format: 'pem', cipher: 'aes-256-cbc', passphrase }
    : { type: 'pkcs8', format: 'pem' });
  writeFileSync(target, pem, { flag: 'wx' });
  written = true;
  if (lstatSync(target).isSymbolicLink()) throw new Error(`${target} is a link.`);
  checkAcl(target, user, false);

  const jwk = publicKey.export({ format: 'jwk' });
  const base64 = value => Buffer.from(value, 'base64url').toString('base64');
  console.log(`Private key written to ${target}${passphrase ? ' (encrypted with MURMUR_RELEASE_KEY_PASSPHRASE)' : ''}.`);
  console.log(`Its folder is readable only by you and SYSTEM. Keep a backup; never commit it.`);
  console.log('');
  console.log('Paste these into src/App/Update/ReleaseKey.cs:');
  console.log(`        internal const string ModulusBase64 = "${base64(jwk.n)}";`);
  console.log(`        internal const string ExponentBase64 = "${base64(jwk.e)}";`);
  console.log('');
  console.log(publicKey.export({ type: 'spki', format: 'pem' }).trim());
} catch (error) {
  if (written) rmSync(target, { force: true });
  abort(`${error.message}${written ? ' The new key was deleted.' : ''} No key was kept.`);
}
