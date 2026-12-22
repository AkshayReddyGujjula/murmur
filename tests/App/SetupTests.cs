using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows.Forms;
using Murmur.App;
using Murmur.App.Core;
using Murmur.App.Local;
using Murmur.App.Models;
using Murmur.App.Settings;
using Murmur.App.Setup;

namespace Murmur.Tests.App
{
    // First-run setup: the decision, folder and drive checks, the speech detector, key translation,
    // the settings merge, the window-message names and the window's size on a small screen (the
    // window is never shown). No microphone, registry or tray.
    internal static class SetupTests
    {
        private static int checks;

        private static void Check(bool condition, string name)
        {
            if (!condition) throw new Exception(name);
            checks++;
        }

        [STAThread]
        public static int Main(string[] args)
        {
            // Stands in for another Murmur.exe process showing a top-level window (see CheckIpcPeers).
            if (args.Length == 2 && args[0] == "--peer-window") return PeerWindow(args[1]);
            try
            {
                CheckArguments();
                CheckFirstRun();
                CheckSyncFolders();
                CheckWritableFolder();
                CheckDriveAdvice();
                CheckSettingsRoundTrip();
                CheckChoices();
                CheckLiveWords();
                CheckMessages();
                CheckIpcPeers();
                CheckSpeechDetector();
                CheckKeyTranslate();
                CheckWizardButtons();
                CheckWizardFitsTheScreen();
                CheckSpeechModelKindFilter();
                Console.WriteLine("PASS: setup first-run decision, sync folders, writable check, drive advice, settings round-trip, choices merge, messages, speech and key checks (" + checks + " checks).");
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("FAIL: " + error.Message);
                return 1;
            }
        }

