using System;
using System.CodeDom.Compiler;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.CSharp;
using Murmur.App;
using Murmur.App.Settings;
using Murmur.App.Update;

namespace Murmur.Tests.App
{
    // Everything happens in a temp folder. gh and Murmur.exe are copies of this test program, which
    // plays the part its file name says. No network, real gh, tray, registry or installed copy.
    internal static class UpdateTests
    {
        private static int checks;
        private static string temp;
        private static byte[] release040, release050;

        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

        private static void Check(bool condition, string name)
        {
            if (!condition) throw new Exception(name);
            checks++;
        }

        [STAThread]
        public static int Main(string[] args)
        {
            string self = Path.GetFileName(Assembly.GetExecutingAssembly().Location);
            if (self == "gh.exe") return PlayGh(args);
            if (self.StartsWith("Murmur", StringComparison.Ordinal)) return PlayMurmur(args);
            try
            {
                temp = Path.Combine(Path.GetTempPath(), "murmur update tests " + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(temp);
                release040 = BuildRelease("0.4.0");
                release050 = BuildRelease("0.5.0");
                CheckVersions();
                CheckFindGh();
                CheckGhProcess();
                CheckLookup();
                CheckDownload();
                CheckClick();
                CheckDoubleClick();
                CheckBusy();
                CheckSwapFailures();
                CheckKilled();
                CheckNothingStartsDuringSwap();
                CheckSwapWhileRunning();
                CheckRestart();
                CheckDaily();
                CheckState();
                CheckCloseSettings();
                CheckArguments();
                CheckTrayStart();
                CheckMessage();
                CheckAboutPane();
                try { Directory.Delete(temp, true); } catch (Exception) { }
                Console.WriteLine("PASS: Update versions, gh, downloads, the click, busy states, swap and rollback, restart, daily check and Settings (" + checks + " checks).");
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("FAIL: " + error.Message + (error is NullReferenceException ? error.StackTrace : ""));
                return 1;
            }
        }

        // ---- The parts this program plays ----

        private static int PlayGh(string[] args)
        {
            switch (Environment.GetEnvironmentVariable("MURMUR_TEST_GH"))
            {
                case "echo":
                    Console.Out.Write(String.Join("|", args) + "\n" + Environment.GetEnvironmentVariable("GH_PROMPT_DISABLED") + Environment.GetEnvironmentVariable("GH_NO_UPDATE_NOTIFIER")
                        + Environment.GetEnvironmentVariable("GH_TELEMETRY") + Environment.GetEnvironmentVariable("GH_DEBUG") + (OnlyMark(Console.OpenStandardInput()) ? " no input" : ""));
                    return 0;
                case "utf8": // gh writes UTF-8, whatever the console uses
                    byte[] text = new UTF8Encoding(false).GetBytes("caf\u00e9 \u2192 \u65e5");
                    using (Stream raw = Console.OpenStandardOutput()) raw.Write(text, 0, text.Length);
                    return 0;
                case "flood":
                    Console.Error.Write(new string('e', 400000));
                    Console.Out.Write(new string('o', 400000));
                    return 3;
                case "warn": // warnings go to stderr and must not hide the answer on stdout
                    Console.Error.Write("warning: something odd happened\n");
                    Console.Out.Write("v0.4.0\n");
                    return 0;
                case "notice": // gh's own "a new version of gh" notice, on stderr
                    Console.Error.Write("A new version of gh is available: v2.99.0\nTo upgrade, run: gh upgrade\n");
                    Console.Out.Write("v0.4.0\n");
                    return 0;
                case "ansi": // a gh that colours its answer anyway
                    Console.Out.Write("\u001b[32mv0.4.0\u001b[0m\n");
                    return 0;
                case "hang":
                    Thread.Sleep(60000);
                    return 0;
                default: return 9;
            }
        }

        // Nothing, or only the byte order mark .NET sends when the console uses UTF-8.
        private static bool OnlyMark(Stream input)
        {
            MemoryStream all = new MemoryStream();
            input.CopyTo(all);
            return all.Length == 0 || BitConverter.ToString(all.ToArray()) == "EF-BB-BF";
        }

        private static int PlayMurmur(string[] args)
        {
            string folder = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
            if (args.Length == 1 && args[0] == "hold") { Thread.Sleep(60000); return 0; }
            File.AppendAllText(Path.Combine(folder, "started.txt"), String.Join(" ", args) + "\n");
            if (args.Length != 1 || args[0] != StartupArguments.UpdatedSwitch) return 0;
            string part = Environment.GetEnvironmentVariable("MURMUR_TEST_START");
            if (part == "crash") return 2;
            if (part == "already running") return 0;
            if (part == "hang")
            {
                File.WriteAllText(Path.Combine(folder, "pid.txt"), Process.GetCurrentProcess().Id.ToString());
                Thread.Sleep(60000);
                return 0;
            }
            using (EventWaitHandle ready = EventWaitHandle.OpenExisting(part)) ready.Set();
            return 0;
        }

        private static string Self { get { return Assembly.GetExecutingAssembly().Location; } }

        // A tiny program with the VERSION resource build.mjs embeds.
        private static byte[] BuildRelease(string version, string name = "Murmur")
        {
            string folder = Folder("build");
            string resource = Path.Combine(folder, "Murmur.VERSION"), exe = Path.Combine(folder, name + ".exe");
            File.WriteAllText(resource, version + "\n");
            CompilerParameters options = new CompilerParameters { GenerateExecutable = true, OutputAssembly = exe };
            options.EmbeddedResources.Add(resource);
            using (CSharpCodeProvider compiler = new CSharpCodeProvider())
            {
                CompilerResults results = compiler.CompileAssemblyFromSource(options, "class P { static int Main() { System.IO.File.WriteAllText(\"ran.txt\", \"\"); return 0; } }");
                if (results.Errors.HasErrors) throw new Exception("test release: " + results.Errors[0]);
            }
            return File.ReadAllBytes(exe);
        }

        private static string Folder(string name)
        {
            string folder = Path.Combine(temp, name + "-" + Guid.NewGuid().ToString("N").Substring(0, 8));
            Directory.CreateDirectory(folder);
            return folder;
        }

        // ---- A whole installed Murmur with a fake gh ----

        private sealed class Rig
        {
            public readonly string Install = Folder("install"), Data = Folder("data");
            public readonly UpdateService.Host Host = new UpdateService.Host();
            public readonly List<string> Notices = new List<string>(), Commands = new List<string>(), Log = new List<string>();
            public readonly Queue<Action> Work = new Queue<Action>();
            public bool Deferred;                          // background work waits for Drain()
            public int Pages, Restarts, Closings;
            public string Busy;
            public bool SettingsClose = true, Online = true;
            public DateTime Now = new DateTime(2026, 12, 20, 9, 0, 0, DateTimeKind.Utc);
            public string Tag = "v0.4.0";
            public byte[] Exe = release040;
            public string Hash;                            // null: the right one
            public GhResult Lookup, Download;              // null: success
            public Action DuringDownload;
            public UpdateService Service;

            public Rig(string current = "0.3.0")
            {
                File.WriteAllText(Path.Combine(Install, "Murmur.exe"), "old");
                Host.CurrentVersion = current;
                Host.Installed = true;
                Host.InstallFolder = Install;
                Host.StatePath = Path.Combine(Data, "app", "update.ini");
                Host.Releases = new Releases(Gh);
                Host.Installer = new UpdateInstaller(Install) { Sleep = delegate { } };
                Host.Background = delegate(Action work) { if (Deferred) Work.Enqueue(work); else work(); };
                Host.Post = delegate(Action action) { action(); };
                Host.Busy = delegate { return Busy; };
                Host.CloseSettings = delegate { Closings++; return SettingsClose; };
                Host.Online = delegate { return Online; };
                Host.UtcNow = delegate { return Now; };
                Host.Notify = delegate(string title, string text) { Notices.Add(title + ": " + text); };
                Host.OpenReleases = delegate { Pages++; };
                Host.Restart = delegate { Restarts++; };
                Host.Log = delegate(string line) { Log.Add(line); };
                Start();
            }

            public void Start() { Service = new UpdateService(Host); }
            public void Drain() { while (Work.Count > 0) Work.Dequeue()(); }
            public string Installed { get { return Convert.ToBase64String(File.ReadAllBytes(Path.Combine(Install, "Murmur.exe"))); } }
            public bool OldInstalled { get { return Installed == Convert.ToBase64String(Encoding.ASCII.GetBytes("old")); } }
            public string Last { get { return Notices.Count == 0 ? "" : Notices[Notices.Count - 1]; } }

            private GhResult Gh(string arguments, int timeoutMs)
            {
                Commands.Add(arguments);
                if (arguments.StartsWith("api ", StringComparison.Ordinal)) return Lookup ?? new GhResult { Output = Tag + "\n" };
                if (DuringDownload != null) DuringDownload();
                if (Download != null) return Download;
                string folder = arguments.Substring(arguments.IndexOf('"') + 1);
                folder = folder.Substring(0, folder.IndexOf('"'));
                File.WriteAllBytes(Path.Combine(folder, "Murmur-Setup.exe"), Exe);
                File.WriteAllText(Path.Combine(folder, "Murmur-Setup.exe.sha256"), (Hash ?? Releases.Sha256(Exe)) + "  Murmur-Setup.exe\n");
                return new GhResult();
            }
        }

        private static GhResult Error(int code, string text) { return new GhResult { ExitCode = code, Error = text }; }

        // A download that writes the setup file and, unless hashFile is null, a checksum file.
        private static GhResult WriteDownload(string arguments, byte[] exe, string hashFile)
        {
            string folder = arguments.Substring(arguments.IndexOf('"') + 1);
            folder = folder.Substring(0, folder.IndexOf('"'));
            File.WriteAllBytes(Path.Combine(folder, "Murmur-Setup.exe"), exe);
            if (hashFile != null) File.WriteAllText(Path.Combine(folder, "Murmur-Setup.exe.sha256"), hashFile);
            return new GhResult();
        }

        // ---- Versions ----

        private static bool Newer(string candidate, string current)
        {
            return ReleaseVersion.Parse(candidate).IsNewerThan(ReleaseVersion.Parse(current));
        }

        private static void CheckVersions()
        {
            Check(Newer("0.4.0", "0.3.0") && Newer("0.10.0", "0.9.9") && Newer("1.0.0", "0.99.99") && Newer("0.3.1", "0.3.0"), "newer versions, compared as numbers");
            Check(!Newer("0.3.0", "0.3.0") && !Newer("0.2.1", "0.3.0") && !Newer("0.9.9", "0.10.0"), "same and older versions are not newer");
            Check(Newer("0.4.0", "0.4.0-beta.2") && !Newer("0.4.0-beta.2", "0.3.0"), "a release replaces its own beta; a beta is never offered");
            foreach (string bad in new[] { null, "", "1.2", "1.2.3.4", "v1.2.3", " 1.2.3", "1.2.3 ", "1.2.3\n", "1.2.x", "9999999.0.0", "(development build)", "0.4.0\" -D x" })
                Check(ReleaseVersion.Parse(bad) == null, "rejects version '" + bad + "'");
        }

        // ---- gh ----

        private static void CheckFindGh()
        {
            string one = Folder("path"), two = Folder("programs");
            File.WriteAllText(Path.Combine(two, "gh.exe"), "x");
            Check(GhCli.Find(one + ";;relative;\"" + two + "\"", new string[0]) == Path.Combine(two, "gh.exe"), "gh.exe from a quoted PATH entry");
            Check(GhCli.Find(one, new[] { two }) == Path.Combine(two, "gh.exe"), "gh.exe from an install folder");
            Check(GhCli.Find(null, new[] { one }) == null && GhCli.Find("bad|<path;.", new[] { one }) == null, "no gh.exe anywhere");
            File.WriteAllText(Path.Combine(one, "gh.exe"), "x");
            Check(GhCli.Find(one, new[] { two }) == Path.Combine(one, "gh.exe"), "PATH comes first");
            string links = Folder("links"), real = Folder("realgh");
            File.WriteAllText(Path.Combine(links, "gh.exe"), ""); // links (WinGet) and app aliases have length 0 themselves
            File.WriteAllText(Path.Combine(real, "gh.exe"), "x");
            Check(GhCli.Find(links + ";" + real, new string[0]) == Path.Combine(links, "gh.exe"), "a gh.exe that is a link is used");
            Environment.SetEnvironmentVariable("MURMUR_TEST_GH_DIR", real);
            Check(GhCli.Find("%MURMUR_TEST_GH_DIR%", new string[0]) == Path.Combine(real, "gh.exe"), "a PATH entry holding a %variable% is expanded");
            Environment.SetEnvironmentVariable("MURMUR_TEST_GH_DIR", null);
            string[] usual = GhCli.InstallFolders();
            Check(Array.IndexOf(usual, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "scoop", "shims")) >= 0, "Scoop's shims are an install folder");
            Check(Array.IndexOf(usual, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "chocolatey", "bin")) >= 0, "Chocolatey's bin is an install folder");
        }

