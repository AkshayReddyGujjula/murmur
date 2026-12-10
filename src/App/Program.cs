using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Murmur.App.Audio;
using Murmur.App.Core;
using Murmur.App.Engine;
using Murmur.App.Ui;
using Murmur.Handoff;

namespace Murmur.App
{
    internal static class Program
    {
        [DllImport("shcore.dll")] private static extern int SetProcessDpiAwareness(int value);
        [DllImport("user32.dll")] private static extern bool SetProcessDPIAware();

        [STAThread]
        public static int Main(string[] args)
        {
            // Invoked by the owned Claude child as VISUAL/EDITOR on Ctrl+G. Copies the unsent
            // prompt to the session handoff file, then empties the prompt so the composer is
            // clean for the next take. Must run before any single-instance or UI logic.
            if (StartupArguments.IsPromptExport(args)) return ExportPrompt(args[1]);
            // The settings window is its own process: no tray mutex, self-install or Claude.
            if (StartupArguments.IsSettings(args)) return Murmur.App.Settings.SettingsProgram.Run();
            if (StartupArguments.IsHardwareSummary(args)) return Murmur.App.Settings.SettingsProgram.HardwareSummary();

            try
            {
                if (!StartupArguments.IsValidLaunch(args))
                    throw new ArgumentException("Use Murmur.exe with no arguments, or --background for a quiet launch.");
                return Start(args);
            }
            catch (Exception error)
            {
                ReportFatal(error, "starting Murmur");
                return 2;
            }
        }

        private static int Start(string[] args)
        {
            DesktopAccess.RequireDesktopAccess();
            if (SelfInstall.Run(args, UserKey())) return 0;
            // Install the desktop binary separately while retaining the existing
            // owned profile/workspace path and its completed Claude setup.
            Murmur.Probe.IsolatedProfile.RootOverride = delegate { return Path.Combine(AppDataLocation.Root, "feasibility-v1"); };
            // Global + per-user names: one Murmur per Windows user across RDP/fast-user-switching
            // sessions, because all of them would share the same data folder and Claude profile.
            string user = UserKey();
            bool owned;
            using (Mutex app = new Mutex(true, "Global\\Murmur.App." + user, out owned))
            {
                if (!owned)
                {
                    // Ask the running tray to show its status. Never wait, enumerate processes or
                    // use window messages that could steal focus from the current app.
                    if (!StartupArguments.IsBackground(args) && !InstanceSignal.TryReveal(user))
                        StartupFailure.ShowMessage("Murmur is already running. Look for its waveform icon in the notification area (including hidden icons).");
                    return 0;
                }
                using (InstanceSignal reveal = InstanceSignal.CreateOwner(user))
                using (Mutex probe = new Mutex(false, "Global\\Murmur.Feasibility.v1." + user))
                {
                    bool probeFree;
                    try { probeFree = probe.WaitOne(0); } catch (AbandonedMutexException) { probeFree = true; }
                    if (!probeFree)
                    {
                        StartupFailure.ShowMessage("Close the Murmur probe first; it shares the same Claude profile.");
                        return 1;
                    }
                    try
                    {
                        EnableDpiAwareness();
                        Application.EnableVisualStyles();
                        Application.SetCompatibleTextRenderingDefault(false);
                        // Explicit launches confirm the shortcut; login/autostart launches stay quiet.
                        bool background = StartupArguments.IsBackground(args);
                        return RunTray(background, reveal);
                    }
                    finally { probe.ReleaseMutex(); }
                }
            }
        }

        private static int RunTray(bool background, InstanceSignal reveal)
        {
            bool fatal = false;
            string dataDirectory = DataDirectory();
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
            Application.ThreadException += delegate(object sender, ThreadExceptionEventArgs e)
            {
                if (fatal) return;
                fatal = true;
                string report = StartupFailure.WriteReport(dataDirectory,
                    StartupFailure.FallbackDirectory(), e.Exception, "UI thread", DateTime.UtcNow);
                StartupFailure.ShowMessage(StartupFailure.FormatMessage(e.Exception, report, "Murmur stopped unexpectedly."));
                // Unknown UI state is not safe to continue; leave the message loop after reporting.
                Application.ExitThread();
            };
            AppDomain.CurrentDomain.UnhandledException += delegate(object sender, UnhandledExceptionEventArgs e)
            {
                StartupFailure.WriteReport(dataDirectory, StartupFailure.FallbackDirectory(),
                    e.ExceptionObject as Exception, "background thread", DateTime.UtcNow);
            };

            using (TrayApp tray = new TrayApp())
            {
                tray.Start(background, reveal);
                Application.Run();
            }
            return fatal ? 2 : 0;
        }

        private static void ReportFatal(Exception error, string stage)
        {
            string report = StartupFailure.WriteReport(DataDirectory(),
                StartupFailure.FallbackDirectory(), error, stage, DateTime.UtcNow);
            StartupFailure.ShowMessage(StartupFailure.FormatMessage(error, report));
        }

        private static string CurrentExecutable()
        {
            try { return Assembly.GetExecutingAssembly().Location; }
            catch (Exception) { return null; }
        }

        private static string DataDirectory()
        {
            try
            {
                string executable = CurrentExecutable();
                if (String.IsNullOrEmpty(executable)) return null;
                string folder = Path.GetDirectoryName(executable);
                if (String.IsNullOrEmpty(folder)) return null;
                return Path.Combine(AppDataLocation.Root, "app");
            }
            catch (Exception) { return null; }
        }

        internal static string UserKey()
        {
            try
            {
                using (System.Security.Principal.WindowsIdentity identity = System.Security.Principal.WindowsIdentity.GetCurrent())
                    if (identity.User != null) return identity.User.Value;
            }
            catch (System.Security.SecurityException) { }
            return Environment.UserName;
        }

        // System DPI awareness keeps the overlay crisp at 125%/150% scaling while WinForms
        // menus still scale their point-sized fonts.
        private static void EnableDpiAwareness()
        {
            try { if (SetProcessDpiAwareness(1) == 0) return; }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
            try { SetProcessDPIAware(); } catch (EntryPointNotFoundException) { }
        }

