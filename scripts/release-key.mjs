// Generates Murmur's update-signing key pair ONCE (RSA-3072).
//
//   node scripts/release-key.mjs
//
// The private key is written outside the repository, by default to
// D:\Murmur\release-key\murmur-release-private.pem (override with MURMUR_RELEASE_KEY).
// It refuses to overwrite an existing key, and restricts the new file's ACL to the current
// user with icacls (that file only). It prints the public key's modulus and exponent (base64)
// to paste into src/App/Update/ReleaseKey.cs. Back the private key up somewhere safe: losing it
// means installed copies can no longer verify future updates.
import { generateKeyPairSync } from 'node:crypto';
import { spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, writeFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';

const target = resolve(process.env.MURMUR_RELEASE_KEY || 'D:\\Murmur\\release-key\\murmur-release-private.pem');
if (existsSync(target)) throw new Error(`A release key already exists at ${target}. Refusing to overwrite it.`);

const { privateKey, publicKey } = generateKeyPairSync('rsa', { modulusLength: 3072, publicExponent: 0x10001 });
mkdirSync(dirname(target), { recursive: true });
writeFileSync(target, privateKey.export({ type: 'pkcs8', format: 'pem' }), { flag: 'wx', mode: 0o600 });

if (process.platform === 'win32') {
  const user = process.env.USERDOMAIN ? `${process.env.USERDOMAIN}\\${process.env.USERNAME}` : process.env.USERNAME;
  const acl = spawnSync('icacls', [target, '/inheritance:r', '/grant:r', `${user}:F`], { encoding: 'utf8', windowsHide: true });
  if (acl.error || acl.status !== 0) {
    console.error(`WARNING: could not restrict the key file's permissions: ${acl.error?.message || acl.stdout + acl.stderr}`);
    process.exitCode = 1;
  }
}

const jwk = publicKey.export({ format: 'jwk' });
const base64 = value => Buffer.from(value, 'base64url').toString('base64');
console.log(`Private key written to ${target} (readable only by you). Keep a backup; never commit it.`);
console.log('');
console.log('Paste these into src/App/Update/ReleaseKey.cs:');
console.log(`        internal const string ModulusBase64 = "${base64(jwk.n)}";`);
console.log(`        internal const string ExponentBase64 = "${base64(jwk.e)}";`);
console.log('');
console.log(publicKey.export({ type: 'spki', format: 'pem' }).trim());