        private static void CheckGhProcess()
        {
            string gh = Path.Combine(Folder("gh"), "gh.exe");
            File.Copy(Self, gh);
            Environment.SetEnvironmentVariable("GH_DEBUG", "api");
            using (GhCli cli = new GhCli(delegate { return gh; }))
            {
                Encoding console = Console.InputEncoding;
                foreach (int codePage in new[] { 437, 65001 })
                {
                    try { Console.InputEncoding = Encoding.GetEncoding(codePage); }
                    catch (IOException) { } // no console
                    try
                    {
                        Environment.SetEnvironmentVariable("MURMUR_TEST_GH", "echo");
                        Check(cli.Run("api \"a b\" c", 20000).Output.EndsWith(" no input"), "no input for gh in code page " + codePage);
                        Environment.SetEnvironmentVariable("MURMUR_TEST_GH", "utf8");
                        Check(cli.Run("x", 20000).Output == "caf\u00e9 \u2192 \u65e5", "gh's output is read as UTF-8 in code page " + codePage);
                    }
                    finally
                    {
                        try { Console.InputEncoding = console; }
                        catch (IOException) { }
                    }
                }
                Environment.SetEnvironmentVariable("MURMUR_TEST_GH", "echo");
                GhResult result = cli.Run("api \"a b\" c", 20000);
                Check(result.Ok && result.Output.Replace("\r", "") == "api|a b|c\n11false no input", "gh gets its arguments, quiet settings and no input: " + result.Output);
                foreach (string mode in new[] { "warn", "notice" })
                {
                    Environment.SetEnvironmentVariable("MURMUR_TEST_GH", mode);
                    result = cli.Run("x", 20000);
                    Check(result.Ok && result.Output.Replace("\r", "").Trim() == "v0.4.0" && result.Error.Length > 0, "gh's " + mode + " on stderr does not hide its answer");
                    Check(new Releases(cli.Run).Latest().Text == "0.4.0", "the version is still read when gh prints a " + mode);
                }
                Environment.SetEnvironmentVariable("MURMUR_TEST_GH", "ansi");
                result = cli.Run("x", 20000);
                Check(result.Ok && result.Output.IndexOf('\u001b') >= 0, "the coloured answer arrived");
                Check(new Releases(cli.Run).Latest().Text == "0.4.0", "a coloured tag is still read as the version");
                Environment.SetEnvironmentVariable("MURMUR_TEST_GH", "flood");
                result = cli.Run("x", 20000);
                Check(!result.Ok && result.ExitCode == 3 && result.Output.Length == 400000 && result.Error.Length == 400000, "large output on both pipes does not block");
                Environment.SetEnvironmentVariable("MURMUR_TEST_GH", "hang");
                Stopwatch watch = Stopwatch.StartNew();
                result = cli.Run("x", 700);
                Check(result.TimedOut && watch.ElapsedMilliseconds < 10000, "a hanging gh times out");
                Check(Gone("gh", gh), "the timed-out gh was ended");
                GhResult atExit = null;
                Thread run = new Thread(delegate() { atExit = cli.Run("x", 50000); });
                run.Start();
                for (int i = 0; i < 100 && Gone("gh", gh); i++) Thread.Sleep(50);
                cli.Dispose();
                Check(run.Join(10000) && !atExit.Ok && Gone("gh", gh), "quitting Murmur ends a running gh");
                Check(!cli.Run("x", 1000).Ok, "nothing starts after quitting");
            }
            Check(new GhCli(delegate { return null; }).Run("x", 1000).Missing, "gh missing");
            string broken = Path.Combine(Folder("gh"), "gh.exe");
            File.WriteAllText(broken, "not a program");
            Check(!new GhCli(delegate { return broken; }).Run("x", 1000).Ok, "a broken gh.exe is a failure, not a crash");
            Environment.SetEnvironmentVariable("GH_DEBUG", null);
        }