        private static int ExportPrompt(string promptPath)
        {
            int code = PromptHandoff.Export(promptPath,
                Environment.GetEnvironmentVariable("MURMUR_SESSION_DIRECTORY"),
                Environment.GetEnvironmentVariable("MURMUR_HANDOFF_PATH"));
            if (code == 0 && Environment.GetEnvironmentVariable("MURMUR_CLEAR_PROMPT") == "1")
            {
                try { File.WriteAllText(promptPath, "", new UTF8Encoding(false)); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return code;
        }
    }

    internal sealed class TrayApp : IDisposable
    {
        private readonly string _dataDir, _settingsPath, _historyPath, _claudePath, _textRulesPath;
        private readonly AppLog _log;
        private AppSettings _settings;    // replaced when the settings window saves
        private TextRules _textRules = new TextRules();
        private TextPipeline _textPipeline;
        private DateTime? _textRulesWriteTimeUtc;
        private readonly TranscriptHistory _history;
        private readonly Control _ui;
        private readonly OverlayWindow _overlay;
        private readonly TakeAudioBuffer _takeAudio;
        private readonly MicLevelMeter _mic;
        private readonly GlobalHotkeys _hotkeys;
        private ShortcutHook _input;      // null when the keyboard hook is unavailable
        private bool _hookFallback;       // RegisterHotKey in Toggle mode instead of the hook
        private readonly System.Windows.Forms.Timer _idleTimer;
        private TrayIcon _tray;
        private DictationEngine _engine;
        private InstanceSignal _reveal;
        private RegisteredWaitHandle _signalWait;
        private Murmur.App.Settings.TrayMessageWindow _messages; // settings-window messages
        private bool _shortcutsSuspended;                         // a shortcut is being recorded
        private int _suspendGeneration;
        private Process _suspendedBy;
        private bool _hotkeyReady;
        private bool _overlayFailed;
        private System.Windows.Forms.Timer _trayRetry;
        private System.Windows.Forms.Timer _pasteTimer;
        private IntPtr _pasteWindow;
        // _takeId: engine id of the take in progress (0 = none), from the start press until it is
        // copied, failed, cancelled or discarded. _takeRecording: Claude confirmed listening.
        private int _takeId;
        private bool _takeRecording, _stopping, _unloadWhenReady, _disposed;
        private string _lastTakeFailure;
        private string _lastResultNotice;
        private bool _accountPending, _accountLogin;
        // First-run guidance: open each account window automatically at most once per launch.
        private bool _background, _autoSignInTried, _autoSetupTried, _welcomePending;
        private Process _installProcess;
        private DateTime _lastActivityUtc = DateTime.UtcNow;
        private Process _accountProcess;
        private string _lastTranscript; // in-memory fallback when copying fails and history is off

        public TrayApp()
        {
            _dataDir = Path.Combine(AppDataLocation.Root, "app");
            Directory.CreateDirectory(_dataDir);
            _settingsPath = Path.Combine(_dataDir, "settings.ini");
            _historyPath = Path.Combine(_dataDir, "history.dat");
            _log = new AppLog(Path.Combine(_dataDir, "murmur.log"));
            _settings = AppSettings.Load(_settingsPath);
            _textRulesPath = AppDataLocation.TextRulesPath;
            _textPipeline = new TextPipeline(_textRules);
            try { ReloadTextRules(); }
            catch (Exception error) { LogTextRulesError("Could not check word rules", error); }
            if (!_settings.KeepHistory) TranscriptHistory.DeleteFile(_historyPath);
            _history = new TranscriptHistory(_historyPath, _settings.HistoryLimit);
            _claudePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "claude.exe");
            PruneStaleHandoffs(Path.Combine(AppDataLocation.Root, "feasibility-v1", "sessions"));
            _ui = new Control();
            _ui.CreateControl();
            IntPtr force = _ui.Handle; // ensure the marshalling handle exists on the UI thread
            GC.KeepAlive(force);
            _overlay = new OverlayWindow();
            _overlay.Fault += OnOverlayFault;
            _overlay.PlaceAtTop = _settings.Placement == OverlayPlacement.TopCenter;
            _takeAudio = new TakeAudioBuffer();
            _takeAudio.Diagnostic += delegate(string message) { _log.Info(message); };
            _mic = new MicLevelMeter(_takeAudio);
            _mic.Diagnostic += delegate(string message) { _log.Info(message); };
            _mic.Level += delegate(float level) { _overlay.PushLevel(level); };
            _mic.Error += delegate(string message)
            {
                int take = Volatile.Read(ref _takeId);
                Post(delegate {
                    _log.Info("Mic level meter unavailable: " + message);
                    if (take != 0 && take == _takeId && _tray != null)
                        _tray.Notify("Voice indicator unavailable", message);
                });
            };
            _hotkeys = new GlobalHotkeys();
            _hotkeys.Pressed += OnHotkey;
            _hotkeys.CancelPressed += OnCancel;
            _hotkeys.PasteLastPressed += PasteLast;
            _idleTimer = new System.Windows.Forms.Timer();
            _idleTimer.Interval = 60000;
            _idleTimer.Tick += delegate { CheckIdle(); };
        }

        public void Start(bool background, InstanceSignal reveal)
        {
            _log.Info("Murmur started.");
            _background = background;
            _log.Info("Desktop integrity level: " + DesktopAccess.IntegrityLevel() + ".");
            // Program creates the event immediately after acquiring the mutex, before
            // constructing TrayApp. Early reopens stay queued until this wait is attached.
            _reveal = reveal;
            if (_reveal != null)
            {
                _signalWait = _reveal.Register(delegate { Post(CheckReveal); });
            }
            CreateEngine(); // before the tray: the tray builds its menu from engine state
            _tray = new TrayIcon(BuildMenu);
            _tray.SetState(false, "Murmur");
            _trayRetry = new System.Windows.Forms.Timer();
            _trayRetry.Interval = 1500;
            _trayRetry.Tick += delegate {
                _trayRetry.Stop(); _trayRetry.Dispose(); _trayRetry = null;
                _tray.RefreshRegistration();
                _log.Info("Refreshed notification icon registration after startup.");
            };
            _trayRetry.Start();
            StartShortcuts(background);
            StartSettingsMessages();
            if (!File.Exists(_claudePath))
            {
                if (background) _tray.Notify("Claude Code not found", "Expected " + _claudePath);
                _log.Info("claude.exe not found at the default path.");
                if (!background) Post(OfferClaudeInstall);
            }
            else if (!background) CheckSignIn();
            if (_settings.Engine != EngineMode.OnDemand) WarmEngine();
            _idleTimer.Start();
            // Login/autostart launches stay quiet; an explicit launch confirms the shortcut without
            // activating or touching the microphone.
            if (!background) AnnounceLaunch();
        }

        private void AnnounceLaunch()
        {
            if (_tray == null) return;
            string hint = LaunchHint();
            _tray.Notify("Murmur is running", hint);
            ShowLaunchPill(hint);
        }

        private string LaunchHint()
        {
            if (!File.Exists(_claudePath)) return "Claude Code not found - open tray menu";
            return _hotkeyReady ? ShortcutLabel() + " to dictate" : "Shortcut unavailable - use tray menu";
        }

        // The keyboard hook gives Toggle, Hold and Hybrid with any binding. If Windows refuses
        // the hook, RegisterHotKey keeps today's Toggle behaviour for representable bindings.
        private void StartShortcuts(bool background)
        {
            ShortcutHook hook = new ShortcutHook(delegate(ShortcutAction action) { Post(delegate { OnShortcut(action); }); });
            hook.Diagnostic += delegate(string line) { _log.Info(line); };
            if (hook.Start(ShortcutConfig.From(_settings), 2000))
            {
                _input = hook;
                _hotkeyReady = true;
                _log.Info("Keyboard hook installed (" + _settings.ShortcutMode + ", " + _settings.DictationShortcut + ").");
                return;
            }
            hook.Dispose();
            _hookFallback = true;
            _log.Info("Keyboard hook unavailable; using RegisterHotKey in toggle mode.");
            _hotkeyReady = _hotkeys.Register(FallbackBinding());
            if (!_hotkeyReady)
            {
                _log.Info("Shortcut unavailable: " + ShortcutLabel());
                if (background) _tray.Notify("Shortcut unavailable", ShortcutLabel() + " is used by another app. Pick another shortcut from the Murmur menu.");
            }
            else if (background) _tray.Notify("Hold-to-talk unavailable", "Using " + ShortcutLabel() + " to start and stop.");
            if (!_settings.PasteLastShortcut.IsEmpty && !_hotkeys.RegisterPasteLast(_settings.PasteLastShortcut))
                _log.Info("Paste-last shortcut unavailable: " + _settings.PasteLastShortcut.Label);
        }

        // RegisterHotKey cannot express modifier-only bindings; those fall back to Ctrl+Space.
        private ShortcutBinding FallbackBinding()
        {
            uint modifiers, key;
            return _settings.DictationShortcut.TryDescribeHotKey(out modifiers, out key) ? _settings.DictationShortcut : AppSettings.DefaultDictation;
        }

        private string ShortcutLabel()
        {
            return (_hookFallback ? FallbackBinding() : _settings.DictationShortcut).Label;
        }

        private string UsageHint()
        {
            string label = ShortcutLabel();
            if (_hookFallback || _settings.ShortcutMode == ShortcutMode.Toggle) return "press " + label + ", speak, then press it again";
            if (_settings.ShortcutMode == ShortcutMode.Hold) return "hold " + label + " while you speak";
            return "hold " + label + " while you speak, or tap it to start and tap again to stop";
        }

        // Runs on the UI thread, posted from the hook thread. Start/Stop are ignored when
        // they no longer fit the take state (e.g. the take already ended).
        private void OnShortcut(ShortcutAction action)
        {
            if (_disposed) return;
            switch (action)
            {
                case ShortcutAction.Start:
                    if (_takeId == 0) OnHotkey();
                    if (_takeId == 0 && _input != null) _input.SetTakeActive(false); // start was refused
                    break;
                case ShortcutAction.Stop:
                    if (_takeId != 0) OnHotkey();
                    break;
                case ShortcutAction.Lock:
                    if (_takeId != 0) _log.Info("Take " + _takeId + " locked on (hands-free).");
                    break;
                case ShortcutAction.Discard:
                    if (_takeId != 0)
                    {
                        _log.Info("Take " + _takeId + " discarded: the shortcut key was part of a key combination.");
                        OnCancel();
                    }
                    break;
                case ShortcutAction.Cancel:
                    OnCancel();
                    break;
                case ShortcutAction.PasteLast:
                    PasteLast();
                    break;
                case ShortcutAction.Meeting:
                    _log.Info("Meeting shortcut pressed (Phase 7).");
                    break;
            }
        }

        private void ApplyShortcutSettings()
        {
            _settings.NormalizeShortcuts();
            if (_input != null && !_shortcutsSuspended) _input.Configure(ShortcutConfig.From(_settings));
        }

        // ---- Settings window: Murmur.exe --settings runs as its own short-lived process. ----

        private void StartSettingsMessages()
        {
            try
            {
                _messages = new Murmur.App.Settings.TrayMessageWindow();
                _messages.SettingsChanged = OnSettingsFileChanged;
                _messages.SuspendShortcuts = SuspendShortcuts;
                _messages.ResumeShortcuts = ResumeShortcuts;
                _messages.DeleteHistory = delegate(long ticks)
                {
                    bool removed = _history.Remove(ticks);
                    if (removed) _log.Info("History entry deleted from settings.");
                    return removed;
                };
                _messages.ClearHistory = delegate { _history.Clear(); _log.Info("History cleared from settings."); return true; };
            }
            catch (Exception error)
            {
                _messages = null;
                _log.Error("Settings window messages unavailable.", error);
            }
        }

        private void OpenSettings()
        {
            try
            {
                ProcessStartInfo info = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, StartupArguments.SettingsSwitch);
                info.UseShellExecute = false;
                info.WorkingDirectory = _dataDir;
                using (Process.Start(info)) { }
            }
            catch (Exception error)
            {
                _log.Error("Could not open settings.", error);
                if (_tray != null) _tray.Notify("Murmur", "Could not open settings.");
            }
        }

