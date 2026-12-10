// UiShots: off-screen screenshot harness for the Murmur UI audit.
//
// This is a development tool only. It is compiled (by scripts/ui-shots.mjs)
// from the real app sources plus this file, with /main:Murmur.UiShots.Program,
// so it can construct the app's internal forms directly. It is never part of
// the shipped Murmur.exe (scripts/build.mjs only compiles src/App, and
// scripts/package.mjs only zips Murmur.exe/Install.ps1/README.txt).
//
// Safety rules enforced here:
// - Every window is created at (-32000,-32000) with WS_EX_NOACTIVATE and
//   SW_SHOWNOACTIVATE; SetForegroundWindow is never called and no real
//   keyboard/mouse input is sent. State changes are plain property sets.
// - Data lives beside this exe (AppDataLocation: <exeDir>\data), which the
//   driver puts under D:\murmur-dev\tmp. Only fake history/stats/settings
//   are seeded there. The microphone is never opened: the setup
//   Microphone page is built without its meter, and Teach-a-word is shown
//   in its not-ready state (no model in the scratch store).
// - Every form opened is closed again; the run logs the foreground window
//   before/after so any accidental activation is visible in harness.log.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Murmur.App;
using Murmur.App.Core;
using Murmur.App.Meetings;
using Murmur.App.Settings;
using Murmur.App.Setup;
using Murmur.App.Update;
using Murmur.App.Ui;