        private static bool Gone(string name, string path)
        {
            foreach (Process process in Process.GetProcessesByName(name))
                using (process)
                {
                    try { if (String.Equals(process.MainModule.FileName, path, StringComparison.OrdinalIgnoreCase)) return false; }
                    catch (Exception) { } // another user's, or just ended
                }
            return true;
        }

        private static UpdateFailure? LookupFailure(GhResult result)
        {
            try { new Releases(delegate { return result; }).Latest(); return null; }
            catch (UpdateException error) { return error.Failure; }
        }

        // The error texts are the ones gh 2.98 printed on this PC.
        private static void CheckLookup()
        {
            Check(LookupFailure(new GhResult { Output = "v0.2.1\n" }) == null, "a normal answer");
            Check(LookupFailure(new GhResult { Output = "\u001b[32mv0.2.1\u001b[0m\r\n" }) == null, "a coloured answer");
            Check(LookupFailure(new GhResult { Missing = true }) == UpdateFailure.GhMissing, "gh missing");
            Check(LookupFailure(new GhResult { TimedOut = true }) == UpdateFailure.TimedOut, "timeout");
            Check(LookupFailure(Error(4, "To get started with GitHub CLI, please run:  gh auth login")) == UpdateFailure.SignedOut, "signed out");
            Check(LookupFailure(Error(1, "gh: Bad credentials (HTTP 401)")) == UpdateFailure.SignedOut, "expired sign-in");
            Check(LookupFailure(Error(1, "gh: Not Found (HTTP 404)")) == UpdateFailure.NoAccess, "404 is no access, never up to date");
            Check(LookupFailure(Error(1, "error connecting to api.github.com\ncheck your internet connection or https://githubstatus.com")) == UpdateFailure.Offline, "offline");
            Check(LookupFailure(Error(1, "Get \"https://api.github.com/\": proxyconnect tcp: dial tcp 127.0.0.1:9: connectex: No connection could be made")) == UpdateFailure.Offline, "proxy down");
            Check(LookupFailure(Error(1, "gh: Server Error (HTTP 502)")) == UpdateFailure.CheckFailed, "GitHub trouble");
            Check(LookupFailure(Error(1, "Error: unknown flag: --jq")) == UpdateFailure.GhTooOld, "an old gh that lacks --jq");
            Check(LookupFailure(Error(1, "unknown command \"api\" for \"gh\"")) == UpdateFailure.GhTooOld, "a very old gh without the api command");
            foreach (string tag in new[] { "", "null", "0.4.0", "v0.4", "v0.4.0-beta.1", "v0.4.0\nv0.5.0" })
                Check(LookupFailure(new GhResult { Output = tag }) == UpdateFailure.CheckFailed, "unusable tag '" + tag + "' is a failed check");
            foreach (string json in new[] { "{\"tag_name\":", "{\"message\":\"Not Found\"}\n", "{\"tag_name\":\"v0.4.0\"}\n" })
                Check(LookupFailure(new GhResult { Output = json }) == UpdateFailure.CheckFailed, "broken or unextracted JSON is a failed check, never up to date: '" + json + "'");
        }

        private static void CheckDownload()
        {
            Check(EmbeddedVersion.Read(release040) == "0.4.0" && EmbeddedVersion.Read(release050) == "0.5.0" && EmbeddedVersion.Read(release040) == "0.4.0", "embedded versions, read more than once");
            Check(EmbeddedVersion.Read(Encoding.ASCII.GetBytes("<html>")) == null && EmbeddedVersion.Read(File.ReadAllBytes(Self)) == null, "no embedded version");
            // In the real tray the running program and the download are both called Murmur.
            Check(EmbeddedVersion.Read(BuildRelease("0.6.0", Assembly.GetExecutingAssembly().GetName().Name)) == "0.6.0", "a download with the running program's own assembly name");
            // A download folder that cannot be created (its parent is a file) fails cleanly.
            string notdir = Path.Combine(Folder("notdir"), "file.txt");
            File.WriteAllText(notdir, "x");
            try
            {
                new Releases(delegate(string a, int t) { return new GhResult(); }).Download(ReleaseVersion.Parse("0.4.0"), Path.Combine(notdir, "updates"));
                Check(false, "an unwritable download folder");
            }
            catch (UpdateException error) { Check(error.Failure == UpdateFailure.DownloadFailed, "an unwritable download folder is a failed download"); }

            // Leftovers of an earlier attempt where the download folder belongs: a plain file,
            // and a folder holding a read-only file. Neither must block the next download.
            Releases download = new Releases(delegate(string a, int t) { return WriteDownload(a, release040, Releases.Sha256(release040) + "  Murmur-Setup.exe\n"); });
            string clash = Path.Combine(Folder("dl"), "updates");
            File.WriteAllText(clash, "leftover");
            Check(Releases.Sha256(download.Download(ReleaseVersion.Parse("0.4.0"), clash)) == Releases.Sha256(release040), "a leftover file where the download folder belongs is cleared");
            Check(!Directory.Exists(clash), "and the download folder is removed afterwards");
            clash = Path.Combine(Folder("dl"), "updates");
            Directory.CreateDirectory(clash);
            string junk = Path.Combine(clash, "junk.txt");
            File.WriteAllText(junk, "leftover");
            File.SetAttributes(junk, FileAttributes.ReadOnly);
            Check(Releases.Sha256(download.Download(ReleaseVersion.Parse("0.4.0"), clash)) == Releases.Sha256(release040), "read-only leftovers in the download folder are cleared");
            Check(!Directory.Exists(clash), "and removed afterwards");

            Rig rig = new Rig();
            rig.Service.UpdateNow();
            Check(rig.Commands.Count == 2 && rig.Commands[0] == "api --hostname github.com repos/AkshayReddyGujjula/murmur/releases/latest --jq .tag_name", "the lookup command");
            Check(rig.Commands[1] == "release download v0.4.0 -R github.com/AkshayReddyGujjula/murmur -p Murmur-Setup.exe -p Murmur-Setup.exe.sha256 -D \"" + Path.Combine(rig.Install, "updates") + "\" --clobber", "the download command");
            Check(!Directory.Exists(Path.Combine(rig.Install, "updates")), "the download is removed after the swap");
        }