        // The settings window saved settings.ini or text-rules.json. Reload and re-apply only
        // what changed; paste options and the idle minutes are read live where they are used.
        private void OnSettingsFileChanged()
        {
            if (_disposed) return;
            _textRulesWriteTimeUtc = null;
            try { ReloadTextRules(); }
            catch (Exception error) { LogTextRulesError("Could not check word rules", error); }
            AppSettings fresh = AppSettings.Load(_settingsPath);
            Murmur.App.Settings.SettingsChange change = Murmur.App.Settings.SettingsDiff.Compare(_settings, fresh);
            if (change == Murmur.App.Settings.SettingsChange.None) return;
            _settings = fresh;
            _log.Info("Settings changed in the settings window (" + change + ").");
            if ((change & Murmur.App.Settings.SettingsChange.Paste) != 0) CancelPendingPasteFromSettings();
            if ((change & Murmur.App.Settings.SettingsChange.Overlay) != 0) _overlay.PlaceAtTop = _settings.Placement == OverlayPlacement.TopCenter;
            if ((change & Murmur.App.Settings.SettingsChange.KeepHistory) != 0 && !_settings.KeepHistory) { _history.Clear(); TranscriptHistory.DeleteFile(_historyPath); }
            if ((change & Murmur.App.Settings.SettingsChange.HistoryLimit) != 0) _history.Limit = _settings.HistoryLimit;
            if ((change & Murmur.App.Settings.SettingsChange.Engine) != 0) ApplyEngineMode();
            if ((change & Murmur.App.Settings.SettingsChange.Shortcuts) != 0) ReapplyShortcuts();
        }

        private void ReapplyShortcuts()
        {
            if (_shortcutsSuspended) return; // ResumeShortcuts applies the newest settings
            if (_input != null) ApplyShortcutSettings();
            else
            {
                _settings.NormalizeShortcuts();
                _hotkeys.Unregister();
                _hotkeyReady = _hotkeys.Register(FallbackBinding());
                if (_settings.DictationShortcut.IsModifierOnly && _tray != null)
                    _tray.Notify("Hold-to-talk unavailable", _settings.DictationShortcut.Label + " needs hold-to-talk. Using " + FallbackBinding().Label + " instead.");
                if (!_hotkeyReady && _tray != null) _tray.Notify("Shortcut unavailable", ShortcutLabel() + " is used by another app. Choose another in Settings.");
                if (!_settings.PasteLastShortcut.IsEmpty && !_hotkeys.RegisterPasteLast(_settings.PasteLastShortcut))
                    _log.Info("Paste-last shortcut unavailable: " + _settings.PasteLastShortcut.Label);
            }
            SetCancelKey(_takeId != 0);
        }

