import { spawnSync } from 'node:child_process';
import { createHash, sign } from 'node:crypto';
import { existsSync, mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { buildRecordName, buildStateChange, loadReleaseKey } from './release-lib.mjs';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
const version = readFileSync(join(root, 'VERSION'), 'utf8').trim();
if (!/^\d+\.\d+\.\d+(?:-[a-z0-9.]+)?$/.test(version)) throw new Error('Invalid VERSION.');
if (process.platform !== 'win32') throw new Error('Build the Windows package on Windows.');
// Update manifests are signed with the release key (scripts/release-key.mjs). Without the key,
// packaging fails unless --unsigned is given (such a package must never be published). An encrypted
// key needs MURMUR_RELEASE_KEY_PASSPHRASE.
const options = process.argv.slice(2);
if (options.some(option => option !== '--unsigned')) throw new Error('Usage: node scripts/package.mjs [--unsigned]');
const unsigned = options.includes('--unsigned');
const keyPath = process.env.MURMUR_RELEASE_KEY || 'D:\\Murmur\\release-key\\murmur-release-private.pem';
if (!unsigned && !existsSync(keyPath)) throw new Error(`Release key not found at ${keyPath}. Set MURMUR_RELEASE_KEY, or pass --unsigned for a local test package.`);
const releaseKey = unsigned ? null : loadReleaseKey(keyPath);
// Recorded before building so publish-release.mjs can require a clean build of exactly HEAD, and
// again after it: a commit, checkout or edit during the build fails the package.
const git = list => spawnSync('git', list, { cwd: root, encoding: 'utf8', windowsHide: true });
function sourceState() {
  const head = git(['rev-parse', 'HEAD']);
  const status = git(['status', '--porcelain']);
  return { commit: head.status === 0 ? head.stdout.trim() : null, status: status.status === 0 ? status.stdout : null };
}
const before = sourceState();
const buildCommit = before.commit;
const buildDirty = before.status === null || before.status.trim() !== '';
const build = spawnSync(process.execPath, [join(root, 'scripts', 'build.mjs'), 'build'], { cwd: root, stdio: 'inherit', windowsHide: true });
if (build.error) throw build.error;
if (build.status !== 0) process.exit(build.status || 1);
const changed = buildStateChange(before, sourceState());
if (changed) { console.error(`Refusing to package: ${changed} Build again.`); process.exit(1); }

const releaseDirectory = join(root, 'release');
const staging = join(releaseDirectory, `staging-${version}-${Date.now()}`);
mkdirSync(staging, { recursive: true });
writeFileSync(join(staging, 'Murmur.exe'), readFileSync(join(root, 'build', 'Murmur.exe')));
writeFileSync(join(staging, 'Install.ps1'), readFileSync(join(root, 'scripts', 'install-release.ps1')));
writeFileSync(join(staging, 'README.txt'), `Murmur ${version} | Windows x64 beta

Ctrl+Space. Speak. Ctrl+Space. Your words are copied.

The easiest download is Murmur-Setup.exe from the releases page below. It is the
same app as Murmur.exe in this ZIP.

WHAT YOU NEED
Windows 10 or 11 (64-bit), a microphone, internet access, and a Claude.ai account.
Voice dictation needs a Claude.ai account sign-in; an API key alone does not work.
Murmur uses Claude Code. If it is missing, Murmur offers to install it for you
(expected at %USERPROFILE%\\.local\\bin\\claude.exe).

INSTALL
1. Extract this entire ZIP to a folder.
2. Double-click Murmur.exe. If Windows says "Windows protected your PC",
   click More info, then Run anyway. Murmur is unsigned beta software.
   Murmur copies itself to %LOCALAPPDATA%\\Murmur, adds a Start menu shortcut
   and starts. No administrator access is needed.
3. If asked, choose Install Claude Code (or Not now, then later use
   Install Claude Code... in the tray menu). Then sign in to your Claude.ai
   account in the browser that opens. If the browser shows a code, copy it,
   click the small Murmur sign-in window, right-click to paste, press Enter.
   The window closes and Murmur says "You're all set!". This is Murmur's own
   sign-in.
4. Click a text field, press Ctrl+Space, wait for the bars, and speak.
   Press Ctrl+Space again to finish. Ctrl+V pastes the result.
   Turn on Auto paste in the tray menu to paste automatically. Esc cancels.

Alternative: open PowerShell in the extracted folder and run
   .\\Install.ps1 -Launch

Murmur checks GitHub for new versions and asks before installing a signed update
(tray menu > Update Murmur...). To update by hand, quit Murmur and run the newer download.
Updates preserve existing Murmur data and sign-in. Fresh installs store data
under %LOCALAPPDATA%\\Murmur\\data. This ZIP contains no account or transcript data.

If Murmur says Claude needs one-time setup, open the tray menu > Account >
Run Claude first-time setup. Answer its questions; for the folder question
choose "Yes, I trust this folder" (press Down, then Enter). When the window
shows an empty box to type in, just close it.

PRIVACY AND LIMITS
Claude Code transcribes audio through Anthropic, not locally. Murmur uses its own
Claude profile. It never submits the transcript as an agent prompt or presses Enter.
It writes the result to the Windows clipboard. Recent history is encrypted for
your Windows user. No transcript text is written to Murmur's log.
The animated waveform is a visual meter; it does not change recognition quality.
Long recordings and end-to-end latency are not guaranteed. Claude CLI changes can
affect compatibility. Windows can block automatic paste into elevated applications.

SOURCE, HELP AND UPDATES
https://github.com/AkshayReddyGujjula/murmur
https://github.com/AkshayReddyGujjula/murmur/releases
`);
const files = ['Murmur.exe', 'Install.ps1', 'README.txt'];
const digest = file => createHash('sha256').update(readFileSync(file)).digest('hex');
writeFileSync(join(staging, 'SHA256SUMS.txt'), files.map(name => `${digest(join(staging, name))}  ${name}`).join('\n') + '\n');
files.push('SHA256SUMS.txt');
const archive = join(releaseDirectory, `Murmur-${version}-windows-x64.zip`);
const zipped = spawnSync('powershell.exe', ['-NoProfile', '-NonInteractive', '-Command',
  "$ErrorActionPreference='Stop'; $files='Murmur.exe','Install.ps1','README.txt','SHA256SUMS.txt' | ForEach-Object { Join-Path $env:MURMUR_PACKAGE_STAGING $_ }; Compress-Archive -LiteralPath $files -DestinationPath $env:MURMUR_PACKAGE_ARCHIVE -CompressionLevel Optimal -Force"], {
  windowsHide: true, stdio: 'inherit', env: { ...process.env, MURMUR_PACKAGE_STAGING: staging, MURMUR_PACKAGE_ARCHIVE: archive },
});
if (zipped.error) throw zipped.error;
if (zipped.status !== 0) process.exit(zipped.status || 1);
writeFileSync(archive + '.sha256', `${digest(archive)}  ${archive.split(/[\\/]/).pop()}\n`);
const setup = join(releaseDirectory, 'Murmur-Setup.exe');
writeFileSync(setup, readFileSync(join(root, 'build', 'Murmur.exe')));
writeFileSync(setup + '.sha256', `${digest(setup)}  Murmur-Setup.exe\n`);
// Murmur-update.json: the exact bytes that are signed (RSA PKCS#1 v1.5, SHA-256) and verified by the app.
const manifest = Buffer.from(JSON.stringify({ product: 'Murmur', version, file: 'Murmur-Setup.exe', size: readFileSync(setup).length, sha256: digest(setup) }), 'utf8');
const manifestPath = join(releaseDirectory, 'Murmur-update.json');
writeFileSync(manifestPath, manifest);
writeFileSync(join(releaseDirectory, buildRecordName), JSON.stringify({ commit: buildCommit, dirty: buildDirty, version, setupSha256: digest(setup) }, null, 2) + '\n');
if (buildDirty) console.warn('The working tree has uncommitted changes: publish-release.mjs will refuse this package.');
if (releaseKey) writeFileSync(manifestPath + '.sig', sign('sha256', manifest, releaseKey).toString('base64') + '\n');
else {
  rmSync(manifestPath + '.sig', { force: true });
  console.warn('UNSIGNED package: Murmur-update.json has no signature. Never publish it.');
}
console.log(`Packaged ${archive}, ${setup} and ${manifestPath}${releaseKey ? ' (signed)' : ''}. Only the executable, installer, readme, checksums and update manifest are included.`);