        // ---- The click ----

        private static void CheckClick()
        {
            Rig rig = new Rig();
            Check(rig.Service.MenuLabel == "Update Murmur", "menu label without a known update");
            rig.Service.UpdateNow();
            Check(rig.Installed == Convert.ToBase64String(release040) && rig.Restarts == 1, "one click installs the new version and restarts");
            Check(File.ReadAllText(Path.Combine(rig.Install, "Murmur.previous.exe")) == "old" && !File.Exists(Path.Combine(rig.Install, "Murmur.next.exe")), "one backup, nothing else left");
            Check(rig.Notices.Count == 1 && rig.Last == "Updating to Murmur 0.4.0: Murmur restarts by itself when the download is done.", "what the user sees: " + rig.Last);
            Check(!File.Exists(Path.Combine(rig.Install, "ran.txt")), "the download is never run before it is installed");

            foreach (string tag in new[] { "v0.3.0", "v0.2.1" })
            {
                rig = new Rig { Tag = tag };
                rig.Service.UpdateNow();
                Check(rig.Last == "Murmur is up to date: You have the newest version, 0.3.0." && rig.Commands.Count == 1 && rig.OldInstalled && rig.Restarts == 0, "no reinstall and no downgrade for " + tag);
            }

            Fails(new Rig { Lookup = new GhResult { Missing = true } }, "isn't installed on this PC", 1);
            Fails(new Rig { Lookup = Error(4, "gh auth login") }, "isn't signed in on this PC", 1);
            Fails(new Rig { Lookup = Error(1, "gh: Not Found (HTTP 404)") }, "can't see Murmur's releases", 1);
            Fails(new Rig { Lookup = Error(1, "Error: unknown flag: --jq") }, "too old to update Murmur", 1);
            Fails(new Rig { Download = Error(1, "Error: unknown flag: --clobber") }, "too old to update Murmur", 1);
            Fails(new Rig { Lookup = Error(1, "error connecting to api.github.com") }, "couldn't reach GitHub", 0);
            Fails(new Rig { Lookup = new GhResult { TimedOut = true } }, "took too long", 0);
            Fails(new Rig { Lookup = Error(1, "gh: Server Error (HTTP 500)") }, "couldn't check for a new version", 0);
            Fails(new Rig { Download = new GhResult { TimedOut = true } }, "took too long", 0);
            Fails(new Rig { Download = Error(1, "gh: Bad credentials (HTTP 401)") }, "isn't signed in", 1); // the sign-in expired during the download
            Fails(new Rig { Download = Error(1, "no assets match the file pattern") }, "couldn't be downloaded", 0);
            Fails(new Rig { Download = Error(1, "write Murmur-Setup.exe: no space left on device") }, "couldn't be downloaded", 0);
            Fails(new Rig { Tag = "0.4.0" }, "couldn't check for a new version", 0); // a tag without "v"
            byte[] cut = new byte[release040.Length / 2];
            Array.Copy(release040, cut, cut.Length);
            Fails(new Rig { Exe = cut }, "damaged or wrong", 0); // cut in half, but with its own correct checksum
            byte[] release010 = BuildRelease("0.10.0");
            rig = new Rig("0.9.0") { Tag = "v0.10.0", Exe = release010 };
            rig.Service.UpdateNow();
            Check(rig.Installed == Convert.ToBase64String(release010) && rig.Restarts == 1, "0.10.0 is newer than 0.9.0 at the click");
            rig = new Rig("0.10.0") { Tag = "v0.9.0" };
            rig.Service.UpdateNow();
            Check(rig.Last == "Murmur is up to date: You have the newest version, 0.10.0." && rig.OldInstalled, "0.9.0 is not offered to 0.10.0");
            Fails(new Rig { Download = new GhResult() }, "couldn't be downloaded", 0); // success, but no file
            Fails(new Rig { Hash = new string('0', 64) }, "damaged or wrong", 0);
            Fails(new Rig { Hash = "" }, "damaged or wrong", 0);
            Fails(new Rig { Exe = release050 }, "damaged or wrong", 0);
            Fails(new Rig { Exe = Encoding.ASCII.GetBytes("<html>") }, "damaged or wrong", 0);

            Rig noHash = new Rig();
            noHash.Host.Releases = new Releases(delegate(string a, int t)
            {
                noHash.Commands.Add(a);
                if (a.StartsWith("api ", StringComparison.Ordinal)) return new GhResult { Output = "v0.4.0\n" };
                return WriteDownload(a, release040, null); // the exe arrived, its checksum did not
            });
            Fails(noHash, "damaged or wrong", 0);

            Rig tabHash = new Rig();
            tabHash.Host.Releases = new Releases(delegate(string a, int t)
            {
                tabHash.Commands.Add(a);
                if (a.StartsWith("api ", StringComparison.Ordinal)) return new GhResult { Output = "v0.4.0\n" };
                return WriteDownload(a, release040, Releases.Sha256(release040) + "\tMurmur-Setup.exe\n");
            });
            tabHash.Service.UpdateNow();
            Check(tabHash.Installed == Convert.ToBase64String(release040) && tabHash.Restarts == 1, "a tab-separated checksum is read");
            Fails(new Rig { SettingsClose = false }, "Close the Murmur Settings window first", 0);

            rig = new Rig { Lookup = Error(1, "ghp_SECRET someone@example.com (HTTP 403)") };
            rig.Service.UpdateNow();
            Check(!String.Join("\n", rig.Log).Contains("SECRET") && String.Join("\n", rig.Log).Contains("HTTP 403"), "the log has gh's codes, never its text");

            rig = new Rig("(development build)");
            rig.Service.UpdateNow();
            Check(rig.Last.Contains("isn't the installed one") && rig.Pages == 1 && rig.Commands.Count == 0, "a build without a version");
            rig = new Rig();
            rig.Host.Installed = false;
            rig.Service.UpdateNow();
            Check(rig.Last.Contains("isn't the installed one") && rig.Pages == 1 && rig.OldInstalled && rig.Commands.Count == 0, "a copy that isn't installed never replaces itself");
        }

        private static void Fails(Rig rig, string notice, int pages)
        {
            rig.Service.UpdateNow();
            Check(rig.Last.StartsWith("Murmur wasn't updated: ", StringComparison.Ordinal) && rig.Last.Contains(notice), "notice '" + notice + "', got: " + rig.Last);
            Check(rig.Last.Length < 255, "the notice fits: " + notice);
            Check(rig.Pages == pages, "releases page opened " + pages + " times: " + notice);
            Check(rig.OldInstalled && rig.Restarts == 0 && !Directory.Exists(Path.Combine(rig.Install, "updates")), "nothing changed: " + notice);
            int asked = rig.Commands.Count;
            rig.Service.UpdateNow();
            Check(rig.Commands.Count > asked, "the next click tries again: " + notice);
        }

        private static void CheckDoubleClick()
        {
            Rig rig = new Rig { Deferred = true };
            rig.Service.UpdateNow();
            rig.Service.UpdateNow();
            Check(rig.Last == "Update Murmur: Murmur is already updating." && rig.Work.Count == 1, "a second click starts nothing");
            rig.Drain();
            Check(rig.Restarts == 1 && rig.Commands.Count == 2, "a double click updates once");
            rig.Service.UpdateNow();
            rig.Drain();
            Check(rig.Restarts == 1 && rig.Commands.Count == 2, "no second update while the old tray quits");
        }