        // The settings window is recording a shortcut, so Murmur must not react to (or swallow)
        // it. Resumes on request, when that process exits, or after a timeout, whichever is first.
        private void SuspendShortcuts(int processId)
        {
            Process owner = null;
            try
            {
                owner = Process.GetProcessById(processId);
                using (Process self = Process.GetCurrentProcess())
                    if (!String.Equals(owner.ProcessName, self.ProcessName, StringComparison.OrdinalIgnoreCase)) { owner.Dispose(); return; }
            }
            catch (Exception)
            {
                if (owner != null) owner.Dispose();
                return;
            }
            if (_suspendedBy != null) _suspendedBy.Dispose();
            _suspendedBy = owner;
            int generation = ++_suspendGeneration;
            owner.Exited += delegate { Post(delegate { if (generation == _suspendGeneration) ResumeShortcuts(); }); };
            try { owner.EnableRaisingEvents = true; }
            catch (Exception) { }
            System.Windows.Forms.Timer timeout = new System.Windows.Forms.Timer();
            timeout.Interval = Murmur.App.Settings.SettingsIpc.SuspendTimeoutMs;
            timeout.Tick += delegate {
                timeout.Stop(); timeout.Dispose();
                if (generation == _suspendGeneration && !_disposed) ResumeShortcuts();
            };
            timeout.Start();
            if (_shortcutsSuspended) return;
            _shortcutsSuspended = true;
            if (_input != null)
            {
                ShortcutConfig paused = ShortcutConfig.From(_settings);
                paused.Dictation = ShortcutBinding.None;
                paused.PasteLast = ShortcutBinding.None;
                paused.Meeting = ShortcutBinding.None;
                paused.Mouse = MouseTrigger.None;
                _input.Configure(paused);
            }
            else _hotkeys.Unregister();
            _log.Info("Shortcuts paused while Settings records a shortcut.");
        }

        private void ResumeShortcuts()
        {
            _suspendGeneration++;
            if (_suspendedBy != null) { _suspendedBy.Dispose(); _suspendedBy = null; }
            if (!_shortcutsSuspended || _disposed) return;
            _shortcutsSuspended = false;
            ReapplyShortcuts();
            _log.Info("Shortcuts resumed.");
        }

        private void ShowLaunchPill(string hint)
        {
            // Notification banners can be disabled in Windows. The tiny no-activate
            // pill still confirms an explicit launch without opening the microphone.
            if (!_overlayFailed && _takeId == 0 && !_overlay.IsShowing)
                _overlay.ShowMode(_hotkeyReady && File.Exists(_claudePath) ? OverlayMode.Done : OverlayMode.Error, hint);
        }

        private void CheckReveal()
        {
            if (_disposed || _tray == null) return;
            _tray.RefreshRegistration();
            _log.Info("Another launch asked for tray status.");
            string status = _engine == null ? "Murmur" : StatusText(_engine.State);
            _tray.Notify("Murmur is already running",
                (_hotkeyReady ? ShortcutLabel() : "Shortcut unavailable") + " · " + status);
            ShowLaunchPill(LaunchHint());
        }

        private void CreateEngine()
        {
            EngineOptions options = new EngineOptions();
            options.ClaudePath = _claudePath;
            _engine = new DictationEngine(options,
                delegate { return (ITerminalHost)new OwnedTerminalHost(); },
                delegate { return (IEngineSession)new ProfileSession(); });
            _engine.StateChanged += delegate(EngineState state) { Post(delegate { OnEngineState(state); }); };
            _engine.TakeRecording += delegate(int id) { Post(delegate { OnTakeRecording(id); }); };
            _engine.TakeTranscript += delegate(int id, string text) { Post(delegate { OnTakeTranscript(id, text); }); };
            _engine.TakeFailed += delegate(int id, string message) { Post(delegate { OnTakeFailed(id, message); }); };
            _engine.TakeDiscarded += delegate(int id) { Post(delegate { OnTakeDiscarded(id); }); };
            _engine.Failed += delegate(string message) { Post(delegate { OnEngineFailed(message); }); };
            _engine.Suspended += delegate { Post(delegate { OnSuspended(); }); };
            _engine.Diagnostic += delegate(string line) { _log.Info(line); };
            _engine.Warning += delegate(string message) { Post(delegate {
                _log.Info(message);
                if (_tray != null) _tray.Notify("Murmur", message);
            }); };
        }

        private void Post(MethodInvoker action)
        {
            if (_disposed) return;
            try { _ui.BeginInvoke(action); } catch (InvalidOperationException) { }
        }

        private void WarmEngine()
        {
            if (AccountBusy()) return;
            _lastActivityUtc = DateTime.UtcNow;
            _engine.Warm();
        }

        private bool AccountBusy()
        {
            return _accountPending || (_accountProcess != null && !_accountProcess.HasExited);
        }

        // ---- Take flow: press = start, press again = stop; Esc cancels at any point. ----
        // Every take has an engine-issued id; events for any other id are stale and ignored,
        // so a late event from a cancelled or older take can never end the current one.

        private void OnHotkey()
        {
            CancelPendingPaste();
            if (_overlayFailed)
            {
                if (_tray != null) _tray.Notify("Voice indicator unavailable", "Restart Murmur before dictating again. Details are in the logs folder.");
                return;
            }
            _lastActivityUtc = DateTime.UtcNow;
            if (_takeId == 0)
            {
                if (AccountBusy()) { _overlay.ShowMode(OverlayMode.Error, "Finish the Claude sign-in window first"); return; }
                if (!File.Exists(_claudePath)) { _overlay.ShowMode(OverlayMode.Error, "Claude Code not found"); return; }
                _takeRecording = false;
                _lastResultNotice = null;
                _stopping = false;
                _pasteWindow = AutoPaste.CaptureTarget().WindowHandle;
                _overlay.ShowMode(OverlayMode.Starting, "");
                if (_overlayFailed) return;
                SetCancelKey(true);
                _takeId = _engine.BeginTake();
                _takeAudio.Begin(_takeId);
                _log.Info("Take " + _takeId + " requested (engine " + _engine.State + ").");
                return;
            }
            if (_stopping) return; // already finishing; Esc still cancels
            EngineState state = _engine.State;
            if (!_takeRecording && (state == EngineState.Starting || state == EngineState.Stopped || state == EngineState.Faulted))
            {
                OnCancel(); // Claude never started listening; nothing was said
                return;
            }
            // Recording, or hold already started but "listening" not yet seen: finalize normally.
            _stopping = true;
            _mic.Stop();
            _takeAudio.End();
            _overlay.ShowMode(OverlayMode.Working, "");
            if (_overlayFailed) return;
            _engine.EndTake(_takeId);
            _log.Info("Take " + _takeId + " stopped by shortcut.");
        }

        private void OnCancel()
        {
            if (_takeId == 0) return;
            int id = _takeId;
            _engine.CancelTake(id);
            EndTakeUi(true);
            _takeAudio.Discard();
            _log.Info("Take " + id + " cancelled.");
            UnloadIfOnDemand();
        }

        private void EndTakeUi(bool hideOverlay)
        {
            CancelPendingPaste();
            _pasteWindow = IntPtr.Zero;
            _takeId = 0;
            _takeRecording = false;
            _stopping = false;
            _mic.Stop();
            SetCancelKey(false);
            if (hideOverlay) _overlay.ShowMode(OverlayMode.Hidden, "");
        }