        private static string TempFolder()
        {
            string folder = Path.Combine(Path.GetTempPath(), "murmur-setup-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            return folder;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, int[] suggested);

        // Moved to a screen with other scaling, Windows suggests a size without looking at the work area.
        private static void CheckWizardFitsTheScreen()
        {
            string folder = TempFolder(), isolated = Environment.GetEnvironmentVariable("MURMUR_SETUP_ISOLATED");
            // Smaller than any real screen: Windows itself allows no window much larger than that one.
            Rectangle screen = new Rectangle(0, 0, 1000, 700);
            Environment.SetEnvironmentVariable("MURMUR_SETUP_ISOLATED", "1"); // never reaches a running tray
            ScaledForm.WorkAreaOverride = delegate { return screen; };
            try
            {
                using (SetupForm form = new SetupForm(folder))
                {
                    Action<string> fits = delegate(string what)
                    {
                        Check(form.Width <= screen.Width && form.Height <= screen.Height, what + " setup fits: " + form.Size + " on " + screen.Size);
                        Check(form.MinimumSize.Width <= screen.Width && form.MinimumSize.Height <= screen.Height, what + " its smallest size fits too");
                    };
                    fits("at first");
                    Size normal = form.Size;
                    Action<int> scaling = delegate(int dpi)
                    {
                        SendMessage(form.Handle, 0x02E0, new IntPtr(dpi | dpi << 16), new[] { 0, 0, normal.Width * dpi / 96, normal.Height * dpi / 96 }); // WM_DPICHANGED
                    };
                    scaling(192);
                    fits("at 200%");
                    Check(form.Size == screen.Size, "and takes the whole work area: " + form.Size);
                    screen = new Rectangle(0, 0, 950, 600);
                    typeof(Form).GetMethod("OnResizeEnd", BindingFlags.Instance | BindingFlags.NonPublic).Invoke(form, new object[] { EventArgs.Empty });
                    fits("on a lower screen with the same scaling");
                    screen = new Rectangle(0, 0, 1000, 700);
                    scaling(96);
                    Check(form.Size == normal, "back at 100% setup has its normal size: " + form.Size);
                }
            }
            finally
            {
                ScaledForm.WorkAreaOverride = null;
                Environment.SetEnvironmentVariable("MURMUR_SETUP_ISOLATED", isolated);
                Directory.Delete(folder, true);
            }
        }

        private static void CheckArguments()
        {
            Check(StartupArguments.IsSetup(new string[] { "--setup" }), "--setup opens the wizard");
            Check(!StartupArguments.IsSetup(new string[] { "--Setup" }) && !StartupArguments.IsSetup(new string[] { "--setup", "x" }), "setup switch is exact");
            Check(!StartupArguments.IsSetup(null) && !StartupArguments.IsSetup(new string[0]), "no args is the tray");
            Check(!StartupArguments.IsValidLaunch(new string[] { "--setup" }), "setup never reaches tray startup");
            Check(!StartupArguments.IsSettings(new string[] { "--setup" }) && !StartupArguments.IsSetup(new string[] { "--settings" }), "setup and settings are distinct");
        }

        private static void CheckFirstRun()
        {
            string folder = TempFolder();
            try
            {
                string path = Path.Combine(folder, "settings.ini");
                // Fresh install: no file, no log.
                AppSettings fresh = AppSettings.Load(path);
                Check(!fresh.SetupCompleted && fresh.SetupPrompts == 0, "a missing settings.ini is a new install");
                Check(FirstRun.Decide(false, false, fresh) == FirstRunAction.Offer, "fresh install offers setup");
                // Used before on defaults: a log but no settings.ini.
                Check(FirstRun.Decide(false, true, AppSettings.Load(path)) == FirstRunAction.MarkCompleted, "a used install without settings.ini is marked done");

                // Existing settings.ini from before the feature (no SetupCompleted key).
                File.WriteAllText(path, "DictationShortcut=RCtrl\r\nAutoPaste=True\r\n");
                AppSettings legacy = AppSettings.Load(path);
                Check(legacy.SetupCompleted, "an existing settings.ini without the key counts as completed");
                Check(FirstRun.Decide(true, true, legacy) == FirstRunAction.None, "existing users are never forced through setup");
                legacy.Save(path);
                Check(File.ReadAllText(path).Contains("SetupCompleted=True"), "upgrade writes the completed marker");

                // The marker: offered on the first and second start, then never again.
                AppSettings pending = new AppSettings();
                pending.SetupPrompts = 1;
                pending.Save(path);
                AppSettings second = AppSettings.Load(path);
                Check(!second.SetupCompleted && second.SetupPrompts == 1, "SetupCompleted=False and the offer count round-trip");
                Check(FirstRun.Decide(true, true, second) == FirstRunAction.Offer, "closing early offers setup once more");
                second.SetupPrompts = 2;
                Check(FirstRun.Decide(true, true, second) == FirstRunAction.None, "then it never nags");
                second.SetupCompleted = true;
                second.SetupPrompts = 0;
                Check(FirstRun.Decide(true, true, second) == FirstRunAction.None, "completed setup is never offered");
                Check(FirstRun.Decide(true, false, null) == FirstRunAction.None, "no settings, no decision");

                File.WriteAllText(path, "SetupCompleted=False\r\nSetupPrompts=99\r\n");
                Check(AppSettings.Load(path).SetupPrompts == 9, "offer count is clamped");
                File.WriteAllText(path, "SetupCompleted=maybe\r\n");
                Check(AppSettings.Load(path).SetupCompleted, "an unreadable marker keeps the existing-install default");
            }
            finally { Directory.Delete(folder, true); }
        }

        private static void CheckSyncFolders()
        {
            string profile = @"C:\Users\Ann";
            Dictionary<string, string> env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            env["OneDrive"] = @"C:\Users\Ann\OneDrive";
            Check(SyncFolders.Detect(@"C:\Users\Ann\OneDrive\Documents\Murmur Meetings", env, profile, null) == "OneDrive", "OneDrive env var");
            Check(SyncFolders.Detect(@"C:\Users\Ann\OneDrive", env, profile, null) == "OneDrive", "the sync root itself");
            Check(SyncFolders.Detect(@"C:\Users\Ann\OneDriveX\Meetings", env, null, null) == null, "a sibling with the same prefix is not inside");
            Check(SyncFolders.Detect(@"C:\Users\Ann\Documents\Murmur Meetings", env, profile, null) == null, "a plain Documents folder is local");
            Dictionary<string, string> business = new Dictionary<string, string>();
            business["OneDriveCommercial"] = @"D:\OneDrive - Contoso";
            Check(SyncFolders.Detect(@"d:\onedrive - contoso\Murmur", business, profile, null) == "OneDrive", "OneDriveCommercial, case-insensitive");
            Dictionary<string, string> consumer = new Dictionary<string, string>();
            consumer["OneDriveConsumer"] = @"E:\Sync\OneDrive\";
            Check(SyncFolders.Detect(@"E:\Sync\OneDrive\Meetings", consumer, profile, null) == "OneDrive", "OneDriveConsumer with a trailing slash");
            Check(SyncFolders.Detect(@"C:\Users\Ann\OneDrive - Fabrikam\Meetings", null, profile, null) == "OneDrive", "OneDrive folder without env vars");
            Check(SyncFolders.Detect(@"C:\Users\Ann\Dropbox\Meetings", null, profile, null) == "Dropbox", "default Dropbox folder");
            Check(SyncFolders.Detect(@"C:\Users\Ann\Google Drive\Meetings", null, profile, null) == "Google Drive", "Google Drive folder in the profile");
            Check(SyncFolders.Detect(@"G:\My Drive\Meetings", null, profile, null) == "Google Drive", "Google Drive for desktop drive");
            Check(SyncFolders.Detect(@"G:\Shared drives\Team\Meetings", null, profile, null) == "Google Drive", "Google shared drives");
            IList<string> dropbox = SyncFolders.DropboxRoots("{\"personal\": {\"path\": \"D:\\\\Dropbox (Personal)\", \"host\": 1}, \"business\": {\"path\": \"D:\\\\Dropbox (Work)\"}}");
            Check(dropbox.Count == 2 && dropbox[0] == @"D:\Dropbox (Personal)" && dropbox[1] == @"D:\Dropbox (Work)", "Dropbox info.json paths");
            Check(SyncFolders.Detect(@"D:\Dropbox (Work)\Calls", null, profile, dropbox) == "Dropbox", "Dropbox folder on another drive");
            Check(SyncFolders.DropboxRoots(null).Count == 0 && SyncFolders.DropboxRoots("not json").Count == 0, "bad info.json is ignored");
            Check(SyncFolders.Detect("", env, profile, null) == null && SyncFolders.Detect("relative\\path", null, null, null) == null, "empty or relative paths");
        }

        private static void CheckWritableFolder()
        {
            string folder = TempFolder();
            try
            {
                string error;
                Check(FolderCheck.TryWritable(folder, out error) && error == null, "a temp folder is writable");
                Check(Directory.GetFileSystemEntries(folder).Length == 0, "the test file is deleted");
                string nested = Path.Combine(folder, "a", "b");
                Check(FolderCheck.TryWritable(nested, out error), "a missing folder can be created");
                Check(!Directory.Exists(Path.Combine(folder, "a")), "folders the check created are removed again");
                File.WriteAllText(Path.Combine(folder, "file"), "x");
                Check(!FolderCheck.TryWritable(Path.Combine(folder, "file", "below"), out error) && error != null, "a path through a file fails with a reason");
                Check(!FolderCheck.TryWritable("relative", out error) && error != null, "relative paths are refused");
                string readOnly = Path.Combine(folder, "ro");
                Directory.CreateDirectory(readOnly);
                System.Security.AccessControl.DirectorySecurity security = Directory.GetAccessControl(readOnly);
                System.Security.Principal.SecurityIdentifier me = System.Security.Principal.WindowsIdentity.GetCurrent().User;
                security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(me,
                    System.Security.AccessControl.FileSystemRights.CreateFiles, System.Security.AccessControl.AccessControlType.Deny));
                Directory.SetAccessControl(readOnly, security);
                Check(!FolderCheck.TryWritable(readOnly, out error) && error != null, "a folder that refuses new files fails");
                security.RemoveAccessRule(new System.Security.AccessControl.FileSystemAccessRule(me,
                    System.Security.AccessControl.FileSystemRights.CreateFiles, System.Security.AccessControl.AccessControlType.Deny));
                Directory.SetAccessControl(readOnly, security);
            }
            finally { Directory.Delete(folder, true); }
        }

        private static DriveFacts Drive(string name, bool isFixed, long freeGb)
        {
            return new DriveFacts { Name = name, IsFixed = isFixed, IsReady = true, FreeBytes = freeGb << 30 };
        }

        private static void CheckDriveAdvice()
        {
            string root = @"C:\Users\Ann\AppData\Local\Murmur\data\models";
            Check(DriveAdvice.SuggestModelsRoot(root, new DriveFacts[] { Drive(@"C:\", true, 50), Drive(@"D:\", true, 900) }) == null, "enough space: keep the default");
            Check(DriveAdvice.SuggestModelsRoot(root, new DriveFacts[] { Drive(@"C:\", true, 6), Drive(@"D:\", true, 400), Drive(@"E:\", true, 900) }) == @"E:\Murmur\models", "low space: the roomiest fixed drive");
            Check(DriveAdvice.SuggestModelsRoot(root, new DriveFacts[] { Drive(@"C:\", true, 6), Drive(@"F:\", false, 900) }) == null, "removable drives are never suggested");
            Check(DriveAdvice.SuggestModelsRoot(root, new DriveFacts[] { Drive(@"C:\", true, 6), Drive(@"D:\", true, 8) }) == null, "no other drive with 10 GB");
            Check(DriveAdvice.SuggestModelsRoot(root, new DriveFacts[] { Drive(@"C:\", true, 9), new DriveFacts { Name = @"D:\", IsFixed = true, IsReady = false } }) == null, "drives that aren't ready are skipped");
            Check(DriveAdvice.SuggestModelsRoot(@"D:\models", new DriveFacts[] { Drive(@"C:\", true, 500), Drive(@"D:\", true, 2) }) == @"C:\Murmur\models", "applies to any current drive");
            Check(DriveAdvice.SuggestModelsRoot(null, new DriveFacts[0]) == null, "no root, no advice");
            Check(DriveAdvice.FreeBytes(Path.GetTempPath()) > 0 && DriveAdvice.FreeBytes("relative") != 0, "free space of a real drive");
            Check(SetupStep.FormatFree(5L << 30, @"D:\x").Contains("D:") && SetupStep.FormatFree(-1, @"D:\x") == "Free space unknown", "free space text");
        }

        private static void CheckSettingsRoundTrip()
        {
            string folder = TempFolder();
            try
            {
                string path = Path.Combine(folder, "settings.ini");
                AppSettings s = new AppSettings();
                s.SetupCompleted = true;
                s.SetupPrompts = 2;
                s.MeetingsDirectory = @"D:\Meetings";
                s.ModelsDirectory = @"D:\Murmur\models";
                s.MeetingConsentAcknowledged = true;
                s.Save(path);
                AppSettings back = AppSettings.Load(path);
                Check(back.SetupCompleted && back.SetupPrompts == 2, "setup fields round-trip");
                Check(back.MeetingsDirectory == @"D:\Meetings" && back.ModelsDirectory == @"D:\Murmur\models" && back.MeetingConsentAcknowledged, "folders and consent round-trip");
                Check(!File.Exists(path + ".tmp"), "atomic save leaves no temp file");
                Check(SettingsDiff.Compare(s, back) == SettingsChange.None, "setup fields need no tray action");
                AppSettings marked = AppSettings.Load(path);
                marked.SetupCompleted = false;
                Check(SettingsDiff.Compare(back, marked) == SettingsChange.None, "the marker alone changes nothing in the tray");
            }
            finally { Directory.Delete(folder, true); }
        }

        private static void CheckChoices()
        {
            AppSettings start = new AppSettings();
            SetupChoices choices = SetupChoices.From(start);
            AppSettings untouched = new AppSettings();
            untouched.AutoPaste = true;           // changed elsewhere (tray menu) while the wizard is open
            untouched.Placement = OverlayPlacement.TopCenter;
            choices.ApplyTo(untouched);
            Check(untouched.AutoPaste && untouched.Placement == OverlayPlacement.TopCenter, "unchanged choices never overwrite other changes");

            choices.Dictation = ShortcutBinding.Parse("RCtrl");
            choices.Mode = ShortcutMode.Hold;
            choices.ModelsDirectory = @"D:\Murmur\models";
            choices.LocalModelId = "cohere-transcribe-nano-Q8_0";
            choices.MeetingConsent = true;
            choices.MeetingsDirectory = @"D:\Meetings";
            AppSettings target = new AppSettings();
            target.KeepHistory = false;
            choices.ApplyTo(target);
            Check(target.DictationShortcut.ToString() == "RCtrl" && target.ShortcutMode == ShortcutMode.Hold, "changed choices are written");
            Check(target.ModelsDirectory == @"D:\Murmur\models" && target.LocalModelId == "cohere-transcribe-nano-Q8_0", "model choices are written");
            Check(target.MeetingConsentAcknowledged && target.MeetingsDirectory == @"D:\Meetings" && !target.KeepHistory, "meetings choices are written, others kept");

            choices.MarkSaved();
            AppSettings later = new AppSettings();
            later.ShortcutMode = ShortcutMode.Toggle;   // changed in Settings after the wizard saved
            choices.ApplyTo(later);
            Check(later.ShortcutMode == ShortcutMode.Toggle, "after a save, only newer wizard changes are written");

            AppSettings consented = new AppSettings();
            consented.MeetingConsentAcknowledged = true;
            SetupChoices keep = SetupChoices.From(consented);
            keep.MeetingConsent = false;
            AppSettings again = new AppSettings();
            again.MeetingConsentAcknowledged = true;
            keep.ApplyTo(again);
            Check(again.MeetingConsentAcknowledged, "skipping meetings never withdraws an earlier consent");
        }

        private static void CheckLiveWords()
        {
            AppSettings fresh = new AppSettings();
            Check(SetupChoices.From(fresh).LivePreview == LivePreviewMode.CaptionPill && LiveWordChoices.IndexOf(LivePreviewMode.CaptionPill) == 0, "today's default is the first answer");
            Check(LiveWordChoices.For(LivePreviewMode.TypeLive).Length == 3 && LiveWordChoices.For(LivePreviewMode.Both).Length == 4, "three answers, and Both only for someone who has it");
            foreach (LivePreviewMode mode in Enum.GetValues(typeof(LivePreviewMode)))
            {
                int index = LiveWordChoices.IndexOf(mode);
                Check(index >= 0 && index < LiveWordChoices.For(mode).Length && LiveWordChoices.At(index) == mode, "running setup again shows " + mode);
                AppSettings had = new AppSettings();
                had.LivePreview = mode;
                AppSettings target = new AppSettings();
                target.LivePreview = mode;
                SetupChoices.From(had).ApplyTo(target);
                Check(target.LivePreview == mode, "an untouched answer keeps " + mode);
            }
            SetupChoices choices = SetupChoices.From(fresh);
            choices.LivePreview = LivePreviewMode.TypeLive;
            AppSettings saved = new AppSettings();
            choices.ApplyTo(saved);
            Check(saved.LivePreview == LivePreviewMode.TypeLive, "a new answer is saved");
        }

        private static void CheckMessages()
        {
            HashSet<uint> ids = new HashSet<uint>();
            foreach (string name in new string[] { SettingsIpc.SettingsChanged, SettingsIpc.SuspendShortcuts, SettingsIpc.ResumeShortcuts,
                SettingsIpc.HistoryDelete, SettingsIpc.HistoryClear })
            {
                uint id = SettingsIpc.Id(name);
                Check(id >= 0xC000, "registered message " + name);
                Check(ids.Add(id), "distinct message " + name);
            }
            // The tray's message window routes the message to its handler.
            using (TrayMessageWindow window = new TrayMessageWindow())
            {
                bool changed = false;
                window.SettingsChanged = delegate { changed = true; };
                SendTo(window, SettingsIpc.SettingsChanged, IntPtr.Zero, IntPtr.Zero);
                Check(changed, "settings changed reaches the tray");
            }
        }

        // Regression: SuspendShortcuts trusted any process named like Murmur, including
        // the tray's own message window. Peers must be another process with the same image path.
        private static void CheckIpcPeers()
        {
            string self = System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName;
            int selfPid = System.Diagnostics.Process.GetCurrentProcess().Id;
            Check(!IpcPeer.IsSibling(selfPid, selfPid, self, self), "own process is not a peer");
            Check(IpcPeer.IsSibling(selfPid + 1, selfPid, self.ToUpperInvariant(), self), "same image path (any case) is a peer");
            Check(!IpcPeer.IsSibling(selfPid + 1, selfPid, Path.Combine(Path.GetTempPath(), "Murmur.exe"), self), "same name, other path is not a peer");
            Check(!IpcPeer.IsSibling(selfPid + 1, selfPid, null, self), "unreadable image is not a peer");
            Check(!IpcPeer.IsSiblingProcess(selfPid), "IsSiblingProcess rejects the tray itself");
            Check(IpcPeer.ImagePath(selfPid) != null && String.Equals(IpcPeer.ImagePath(selfPid), self, StringComparison.OrdinalIgnoreCase), "image path query");

            using (System.Diagnostics.Process good = StartPeer(SetupProgram.WindowTitle))
            {
                try
                {
                    Check(IpcPeer.IsSiblingProcess(good.Id), "a second process of the same exe is a peer");
                }
                finally
                {
                    try { if (!good.HasExited) { good.Kill(); good.WaitForExit(5000); } } catch (Exception) { }
                }
            }
        }

        private static System.Diagnostics.Process StartPeer(string title)
        {
            string self = System.Diagnostics.Process.GetCurrentProcess().MainModule.FileName;
            var info = new System.Diagnostics.ProcessStartInfo(self, "--peer-window \"" + title + "\"");
            info.UseShellExecute = false;
            info.CreateNoWindow = true;
            return System.Diagnostics.Process.Start(info);
        }

        private sealed class QuietForm : System.Windows.Forms.Form
        {
            protected override bool ShowWithoutActivation { get { return true; } }
        }

        // A minimized, never-activated top-level window that exits by itself after 30 s.
        private static int PeerWindow(string title)
        {
            using (QuietForm form = new QuietForm())
            {
                form.Text = title;
                form.ShowInTaskbar = false;
                form.WindowState = System.Windows.Forms.FormWindowState.Minimized;
                form.StartPosition = System.Windows.Forms.FormStartPosition.Manual;
                form.Location = new System.Drawing.Point(-32000, -32000);
                var timer = new System.Windows.Forms.Timer { Interval = 30000 };
                timer.Tick += delegate { form.Close(); };
                timer.Start();
                System.Windows.Forms.Application.Run(form);
            }
            return 0;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

        private static void SendTo(TrayMessageWindow window, string name, IntPtr wParam, IntPtr lParam)
        {
            SendMessage(window.Handle, SettingsIpc.Id(name), wParam, lParam);
        }

        // Wizard buttons by token, not by paint (no window is shown): secondaries are Card with a
        // LineStrong edge so they read as buttons on Window; only the primary keeps the Ink fill.
        private static void CheckWizardButtons()
        {
            using (System.Windows.Forms.Button secondary = SetupStep.FlatButton("Back", false))
            using (System.Windows.Forms.Button primary = SetupStep.FlatButton("Next", true))
            {
                Check(secondary.BackColor.ToArgb() == Murmur.App.Ui.Theme.Card.ToArgb()
                    && secondary.FlatAppearance.BorderColor.ToArgb() == Murmur.App.Ui.Theme.LineStrong.ToArgb(), "wizard secondary button is Card with LineStrong edge");
                Check(primary.BackColor.ToArgb() == Murmur.App.Ui.Theme.Text.ToArgb()
                    && primary.FlatAppearance.BorderColor.ToArgb() == Murmur.App.Ui.Theme.Text.ToArgb(), "wizard primary button keeps the Ink fill");
            }
        }

        // Only kind == "model" is a speech transcription model: installing Silero VAD or the
        // diarization model alone must never satisfy the Offline model step.
        private static void CheckSpeechModelKindFilter()
        {
            string folder = TempFolder();
            try
            {
                var store = new ModelStore(folder);
                WriteInstalled(store, EmbeddedModelCatalog.CreateVad());
                WriteInstalled(store, EmbeddedModelCatalog.CreateDiarization());
                IList<InstalledModel> installed = store.ListInstalled();
                Check(installed.Count == 2, "VAD and diarization markers are listed as installed");
                Check(installed.FirstOrDefault(item => item.Kind == "model") == null, "VAD and diarization do not count as an installed speech model");
                Check(LocalModels.Scan(folder).Count == 0, "VAD and diarization are excluded from the speech model scan");
                ModelEntry speech = EmbeddedModelCatalog.Create().Entries.First(entry => entry.Kind == "model");
                WriteInstalled(store, speech);
                InstalledModel found = store.ListInstalled().FirstOrDefault(item => item.Kind == "model");
                Check(found != null && found.Id == speech.Id, "a speech model kind counts as installed");
            }
            finally { Directory.Delete(folder, true); }
        }

        private static void WriteInstalled(ModelStore store, ModelEntry entry)
        {
            string folder = store.ModelDirectory(entry.Id);
            Directory.CreateDirectory(folder);
            ModelFile file = entry.Files[0];
            string path = Path.Combine(folder, file.FileName);
            using (var stream = File.Create(path)) stream.SetLength(file.SizeBytes);
            ModelStore.WriteMarker(folder, new InstallRecord
            {
                id = entry.Id, kind = entry.Kind, displayName = entry.DisplayName,
                family = entry.Family, runtime = entry.Runtime, catalogVersion = 2,
                files = new[] { new InstalledFile { fileName = file.FileName, sizeBytes = file.SizeBytes, sha256 = file.Sha256 } }
            });
        }

        private static void CheckSpeechDetector()
        {
            SpeechDetector quiet = new SpeechDetector();
            for (int i = 0; i < 200; i++) quiet.Feed(0.2f, 40);   // fan noise, about -48 dBFS, for 8 s
            Check(!quiet.Detected, "room noise is not speech");
            SpeechDetector knock = new SpeechDetector();
            knock.Feed(0.9f, 40); knock.Feed(0.9f, 40); knock.Feed(0.1f, 40);
            Check(!knock.Detected, "a short knock is not speech");
            SpeechDetector speech = new SpeechDetector();
            for (int i = 0; i < 10; i++) { speech.Feed(0.5f, 40); speech.Feed(0.1f, 40); }
            Check(speech.Detected && Math.Abs(speech.Peak - 0.5f) < 0.001f, "speech-level audio over 300 ms in total");
            SpeechDetector stalled = new SpeechDetector();
            stalled.Feed(0.6f, 5000);
            Check(!stalled.Detected, "one stalled tick counts at most 100 ms");
            speech.Reset();
            Check(!speech.Detected && speech.Peak == 0, "reset");
        }

        private static void CheckKeyTranslate()
        {
            Check(KeyTranslate.ToHookVk(0x11, true, 0x1D) == 0xA3 && KeyTranslate.ToHookVk(0x11, false, 0x1D) == 0xA2, "right and left Ctrl");
            Check(KeyTranslate.ToHookVk(0x12, true, 0x38) == 0xA5 && KeyTranslate.ToHookVk(0x12, false, 0x38) == 0xA4, "right and left Alt");
            Check(KeyTranslate.ToHookVk(0x10, false, 0x36) == 0xA1 && KeyTranslate.ToHookVk(0x10, false, 0x2A) == 0xA0, "right and left Shift");
            Check(KeyTranslate.ToHookVk(0x20, false, 0x39) == 0x20, "other keys pass through");
            Check(MicDevice.IsHandsFree("Headset (CMF Headphone Pro)", "BTHHFENUM"), "Windows 11 Bluetooth hands-free endpoint by enumerator");
            Check(MicDevice.IsHandsFree("Headset (Jabra Hands-Free AG Audio)", null), "older hands-free names");
            Check(!MicDevice.IsHandsFree("Microphone (Realtek(R) Audio)", "HDAUDIO") && !MicDevice.IsHandsFree("Headset Microphone (Jabra Evolve)", "USB"), "wired and USB microphones");
            Check(!MicDevice.IsHandsFree(null, null), "unknown device");

            // The probe feeds the same machine as the tray hook: Right Ctrl alone starts a take,
            // Ctrl+Space starts one, and paste-last is reported separately.
            ShortcutMachine machine = new ShortcutMachine();
            ShortcutConfig config = new ShortcutConfig();
            config.Dictation = ShortcutBinding.Parse("RCtrl");
            config.PasteLast = ShortcutBinding.Parse("Ctrl+Alt+V");
            config.Mode = ShortcutMode.Hybrid;
            machine.Configure(config);
            InputResult down = machine.Feed(new InputEvent(KeyTranslate.ToHookVk(0x11, true, 0x1D), true, 1000));
            Check(down.Action == ShortcutAction.Start, "Right Ctrl from a window message starts a take");
            machine.Feed(new InputEvent(KeyTranslate.ToHookVk(0x11, true, 0x1D), false, 1100));
            machine.SetTakeActive(false);
            machine.Feed(new InputEvent(KeyTranslate.ToHookVk(0x11, false, 0x1D), true, 2000));
            machine.Feed(new InputEvent(KeyTranslate.ToHookVk(0x12, false, 0x38), true, 2010));
            InputResult paste = machine.Feed(new InputEvent(0x56, true, 2020));
            Check(paste.Action == ShortcutAction.PasteLast, "Ctrl+Alt+V from window messages is paste last");
        }
    }
}