        // ---- Busy ----

        private static void CheckBusy()
        {
            Rig rig = new Rig { Busy = "Finish the dictation first" };
            rig.Service.UpdateNow();
            Check(rig.Last == "Murmur wasn't updated: Finish the dictation first, then update Murmur." && rig.Commands.Count == 0, "busy before the click");
            rig = new Rig();
            rig.DuringDownload = delegate { rig.Busy = "Stop the meeting recording first"; };
            rig.Service.UpdateNow();
            Check(rig.Closings == 0, "busy since the download: the Settings window is left open");
            Check(rig.Last.Contains("Stop the meeting recording first") && rig.OldInstalled && rig.Restarts == 0, "busy since the download");
            rig = new Rig();
            rig.Host.CloseSettings = delegate { rig.Busy = "Finish the dictation first"; return true; };
            rig.Service.UpdateNow();
            Check(rig.Last.Contains("Finish the dictation first") && rig.OldInstalled && rig.Restarts == 0, "busy since Settings was closed");
            rig.Busy = null;
            rig.Host.CloseSettings = delegate { return true; };
            rig.Service.UpdateNow();
            Check(rig.Restarts == 1, "updates once Murmur is idle again");

            Func<string, bool> none = delegate { return false; };
            Check(UpdateBusy.Describe(false, false, false, false, false, none) == null, "idle");
            Check(UpdateBusy.Describe(true, false, false, false, false, none) == "Finish the dictation first", "dictation");
            Check(UpdateBusy.Describe(false, true, false, false, false, none) == "Stop the meeting recording first", "meeting");
            Check(UpdateBusy.Describe(false, false, true, false, false, none) == "Wait for the meeting transcript to finish", "meeting transcript");
            Check(UpdateBusy.Describe(false, false, false, true, false, none) == "Finish setting up Claude first", "Claude setup");
            Check(UpdateBusy.Describe(false, false, false, false, true, none) == "Close the open Murmur window first", "open dialog");
            Check(Held("Murmur.Setup.") == "Finish or close Murmur Setup first", "setup window");
            Check(Held("Murmur.Busy.Models.") == "Wait for the model download to finish", "model download");
            Check(Held("Murmur.Busy.Files.") == "Wait for the file transcription to finish", "file transcription");
            Check(Held("Murmur.Busy.Labels.") == "Wait for the speaker labels to finish", "speaker labels");

            string work = "Test" + Guid.NewGuid().ToString("N");
            Check(!UpdateBusy.IsHeld(UpdateBusy.Name(work)), "no work yet");
            using (UpdateBusy.Hold(work))
            using (UpdateBusy.Hold(work)) Check(UpdateBusy.IsHeld(UpdateBusy.Name(work)), "work in progress");
            Check(!UpdateBusy.IsHeld(UpdateBusy.Name(work)), "work finished");

            // The tray's own flags, each on its own.
            foreach (string flag in new[] { "_stopping", "_queuedStart", "_retryRunning" }) Check(TrayReason(flag, true) == "Finish the dictation first", flag);
            Check(TrayReason("_takeId", 5) == "Finish the dictation first" && TrayReason("_extraTranscriptions", 1) == "Finish the dictation first", "a take and a re-transcription");
            using (System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer())
                foreach (string delivery in new[] { "_pasteTimer", "_livePatchTimer", "_returnTimer" }) Check(TrayReason(delivery, timer) == "Finish the dictation first", delivery);
        }

        private static string Held(string part)
        {
            return UpdateBusy.Describe(false, false, false, false, false, delegate(string name) { return name.Contains(part); });
        }

        private static string TrayReason(string field, object value)
        {
            const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
            TrayApp app = (TrayApp)FormatterServices.GetUninitializedObject(typeof(TrayApp));
            GC.SuppressFinalize(app);
            typeof(TrayApp).GetField(field, Private).SetValue(app, value);
            return (string)typeof(TrayApp).GetMethod("UpdateBusyReason", Private).Invoke(app, null);
        }

        // ---- Swap ----

        private const string Unchanged = "Murmur wasn't updated: Murmur couldn't replace its program file, so nothing was changed. Try again, or restart your PC first.";