        private void SetCancelKey(bool active)
        {
            // With the hook, Esc is handled by the shortcut machine only while a take is active.
            if (_input != null) { _input.SetTakeActive(active); return; }
            if (!_hotkeys.SetCancelActive(active && _settings.EscapeCancels) && active && _settings.EscapeCancels)
            {
                _log.Info("Esc cancel shortcut unavailable.");
                if (_tray != null) _tray.Notify("Esc unavailable", "Use Cancel dictation in the Murmur tray menu to discard this take.");
            }
        }

        private void UnloadIfOnDemand()
        {
            if (_settings.Engine == EngineMode.OnDemand && _takeId == 0) _engine.Unload();
        }

        private void OnEngineState(EngineState state)
        {
            _log.Info("Engine " + state + ".");
            if (_tray != null) _tray.SetState(state == EngineState.Recording, "Murmur - " + StatusText(state));
            if (state != EngineState.Recording) _mic.Stop();
            if (state == EngineState.Ready && _welcomePending && _tray != null)
            {
                _welcomePending = false;
                _tray.Notify("You're all set!", "Click into any text box, " + UsageHint() + ". Ctrl+V pastes your words.");
            }
            if (state == EngineState.Ready && _takeId == 0 && _settings.Engine == EngineMode.OnDemand && _unloadWhenReady)
            {
                _unloadWhenReady = false;
                _engine.Unload();
            }
        }

        private void OnTakeRecording(int id)
        {
            if (id != _takeId || _stopping) return;
            _takeRecording = true;
            _overlay.ShowMode(OverlayMode.Recording, "");
            if (_overlayFailed) return;
            _mic.Start(); // the meter only runs while Claude is actually listening
        }

        private void OnOverlayFault(string message)
        {
            _overlayFailed = true;
            bool cancelled = _takeId != 0;
            _log.Info("Voice indicator unavailable: " + message);
            if (cancelled) OnCancel();
            if (_tray != null) _tray.Notify("Voice indicator unavailable", "Restart Murmur before dictating again.");
            StartupFailure.ShowMessage("Murmur could not display the voice indicator.\r\n\r\n" +
                (cancelled ? "The current take was cancelled.\r\n" : "") +
                "Restart Murmur before dictating again.\r\n\r\n" + message);
        }

        private void OnTakeTranscript(int id, string text)
        {
            // A completion can already be queued on the UI thread when Esc or
            // Restart cancels the take. Reject it before history/clipboard work.
            if (id <= 0 || id != _takeId) return;
            IntPtr pasteWindow = _pasteWindow;
            _lastActivityUtc = DateTime.UtcNow;
            try
            {
                ReloadTextRules();
                text = _textPipeline.Apply(text);
            }
            catch (Exception error) { LogTextRulesError("Could not process transcript", error); }
            if (string.IsNullOrEmpty(text))
            {
                OnTakeFailed(id, "No text to copy");
                return;
            }
            EndTakeUi(false);
            // Keep the in-memory recovery text immediately. Persist encrypted
            // history only after copying and the initial auto-paste attempt.
            if (!_settings.KeepHistory) _lastTranscript = text;
            try { Deliver(text, pasteWindow, "take " + id); }
            finally
            {
                // Clipboard failure still leaves the take available in Recent.
                if (_settings.KeepHistory) _history.Add(text);
                _takeAudio.Discard();
            }
            UnloadIfOnDemand();
        }

        // Paste-last: the newest Recent entry (or the in-memory last transcript when
        // history is off) goes through the same copy and auto-paste rules as a take.
        private void PasteLast()
        {
            if (_takeId != 0 || _overlayFailed) return;
            CancelPendingPaste();
            string text = null;
            if (_settings.KeepHistory)
            {
                IList<HistoryEntry> items = _history.Items;
                if (items.Count > 0) text = items[0].Text;
            }
            else text = _lastTranscript;
            if (string.IsNullOrEmpty(text)) { _overlay.ShowResult(false, "Nothing to paste yet"); return; }
            Deliver(text, AutoPaste.CaptureTarget().WindowHandle, "last transcript");
        }

        private void Deliver(string text, IntPtr pasteWindow, string what)
        {
            string error;
            // With auto paste the destination is known before copying, so a
            // password field is refused before the clipboard is written and
            // terminals receive single-line text. History keeps the original.
            IntPtr window = IntPtr.Zero;
            PasteDecision decision = null;
            string clipboardText = text;
            if (_settings.AutoPaste)
            {
                window = AutoPaste.SelectTarget(_settings.PasteInto, pasteWindow, AutoPaste.CaptureTarget()).WindowHandle;
                decision = AutoPaste.Decide(AutoPaste.Inspect(window));
                if (decision.IsTerminal) clipboardText = AutoPaste.FlattenForTerminal(text);
            }
            if (decision != null && decision.Route == PasteRoute.RefusePassword)
            {
                _log.Info("The " + what + " was not copied or pasted: the focused field is a password box.");
                _lastResultNotice = "Not pasted into a password field - copy it from Recent";
                _overlay.ShowResult(false, "Not pasted into a password field");
            }
            else if (ClipboardWriter.TrySetText(clipboardText, _settings.PrivateClipboard, out error))
            {
                _log.Info("Copied " + what + " (" + clipboardText.Length + " chars).");
                _lastResultNotice = null;
                if (decision != null)
                    BeginAutoPaste(new AutoPasteTarget(window, AutoPaste.CaptureTarget().ClipboardSequence), decision);
                else _overlay.ShowResult(true, "Copied");
            }
            else
            {
                _log.Info("Clipboard write failed: " + error);
                _lastResultNotice = "Couldn't copy - open Recent to try again";
                _overlay.ShowResult(false, "Couldn't copy - open Recent in the tray menu");
                if (_tray != null) _tray.Notify("Couldn't copy", "Open Recent in the Murmur tray menu to copy the transcript again.");
            }
        }

        private void CancelPendingPaste()
        {
            System.Windows.Forms.Timer timer = _pasteTimer;
            _pasteTimer = null;
            if (timer != null) { timer.Stop(); timer.Dispose(); }
        }

        private void ReloadTextRules()
        {
            DateTime lastWrite = File.GetLastWriteTimeUtc(_textRulesPath);
            if (_textRulesWriteTimeUtc == lastWrite) return;
            TextRules rules;
            TextRules.TryLoad(_textRulesPath, _log, out rules);
            _textPipeline = new TextPipeline(rules);
            _textRules = rules;
            _textRulesWriteTimeUtc = lastWrite;
        }

        private void LogTextRulesError(string message, Exception error)
        {
            _log.Error(message + " (" + error.GetType().Name + ").", null);
        }

        private void CancelPendingPasteFromSettings()
        {
            bool pending = _pasteTimer != null;
            CancelPendingPaste();
            if (pending && !_overlayFailed) _overlay.ShowResult(true, "Copied");
        }