namespace Murmur.UiShots
{
    internal static class UiShotProgram
    {
        private static TextWriter _log;
        private static string[] _args;
        private static string _outDir;
        private static string _dataDir;
        private static readonly List<string> IndexLines = new List<string>();
        private static readonly List<string> Failures = new List<string>();
        private static IntPtr _foregroundAtStart;

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr window, int command);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
        private static extern IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool PrintWindow(IntPtr window, IntPtr dc, uint flags);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr window, out Rect rect);

        [StructLayout(LayoutKind.Sequential)]
        private struct Rect { public int Left, Top, Right, Bottom; }

        private const int GwlExStyle = -20;
        private const long WsExNoActivate = 0x08000000;
        private const int SwShowNoActivate = 4;
        private const uint SwpNoSize = 0x0001;
        private const uint SwpNoActivate = 0x0010;
        private const uint SwpShowWindow = 0x0040;
        private const int Offscreen = -32000;

        // STA is required: controls with AllowDrop (FilesPane) register for
        // OLE drag-and-drop, which throws ThreadStateException on an MTA
        // thread. The exception handlers below guarantee the harness never
        // shows a dialog: every failure is logged and exits non-zero.
        [STAThread]
        public static int Main(string[] args)
        {
            _args = args;
            bool harnessMode = args != null && args.Length >= 1 && !args[0].StartsWith("--", StringComparison.Ordinal);
            string earlyLog = harnessMode
                ? Path.Combine(Path.GetFullPath(args[0]), "harness.log")
                : Path.Combine(Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location), "uishots-child.log");
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e)
            {
                LogFatal(earlyLog, "ThreadException", e.Exception);
                Environment.Exit(3);
            };
            AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs e)
            {
                LogFatal(earlyLog, "UnhandledException", e.ExceptionObject as Exception);
                Environment.Exit(3);
            };

            // Child switches the app itself invokes with this exe's path
            // (hardware probe, ASR worker, hardware summary) must behave
            // exactly like Murmur.exe, so forward them untouched.
            if (StartupArguments.IsHardwareFacts(args) || StartupArguments.IsHardwareSummary(args)
                || StartupArguments.IsAsrWorker(args) || StartupArguments.IsSettings(args)
                || StartupArguments.IsSetup(args) || StartupArguments.IsSettingsFiles(args))
            {
                return global::Murmur.App.Program.Main(args);
            }
            if (args == null || args.Length < 1 || args.Length > 2)
            {
                return 2;
            }
            if (args.Length == 2 && args[1] != "--overlay-only")
            {
                return 2;
            }
            _outDir = Path.GetFullPath(args[0]);
            Directory.CreateDirectory(_outDir);
            using (FileStream stream = new FileStream(Path.Combine(_outDir, "harness.log"), FileMode.Create, FileAccess.Write, FileShare.Read))
            using (StreamWriter writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                _log = writer;
                Log("UiShots starting. args=" + String.Join(" ", args));
                try
                {
                    Run();
                }
                catch (Exception error)
                {
                    Log("FATAL: " + error);
                    Failures.Add("harness crashed: " + error.Message);
                }
                Log("Foreground at start vs end: " + _foregroundAtStart + " / " + GetForegroundWindow());
                WriteIndex();
                writer.Flush();
            }
            return Failures.Count == 0 ? 0 : 1;
        }

        private static void Run()
        {
            SettingsProgram.EnableDpiAwareness();
            Theme.EnableProcessDarkMode();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            _foregroundAtStart = GetForegroundWindow();
            Log("Foreground window at start: " + _foregroundAtStart);

            bool overlayOnly = _args != null && _args.Length == 2;
            _dataDir = Path.Combine(AppDataLocation.Root, "app");
            Directory.CreateDirectory(_dataDir);
            SeedData();
            if (overlayOnly)
            {
                CaptureOverlay();
                Log("Open forms left: " + Application.OpenForms.Count);
                return;
            }

            SettingsForm settings = null;
            try
            {
                settings = new SettingsForm(_dataDir);
                ShowOffscreen(settings);
                Pump(500);
                CaptureSettingsPanes(settings);
                CaptureDialogs(settings);
                CaptureMenus(settings);
            }
            finally
            {
                if (settings != null) { CloseForm(settings); }
            }

            try { CaptureSettingsHistoryOff(); }
            catch (Exception error) { Fail("settings-history-off", error); RestoreHistoryOn(); }

            try { CaptureSetup(); }
            catch (Exception error) { Fail("setup", error); }

            try { CaptureOverlay(); }
            catch (Exception error) { Fail("overlay", error); }

            try { CaptureMeetingPrompt(); }
            catch (Exception error) { Fail("meeting-prompt", error); }

            Log("Open forms left: " + Application.OpenForms.Count);
            foreach (Form open in Application.OpenForms) Log("  still open: " + open.Text + " handle=" + open.Handle);
        }

        // ---------- seeding (isolated scratch data only) ----------

        private static string SettingsPath { get { return Path.Combine(_dataDir, "settings.ini"); } }
        private static string HistoryPath { get { return Path.Combine(_dataDir, "history.dat"); } }
        private static string StatsPath { get { return Path.Combine(_dataDir, "stats.dat"); } }

        private static void SeedData()
        {
            Directory.CreateDirectory(Path.Combine(AppDataLocation.Root, "sample-meetings"));
            Directory.CreateDirectory(Path.Combine(AppDataLocation.Root, "sample-models"));
            AppSettings settings = new AppSettings();
            settings.MeetingsDirectory = Path.Combine(AppDataLocation.Root, "sample-meetings");
            settings.ModelsDirectory = Path.Combine(AppDataLocation.Root, "sample-models");
            settings.KeepHistory = true;
            settings.AutoPaste = false;
            settings.MeetingDetection = false;
            settings.Save(SettingsPath);

            TranscriptHistory history = new TranscriptHistory(HistoryPath, 200);
            history.Clear();
            history.Add("The quick brown fox jumps over the lazy dog near the river bank.");
            Thread.Sleep(15);
            history.Add("Please send the invoice to accounting before Friday afternoon.\r\nSecond line of the same transcript.");
            Thread.Sleep(15);
            history.Add("We reviewed the budget numbers and agreed to revisit the hiring plan next week.");

            using (UsageStats stats = new UsageStats(StatsPath))
            {
                Random random = new Random(42);
                for (int day = 39; day >= 0; day--)
                {
                    DateTime when = DateTime.Today.AddDays(-day);
                    int takes = 1 + random.Next(6);
                    for (int take = 0; take < takes; take++)
                    {
                        int words = 20 + random.Next(180);
                        stats.Record(when.AddMinutes(take * 37), words, words * 6, words * 900L, take % 3 == 0 ? StatsEngine.Local : StatsEngine.Claude);
                    }
                }
                stats.Flush();
            }

            TextRules rules = new TextRules();
            rules.Replacements.Add(new ReplacementRule { From = "murmur app", To = "Murmur", Enabled = true });
            rules.Replacements.Add(new ReplacementRule { From = "vs code", To = "VS Code", Enabled = true });
            rules.Vocabulary.Add(new VocabularyRule { Term = "Kubernetes", SoundsLike = new string[] { "cooper netties", "kubernetes" }, Enabled = true });
            rules.Vocabulary.Add(new VocabularyRule { Term = "PostgreSQL", SoundsLike = new string[] { "postgress" }, Enabled = true });
            rules.Snippets.Add(new SnippetRule { Trigger = "my signature", Text = "Kind regards,\r\nSample User", Enabled = true, Anywhere = false });
            rules.Save(AppDataLocation.TextRulesPath);
            Log("Seeded isolated data under " + _dataDir);
        }

        private static void RestoreHistoryOn()
        {
            try
            {
                AppSettings settings = AppSettings.Load(SettingsPath);
                settings.KeepHistory = true;
                settings.Save(SettingsPath);
            }
            catch (Exception error) { Log("restore history-on failed: " + error.Message); }
        }

        // ---------- settings window ----------

        private static readonly string[] PaneNames = { "General", "Shortcuts", "Paste", "Engine", "Text", "Models", "Meetings", "Files", "History", "Stats", "About" };

        private static void CaptureSettingsPanes(SettingsForm form)
        {
            Size normalClient = form.ClientSize;
            foreach (string paneName in PaneNames)
            {
                Step("settings pane " + paneName, delegate
                {
                    form.ShowPaneByName(paneName);
                    Pump(PanePumpMs(paneName));
                    Panel pane = GetPane(form, paneName);
                    if (paneName == "General") { FitAndPrint(form, pane, "settings-general-01-history-on.png", "Settings > General (history on: limit enabled)"); CaptureTitleBar(form); }
                    else if (paneName == "Shortcuts")
                    {
                        FitAndPrint(form, pane, "settings-shortcuts-01-hybrid.png", "Settings > Shortcuts (Hybrid mode, hold threshold enabled)");
                        ComboBox mode = FindControl<ComboBox>(pane, delegate(ComboBox c) { return c.AccessibleName == "Shortcut mode"; });
                        if (mode != null) { mode.SelectedIndex = 2; Pump(250); FitAndPrint(form, pane, "settings-shortcuts-02-toggle.png", "Settings > Shortcuts (Toggle mode: hold threshold disabled)"); mode.SelectedIndex = 0; Pump(250); }
                    }
                    else if (paneName == "Paste")
                    {
                        FitAndPrint(form, pane, "settings-paste-01-autopaste-off.png", "Settings > Paste (auto paste off: destination/Enter/return controls disabled)");
                        CheckBox auto = FindCheck(pane, "Paste automatically");
                        if (auto != null)
                        {
                            auto.Checked = true; Pump(250);
                            FitAndPrint(form, pane, "settings-paste-02-autopaste-on.png", "Settings > Paste (auto paste on: destination enabled)");
                            auto.Checked = false; Pump(250);
                        }
                    }
                    else if (paneName == "Text") CaptureTextPane(form, pane);
                    else if (paneName == "Meetings")
                    {
                        FitAndPrint(form, pane, "settings-meetings-01-detection-off.png", "Settings > Meetings (detection off: app checkboxes disabled)");
                        CheckBox detect = FindCheck(pane, "Ask to record when a meeting starts");
                        if (detect != null)
                        {
                            detect.Checked = true; Pump(300);
                            FitAndPrint(form, pane, "settings-meetings-02-detection-on.png", "Settings > Meetings (detection on: per-app checkboxes enabled)");
                            detect.Checked = false; Pump(250);
                        }
                    }
                    else if (paneName == "Files") CaptureFilesPane(form, pane);
                    else if (paneName == "History")
                    {
                        FitAndPrint(form, pane, "settings-history-01-none-selected.png", "Settings > History (seeded entries, nothing selected: Copy/Delete/Add disabled)");
                        ListView list = FindControl<ListView>(pane, delegate(ListView l) { return l.AccessibleName == "Recent transcripts"; });
                        if (list != null && list.Items.Count > 0) { list.Items[0].Selected = true; Pump(300); }
                        FitAndPrint(form, pane, "settings-history-02-selected.png", "Settings > History (first entry selected: preview filled, actions enabled)");
                        if (list != null && list.Items.Count > 0) { list.Items[0].Selected = false; Pump(200); }
                    }
                    else
                    {
                        string slug = paneName.ToLowerInvariant();
                        FitAndPrint(form, pane, "settings-" + slug + "-01.png", "Settings > " + paneName);
                    }
                    form.ClientSize = normalClient;
                    Pump(150);
                });
            }
        }

        private static int PanePumpMs(string paneName)
        {
            if (paneName == "Models") return 16000;   // hardware-summary child process
            if (paneName == "Engine" || paneName == "Meetings") return 1200;
            return 550;
        }

        private static void CaptureTextPane(SettingsForm form, Panel pane)
        {
            TabControl tabs = FindControl<TabControl>(pane, delegate(TabControl t) { return true; });
            FitAndPrint(form, pane, "settings-text-01-cleanup-replacements.png", "Settings > Text (clean-up toggles + Replacements tab; voice commands grid below)");
            if (tabs == null || tabs.TabCount < 4) return;
            tabs.SelectedIndex = 1; Pump(300);
            FitAndPrint(form, pane, "settings-text-02-vocabulary.png", "Settings > Text > Vocabulary tab (Add word / Teach a word buttons)");
            tabs.SelectedIndex = 2; Pump(300);
            FitAndPrint(form, pane, "settings-text-03-snippets.png", "Settings > Text > Snippets tab (Mid-dictation checkbox column)");
            tabs.SelectedIndex = 3; Pump(300);
            TextBox testIn = FindControl<TextBox>(pane, delegate(TextBox t) { return t.AccessibleName == "Test text, as if dictated"; });
            if (testIn != null) testIn.Text = "um so the murmur app on tuesday sorry wednesday costs 4000 dollars";
            Pump(300);
            FitAndPrint(form, pane, "settings-text-04-test.png", "Settings > Text > Test tab (sample input run through the rules)");
            tabs.SelectedIndex = 0; Pump(200);
        }

        private static void CaptureFilesPane(SettingsForm form, Panel pane)
        {
            FitAndPrint(form, pane, "settings-files-01-empty.png", "Settings > Files (empty queue, save next to source on)");
            CheckBox nextToSource = FindCheck(pane, "Save transcripts next to each source file");
            if (nextToSource != null) { nextToSource.Checked = false; Pump(300); }
            FitAndPrint(form, pane, "settings-files-02-choose-output.png", "Settings > Files (next-to-source off: \"Change output folder…\" enabled)");
            if (nextToSource != null) nextToSource.Checked = true;

            ListView queue = GetPrivateField<ListView>(pane, "_queue");
            ProgressBar progress = GetPrivateField<ProgressBar>(pane, "_progress");
            Label status = GetPrivateField<Label>(pane, "_status");
            if (queue != null)
            {
                ListViewItem item = new ListViewItem("sample-recording.wav");
                item.Tag = @"D:\murmur-dev\tmp\ui-shots\sample-recording.wav";
                item.SubItems.Add("Transcribing");
                queue.Items.Add(item);
            }
            if (progress != null) progress.Value = 450;
            if (status != null) status.Text = "Transcribing sample-recording.wav (chunk 2/6) - about 12s left";
            SetPrivateField(pane, "_running", true);
            InvokePrivate(pane, "UpdateButtons", null);
            Pump(350);
            FitAndPrint(form, pane, "settings-files-03-running.png", "Settings > Files (running state: fake queued file, progress at 45%, controls disabled)");
            SetPrivateField(pane, "_running", false);
            InvokePrivate(pane, "UpdateButtons", null);
            Pump(200);
        }

        private static void CaptureTitleBar(SettingsForm form)
        {
            // Whole-window PrintWindow already includes the non-client area;
            // save a titled crop of just the top strip for a closer look.
            // The harness never activates windows, so this is the inactive
            // frame; the dark active caption comes from Theme.ApplyDarkTitleBar.
            using (Bitmap whole = PrintWindowToBitmap(form))
            {
                int strip = Math.Min(whole.Height, Math.Max(36, form.Font.Height * 2));
                using (Bitmap crop = whole.Clone(new Rectangle(0, 0, whole.Width, strip), whole.PixelFormat))
                {
                    SavePng(crop, "settings-titlebar.png", "Settings window title bar strip (inactive frame: harness windows are never activated; caption colour is the dark DWM title bar)");
                }
            }
        }

        private static void CaptureSettingsHistoryOff()
        {
            AppSettings settings = AppSettings.Load(SettingsPath);
            settings.KeepHistory = false;
            settings.Save(SettingsPath);
            SettingsForm form = new SettingsForm(_dataDir);
            try
            {
                ShowOffscreen(form);
                Pump(500);
                Size normalClient = form.ClientSize;
                form.ShowPaneByName("General");
                Pump(600);
                FitAndPrint(form, GetPane(form, "General"), "settings-general-02-history-off.png", "Settings > General (history off: \"Keep the last\" disabled)");
                form.ClientSize = normalClient;
                form.ShowPaneByName("History");
                Pump(600);
                FitAndPrint(form, GetPane(form, "History"), "settings-history-00-off.png", "Settings > History with history turned off");
                form.ClientSize = normalClient;
            }
            finally
            {
                CloseForm(form);
                RestoreHistoryOn();
            }
        }

        // ---------- dialogs ----------

        private static void CaptureDialogs(SettingsForm host)
        {
            Step("dialog theme confirm", delegate
            {
                CaptureModal(delegate
                {
                    Theme.ShowConfirm(host, "Delete all saved transcripts? This cannot be undone.", "OK", "Cancel");
                }, host, "dialog-theme-confirm.png", "Theme.ShowConfirm example (dark confirm dialog, OK/Cancel)");
            });
            Step("dialog theme alert", delegate
            {
                CaptureModal(delegate
                {
                    Theme.ShowAlert(host, "Murmur needs the microphone permission before it can dictate. Open Windows Settings > Privacy > Microphone and allow desktop apps.");
                }, host, "dialog-theme-alert.png", "Theme.ShowAlert example (single OK button, long wrapped text)");
            });
            Step("dialog add word", delegate
            {
                CaptureModal(delegate
                {
                    string term, heard;
                    AddWordDialog.Ask(host, host, "Murmur", "murmer", out term, out heard);
                }, host, "dialog-add-to-vocabulary.png", "Add to vocabulary dialog (Correct spelling / Sounds like)");
            });
            Step("dialog snippet editor", delegate
            {
                object pane = GetPane(host, "Text");
                CaptureModal(delegate { InvokePrivate(pane, "EditSnippet", new object[] { 0 }); }, host, "dialog-snippet-editor.png", "Snippet text editor (Text > Snippets, Edit text)");
            });
            Step("dialog teach a word", delegate
            {
                using (TeachWordDialog dialog = new TeachWordDialog(host))
                {
                    ShowOffscreen(dialog);
                    Pump(4000);
                    PrintFormToFile(dialog, "dialog-teach-a-word.png", "Teach a word dialog (offline engine not ready in scratch store: Open Models shown; ready state needs a downloaded model)");
                    dialog.Close();
                }
            });
            Step("dialog update prompt", delegate
            {
                int[] result = new int[1];
                using (Form dialog = UpdateDialogs.Build("Murmur 0.3.0 is available (you have 0.2.0). Install now?\r\n\r\nMurmur closes, updates itself and starts again in a few seconds. Your settings, history and sign-in are kept.", "https://example.invalid/releases", new string[] { "Install", "Later", "Skip this version" }, result))
                {
                    ShowOffscreen(dialog);
                    dialog.TopMost = false;
                    Pump(800);
                    dialog.Invalidate(true);
                    dialog.Update();
                    Pump(200);
                    PrintFormSmart(dialog, "dialog-update-offer.png", "Update available prompt (Install / Later / Skip this version + Release notes link)");
                    dialog.Close();
                }
            });
            Step("dialog update confirm", delegate
            {
                int[] result = new int[1];
                using (Form dialog = UpdateDialogs.Build("Murmur will close now and install the update. Continue?", null, new string[] { "Yes, install", "Not now" }, result))
                {
                    ShowOffscreen(dialog);
                    dialog.TopMost = false;
                    Pump(800);
                    dialog.Invalidate(true);
                    dialog.Update();
                    Pump(200);
                    PrintFormSmart(dialog, "dialog-update-confirm.png", "Update confirmation dialog (two buttons, safe choice focused)");
                    dialog.Close();
                }
            });
        }

        // Runs a modal dialog owned by an off-screen host, captures it from a
        // timer tick inside the modal loop, then closes it without input.
        private static void CaptureModal(Action show, Form owner, string fileName, string description)
        {
            bool captured = false;
            bool busy = false;
            int ticks = 0;
            System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
            timer.Interval = 60;
            timer.Tick += delegate
            {
                ticks++;
                if (captured || busy) return;
                busy = true;
                Form modal = null;
                foreach (Form open in Application.OpenForms)
                {
                    if (open != owner && open.Visible) modal = open;
                }
                if (modal == null)
                {
                    busy = false;
                    if (ticks > 160) { timer.Stop(); }
                    return;
                }
                modal.StartPosition = FormStartPosition.Manual;
                SetWindowPos(modal.Handle, IntPtr.Zero, Offscreen, Offscreen, 0, 0, SwpNoSize | SwpNoActivate | SwpShowWindow);
                Pump(150);
                PrintFormToFile(modal, fileName, description);
                captured = true;
                timer.Stop();
                modal.Close();
            };
            timer.Start();
            try { show(); }
            finally { timer.Stop(); timer.Dispose(); }
            if (!captured) throw new InvalidOperationException("modal dialog was never captured");
        }

        // ---------- menus ----------

        private static void CaptureMenus(SettingsForm settingsForm)
        {
            Step("tray menu", delegate
            {
                List<TrayItem> items = new List<TrayItem>();
                items.Add(TrayHeader("Murmur  -  Ready"));
                items.Add(TrayHeader("Ctrl+Space to dictate"));
                items.Add(TrayEntry("Start dictation", false, false));
                items.Add(TrayEntry("Start meeting recording", false, false));
                items.Add(TrayEntry("Transcribe a file...", false, false));
                items.Add(TrayEntry("Auto paste", true, false));
                items.Add(TraySeparator());
                TrayItem recent = TrayEntry("Recent", false, false);
                recent.Children.Add(TrayEntry("The quick brown fox jumps over the lazy dog...   2m ago", false, false));
                recent.Children.Add(TrayEntry("Please send the invoice to accounting...   5m ago", false, false));
                recent.Children.Add(TraySeparator());
                recent.Children.Add(TrayEntry("Clear history", false, false));
                items.Add(recent);
                items.Add(TraySeparator());
                items.Add(TrayEntry("Settings...", false, false));
                items.Add(TrayEntry("Update Murmur...", false, false));
                items.Add(TrayEntry("Run setup...", false, false));
                TrayItem account = TrayEntry("Account", false, false);
                account.Children.Add(TrayEntry("Sign in to Claude...", false, false));
                account.Children.Add(TrayEntry("Run Claude first-time setup...", false, false));
                account.Children.Add(TraySeparator());
                account.Children.Add(TrayEntry("Restart Claude engine", false, false));
                items.Add(account);
                items.Add(TraySeparator());
                items.Add(TrayEntry("Quit Murmur", false, false));

                using (TrayIcon tray = new TrayIcon(delegate { return items; }, false))
                {
                    ContextMenuStrip menu = tray.MenuForTests;
                    CaptureStrip(menu, "tray-menu.png", "Tray context menu (representative idle items with headers, checks, separators and submenus)");
                }
            });
            Step("history context menu", delegate
            {
                Panel pane = GetPane(settingsForm, "History");
                ListView list = FindControl<ListView>(pane, delegate(ListView l) { return l.AccessibleName == "Recent transcripts"; });
                Control menuOwner = list != null ? (Control)list : pane;
                ContextMenuStrip menu = menuOwner.ContextMenuStrip;
                if (menu == null) throw new InvalidOperationException("history context menu not found");
                CaptureStrip(menu, "settings-history-context-menu.png", "History right-click menu (Add to vocabulary / Copy transcript)");
            });
        }

        private static TrayItem TrayEntry(string text, bool check, bool disabled)
        {
            TrayItem item = new TrayItem();
            item.Text = text;
            item.Checked = check;
            item.Enabled = !disabled;
            return item;
        }

        private static TrayItem TrayHeader(string text)
        {
            TrayItem item = TrayEntry(text, false, true);
            item.IsHeader = true;
            return item;
        }

        private static TrayItem TraySeparator()
        {
            TrayItem item = new TrayItem();
            item.IsSeparator = true;
            return item;
        }

        // Paints a ToolStrip/ContextMenuStrip without showing it. Falls back
        // to showing it at the off-screen point if the paint comes out blank.
        private static void CaptureStrip(ContextMenuStrip menu, string fileName, string description)
        {
            menu.CreateControl();
            menu.PerformLayout();
            Size preferred = menu.GetPreferredSize(new Size(2000, 2000));
            if (preferred.Width < 10)
            {
                menu.Size = new Size(320, Math.Max(120, menu.Font.Height * menu.Items.Count + 16));
                preferred = menu.Size;
            }
            using (Bitmap bitmap = new Bitmap(Math.Max(1, preferred.Width), Math.Max(1, preferred.Height)))
            {
                menu.DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size));
                if (!IsBlank(bitmap))
                {
                    // Trim trailing empty rows from the provisional height.
                    SavePng(bitmap, fileName, description);
                    return;
                }
            }
            Log("DrawToBitmap was blank for " + fileName + "; falling back to off-screen Show");
            menu.Show(new Point(Offscreen, Offscreen));
            Pump(400);
            try
            {
                PrintFormToFile(menu, fileName, description + " (shown off-screen for capture)");
            }
            finally
            {
                menu.Close();
            }
        }

        private static bool IsBlank(Bitmap bitmap)
        {
            int nonTransparent = 0;
            for (int y = 0; y < bitmap.Height; y += 3)
            {
                for (int x = 0; x < bitmap.Width; x += 3)
                {
                    if (bitmap.GetPixel(x, y).A > 0) nonTransparent++;
                }
            }
            return nonTransparent < 20;
        }

        // ---------- setup wizard ----------

        private static void CaptureSetup()
        {
            SetupForm form = new SetupForm(_dataDir);
            try
            {
                ShowOffscreen(form);
                Pump(500);
                Size normalClient = form.ClientSize;
                string[] slugs = { "welcome", "transcriber", "microphone", "offline-model", "shortcuts", "meetings", "try-it", "finish" };
                // Microphone (2) is captured last, built by hand: Go() would
                // start the real MicLevelMeter, and the harness never opens
                // the microphone.
                int[] order = { 0, 1, 3, 4, 5, 6, 7 };
                foreach (int index in order)
                {
                    int step = index;
                    Step("setup page " + slugs[step], delegate
                    {
                        form.Go(step);
                        Pump(step == SetupForm.OfflineModel ? 7000 : step == SetupForm.Transcriber ? 900 : 700);
                        Panel scrollable = GetSetupStepPanel(form, step);
                        if (step == SetupForm.Meetings)
                        {
                            FitAndPrint(form, scrollable, "setup-meetings-01-off.png", "Setup > Meetings (optional step off: details hidden)");
                            CheckBox enable = FindCheck(form, "Set up meeting recording");
                            if (enable != null) { enable.Checked = true; Pump(1500); }
                            FitAndPrint(form, scrollable, "setup-meetings-02-on-no-consent.png", "Setup > Meetings (on, consent unticked: folder/consent/shortcut shown, Next disabled)");
                            CheckBox consent = FindCheck(form, "I understand, and I'll tell people when it's required");
                            if (consent != null) consent.Checked = true;
                            Pump(300);
                            FitAndPrint(form, scrollable, "setup-meetings-03-on-consented.png", "Setup > Meetings (on with consent ticked)");
                        }
                        else
                        {
                            FitAndPrint(form, scrollable, "setup-" + slugs[step] + "-01.png", "Setup > " + SetupForm.StepNames[step]);
                        }
                        form.ClientSize = normalClient;
                        Pump(150);
                    });
                }
                Step("setup page microphone (no mic)", delegate
                {
                    ManualMicrophonePage(form);
                    Pump(500);
                    Panel scrollable = GetPrivateField<Panel>(form, "_content");
                    Panel stepPanel = null;
                    foreach (Control child in scrollable.Controls) if (child.Visible) stepPanel = child as Panel;
                    FitAndPrint(form, stepPanel != null ? stepPanel : scrollable, "setup-microphone-01.png", "Setup > Microphone (page built without opening a device; sample name and meter value are stand-ins)");
                    form.ClientSize = normalClient;
                });
            }
            finally
            {
                CloseForm(form);
            }
        }

        private static void ManualMicrophonePage(SetupForm form)
        {
            object step = InvokePrivate(form, "CreateStep", new object[] { SetupForm.Microphone });
            Panel panel = (Panel)step;
            Panel content = GetPrivateField<Panel>(form, "_content");
            panel.Dock = DockStyle.Fill;
            panel.Visible = false;
            panel.AccessibleName = SetupForm.StepNames[SetupForm.Microphone];
            content.Controls.Add(panel);
            ((SetupStep)step).Build();
            Theme.StyleTree(panel);
            foreach (Control child in content.Controls) child.Visible = child == panel;
            SetPrivateField(form, "_current", SetupForm.Microphone);
            StepStrip strip = GetPrivateField<StepStrip>(form, "_strip");
            strip.Current = SetupForm.Microphone;
            strip.Labels = SetupForm.StepNames;
            Label title = GetPrivateField<Label>(form, "_title");
            Label subtitle = GetPrivateField<Label>(form, "_subtitle");
            Button back = GetPrivateField<Button>(form, "_back");
            Button next = GetPrivateField<Button>(form, "_next");
            title.Text = ((SetupStep)step).Title;
            subtitle.Text = ((SetupStep)step).Subtitle;
            back.Visible = true;
            next.Text = "Next";
            form.MicNameRead = true;
            form.MicMissing = false;
            form.MicName = "Sample microphone (harness stand-in)";
            form.MicError = null;
            ((MicrophoneStep)step).ShowLevel(0.55f);
            ((SetupStep)step).RefreshView();
            next.Enabled = true;
        }

        private static Panel GetSetupStepPanel(SetupForm form, int index)
        {
            Array steps = GetPrivateFieldValue(form, "_steps") as Array;
            Panel panel = steps != null && index >= 0 && index < steps.Length ? steps.GetValue(index) as Panel : null;
            if (panel == null) throw new InvalidOperationException("setup step panel missing");
            return panel;
        }

        // ---------- overlay pill ----------

        private static void CaptureOverlay()
        {
            OverlayFramePresenter presenter = new OverlayFramePresenter();
            OverlayWindow overlay = new OverlayWindow(presenter);
            try
            {
                OverlayShot(overlay, presenter, OverlayMode.Starting, "", false, "overlay-starting.png", "Overlay pill: Starting (three pulsing dots)");
                WavePattern(overlay, 0.65f);
                OverlayShot(overlay, presenter, OverlayMode.Recording, "", false, "overlay-recording.png", "Overlay pill: Recording (red dot + live waveform bars)");
                OverlayShot(overlay, presenter, OverlayMode.Working, "", false, "overlay-working.png", "Overlay pill: Working (transcribing shimmer dots)");
                OverlayShot(overlay, presenter, OverlayMode.Done, "Copied", true, "overlay-done-copied.png", "Overlay pill: Done notice, compact check (\"Copied\")");
                OverlayShot(overlay, presenter, OverlayMode.Done, "Copied - press Ctrl+V to paste", false, "overlay-notice-copied-paste.png", "Overlay pill: Done notice with guidance text");
                OverlayShot(overlay, presenter, OverlayMode.Error, "No speech detected", false, "overlay-error-nospeech.png", "Overlay pill: Error notice (\"No speech detected\")");
                OverlayShot(overlay, presenter, OverlayMode.Error, "Claude Code not found - open tray menu", false, "overlay-error-long.png", "Overlay pill: long Error notice (width fits text)");
                SetOverlayFloat(overlay, "smoothYouLevel", 0.75f);
                SetOverlayFloat(overlay, "smoothThemLevel", 0.35f);
                OverlayShot(overlay, presenter, OverlayMode.Meeting, "12:34", false, "overlay-meeting.png", "Overlay pill: Meeting recording (elapsed clock, You/Them dots)");

                // Offline live preview: the stock recording pill with the caption card under it
                // (only when the caption is enabled). Rendered on a dark backdrop and on a mock
                // work area so the position relative to the screen edge is visible.
                Step("overlay claude recording", delegate
                {
                    LiveOverlayShot(overlay, presenter, true, null, null,
                        "overlay-claude-recording.png", "Claude mode recording pill (reference for every live-preview mode)");
                });
                Step("overlay live caption", delegate
                {
                    LiveOverlayShot(overlay, presenter, true, "Let's send the revised plan", "to the whole",
                        "overlay-live-caption.png", "Live preview: caption card under the stock pill, tentative tail muted");
                });
                Step("overlay live caption two lines", delegate
                {
                    LiveOverlayShot(overlay, presenter, true,
                        "Before Friday let's send the revised plan and the budget notes to the whole team on Tuesday",
                        "and ask everyone for feedback",
                        "overlay-live-caption-2lines.png", "Live preview: caption wrapped to two lines, oldest words dropped, newest visible");
                });
                Step("overlay typing live", delegate
                {
                    LiveOverlayShot(overlay, presenter, true, null, null,
                        "overlay-typing-live.png", "Live preview, type live only: exactly the stock recording pill, no caption");
                });
                Step("overlay live caption bottom edge", delegate
                {
                    LiveOverlayShot(overlay, presenter, false, "Let's send the revised plan to the whole team", "on Tuesday",
                        "overlay-live-caption-bottom.png", "Live preview at the bottom screen edge: pill moved up, card on-screen above the taskbar line");
                });
                Step("overlay live final", delegate
                {
                    LiveOverlayShot(overlay, presenter, true, "Let's send the revised plan to the whole team on Tuesday", null,
                        "overlay-live-final.png", "Live preview finished: compact check pill with the final transcript in the card", true);
                });
            }
            finally
            {
                overlay.Dispose();
            }
        }

        private static void OverlayShot(OverlayWindow overlay, OverlayFramePresenter presenter, OverlayMode mode, string caption, bool compact, string fileName, string description)
        {
            EnterOverlay(overlay, mode, caption);
            SetPrivateField(overlay, "compactResult", compact);
            object cache = InvokePrivate(overlay, "EnsureDrawCache", null);
            object measured = InvokeStaticPrivate(typeof(OverlayWindow), "Measure", new object[] { mode, caption, 1f, cache });
            Size size = (Size)measured;
            if (compact)
            {
                int side = (int)Math.Round(OverlayMotion.Height);
                size = new Size(side, side);
            }
            SetPrivateField(overlay, "targetSize", new SizeF(size.Width, size.Height));
            SetPrivateField(overlay, "fromSize", new SizeF(size.Width, size.Height));
            int width = size.Width + 48;
            int height = size.Height + 36;
            SetPrivateField(overlay, "voiceCanvasHeight", height);
            double seconds = (mode == OverlayMode.Done || mode == OverlayMode.Error) ? 0.6 : 1.0;
            InvokePrivate(overlay, "RenderFrame", new object[] { seconds, IntPtr.Zero, width, height });
            SavePresenterFrame(presenter, fileName, description);
            ClearLive(overlay);
        }

        // Lays the overlay out exactly as the app does on a fake 1280x720 work area (no window is
        // created or shown), applies the caption, then saves the presenter frame twice: on a dark
        // backdrop, and placed inside a mock work area (dashed line = work-area edge).
        private static void LiveOverlayShot(OverlayWindow overlay, OverlayFramePresenter presenter, bool top,
            string committed, string tentative, string fileName, string description, bool final = false)
        {
            Rectangle area = new Rectangle(0, 0, 1280, 720);
            EnterOverlay(overlay, final ? OverlayMode.Done : OverlayMode.Recording, final ? "Pasted" : "");
            WavePattern(overlay, 0.65f);
            overlay.PlaceAtTop = top;
            SetPrivateField(overlay, "workArea", area);
            SetPrivateField(overlay, "animate", false);
            SetPrivateField(overlay, "compactResult", final);
            Size voice = final ? new Size((int)Math.Round(OverlayMotion.Height), (int)Math.Round(OverlayMotion.Height))
                : new Size((int)OverlayMotion.RecordingWidth, (int)Math.Round(OverlayMotion.Height));
            SetPrivateField(overlay, "targetSize", new SizeF(voice.Width, voice.Height));
            SetPrivateField(overlay, "fromSize", new SizeF(voice.Width, voice.Height));
            Stopwatch clock = (Stopwatch)GetPrivateFieldValue(overlay, "animation");
            if (final)
            {
                object animator = GetPrivateField<object>(overlay, "liveCaption");
                InvokeOn(animator, "SetFinal", new object[] { committed, 0.0 });
                InvokePrivate(overlay, "RebuildLiveLayout", new object[] { clock.Elapsed.TotalSeconds });
                InvokePrivate(overlay, "ApplyBounds", new object[] { false });
            }
            else
            {
                InvokePrivate(overlay, "ApplyBounds", new object[] { false });
                if (committed != null) overlay.SetLiveCaption(committed, tentative ?? "", 0);
            }
            SetPrivateField(overlay, "cardSize", GetPrivateField<SizeF>(overlay, "cardTarget"));
            Log("overlay live " + fileName + ": bounds=" + overlay.Bounds + " block=" + (GetPrivateFieldValue(overlay, "liveBlock") != null));
            double seconds = final ? 0.6 : clock.Elapsed.TotalSeconds + 1.0;
            InvokePrivate(overlay, "RenderFrame", new object[] { seconds, IntPtr.Zero, overlay.Width, overlay.Height });
            Bitmap frame = presenter.Frame;
            if (frame == null) throw new InvalidOperationException("overlay presenter has no frame");
            Color backdrop = Color.FromArgb(0x15, 0x16, 0x1B);
            using (Bitmap dark = new Bitmap(frame.Width + 96, frame.Height + 64, PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(dark))
                {
                    g.Clear(backdrop);
                    g.DrawImage(frame, 48, 32, frame.Width, frame.Height);
                }
                SavePng(dark, fileName, description + " (exact presenter frame on a dark backdrop)");
            }
            // Mock work-area crop: 520 px wide, the 200 px nearest the chosen edge.
            Rectangle crop = new Rectangle(area.Left + area.Width / 2 - 260, top ? area.Top : area.Bottom - 200, 520, 200);
            using (Bitmap screen = new Bitmap(crop.Width, crop.Height + 24, PixelFormat.Format32bppArgb))
            {
                using (Graphics g = Graphics.FromImage(screen))
                using (Pen edge = new Pen(Color.FromArgb(0x84, 0xB8, 0xFF), 1f))
                {
                    g.Clear(Color.FromArgb(0x2A, 0x2D, 0x36));
                    int edgeY = top ? 24 : crop.Height;
                    using (SolidBrush taskbar = new SolidBrush(Color.FromArgb(0x10, 0x10, 0x13)))
                        g.FillRectangle(taskbar, 0, top ? 0 : edgeY, crop.Width, 24);
                    edge.DashStyle = System.Drawing.Drawing2D.DashStyle.Dash;
                    g.DrawLine(edge, 0, edgeY, crop.Width, edgeY);
                    int offsetY = top ? 24 : 0;
                    g.DrawImage(frame, overlay.Left - crop.Left, overlay.Top - crop.Top + offsetY, frame.Width, frame.Height);
                }
                SavePng(screen, Path.GetFileNameWithoutExtension(fileName) + "-onscreen.png",
                    description + " (placed on a mock " + (top ? "top" : "bottom") + " work-area edge, 24px taskbar strip)");
            }
            ClearLive(overlay);
        }

        private static void SavePresenterFrame(OverlayFramePresenter presenter, string fileName, string description)
        {
            Bitmap frame = presenter.Frame;
            if (frame == null) throw new InvalidOperationException("overlay presenter has no frame");
            using (Bitmap clone = new Bitmap(frame.Width, frame.Height, PixelFormat.Format32bppArgb))
            {
                using (Graphics graphics = Graphics.FromImage(clone))
                {
                    graphics.Clear(Color.White);
                    graphics.DrawImage(frame, Point.Empty);
                }
                SavePng(clone, fileName, description + " (exact presenter frame, composited on white)");
            }
        }

        private static void EnterOverlay(OverlayWindow overlay, OverlayMode mode, string caption)
        {
            object state = GetPrivateField<object>(overlay, "state");
            InvokeOn(state, "Enter", new object[] { mode, DateTime.UtcNow });
            SetPrivateField(overlay, "caption", caption ?? "");
            SetPrivateField(overlay, "previousMode", OverlayMode.Hidden);
            SetPrivateField(overlay, "previousCompact", false);
            SetPrivateField(overlay, "fromSize", new SizeF(0, 0));
            SetPrivateField(overlay, "targetSize", new SizeF(0, 0));
        }

        private static void ClearLive(OverlayWindow overlay)
        {
            object animator = GetPrivateField<object>(overlay, "liveCaption");
            if (animator != null) InvokeOn(animator, "Reset", null);
            SetPrivateField(overlay, "liveBlock", null);
            SetPrivateField(overlay, "fadingBlock", null);
            SetPrivateField(overlay, "cardSize", SizeF.Empty);
            SetPrivateField(overlay, "stackReserved", false);
            SetPrivateField(overlay, "liftFrom", 0f);
        }

        private static void WavePattern(OverlayWindow overlay, float level)
        {
            object wave = GetPrivateField<object>(overlay, "animatedWave");
            FieldInfo values = wave.GetType().GetField("Values", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            float[] bars = (float[])values.GetValue(wave);
            for (int i = 0; i < bars.Length; i++)
            {
                double contour = 0.45 + 0.55 * Math.Abs(Math.Sin(i * 0.9));
                bars[i] = Math.Max(0f, Math.Min(1f, level * (float)contour));
            }
            SetOverlayFloat(overlay, "pendingLevel", level);
        }

        private static void SetOverlayFloat(OverlayWindow overlay, string field, float value)
        {
            SetPrivateField(overlay, field, value);
        }

        // ---------- meeting prompt ----------

        private static void CaptureMeetingPrompt()
        {
            MeetingMatch match = new MeetingMatch();
            match.App = MeetingApps.FindByKey("zoom");
            match.Service = "Zoom";
            using (MeetingPromptWindow window = new MeetingPromptWindow(match))
            {
                window.Location = new Point(Offscreen, Offscreen);
                window.Show();
                Pump(500);
                window.TopMost = false;
                window.Invalidate(true);
                window.Update();
                Pump(250);
                Log("meeting prompt size: " + window.Width + "x" + window.Height + " location=" + window.Location);
                using (Bitmap viaPrint = PrintWindowToBitmap(window))
                using (Bitmap viaDraw = new Bitmap(Math.Max(1, window.Width), Math.Max(1, window.Height), PixelFormat.Format32bppArgb))
                {
                    window.DrawToBitmap(viaDraw, new Rectangle(Point.Empty, viaDraw.Size));
                    double printInk = InkFraction(viaPrint);
                    double drawInk = InkFraction(viaDraw);
                    Log("meeting prompt ink: print=" + printInk + " draw=" + drawInk);
                    if (drawInk > printInk) SavePng(viaDraw, "meeting-detection-prompt.png", "Meeting detection prompt toast (\"Zoom is using your microphone.\") (DrawToBitmap capture)");
                    else SavePng(viaPrint, "meeting-detection-prompt.png", "Meeting detection prompt toast (\"Zoom is using your microphone.\")");
                }
                window.Close();
            }
        }

        // ---------- generic helpers ----------

        private static void Step(string name, Action action)
        {
            try
            {
                action();
                Log("OK   " + name);
            }
            catch (Exception error)
            {
                Fail(name, error);
            }
        }

        private static void Fail(string name, Exception error)
        {
            Log("FAIL " + name + ": " + error);
            Failures.Add(name + ": " + error.Message);
            IndexLines.Add("- NOT CAPTURED `" + name + "` - " + error.Message);
        }

        private static void Log(string message)
        {
            if (_log != null) { _log.WriteLine(message); _log.Flush(); }
        }

        private static void LogFatal(string logPath, string kind, Exception error)
        {
            string line = kind + ": " + (error == null ? "(non-exception object)" : error.ToString());
            try
            {
                if (_log != null) { _log.WriteLine(line); _log.Flush(); }
                else
                {
                    string dir = Path.GetDirectoryName(logPath);
                    if (!String.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    File.AppendAllText(logPath, line + Environment.NewLine, new UTF8Encoding(false));
                }
            }
            catch (Exception) { }
            try { Console.Error.WriteLine(line); } catch (Exception) { }
        }

        private static void Pump(int milliseconds)
        {
            int start = Environment.TickCount;
            while (unchecked(Environment.TickCount - start) < milliseconds)
            {
                Application.DoEvents();
                Thread.Sleep(10);
            }
            Application.DoEvents();
        }

        private static void ShowOffscreen(Form form)
        {
            form.StartPosition = FormStartPosition.Manual;
            form.Location = new Point(Offscreen, Offscreen);
            IntPtr handle = form.Handle;
            IntPtr style = GetWindowLongPtr(handle, GwlExStyle);
            SetWindowLongPtr(handle, GwlExStyle, new IntPtr(style.ToInt64() | WsExNoActivate));
            ShowWindow(handle, SwShowNoActivate);
            form.Show();
            SetWindowPos(form.Handle, IntPtr.Zero, Offscreen, Offscreen, 0, 0, SwpNoSize | SwpNoActivate | SwpShowWindow);
            form.PerformLayout();
        }

        private static void CloseForm(Form form)
        {
            try { form.Close(); } catch (Exception error) { Log("close failed: " + error.Message); }
            try { form.Dispose(); } catch (Exception) { }
        }

        private static Bitmap PrintWindowToBitmap(Form form)
        {
            Rect rect;
            if (!GetWindowRect(form.Handle, out rect)) throw new InvalidOperationException("GetWindowRect failed");
            int width = rect.Right - rect.Left;
            int height = rect.Bottom - rect.Top;
            if (width <= 0 || height <= 0) throw new InvalidOperationException("window has no size");
            Bitmap bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            using (Graphics graphics = Graphics.FromImage(bitmap))
            {
                IntPtr dc = graphics.GetHdc();
                try
                {
                    if (!PrintWindow(form.Handle, dc, 2)) throw new InvalidOperationException("PrintWindow failed");
                }
                finally { graphics.ReleaseHdc(dc); }
            }
            return bitmap;
        }

        private static void PrintFormToFile(Form form, string fileName, string description)
        {
            using (Bitmap bitmap = PrintWindowToBitmap(form))
            {
                SavePng(bitmap, fileName, description);
            }
        }

        // PrintWindow first; if the capture came out as a blank white client
        // (top-most off-screen windows can render that way), retry with
        // DrawToBitmap and keep whichever looks like a real dialog.
        private static void PrintFormSmart(Form form, string fileName, string description)
        {
            using (Bitmap bitmap = PrintWindowToBitmap(form))
            {
                if (WhiteFraction(bitmap) < 0.8)
                {
                    SavePng(bitmap, fileName, description);
                    return;
                }
            }
            Log("PrintWindow blank for " + fileName + "; retrying with DrawToBitmap");
            using (Bitmap bitmap = new Bitmap(Math.Max(1, form.Width), Math.Max(1, form.Height), PixelFormat.Format32bppArgb))
            {
                form.DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size));
                SavePng(bitmap, fileName, description + " (DrawToBitmap capture)");
            }
        }

        private static double InkFraction(Bitmap bitmap)
        {
            int ink = 0, total = 0;
            for (int y = 0; y < bitmap.Height; y += 2)
            {
                for (int x = 0; x < bitmap.Width; x += 2)
                {
                    Color pixel = bitmap.GetPixel(x, y);
                    total++;
                    if (pixel.R > 24 || pixel.G > 24 || pixel.B > 24) ink++;
                }
            }
            return total == 0 ? 0 : (double)ink / total;
        }

        private static double WhiteFraction(Bitmap bitmap)
        {
            int white = 0, total = 0;
            for (int y = 0; y < bitmap.Height; y += 2)
            {
                for (int x = 0; x < bitmap.Width; x += 2)
                {
                    Color pixel = bitmap.GetPixel(x, y);
                    total++;
                    if (pixel.R > 245 && pixel.G > 245 && pixel.B > 245) white++;
                }
            }
            return total == 0 ? 0 : (double)white / total;
        }

        // For a ContextMenuStrip handle (PrintWindow on the strip itself).
        private static void PrintFormToFile(Control control, string fileName, string description)
        {
            Rect rect;
            if (!GetWindowRect(control.Handle, out rect)) throw new InvalidOperationException("GetWindowRect failed");
            int width = rect.Right - rect.Left;
            int height = rect.Bottom - rect.Top;
            if (width <= 0 || height <= 0) throw new InvalidOperationException("control has no size");
            using (Bitmap bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb))
            {
                using (Graphics graphics = Graphics.FromImage(bitmap))
                {
                    IntPtr dc = graphics.GetHdc();
                    try
                    {
                        if (!PrintWindow(control.Handle, dc, 2)) throw new InvalidOperationException("PrintWindow failed");
                    }
                    finally { graphics.ReleaseHdc(dc); }
                }
                SavePng(bitmap, fileName, description);
            }
        }

        private static void SavePng(Bitmap bitmap, string fileName, string description)
        {
            string path = Path.Combine(_outDir, fileName);
            bitmap.Save(path, ImageFormat.Png);
            Log("saved " + fileName + " " + bitmap.Width + "x" + bitmap.Height);
            IndexLines.Add("- `" + fileName + "` - " + description);
        }

        // Captures a scrolling pane at the normal window size as one shot
        // when it fits, otherwise as numbered scroll positions with a small
        // overlap so no row is lost at a boundary. (Enlarging the off-screen
        // window instead fights the virtual-screen clamp: a window at
        // (-32000,-32000) cannot grow past the primary screen size.)
        // Content extent = viewport height + VerticalScroll.Maximum.
        private static void FitAndPrint(Form form, Panel scrollable, string fileName, string description)
        {
            Pump(250);
            int viewport = Math.Max(1, scrollable.Height);
            int extent = viewport + Math.Max(0, scrollable.VerticalScroll.Maximum);
            Log("fit " + fileName + ": viewport=" + viewport + " extent=" + extent + " max=" + scrollable.VerticalScroll.Maximum);
            if (extent <= viewport + 2)
            {
                scrollable.AutoScrollPosition = Point.Empty;
                Pump(150);
                PrintFormToFile(form, fileName, description);
                return;
            }
            string stem = fileName.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? fileName.Substring(0, fileName.Length - 4) : fileName;
            int step = Math.Max(50, (int)(viewport * 0.85));
            int maxOffset = extent - viewport;
            int part = 1;
            for (int offset = 0; ; offset += step)
            {
                if (offset > maxOffset) offset = maxOffset;
                scrollable.AutoScrollPosition = new Point(0, offset);
                Pump(200);
                PrintFormToFile(form, stem + "-" + part.ToString("00") + ".png", description + " (scroll part " + part + " of the pane)");
                part++;
                if (offset >= maxOffset) break;
            }
            scrollable.AutoScrollPosition = Point.Empty;
            Pump(150);
        }

        private static Panel GetPane(SettingsForm form, string paneName)
        {
            Array panes = GetPrivateFieldValue(form, "_panes") as Array;
            int index = Array.IndexOf(PaneNames, paneName);
            Panel pane = panes != null && index >= 0 && index < panes.Length ? panes.GetValue(index) as Panel : null;
            if (pane == null) throw new InvalidOperationException("pane not built: " + paneName);
            return pane;
        }

        private static IEnumerable<Control> AllControls(Control root)
        {
            yield return root;
            foreach (Control child in root.Controls)
            {
                foreach (Control descendant in AllControls(child)) yield return descendant;
            }
        }

        private static T FindControl<T>(Control root, Func<T, bool> predicate) where T : Control
        {
            foreach (Control control in AllControls(root))
            {
                T typed = control as T;
                if (typed != null && predicate(typed)) return typed;
            }
            return null;
        }

        private static CheckBox FindCheck(Control root, string text)
        {
            return FindControl<CheckBox>(root, delegate(CheckBox c) { return c.Text == text; });
        }

        private static FieldInfo FindField(object target, string name)
        {
            Type type = target.GetType();
            while (type != null)
            {
                FieldInfo field = type.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (field != null) return field;
                type = type.BaseType;
            }
            throw new InvalidOperationException("field not found: " + name + " on " + target.GetType().FullName);
        }

        private static T GetPrivateField<T>(object target, string name)
        {
            object value = FindField(target, name).GetValue(target);
            return value == null ? default(T) : (T)value;
        }

        private static object GetPrivateFieldValue(object target, string name)
        {
            return FindField(target, name).GetValue(target);
        }

        private static void SetPrivateField(object target, string name, object value)
        {
            FindField(target, name).SetValue(target, value);
        }

        private static object InvokePrivate(object target, string name, object[] args)
        {
            MethodInfo method = FindMethod(target.GetType(), name);
            return method.Invoke(target, args);
        }

        private static object InvokeOn(object target, string name, object[] args)
        {
            return InvokePrivate(target, name, args);
        }

        private static object InvokeStaticPrivate(Type type, string name, object[] args)
        {
            MethodInfo method = FindMethod(type, name);
            return method.Invoke(null, args);
        }

        private static MethodInfo FindMethod(Type type, string name)
        {
            while (type != null)
            {
                MethodInfo method = type.GetMethod(name, BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                if (method != null) return method;
                type = type.BaseType;
            }
            throw new InvalidOperationException("method not found: " + name);
        }

        private static void WriteIndex()
        {
            StringBuilder text = new StringBuilder();
            text.AppendLine("# Murmur UI audit screenshots");
            text.AppendLine();
            text.AppendLine("Generated by `node scripts/ui-shots.mjs` (tools/ui-shots/UiShots.cs). All windows were created off-screen and never activated; no input was sent and no microphone was used. Fake seeded data only (scratch data folder beside the harness exe).");
            text.AppendLine();
            text.AppendLine("Not captured on purpose:");
            text.AppendLine("- StartupFailure dialogs (modal, centred on the primary screen with no owner parameter; the identical Theme/Update dialog patterns are captured instead).");
            text.AppendLine("- OS file/folder pickers (system dialogs, not Murmur UI).");
            text.AppendLine("- Active title-bar frame (windows are never activated by design; the captured frame is inactive with the dark DWM caption colour).");
            text.AppendLine("- Teach-a-word ready state (needs a downloaded offline model in the scratch store; the not-ready state is captured).");
            text.AppendLine("- Setup Microphone live level (page built without opening a device; sample name/meter value are stand-ins).");
            text.AppendLine();
            foreach (string line in IndexLines) text.AppendLine(line);
            File.WriteAllText(Path.Combine(_outDir, "index.md"), text.ToString(), new UTF8Encoding(false));
        }
    }
}