        private static void CheckSwapFailures()
        {
            foreach (string step in new[] { "write", "replace" })
            {
                Rig rig = new Rig();
                string failing = step;
                UpdateInstaller installer = rig.Host.Installer;
                Action<string, byte[]> write = installer.Write;
                Action<string, string, string> replace = installer.Replace;
                installer.Write = delegate(string path, byte[] bytes) { if (failing == "write") throw new IOException("disk full"); write(path, bytes); };
                installer.Replace = delegate(string from, string to, string backup) { if (failing == "replace") throw new UnauthorizedAccessException(); replace(from, to, backup); };
                rig.Service.UpdateNow();
                Check(rig.OldInstalled && rig.Restarts == 0 && !rig.Service.Installing, "'" + step + "' fails: the old version stays installed and running");
                Check(rig.Last == Unchanged, "'" + step + "' fails: the notice");
                failing = "";
                rig.Service.UpdateNow();
                Check(rig.Installed == Convert.ToBase64String(release040) && rig.Restarts == 1, "'" + step + "' works at the next click");
            }

            // Windows' documented halfway error: Murmur.exe became the backup, the new file did not move.
            Rig halfway = new Rig();
            string installed = Path.Combine(halfway.Install, "Murmur.exe"), kept = Path.Combine(halfway.Install, "Murmur.previous.exe");
            Action<string, string, string> whole = halfway.Host.Installer.Replace;
            Action<string, string, string> half = delegate(string from, string to, string backup) { if (File.Exists(to)) File.Move(to, backup); throw new IOException("halfway"); };
            halfway.Host.Installer.Replace = half;
            halfway.Service.UpdateNow();
            Check(halfway.OldInstalled && halfway.Restarts == 0 && halfway.Last == Unchanged, "a replace that stops halfway is undone");
            halfway.Host.Installer.Move = delegate(string from, string to) { if (from == kept) throw new IOException("locked"); File.Move(from, to); };
            halfway.Service.UpdateNow();
            Check(halfway.OldInstalled && File.ReadAllText(kept) == "old" && halfway.Last == Unchanged, "a locked backup is copied back");
            File.Delete(kept);
            halfway.Host.Installer.Move = delegate { throw new IOException("locked"); };
            halfway.Service.UpdateNow();
            Check(!File.Exists(installed) && File.ReadAllText(kept) == "old" && halfway.Restarts == 0, "even a failed way back keeps the old version and its tray");
            Check(halfway.Last == "Murmur wasn't updated: Murmur's program file is missing. Choose Update Murmur again before you quit Murmur, or it won't start next time.", "and the notice doesn't say that nothing was changed");
            halfway.Host.Installer.Move = File.Move;
            halfway.Host.Installer.Replace = whole;
            halfway.Service.UpdateNow();
            Check(halfway.Restarts == 1 && File.ReadAllText(kept) == "old" && halfway.Installed == Convert.ToBase64String(release040), "the next click repairs that");
            halfway.Host.Installer.Replace = half;
            File.Delete(Path.Combine(halfway.Install, "Murmur.next.exe"));
            halfway.Host.Installer.Restore();
            Check(halfway.OldInstalled, "going back survives it too");

            // Files held for longer than a moment. The budget is spent here without waiting.
            Rig scanned = new Rig();
            int waited = 0;
            FileStream scanner = null;
            Action<string, byte[]> store = scanned.Host.Installer.Write;
            scanned.Host.Installer.Write = delegate(string path, byte[] bytes) { store(path, bytes); scanner = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); };
            scanned.Host.Installer.Sleep = delegate(int milliseconds) { waited += milliseconds; if (waited > 5000) scanner.Dispose(); };
            scanned.Service.UpdateNow();
            Check(scanned.Restarts == 1 && waited > 5000 && scanned.Installed == Convert.ToBase64String(release040), "a virus scanner may hold the new file for 5 seconds");
            Rig held = new Rig();
            waited = 0;
            held.Host.Installer.Sleep = delegate(int milliseconds) { waited += milliseconds; };
            using (new FileStream(Path.Combine(held.Install, "Murmur.exe"), FileMode.Open, FileAccess.Read, FileShare.Read)) held.Service.UpdateNow();
            Check(held.OldInstalled && held.Last == Unchanged && waited > 8000 && waited < 15000, "a Murmur.exe that stays locked is given up on");
        }

        private sealed class KilledException : Exception { }

        // The process dies (power cut, Task Manager) before or after any single file step: no clean-up
        // runs, and Murmur.exe must be a whole version all the same.
        private static void CheckKilled()
        {
            for (int kill = 0; kill < 8; kill++)
                foreach (bool goingBack in new[] { false, true })
                {
                    string folder = Folder("killed"), exe = Path.Combine(folder, "Murmur.exe");
                    File.WriteAllText(exe, "old");
                    if (goingBack) new UpdateInstaller(folder).Install(Encoding.ASCII.GetBytes("new"));
                    UpdateInstaller installer = new UpdateInstaller(folder) { Sleep = delegate { } };
                    int at = 0, dying = kill;
                    Action point = delegate { if (at++ == dying) throw new KilledException(); };
                    Action<string, byte[]> write = installer.Write;
                    Action<string, string, string> replace = installer.Replace;
                    installer.Write = delegate(string path, byte[] bytes) { point(); write(path, bytes); point(); };
                    installer.Replace = delegate(string from, string to, string backup) { point(); replace(from, to, backup); point(); };
                    installer.Move = delegate { throw new InvalidOperationException("clean-up after a kill"); };
                    bool killed = false;
                    try { if (goingBack) installer.Restore(); else installer.Install(Encoding.ASCII.GetBytes("new")); }
                    catch (KilledException) { killed = true; }
                    string now = File.Exists(exe) ? File.ReadAllText(exe) : "missing";
                    Check(now == "old" || now == "new", (goingBack ? "going back" : "update") + " killed at point " + kill + ": Murmur.exe is " + now);
                    Check(killed == (kill < 4), "every step was cut off once");
                }
        }

        // From the last busy check to the exit, a shortcut press must not start a take or a meeting.
        private static void CheckNothingStartsDuringSwap()
        {
            Rig rig = new Rig { Deferred = true };
            rig.Service.UpdateNow();
            rig.Work.Dequeue()();       // lookup and download
            Check(!rig.Service.Installing, "the download blocks nothing");
            rig.Work.Dequeue()();       // Settings closed, last busy check
            Check(rig.Service.Installing && rig.OldInstalled && rig.Work.Count == 1, "the swap runs in the background, with the flag set before it");

            const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
            TrayApp app = (TrayApp)FormatterServices.GetUninitializedObject(typeof(TrayApp));
            GC.SuppressFinalize(app);
            typeof(TrayApp).GetField("_updates", Private).SetValue(app, rig.Service);
            foreach (string press in new[] { "OnHotkey", "ToggleMeeting", "StartMeeting", "PasteLast" }) typeof(TrayApp).GetMethod(press, Private).Invoke(app, null);
            Check((int)typeof(TrayApp).GetField("_takeId", Private).GetValue(app) == 0 && typeof(TrayApp).GetField("_meeting", Private).GetValue(app) == null, "a press during the swap starts nothing");
            rig.Drain();
            Check(rig.Restarts == 1 && rig.Service.Installing, "nothing starts until the tray has quit");
            typeof(TrayApp).GetField("_updates", Private).SetValue(app, new Rig().Service);
            Check(!(bool)typeof(TrayApp).GetMethod("RefusedForUpdate", Private).Invoke(app, null), "without an update, presses work");

            Rig denied = new Rig();
            denied.Host.CloseSettings = delegate { throw new System.ComponentModel.Win32Exception(5); };
            denied.Service.UpdateNow();
            Check(denied.Last == "Murmur wasn't updated: Close the Murmur Settings window first, then update Murmur." && denied.OldInstalled && denied.Restarts == 0, "an error while closing Settings counts as still open");
            denied.Host.CloseSettings = delegate { return true; };
            denied.Service.UpdateNow();
            Check(denied.Restarts == 1, "and the next click works");
        }

        private static void CheckSwapWhileRunning()
        {
            string folder = Folder("running");
            string exe = Path.Combine(folder, "Murmur.exe");
            File.Copy(Self, exe);
            File.WriteAllText(Path.Combine(folder, "data-location.txt"), @"D:\elsewhere");
            Directory.CreateDirectory(Path.Combine(folder, "data"));
            File.WriteAllText(Path.Combine(folder, "data", "settings.ini"), "kept");
            using (Process tray = Process.Start(new ProcessStartInfo(exe, "hold") { UseShellExecute = false, CreateNoWindow = true }))
            using (Process worker = Process.Start(new ProcessStartInfo(exe, "hold") { UseShellExecute = false, CreateNoWindow = true }))
            {
                try
                {
                    Thread.Sleep(300);
                    new UpdateInstaller(folder).Install(release040);
                    Check(!tray.HasExited && !worker.HasExited, "the tray and its worker keep running during the swap");
                    Check(EmbeddedVersion.Read(File.ReadAllBytes(exe)) == "0.4.0", "the new version is installed under a running tray and worker");
                    Check(File.ReadAllText(Path.Combine(folder, "data-location.txt")) == @"D:\elsewhere" && File.ReadAllText(Path.Combine(folder, "data", "settings.ini")) == "kept", "data beside the exe and data-location.txt are untouched");
                    bool refused = false;
                    try { new UpdateInstaller(folder) { Sleep = delegate { } }.Install(release050); } catch (IOException) { refused = true; }
                    Check(refused && EmbeddedVersion.Read(File.ReadAllBytes(exe)) == "0.4.0", "a second update while the old one still runs changes nothing");
                    // Going back is done by the old tray itself: its program file is Murmur.previous.exe then.
                    new UpdateInstaller(folder).Restore();
                    Check(!tray.HasExited && Releases.Sha256(File.ReadAllBytes(exe)) == Releases.Sha256(File.ReadAllBytes(Self)), "the old version goes back while it still runs");
                }
                finally { tray.Kill(); worker.Kill(); tray.WaitForExit(); worker.WaitForExit(); }
            }
            new UpdateInstaller(folder).Install(release040);
            new UpdateInstaller(folder).Install(release050);
            Check(EmbeddedVersion.Read(File.ReadAllBytes(exe)) == "0.5.0" && EmbeddedVersion.Read(File.ReadAllBytes(Path.Combine(folder, "Murmur.previous.exe"))) == "0.4.0", "the next update keeps only the last version as backup");
        }

        // ---- Restart ----

        private static void CheckRestart()
        {
            Check(Restarted("ready", false, 20000) == "--updated", "the new version starts and reports in");
            Check(Restarted("already running", false, 20000) == "--updated", "Murmur opened by hand in between counts as running");
            Check(Restarted("crash", true, 20000) == "--updated,--update-failed", "a new version that crashes is undone");
            Check(Restarted("hang", true, 1500) == "--updated,--update-failed", "a new version that never comes up is ended and undone");
            Check(Restarted("not a program", true, 20000) == "--update-failed", "a new version Windows can't start is undone");

            // When even putting the old version back fails, the log names the backup file only:
            // the full path carries the Windows user name.
            string folder = Folder("restore-log"), exe = Path.Combine(folder, "Murmur.exe");
            byte[] old = File.ReadAllBytes(Self), next = Append(old, 7);
            File.WriteAllBytes(exe, old);
            Environment.SetEnvironmentVariable("MURMUR_TEST_START", "crash");
            List<string> restoreLog = new List<string>();
            UpdateInstaller installer = new UpdateInstaller(folder) { Sleep = delegate { } };
            installer.Install(next);
            installer.Write = delegate(string path, byte[] bytes) { throw new IOException("disk full"); };
            using (EventWaitHandle ready = new EventWaitHandle(false, EventResetMode.ManualReset, "Local\\Murmur.Test." + Guid.NewGuid().ToString("N")))
                Check(!installer.Restart(ready, 20000, restoreLog.Add), "a failed restore is reported");
            string restoreText = String.Join("\n", restoreLog);
            Check(restoreText.Contains("Murmur.previous.exe"), "the restore failure names the backup file: " + restoreText);
            Check(!restoreText.Contains(folder), "the restore failure does not log the install folder: " + restoreText);
        }

        // Runs the real last step with stand-ins; returns how Murmur.exe was started, in order.
        private static string Restarted(string part, bool undone, int timeoutMs)
        {
            string folder = Folder("restart");
            string exe = Path.Combine(folder, "Murmur.exe"), started = Path.Combine(folder, "started.txt");
            byte[] old = File.ReadAllBytes(Self), next = part == "not a program" ? Encoding.ASCII.GetBytes(part) : Append(old, 7);
            File.WriteAllBytes(exe, old);
            string signal = "Local\\Murmur.Test." + Guid.NewGuid().ToString("N");
            Environment.SetEnvironmentVariable("MURMUR_TEST_START", part == "ready" ? signal : part);
            List<string> log = new List<string>();
            UpdateInstaller installer = new UpdateInstaller(folder);
            installer.Install(next);
            bool ok;
            using (EventWaitHandle ready = new EventWaitHandle(false, EventResetMode.ManualReset, signal))
                ok = installer.Restart(ready, timeoutMs, log.Add);
            Check(ok == !undone, part + ": result. " + String.Join(" ", log));
            byte[] installed = File.ReadAllBytes(exe);
            Check(Releases.Sha256(installed) == Releases.Sha256(undone ? old : next), part + ": the right version is installed");
            Check(Releases.Sha256(File.ReadAllBytes(Path.Combine(folder, "Murmur.previous.exe"))) == Releases.Sha256(old), part + ": backup");
            if (part == "hang") Check(Ended(Int32.Parse(File.ReadAllText(Path.Combine(folder, "pid.txt")))), "the hung new version was ended");
            for (int i = 0; undone && i < 100 && !(File.Exists(started) && File.ReadAllText(started).Contains(StartupArguments.UpdateFailedSwitch)); i++) Thread.Sleep(50);
            Thread.Sleep(100);
            return File.ReadAllText(started).Trim().Replace("\n", ",");
        }

        private static bool Ended(int pid)
        {
            try { using (Process process = Process.GetProcessById(pid)) return process.HasExited; }
            catch (ArgumentException) { return true; }
        }

        private static byte[] Append(byte[] bytes, byte extra)
        {
            byte[] longer = new byte[bytes.Length + 1];
            bytes.CopyTo(longer, 0);
            longer[bytes.Length] = extra;
            return longer;
        }

        // ---- Once a day ----

        private static void CheckDaily()
        {
            Check(UpdateService.FirstTick == TimeSpan.FromMinutes(3) && UpdateService.TickEvery == TimeSpan.FromHours(1), "the first check is a few minutes after start");
            Rig rig = new Rig();
            rig.Service.Tick();
            Check(rig.Commands.Count == 1 && rig.Notices.Count == 1 && rig.Last == "Murmur 0.4.0 is available: To install it, click the Murmur icon and choose Update to 0.4.0.", "the first check finds an update: " + rig.Last);
            Check(rig.Service.MenuLabel == "Update to 0.4.0" && rig.OldInstalled && rig.Restarts == 0, "nothing is installed without a click");
            for (int hour = 1; hour < 24; hour++) { rig.Now = rig.Now.AddHours(1); rig.Service.Tick(); }
            Check(rig.Commands.Count == 1, "no second check within 24 hours");
            rig.Now = rig.Now.AddHours(1);
            rig.Service.Tick();
            Check(rig.Commands.Count == 2 && rig.Notices.Count == 1, "checked again after 24 hours, without a second notice");
            rig.Start();
            Check(rig.Service.MenuLabel == "Update to 0.4.0", "the menu still says so after a restart");
            rig.Service.Tick();
            Check(rig.Commands.Count == 3 && rig.Notices.Count == 1, "no second notice after a restart");
            rig.Tag = "v0.5.0";
            rig.Now = rig.Now.AddDays(1);
            rig.Service.Tick();
            Check(rig.Notices.Count == 2 && rig.Last.StartsWith("Murmur 0.5.0 is available", StringComparison.Ordinal), "a newer version gets its own notice");
            rig.Now = rig.Now.AddDays(-30);
            rig.Service.Tick();
            Check(rig.Commands.Count == 5, "a clock set back does not stop the checks");
            rig.Tag = "v0.3.0";
            rig.Now = rig.Now.AddDays(1);
            rig.Service.Tick();
            Check(rig.Service.MenuLabel == "Update Murmur" && rig.Notices.Count == 2, "a withdrawn release is forgotten quietly");

            foreach (GhResult result in new[] { new GhResult { Missing = true }, new GhResult { TimedOut = true }, Error(4, ""), Error(1, "HTTP 404") })
            {
                rig = new Rig { Lookup = result };
                rig.Service.Tick();
                rig.Now = rig.Now.AddHours(1);
                rig.Service.Tick();
                Check(rig.Notices.Count == 0 && rig.Pages == 0 && rig.Log.Count == 1 && rig.Commands.Count == 1, "an unusable gh is only logged, and left alone for a day");
            }
            rig = new Rig { Online = false };
            rig.Service.Tick();
            Check(rig.Commands.Count == 0 && rig.Notices.Count == 0, "skipped when offline");
            rig.Online = true;
            rig.Lookup = Error(1, "error connecting to api.github.com");
            rig.Service.Tick();
            rig.Lookup = null;
            rig.Service.Tick();
            Check(rig.Commands.Count == 2 && rig.Notices.Count == 1, "tried again at the next tick once online");

            rig = new Rig();
            Directory.CreateDirectory(Path.GetDirectoryName(rig.Host.StatePath));
            File.WriteAllText(rig.Host.StatePath, "AutoCheck=0\r\nSkipVersion=\r\nLastCheckUtc=\r\n");
            rig.Service.Tick();
            Check(rig.Commands.Count == 0, "AutoCheck=0 from an older Murmur is respected");
            rig.Service.UpdateNow();
            Check(rig.Restarts == 1 && !UpdateState.Load(rig.Host.StatePath).AutoCheck, "a click still works and leaves the choice alone");

            rig = new Rig { Deferred = true };
            rig.Service.UpdateNow();
            rig.Service.Tick();
            Check(rig.Work.Count == 1, "no daily check during an update");
            rig = new Rig { Busy = "Finish the dictation first" };
            rig.Service.Tick();
            Check(rig.Notices.Count == 0 && rig.Service.MenuLabel == "Update to 0.4.0" && rig.Restarts == 0, "no daily notice during a dictation, but the menu knows");
            rig.Now = rig.Now.AddHours(1);
            rig.Service.Tick();
            Check(rig.Notices.Count == 0, "still none an hour later in a meeting");
            rig.Start();
            rig.Busy = null;
            rig.Service.Tick();
            Check(rig.Notices.Count == 1 && rig.Last.StartsWith("Murmur 0.4.0 is available", StringComparison.Ordinal), "told when Murmur is free again, also after a restart");
            rig.Busy = "Finish the dictation first";
            rig.Now = rig.Now.AddDays(1);
            rig.Service.Tick();
            rig.Busy = null;
            rig.Now = rig.Now.AddHours(1);
            rig.Service.Tick();
            Check(rig.Notices.Count == 1 && rig.Commands.Count == 4, "once, and then only checked daily again");
            rig = new Rig { Busy = "Finish the dictation first" };
            rig.Service.Tick();
            rig.Busy = null;
            rig.Now = rig.Now.AddHours(1);
            rig.Service.Tick();
            Check(rig.Notices.Count == 1, "told at the next hourly tick");
            rig = new Rig();
            rig.Host.Installed = false;
            rig.Service.Tick();
            Check(rig.Commands.Count == 0, "a copy that isn't installed never checks");
        }

        private static void CheckState()
        {
            string path = Path.Combine(Folder("state"), "app", "update.ini");
            Check(UpdateState.Load(path).AutoCheck && UpdateState.Load(path).AvailableVersion == "", "defaults");
            Check(UpdateState.Change(path, delegate(UpdateState s) { s.AvailableVersion = "0.4.0"; }) && UpdateState.Change(path, delegate(UpdateState s) { s.AutoCheck = false; }), "saves");
            Check(File.ReadAllText(path) == "AutoCheck=0\r\nAvailableVersion=0.4.0\r\n", "each writer keeps the other's key");
            Check(Directory.GetFiles(Path.GetDirectoryName(path)).Length == 1, "no temp files left");
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                Check(!UpdateState.Change(path, delegate(UpdateState s) { s.AutoCheck = true; }), "a locked file is reported");
        }

        // ---- Settings, switches and messages ----

        private static void CheckCloseSettings()
        {
            string name = "Murmur Test " + Guid.NewGuid().ToString("N").Substring(0, 8), mutex = "Local\\" + name;
            Check(SettingsProgram.CloseOpenWindow(name, mutex, 0), "no window open");
            foreach (bool dialogOpen in new[] { false, true })
            {
                Form form = null;
                using (ManualResetEvent shown = new ManualResetEvent(false))
                {
                    Thread window = new Thread(delegate()
                    {
                        using (new Mutex(false, mutex))
                        using (form = new Form { Text = name, Opacity = 0, ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new System.Drawing.Point(-30000, -30000) })
                        {
                            form.Shown += delegate { form.Enabled = !dialogOpen; shown.Set(); };
                            Application.Run(form);
                        }
                    });
                    window.SetApartmentState(ApartmentState.STA);
                    window.IsBackground = true;
                    window.Start();
                    Check(shown.WaitOne(10000), "test window");
                    Check(SettingsProgram.CloseOpenWindow(name, mutex, 10000) == !dialogOpen, dialogOpen ? "a window showing a dialog is left alone" : "the Settings window is closed");
                    if (dialogOpen) form.BeginInvoke(new MethodInvoker(form.Close));
                    Check(window.Join(10000), "the test window ended");
                }
            }
        }

        private static void CheckArguments()
        {
            foreach (string name in new[] { "--updated", "--update-failed" })
            {
                string[] args = { name };
                Check(StartupArguments.IsAfterUpdate(args) && StartupArguments.IsValidLaunch(args) && !StartupArguments.IsBackground(args), name + " is a valid launch");
                Check(!StartupArguments.IsValidLaunch(new[] { name, "x" }) && !StartupArguments.IsAfterUpdate(new[] { name.ToUpperInvariant() }), name + " is exact");
            }
            Check(!StartupArguments.IsAfterUpdate(null) && !StartupArguments.IsAfterUpdate(new string[0]) && !StartupArguments.IsAfterUpdate(new[] { "--background" }), "other launches");
        }

        // The tray's own half, without a tray: its timers never run because nothing pumps messages here.
        private static void CheckTrayStart()
        {
            const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
            TrayApp app = (TrayApp)FormatterServices.GetUninitializedObject(typeof(TrayApp));
            GC.SuppressFinalize(app);
            string data = Folder("tray"), log = Path.Combine(data, "murmur.log");
            File.WriteAllText(Path.Combine(data, "update.ini"), "AvailableVersion=99.0.0");
            typeof(TrayApp).GetField("_dataDir", Private).SetValue(app, data);
            typeof(TrayApp).GetField("_log", Private).SetValue(app, new Murmur.App.Core.AppLog(log));
            UpdateRestart.ReadyEvent = "Local\\Murmur.Test." + Guid.NewGuid().ToString("N");
            using (EventWaitHandle ready = new EventWaitHandle(false, EventResetMode.ManualReset, UpdateRestart.ReadyEvent))
            {
                foreach (string[] args in new[] { new string[0], new[] { "--background" }, new[] { "--update-failed" }, new[] { "--updated" } })
                {
                    Check(!ready.WaitOne(0), "no signal yet");
                    typeof(TrayApp).GetMethod("StartUpdates", Private).Invoke(app, new object[] { args });
                    typeof(TrayApp).GetMethod("StopUpdates", Private).Invoke(app, null);
                }
                Check(ready.WaitOne(0), "a tray started with --updated reports in");
            }
            string lines = File.ReadAllText(log);
            Check(lines.Contains("The update did not start") && lines.Contains("Updated to Murmur"), "the log says how the update went");
            Check(((UpdateService)typeof(TrayApp).GetField("_updates", Private).GetValue(app)).MenuLabel == "Update Murmur", "a build without a version offers nothing");
            UpdateRestart.Finish(); // nothing pending: an ordinary quit starts nothing
        }

        private static void CheckMessage()
        {
            using (TrayMessageWindow window = new TrayMessageWindow())
            {
                int asked = 0;
                window.UpdateNow = delegate { asked++; };
                SendMessage(window.Handle, SettingsIpc.Id(SettingsIpc.UpdateNow), IntPtr.Zero, IntPtr.Zero);
                Check(asked == 1, "Settings' button reaches the tray");
            }
        }

        // The button itself is never pressed here: it would reach a Murmur running on this PC.
        private static void CheckAboutPane()
        {
            string data = Folder("settings");
            string ini = Path.Combine(data, "update.ini");
            File.WriteAllText(ini, "AutoCheck=0\r\n");
            using (SettingsForm form = new SettingsForm(data, "About"))
            {
                CheckBox box = null;
                Button button = null;
                foreach (Control control in Descendants(form))
                {
                    if (control is CheckBox && control.Text == "Check for a new version once a day") box = (CheckBox)control;
                    if (control is Button && control.Text == "Update Murmur") button = (Button)control;
                }
                Check(box != null && button != null, "About has the check box and the button");
                Check(!box.Checked && File.ReadAllText(ini) == "AutoCheck=0\r\n", "About shows the saved choice without writing");
                box.Checked = true;
                Check(UpdateState.Load(ini).AutoCheck, "ticking it saves");
                box.Checked = false;
                Check(!UpdateState.Load(ini).AutoCheck, "unticking it saves");
            }
        }

        private static IEnumerable<Control> Descendants(Control parent)
        {
            foreach (Control child in parent.Controls)
            {
                yield return child;
                foreach (Control inner in Descendants(child)) yield return inner;
            }
        }
    }
}