        private void BeginAutoPaste(AutoPasteTarget target, PasteDecision decision)
        {
            CancelPendingPaste();
            string chord = AutoPaste.ChordLabel(decision.Chord);
            if (decision.Route == PasteRoute.ClipboardOnlyElevated)
            {
                // Windows (UIPI) silently drops input sent to a higher-integrity app.
                _log.Info("Auto-paste skipped: the target app runs at a higher integrity level.");
                _lastResultNotice = "Copied - this app runs as administrator; press " + chord;
                _overlay.ShowResult(true, _lastResultNotice);
                if (_tray != null) _tray.Notify("Transcript copied", "Windows blocks automatic paste into apps running as administrator. Press " + chord + " to paste.");
                return;
            }
            System.Windows.Forms.Timer paste = new System.Windows.Forms.Timer();
            _pasteTimer = paste;
            paste.Interval = 25;
            Stopwatch elapsed = Stopwatch.StartNew();
            AutoPasteDelivery delivery = new AutoPasteDelivery();
            EventHandler attempt = delegate {
                if (_disposed || _pasteTimer != paste) return;
                if (_takeId != 0 || !_settings.AutoPaste) { CancelPendingPaste(); return; }
                string error;
                PasteProgress progress = delivery.Attempt(elapsed.ElapsedMilliseconds,
                    delegate(out string message) { return AutoPaste.TrySendPaste(target, decision.Chord, false, out message); },
                    delegate(out string message) { return AutoPaste.TrySendPaste(target, decision.Chord, true, out message); }, out error);
                if (progress == PasteProgress.WaitingForKeys) return;
                CancelPendingPaste();
                if (progress == PasteProgress.Sent)
                {
                    _overlay.ShowResult(true, "Pasted");
                    if (_settings.SendEnterAfterPaste) BeginEnterAfterPaste(target);
                }
                else
                {
                    _log.Info(error);
                    // Focus rejection can precede the clipboard guard. Check the
                    // sequence again before telling the user Ctrl+V is available.
                    bool stillCopied = AutoPaste.CaptureTarget().ClipboardSequence == target.ClipboardSequence;
                    bool password = error == AutoPaste.PasswordError;
                    _lastResultNotice = !stillCopied ? "Clipboard changed - copy the transcript from Recent"
                        : password ? "Copied - not pasted into a password field" : "Copied - press " + chord + " to paste";
                    _overlay.ShowResult(stillCopied, _lastResultNotice);
                    if (_tray != null) _tray.Notify(stillCopied ? "Transcript copied" : "Clipboard changed",
                        stillCopied ? "Automatic paste was skipped. Press " + chord + " to paste." : "The transcript is in Recent. Copy it again before pasting.");
                }
            };
            paste.Tick += attempt;
            // No fixed delay: send immediately when possible; briefly wait for the
            // stop shortcut's keys to be released, while retaining all target guards.
            attempt(null, EventArgs.Empty);
            if (_pasteTimer == paste) paste.Start();
        }

        // Some targets (terminals, browsers) paste asynchronously, so Enter
        // follows after a short delay and only into the same window.
        private void BeginEnterAfterPaste(AutoPasteTarget target)
        {
            System.Windows.Forms.Timer enter = new System.Windows.Forms.Timer();
            _pasteTimer = enter;
            enter.Interval = 150;
            enter.Tick += delegate {
                if (_disposed || _pasteTimer != enter) return;
                CancelPendingPaste();
                if (_takeId != 0 || !_settings.AutoPaste || !_settings.SendEnterAfterPaste) return;
                string error;
                if (!AutoPaste.TrySendEnter(target, out error)) _log.Info("Enter after paste skipped: " + error);
            };
            enter.Start();
        }

        private void OnTakeFailed(int id, string message)
        {
            _lastTakeFailure = message;
            _log.Info("Take " + id + " failed: " + message);
            if (id != _takeId) return;
            _lastResultNotice = message;
            EndTakeUi(false);
            _takeAudio.KeepForRescue(id);
            if (_takeAudio.HasRescueAudio) _log.Info("Retained take " + id + " audio for rescue (" + _takeAudio.SampleCount + " samples).");
            _overlay.ShowResult(false, message);
            if (_tray != null) _tray.Notify("Dictation failed", message);
            UnloadIfOnDemand();
        }

        private void OnTakeDiscarded(int id)
        {
            _log.Info("Take " + id + " discarded.");
            if (id != _takeId) return;
            EndTakeUi(true);
            _takeAudio.Discard();
            UnloadIfOnDemand();
        }

        // Engine failures not tied to a take (e.g. sign-in needed during warm-up).
        private void OnEngineFailed(string message)
        {
            if (_takeId != 0) return; // reported through TakeFailed
            if (_lastTakeFailure == message) { _lastTakeFailure = null; return; }
            _log.Info("Engine failed: " + message);
            if (GuideAccountStep(message)) return;
            if (_tray != null) _tray.Notify("Murmur", message);
        }

        private void CheckIdle()
        {
            if (_takeAudio.ExpireRescue()) _log.Info("Discarded expired rescue audio.");
            if (_takeId != 0 || _settings.Engine != EngineMode.UnloadWhenIdle || _engine.State != EngineState.Ready) return;
            if ((DateTime.UtcNow - _lastActivityUtc).TotalMinutes >= _settings.IdleUnloadMinutes)
            {
                _log.Info("Unloading Claude after idle period.");
                _engine.Unload();
            }
        }

        internal bool TryGetRescueAudio(out TakeAudioSnapshot snapshot)
        {
            if (_takeAudio == null) { snapshot = null; return false; }
            return _takeAudio.TryGetRescueAudio(out snapshot);
        }

        private static string StatusText(EngineState state)
        {
            switch (state)
            {
                case EngineState.Ready: return "Ready";
                case EngineState.Starting: return "Starting Claude...";
                case EngineState.Recording: return "Listening";
                case EngineState.Finalizing: return "Transcribing...";
                case EngineState.Faulted: return "Needs attention";
                default: return "Sleeping (starts on shortcut)";
            }
        }

        // ---- Tray menu ----

        private List<TrayItem> BuildMenu()
        {
            List<TrayItem> menu = new List<TrayItem>();
            menu.Add(Header("Murmur  ·  " + StatusText(_engine.State)));
            menu.Add(Header(_hotkeyReady ? ShortcutLabel() + " to dictate" : "Shortcut unavailable - change it in Settings"));
            if (_hookFallback) menu.Add(Header("Hold-to-talk unavailable; using toggle"));
            if (!String.IsNullOrEmpty(_lastResultNotice)) menu.Add(Header(_lastResultNotice));
            menu.Add(Item(_takeId == 0 ? "Start dictation" : "Stop dictation", OnHotkey));
            if (_takeId != 0) menu.Add(Item("Cancel dictation", OnCancel));
            menu.Add(Choice("Auto paste", _settings.AutoPaste, delegate {
                _settings.AutoPaste = !_settings.AutoPaste;
                CancelPendingPasteFromSettings(); Save();
            }));
            menu.Add(Separator());

            TrayItem recent = Item("Recent", null);
            if (_settings.KeepHistory)
            {
                IList<HistoryEntry> items = _history.Items;
                if (items.Count == 0) recent.Children.Add(Header("Nothing yet"));
                for (int i = 0; i < items.Count && i < 12; i++)
                    recent.Children.Add(CopyItem(items[i].Text, Ago(items[i].TimeUtc)));
                if (items.Count > 0)
                {
                    recent.Children.Add(Separator());
                    recent.Children.Add(Item("Clear history", delegate { _history.Clear(); _log.Info("History cleared."); }));
                }
            }
            else
            {
                recent.Children.Add(Header("History is off"));
                if (_lastTranscript != null) recent.Children.Add(CopyItem(_lastTranscript, "last"));
            }
            menu.Add(recent);
            menu.Add(Separator());

            menu.Add(Item("Settings…", OpenSettings));
            if (!File.Exists(_claudePath) && _installProcess == null)
                menu.Add(Item("Install Claude Code...", delegate { OfferClaudeInstall(); }));
            TrayItem account = Item("Account", null);
            account.Children.Add(Item("Sign in to Claude...", delegate { RequestAccount(true); }));
            account.Children.Add(Item("Run Claude first-time setup...", delegate { RequestAccount(false); }));
            account.Children.Add(Separator());
            account.Children.Add(Item("Restart Claude engine", delegate { RestartEngine(); }));
            menu.Add(account);
            menu.Add(Separator());
            menu.Add(Item("Quit Murmur", delegate { Application.ExitThread(); }));
            return menu;
        }

