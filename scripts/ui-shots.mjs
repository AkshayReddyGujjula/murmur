// Builds and runs the off-screen UI screenshot harness: SettingsShots.cs for the
// Settings window, UiShots.cs for setup, dialogs, tray menu and recording pill.
//
//   node scripts/ui-shots.mjs [--settings [part]] [--out <folder>] [--scratch <folder>] [--overlay-only]
//
// The harness exe is compiled from the real app sources into a scratch folder
// under .test-output (never the installed Murmur), with
// TEMP/TMP pinned there too. Murmur keeps its data beside the exe in a `data`
// folder, so the scratch copy is fully isolated: it only ever sees the fake
// seeded history/stats/settings the harness writes. Nothing here launches
// build\Murmur.exe, touches %LOCALAPPDATA%\Murmur, opens the microphone, or
// sends input. Output PNGs + index.md land in
// .test-output/ui-shots by default. This tool is not shipped: scripts/package.mjs only copies
// Murmur.exe, Install.ps1 and README.txt into the release zip.
import { spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, readdirSync, rmSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..');
if (process.platform !== 'win32') throw new Error('The UI screenshot harness is Windows-only.');

const args = process.argv.slice(2);
let outDir = join(root, '.test-output', 'ui-shots');
let scratch = join(root, '.test-output', 'shots', 'ui');
let overlayOnly = false;
let settings = null; // --settings [part]: only the WPF Settings window
for (let i = 0; i < args.length; i++) {
  if (args[i] === '--out' && args[i + 1]) outDir = resolve(args[++i]);
  else if (args[i] === '--scratch' && args[i + 1]) scratch = resolve(args[++i]);
  else if (args[i] === '--overlay-only') overlayOnly = true;
  else if (args[i] === '--settings') settings = args[i + 1] && !args[i + 1].startsWith('--') ? [args[++i]] : [];
  else throw new Error('Usage: node scripts/ui-shots.mjs [--settings [part]] [--out <folder>] [--scratch <folder>] [--overlay-only]');
}
if (!/^d:[\\/]/i.test(scratch)) throw new Error(`Scratch folder must be on D: (got ${scratch}). C: is nearly full.`);
const tmpRoot = join(scratch, '..');
mkdirSync(tmpRoot, { recursive: true });
mkdirSync(scratch, { recursive: true });
mkdirSync(outDir, { recursive: true });

// RAM guard: refuse to start when the machine is already above 93% used.
const memProbe = spawnSync('powershell.exe', ['-NoProfile', '-NonInteractive', '-Command',
  '$os = Get-CimInstance Win32_OperatingSystem; [math]::Round((1 - $os.FreePhysicalMemory / $os.TotalVisibleMemorySize) * 100, 1)'],
  { encoding: 'utf8', windowsHide: true });
const usedPercent = Number((memProbe.stdout || '').trim());
if (Number.isFinite(usedPercent) && usedPercent > 93) {
  throw new Error(`Refusing to run: RAM is at ${usedPercent}% (limit 93%).`);
}
console.log(`RAM used: ${Number.isFinite(usedPercent) ? usedPercent + '%' : 'unknown'}`);

const compiler = join(process.env.WINDIR || 'C:\\Windows', 'Microsoft.NET', 'Framework64', 'v4.0.30319', 'csc.exe');
if (!existsSync(compiler)) throw new Error('Windows .NET Framework x64 compiler is required.');

function sources(folder) {
  if (!existsSync(join(root, folder))) return [];
  return readdirSync(join(root, folder), { withFileTypes: true }).flatMap(entry =>
    entry.isDirectory() ? sources(join(folder, entry.name)) : entry.name.endsWith('.cs') ? [join(folder, entry.name)] : []);
}
const winRefs = ['/reference:System.Windows.Forms.dll', '/reference:System.Drawing.dll', '/reference:System.Security.dll', '/reference:System.Web.Extensions.dll', '/reference:System.Management.dll',
  `/lib:${join(dirname(compiler), 'WPF')}`, ...['PresentationFramework', 'PresentationCore', 'WindowsBase', 'System.Xaml', 'UIAutomationTypes', 'UIAutomationProvider'].map(name => `/reference:${name}.dll`),
  `/resource:${join(root, 'src/App/SettingsUi/Styles.xaml')},Murmur.Styles`, `/resource:${join(root, 'src/App/SettingsUi/Texts.txt')},Murmur.Texts`];
const exe = join(scratch, 'UiShots.exe');
for (const stale of ['UiShots.exe', 'data']) rmSync(join(scratch, stale), { recursive: true, force: true });
mkdirSync(join(scratch, 'data', 'app'), { recursive: true });
const compileArgs = ['/nologo', '/platform:x64', '/codepage:65001', '/warnaserror+', '/optimize+', settings ? '/target:exe' : '/target:winexe',
  `/out:${exe}`, `/main:Murmur.UiShots.${settings ? 'SettingsShotProgram' : 'UiShotProgram'}`, ...winRefs,
  ...(existsSync(join(root, 'assets', 'murmur.ico')) ? [`/win32icon:${join(root, 'assets', 'murmur.ico')}`] : []),
  ...(existsSync(join(root, 'VERSION')) ? [`/resource:${join(root, 'VERSION')},Murmur.VERSION`] : []),
  ...[...sources('src/App'), settings ? 'tools/ui-shots/SettingsShots.cs' : 'tools/ui-shots/UiShots.cs'].map(file => join(root, file))];
const compiled = spawnSync(compiler, compileArgs, { cwd: root, stdio: 'inherit', windowsHide: true, shell: false });
if (compiled.error) throw compiled.error;
if (compiled.status !== 0) process.exit(compiled.status || 1);
console.log(`Built ${exe} (development harness only; not shipped).`);

const env = {
  ...process.env,
  TEMP: tmpRoot,
  TMP: tmpRoot,
  MURMUR_SETUP_ISOLATED: '1',
};
if (settings) {
  const shots = spawnSync(exe, [outDir, ...settings], { cwd: scratch, stdio: 'inherit', windowsHide: true, shell: false, env, timeout: 120000 });
  if (shots.error) throw shots.error;
  process.exit(shots.status || 0);
}
for (const name of readdirSync(outDir)) {
  if (/\.png$/i.test(name) || name === 'index.md' || name === 'harness.log') rmSync(join(outDir, name), { force: true });
}
const run = spawnSync(exe, overlayOnly ? [outDir, '--overlay-only'] : [outDir], { cwd: scratch, stdio: 'inherit', windowsHide: true, shell: false, env, timeout: 420000 });
if (run.error) throw run.error;
if (run.status !== 0) {
  console.error(`UiShots exited with ${run.status}. See ${join(outDir, 'harness.log')}`);
  process.exit(run.status || 1);
}
if (!existsSync(join(outDir, 'index.md'))) throw new Error(`No index.md was produced in ${outDir}.`);
const pngs = readdirSync(outDir).filter(name => name.endsWith('.png'));
console.log(`Done: ${pngs.length} PNGs + index.md in ${outDir}`);
console.log('Index:');
for (const name of pngs.sort()) console.log(`  ${name}`);