        private TrayItem CopyItem(string text, string age)
        {
            return Item(Preview(text) + "   " + age, delegate {
                string error;
                bool copied = ClipboardWriter.TrySetText(text, _settings.PrivateClipboard, out error);
                if (!_overlayFailed) _overlay.ShowResult(copied, copied ? "Copied" : "Couldn't copy");
                else if (_tray != null) _tray.Notify("Murmur", copied ? "Copied" : "Couldn't copy");
            });
        }

        // Applies _settings.Engine after the settings window changed it.
        private void ApplyEngineMode()
        {
            EngineMode mode = _settings.Engine;
            _lastActivityUtc = DateTime.UtcNow;
            _unloadWhenReady = false;
            if (mode == EngineMode.AlwaysReady) WarmEngine();
            else if (mode == EngineMode.OnDemand && _takeId == 0)
            {
                EngineState state = _engine.State;
                if (state == EngineState.Starting) _unloadWhenReady = true; // unload once it settles
                else if (state != EngineState.Stopped) _engine.Unload();
            }
        }

        private void RestartEngine()
        {
            if (AccountBusy()) return;
            int cancelled = _takeId;
            if (cancelled != 0) _engine.CancelTake(cancelled);
            EndTakeUi(true);
            if (cancelled != 0) _takeAudio.Discard();
            _engine.Unload();
            if (_settings.Engine != EngineMode.OnDemand) WarmEngine();
            _log.Info("Engine restarted from menu.");
        }

        // Sign-in/setup runs Claude's own console UI against Murmur's separate profile. The engine
        // is suspended first (child closed, starts refused) so the two never share the profile.
        // Opens the sign-in or setup window the first time Claude reports it is needed in an
        // explicit launch, after explaining what will happen. Later failures only notify.
        private bool GuideAccountStep(string message)
        {
            if (_background || AccountBusy()) return false;
            if (message == DictationEngine.SignInMessage && !_autoSignInTried)
            {
                _autoSignInTried = true;
                _welcomePending = true;
                StartupFailure.ShowMessage("Welcome to Murmur!\r\n\r\n" +
                    "First, sign in to your Claude account. When you click OK, a small window opens and your web browser asks you to sign in.\r\n\r\n" +
                    "If the browser shows a code, copy it, click the small window, paste it (right-click) and press Enter.\r\n\r\n" +
                    "Murmur uses its own separate sign-in, so your other Claude apps aren't affected. Murmur tells you when it's ready.");
                RequestAccount(true);
                return true;
            }
            if (message == DictationEngine.SetupMessage && !_autoSetupTried)
            {
                _autoSetupTried = true;
                _welcomePending = true;
                StartupFailure.ShowMessage("Claude needs a quick one-time setup.\r\n\r\n" +
                    "When you click OK, a window opens. Follow its questions (press Enter to accept). " +
                    "If it asks whether you trust a folder, press the Down arrow to pick \"Yes, I trust this folder\", then press Enter.\r\n\r\n" +
                    "When the window shows an empty box to type in, setup is done: just close that window.");
                RequestAccount(false);
                return true;
            }
            return false;
        }

        // The composer appears before Claude reports "Not logged in", so readiness alone can't
        // reveal a missing sign-in. `claude auth status` exits 1 with "loggedIn": false then.
        private void CheckSignIn()
        {
            string claude = _claudePath;
            ProfileSession created;
            // Created here, before any engine warm-up, so two threads never initialize a fresh profile at once.
            try { created = new ProfileSession(); }
            catch (Exception error) { _log.Error("Sign-in check failed.", error); return; }
            ThreadPool.QueueUserWorkItem(delegate
            {
                bool signedOut = false;
                try
                {
                    using (ProfileSession session = created)
                    {
                        ProcessStartInfo info = new ProcessStartInfo(claude, "auth status");
                        info.UseShellExecute = false;
                        info.CreateNoWindow = true;
                        info.RedirectStandardOutput = true;
                        info.WorkingDirectory = session.Workspace;
                        foreach (KeyValuePair<string, string> entry in session.Environment)
                            if (entry.Value == null) info.EnvironmentVariables.Remove(entry.Key);
                            else info.EnvironmentVariables[entry.Key] = entry.Value;
                        using (Process status = Process.Start(info))
                        {
                            System.Threading.Tasks.Task<string> output = status.StandardOutput.ReadToEndAsync();
                            if (!status.WaitForExit(20000)) { try { status.Kill(); } catch (Exception) { } return; }
                            signedOut = status.ExitCode != 0 && output.Wait(2000) &&
                                output.Result.Replace(" ", "").IndexOf("\"loggedIn\":false", StringComparison.Ordinal) >= 0;
                        }
                    }
                }
                catch (Exception error) { _log.Error("Sign-in check failed.", error); return; }
                if (signedOut) Post(delegate {
                    _log.Info("Claude sign-in needed.");
                    if (!GuideAccountStep(DictationEngine.SignInMessage) && _tray != null)
                        _tray.Notify("Murmur", DictationEngine.SignInMessage);
                });
            });
        }

        private void OfferClaudeInstall()
        {
            if (_disposed || _installProcess != null || File.Exists(_claudePath)) return;
            if (!StartupFailure.Ask("Murmur uses Claude Code to turn your speech into text, and it isn't installed on this PC yet.\r\n\r\n" +
                "Install it now? A window opens and runs Anthropic's official installer. It takes about a minute and doesn't need administrator access.",
                "Install Claude Code", "Not now"))
            {
                if (_tray != null) _tray.Notify("Claude Code not installed", "Open the Murmur menu and choose Install Claude Code when you're ready.");
                return;
            }
            try
            {
                ProcessStartInfo info = new ProcessStartInfo("powershell.exe",
                    "-NoProfile -ExecutionPolicy Bypass -Command \"irm https://claude.ai/install.ps1 | iex; " +
                    "if (-not (Test-Path (Join-Path $env:USERPROFILE '.local\\bin\\claude.exe'))) { Read-Host 'Claude Code did not finish installing. Press Enter to close' }\"");
                info.UseShellExecute = false;
                info.CreateNoWindow = false;
                _installProcess = Process.Start(info);
                _installProcess.EnableRaisingEvents = true;
                _installProcess.Exited += delegate { Post(OnClaudeInstallFinished); };
                _log.Info("Started Claude Code installer.");
            }
            catch (Exception error)
            {
                _installProcess = null;
                _log.Error("Could not start the Claude Code installer.", error);
                StartupFailure.ShowMessage("Murmur couldn't start the Claude Code installer.\r\n\r\nInstall it from https://code.claude.com/docs/en/setup, then reopen Murmur.");
            }
        }

        private void OnClaudeInstallFinished()
        {
            _installProcess = null;
            if (File.Exists(_claudePath))
            {
                _log.Info("Claude Code installed.");
                CheckSignIn();
                WarmEngine();
                return;
            }
            _log.Info("Claude Code installer finished without claude.exe.");
            StartupFailure.ShowMessage("Claude Code wasn't installed.\r\n\r\nTry again from the Murmur menu (Install Claude Code), or install it from https://code.claude.com/docs/en/setup and reopen Murmur.");
        }

        private void RequestAccount(bool login)
        {
            if (AccountBusy()) return;
            if (!File.Exists(_claudePath)) { _tray.Notify("Claude Code not found", _claudePath); return; }
            int cancelled = _takeId;
            if (cancelled != 0) _engine.CancelTake(cancelled);
            EndTakeUi(true);
            if (cancelled != 0) _takeAudio.Discard();
            _accountPending = true;
            _accountLogin = login;
            _engine.Suspend(); // continues in OnSuspended
        }

        private void OnSuspended()
        {
            if (_accountPending) LaunchAccountWindow();
        }

        private void LaunchAccountWindow()
        {
            _accountPending = false;
            ProfileSession session = null;
            try
            {
                session = new ProfileSession();
                StringBuilder arguments = new StringBuilder();
                if (_accountLogin) arguments.Append("auth login");
                else foreach (string argument in session.Arguments) { if (arguments.Length > 0) arguments.Append(' '); arguments.Append(Murmur.Transport.OwnedTerminal.QuoteArgument(argument)); }
                ProcessStartInfo info = new ProcessStartInfo(_claudePath, arguments.ToString());
                info.UseShellExecute = false;
                info.CreateNoWindow = false;
                // Setup runs in the sessions root (sessions\<id>\workspace -> sessions) so the
                // user's folder-trust choice covers every later per-session workspace.
                info.WorkingDirectory = _accountLogin ? session.Workspace
                    : Path.GetDirectoryName(Path.GetDirectoryName(session.Workspace));
                foreach (KeyValuePair<string, string> entry in session.Environment)
                    if (entry.Value == null) info.EnvironmentVariables.Remove(entry.Key);
                    else info.EnvironmentVariables[entry.Key] = entry.Value;
                ProfileSession owned = session;
                _accountProcess = Process.Start(info);
                session = null;
                _accountProcess.EnableRaisingEvents = true;
                _accountProcess.Exited += delegate {
                    owned.Dispose();
                    Post(delegate {
                        _log.Info("Claude account window closed.");
                        _engine.Resume();
                        if (_settings.Engine != EngineMode.OnDemand) WarmEngine();
                    });
                };
                _log.Info(_accountLogin ? "Opened Claude sign-in." : "Opened Claude first-time setup.");
            }
            catch (Exception error)
            {
                if (session != null) session.Dispose();
                _accountProcess = null;
                _log.Error("Could not open Claude account window.", error);
                _tray.Notify("Murmur", "Could not open Claude: " + error.Message);
                _engine.Resume();
                if (_settings.Engine != EngineMode.OnDemand) WarmEngine();
            }
        }

        // A crash between Claude's export and Murmur's read could leave a plaintext handoff file
        // in an old session folder. Remove only those exact Murmur-created files, and never
        // follow a link out of Murmur's own data folder.
        private void PruneStaleHandoffs(string sessionsRoot)
        {
            try
            {
                if (!Directory.Exists(sessionsRoot)) return;
                for (string current = Path.GetFullPath(sessionsRoot); current != null; current = Path.GetDirectoryName(current))
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) return;
                if (!File.Exists(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(sessionsRoot)), ".murmur-owned-root"))) return;
                foreach (string directory in Directory.GetDirectories(sessionsRoot))
                {
                    if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) continue;
                    foreach (string file in Directory.GetFiles(directory, "handoff.txt*"))
                    {
                        string name = Path.GetFileName(file);
                        if (name == "handoff.txt" || name.EndsWith(".staging", StringComparison.OrdinalIgnoreCase))
                        {
                            try { File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                        }
                    }
                }
            }
            catch (Exception error) { _log.Error("Stale handoff cleanup failed.", error); }
        }

        private void Save()
        {
            try { _settings.Save(_settingsPath); }
            catch (Exception error) { _log.Error("Settings save failed.", error); }
        }

        private static TrayItem Item(string text, Action click) { TrayItem item = new TrayItem(); item.Text = text; item.OnClick = click; return item; }
        private static TrayItem Choice(string text, bool on, Action click) { TrayItem item = Item(text, click); item.Checked = on; return item; }
        private static TrayItem Header(string text) { TrayItem item = new TrayItem(); item.Text = text; item.IsHeader = true; item.Enabled = false; return item; }
        private static TrayItem Separator() { TrayItem item = new TrayItem(); item.IsSeparator = true; return item; }

        private static string Preview(string text)
        {
            string flat = text.Replace("\r", " ").Replace("\n", " ").Replace("\t", " ").Trim();
            return flat.Length <= 46 ? flat : flat.Substring(0, 45).TrimEnd() + "…";
        }

        private static string Ago(DateTime utc)
        {
            TimeSpan age = DateTime.UtcNow - utc;
            if (age.TotalMinutes < 1) return "now";
            if (age.TotalHours < 1) return (int)age.TotalMinutes + "m";
            if (age.TotalDays < 1) return (int)age.TotalHours + "h";
            return (int)age.TotalDays + "d";
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_trayRetry != null) { _trayRetry.Stop(); _trayRetry.Dispose(); _trayRetry = null; }
            CancelPendingPaste();
            _overlay.ShowMode(OverlayMode.Hidden, "");
            _idleTimer.Stop(); _idleTimer.Dispose();
            if (_signalWait != null) { _signalWait.Unregister(null); _signalWait = null; }
            _reveal = null; // Program owns the event and closes it after the tray is disposed.
            if (_input != null) _input.Dispose();
            if (_messages != null) _messages.Dispose();
            if (_suspendedBy != null) _suspendedBy.Dispose();
            _hotkeys.Dispose();
            _mic.Dispose();
            _takeAudio.Discard();
            if (_tray != null) _tray.Dispose(); // icon disappears immediately
            if (_engine != null) _engine.Dispose(); // closes the owned Claude child (bounded wait)
            if (_accountProcess != null)
            {
                try { if (!_accountProcess.HasExited) _accountProcess.Kill(); } catch (Exception) { }
                _accountProcess.Dispose();
            }
            _overlay.Dispose();
            _ui.Dispose();
            _log.Info("Murmur exited.");
        }
    }
}
