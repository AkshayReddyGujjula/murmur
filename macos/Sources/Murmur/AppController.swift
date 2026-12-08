import AppKit
import AVFoundation
import MurmurCore

/// Wires engine, shortcuts, overlay, meter, clipboard and menu together.
/// All UI state lives on the main thread; engine callbacks hop here.
final class AppController: NSObject, NSMenuDelegate {
    private let dataRoot: String
    private let appDir: String
    private let claudeRoot: String
    private let settingsPath: String
    private let historyPath: String
    private let log: AppLog
    private var settings: AppSettings
    private let history: TranscriptHistory
    private let overlay = OverlayPanel()
    private let mic = MicLevelMeter()
    private let hotkeys = Hotkeys()
    private let fnMonitor = FnHoldMonitor()
    private var trustTimer: Timer?
    private var pendingHoldStart: DispatchWorkItem?
    private var engine: DictationEngine!
    private var statusItem: NSStatusItem!
    private var claudePath: String?
    private var idleTimer: Timer?

    // Take state: engine-issued id of the take in progress (0 = none).
    private var takeId = 0
    private var takeRecording = false
    private var stopping = false
    private var takeStartedAt = Date()
    private var startTarget: PasteTarget?
    private var hotkeyReady = false
    private var unloadWhenReady = false
    private var lastActivity = Date()
    private var lastTakeFailure: String?
    private var lastNotice: String?
    private var lastTranscript: String?
    private var pasteTimer: Timer?

    // Account (sign-in / first-time setup) runs in Terminal against Murmur's own profile.
    private var accountPending = false
    private var accountLogin = false
    private var accountSession: ProfileSession?
    private var accountMarker: String?
    private var accountTimer: Timer?

    // Murmur's own Claude sign-in, from `claude auth status` (nil = unknown).
    private var signedIn: Bool?
    private var signInCheckedAt = Date.distantPast
    private var signInChecking = false
    private var accountFirstRun = false

    override init() {
        let support = FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask).first!.path
        dataRoot = (support as NSString).appendingPathComponent("Murmur")
        appDir = (dataRoot as NSString).appendingPathComponent("app")
        claudeRoot = (dataRoot as NSString).appendingPathComponent("claude")
        try? FileManager.default.createDirectory(atPath: appDir, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        settingsPath = (appDir as NSString).appendingPathComponent("settings.ini")
        historyPath = (appDir as NSString).appendingPathComponent("history.dat")
        log = AppLog(path: (appDir as NSString).appendingPathComponent("murmur.log"))
        settings = AppSettings.load(path: settingsPath)
        if !settings.keepHistory { TranscriptHistory.deleteFile(path: historyPath) }
        // Loaded after launch: the Keychain prompt for the history key (shown
        // again after an ad-hoc rebuild) must not keep Murmur from starting.
        history = TranscriptHistory(path: historyPath, limit: settings.historyLimit, loadNow: false)
        super.init()
    }

    // MARK: - Lifecycle

    func start(background: Bool) {
        log.info("Murmur started (\(Bundle.main.bundlePath)).")
        claudePath = ClaudeLocator.find()
        if claudePath == nil { log.info("Claude Code not found.") }
        ProfileSession.pruneStaleHandoffs(root: claudeRoot)
        createEngine()
        history.loadInBackground()

        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
        statusItem.button?.image = StatusIcon.image(recording: false)
        statusItem.button?.toolTip = "Murmur"
        let menu = NSMenu()
        menu.delegate = self
        menu.autoenablesItems = false
        statusItem.menu = menu

        overlay.placeAtTop = settings.placement == .topCenter
        mic.onLevel = { [weak self] level in self?.overlay.pushLevel(level) }
        mic.onError = { [weak self] message in DispatchQueue.main.async { self?.log.info("Mic meter: \(message)") } }
        hotkeys.onPressed = { [weak self] in self?.onHotkey() }
        hotkeys.onCancel = { [weak self] in self?.onCancel() }
        fnMonitor.onDown = { [weak self] in self?.onHoldDown() }
        fnMonitor.onUp = { [weak self] in self?.onHoldUp() }
        fnMonitor.onEscape = { [weak self] in
            guard let self, self.settings.escapeCancels else { return }
            self.onCancel()
        }
        applyShortcut(settings.hotkey, announceFailure: false)

        requestMicrophoneAccess()
        if settings.engine != .onDemand { warmEngine() }
        idleTimer = Timer.scheduledTimer(withTimeInterval: 60, repeats: true) { [weak self] _ in self?.checkIdle() }
        if !background { overlay.show(.message(launchHint(), isError: !launchOK)) }
        refreshSignIn(offerFirstRun: true)
    }

    // MARK: - Setup

    /// Refreshes the cached sign-in state. On the very first run, a signed-out
    /// profile opens the sign-in window once, like the Windows guided first run.
    private func refreshSignIn(offerFirstRun: Bool = false) {
        guard let claude = claudePath, !signInChecking else { return }
        signInChecking = true
        ClaudeAuth.check(claude: claude, root: claudeRoot) { [weak self] result in
            guard let self else { return }
            self.signInChecking = false
            self.signInCheckedAt = Date()
            if let result { self.signedIn = result }
            guard offerFirstRun, result == false, !self.settings.signInOffered, !self.accountBusy else { return }
            // signInOffered is saved only once the window has really opened.
            self.log.info("First run: opening Claude sign-in.")
            self.overlay.show(.message("Welcome to Murmur — sign in to Claude in the window that opens", isError: false))
            self.accountFirstRun = true
            self.requestAccount(login: true)
        }
    }

    /// Unfinished setup steps, each with a one-click fix. Empty when all done.
    private func setupItems() -> [NSMenuItem] {
        var steps: [(done: Bool, title: String, fix: () -> Void)] = []
        steps.append((claudePath != nil, "Install Claude Code", {
            if let url = URL(string: "https://code.claude.com/docs/en/setup") { NSWorkspace.shared.open(url) }
        }))
        steps.append((Microphone.status == .authorized, "Allow the microphone", { [weak self] in
            if Microphone.status == .notDetermined { self?.requestMicrophoneAccess() } else { Microphone.openSettings() }
        }))
        if settings.hotkey.isHold || settings.autoPaste {
            steps.append((Accessibility.isTrusted, settings.hotkey.isHold ? "Allow Accessibility (Fn key, auto paste)" : "Allow Accessibility (auto paste)", {
                Accessibility.request()
                Accessibility.openSettings()
            }))
        }
        if settings.hotkey.isHold {
            steps.append((GlobeKey.doesNothing, "Set the 🌐 key to Do Nothing", { [weak self] in self?.confirmGlobeKey() }))
        }
        if claudePath != nil, let signedIn {
            steps.append((signedIn, "Sign in to Claude", { [weak self] in self?.requestAccount(login: true) }))
        }
        guard steps.contains(where: { !$0.done }) else { return [] }
        return steps.map { step in
            if step.done {
                let done = header("✅ " + step.title)
                return done
            }
            return item("⚠️ " + step.title + "…", step.fix)
        }
    }

    private func confirmGlobeKey() {
        let alert = NSAlert()
        alert.messageText = "Set the 🌐 key to Do Nothing?"
        alert.informativeText = "Holding Fn dictates with Murmur. Otherwise macOS also opens the emoji picker or Apple Dictation when you press it. This changes System Settings › Keyboard › “Press 🌐 key to”; you can change it back there."
        alert.addButton(withTitle: "Set to Do Nothing")
        alert.addButton(withTitle: "Cancel")
        NSApp.activate(ignoringOtherApps: true)
        guard alert.runModal() == .alertFirstButtonReturn else { return }
        GlobeKey.setDoNothing { [weak self] outcome in
            guard let self else { return }
            switch outcome {
            case .applied:
                self.log.info("🌐 key set to Do Nothing.")
                self.overlay.show(.message("🌐 key set to Do Nothing", isError: false))
            case .savedNotApplied:
                self.log.info("🌐 key saved as Do Nothing; macOS did not confirm applying it.")
                self.overlay.show(.message("Saved — log out and back in if the 🌐 key still opens emoji", isError: false))
            case .failed:
                self.log.info("Could not change the 🌐 key setting.")
                self.overlay.show(.message("Couldn't change it — use System Settings › Keyboard", isError: true))
            }
        }
    }

    func shutdown() {
        cancelPendingPaste()
        overlay.show(.hidden)
        idleTimer?.invalidate()
        trustTimer?.invalidate()
        hotkeys.unregisterMain()
        hotkeys.setCancelActive(false)
        fnMonitor.stop()
        mic.stop()
        engine?.dispose(waitForChild: 2.5)
        // Like Windows, quitting ends an unfinished sign-in, so a relaunch never
        // runs its own Claude alongside it.
        if let marker = accountMarker, !FileManager.default.fileExists(atPath: marker) {
            AccountScript.stop(pidFile: AccountScript.pidFile(forMarker: marker), timeout: 1.5)
        }
        accountSession?.dispose()
        log.info("Murmur exited.")
    }

    /// Another launch of the app: show status without stealing focus.
    func reveal() {
        overlay.show(.message(launchHint(), isError: !launchOK))
    }

    private var launchOK: Bool { claudePath != nil && hotkeyReady }

    private func launchHint() -> String {
        if claudePath == nil { return "Claude Code not found — open the Murmur menu" }
        if !hotkeyReady && settings.hotkey.isHold { return "Allow Murmur in Accessibility to use Fn" }
        if !hotkeyReady { return "Shortcut unavailable — choose another in the menu" }
        return settings.hotkey.isHold ? "Hold Fn to dictate" : "\(settings.hotkey.label) to dictate"
    }

    private func requestMicrophoneAccess() {
        switch AVCaptureDevice.authorizationStatus(for: .audio) {
        case .notDetermined:
            AVCaptureDevice.requestAccess(for: .audio) { [weak self] granted in
                DispatchQueue.main.async { self?.log.info("Microphone access \(granted ? "granted" : "denied").") }
            }
        case .denied, .restricted:
            log.info("Microphone access is denied.")
        default:
            break
        }
    }

    private func createEngine() {
        let root = claudeRoot
        let exportCommand = Bundle.main.executablePath ?? CommandLine.arguments[0]
        engine = DictationEngine(options: EngineOptions(claudePath: claudePath ?? "/nonexistent/claude"),
                                 terminals: { OwnedTerminal() },
                                 sessions: { try ProfileSession(root: root, exportCommand: exportCommand) })
        engine.onStateChanged = { [weak self] s in DispatchQueue.main.async { self?.onEngineState(s) } }
        engine.onTakeRecording = { [weak self] id in DispatchQueue.main.async { self?.onTakeRecording(id) } }
        engine.onTakeTranscript = { [weak self] id, text in DispatchQueue.main.async { self?.onTakeTranscript(id, text) } }
        engine.onTakeFailed = { [weak self] id, msg in DispatchQueue.main.async { self?.onTakeFailed(id, msg) } }
        engine.onTakeDiscarded = { [weak self] id in DispatchQueue.main.async { self?.onTakeDiscarded(id) } }
        engine.onFailed = { [weak self] msg in DispatchQueue.main.async { self?.onEngineFailed(msg) } }
        engine.onSuspended = { [weak self] closed in DispatchQueue.main.async { self?.onSuspended(childClosed: closed) } }
        engine.onDiagnostic = { [weak self] line in self?.log.info(line) }
        engine.onWarning = { [weak self] msg in DispatchQueue.main.async { self?.log.info(msg); self?.lastNotice = msg } }
    }

    private func warmEngine() {
        guard !accountBusy, claudePath != nil else { return }
        lastActivity = Date()
        engine.warm()
    }

    private var accountBusy: Bool { accountPending || accountSession != nil }

    // MARK: - Take flow
    // Toggle: press = start, press again = stop. Hold (Fn): down = start, up = stop.
    // Esc cancels at any point. Events for any id other than the current take are stale.

    private func onHotkey() {
        cancelPendingPaste()
        lastActivity = Date()
        if takeId == 0 {
            startTake()
            return
        }
        if stopping { return }
        let state = engine.state
        if !takeRecording && (state == .starting || state == .stopped || state == .faulted) {
            onCancel() // Claude never started listening; nothing was said
            return
        }
        stopTake()
    }

    /// Fn must stay down this long before a take starts, so a tap shows nothing.
    private static let holdThreshold: TimeInterval = 0.3

    private func onHoldDown() {
        guard settings.hotkey.isHold, takeId == 0, pendingHoldStart == nil else { return }
        let start = DispatchWorkItem { [weak self] in
            guard let self, self.pendingHoldStart != nil else { return }
            self.pendingHoldStart = nil
            guard self.settings.hotkey.isHold, self.takeId == 0 else { return }
            self.cancelPendingPaste()
            self.lastActivity = Date()
            self.startTake()
        }
        pendingHoldStart = start
        DispatchQueue.main.asyncAfter(deadline: .now() + AppController.holdThreshold, execute: start)
    }

    private func onHoldUp() {
        if let pending = pendingHoldStart {
            // A quick tap is not a dictation.
            pending.cancel()
            pendingHoldStart = nil
            return
        }
        guard settings.hotkey.isHold, takeId != 0, !stopping else { return }
        // Claude never started listening: nothing was said.
        if !takeRecording && engine.state != .ready && engine.state != .recording {
            onCancel()
            return
        }
        stopTake()
    }

    private func startTake() {
        if accountBusy { overlay.show(.message(DictationEngine.suspendedMessage, isError: true)); return }
        guard let path = claudePath, FileManager.default.isExecutableFile(atPath: path) else {
            overlay.show(.message("Claude Code not found", isError: true))
            return
        }
        takeRecording = false
        stopping = false
        lastNotice = nil
        takeStartedAt = Date()
        // Only the "window where dictation started" mode needs the start window.
        startTarget = settings.autoPaste && settings.pasteInto == .originalWindow ? PasteTarget.current() : nil
        overlay.show(.starting)
        setCancelKey(true)
        takeId = engine.beginTake()
        log.info("Take \(takeId) requested (engine \(engine.state)).")
    }

    private func stopTake() {
        stopping = true
        mic.stop()
        overlay.show(.working)
        engine.endTake(takeId)
        log.info("Take \(takeId) stopped by shortcut.")
    }

    private func onCancel() {
        pendingHoldStart?.cancel()
        pendingHoldStart = nil
        guard takeId != 0 else { return }
        let id = takeId
        engine.cancelTake(id)
        endTakeUI(hideOverlay: true)
        log.info("Take \(id) cancelled.")
        unloadIfOnDemand()
    }

    private func endTakeUI(hideOverlay: Bool) {
        cancelPendingPaste()
        takeId = 0
        takeRecording = false
        stopping = false
        mic.stop()
        setCancelKey(false)
        if hideOverlay { overlay.show(.hidden) }
    }

    private func setCancelKey(_ active: Bool) {
        let want = active && settings.escapeCancels
        if !hotkeys.setCancelActive(want) && want { log.info("Esc cancel shortcut unavailable.") }
    }

    private func unloadIfOnDemand() {
        if settings.engine == .onDemand && takeId == 0 { engine.unload() }
    }

    private func onEngineState(_ state: EngineState) {
        log.info("Engine \(state).")
        statusItem?.button?.image = StatusIcon.image(recording: state == .recording)
        statusItem?.button?.toolTip = "Murmur — \(statusText(state))"
        if state != .recording { mic.stop() }
        if state == .ready && takeId == 0 && settings.engine == .onDemand && unloadWhenReady {
            unloadWhenReady = false
            engine.unload()
        }
    }

    private func onTakeRecording(_ id: Int) {
        guard id == takeId, !stopping else { return }
        takeRecording = true
        overlay.show(.recording)
        mic.start() // the meter only runs while Claude is actually listening
    }

    private func onTakeTranscript(_ id: Int, _ text: String) {
        guard id > 0, id == takeId else { return }
        let originalTarget = startTarget
        lastActivity = Date()
        endTakeUI(hideOverlay: false)
        if !settings.keepHistory { lastTranscript = text }
        defer {
            // Clipboard failure still leaves the take available in Recent.
            if settings.keepHistory { history.add(text) }
            unloadIfOnDemand()
        }
        guard let changeCount = Clipboard.set(text) else {
            log.info("Clipboard write failed.")
            lastNotice = "Couldn't copy — open Recent to try again"
            overlay.show(.message("Couldn't copy — open Recent in the menu", isError: true))
            return
        }
        log.info("Copied transcript of take \(id) (\(text.count) chars).")
        lastNotice = nil
        if settings.autoPaste {
            let target = settings.pasteInto == .originalWindow ? originalTarget : PasteTarget.current()
            beginAutoPaste(target: target, changeCount: changeCount)
        } else {
            overlay.show(.result(true))
        }
    }

    private func beginAutoPaste(target: PasteTarget?, changeCount: Int) {
        cancelPendingPaste()
        if !Accessibility.isTrusted {
            Accessibility.requestOnce()
            lastNotice = "Copied — allow Murmur in Accessibility for auto paste"
            overlay.show(.message("Copied — press ⌘V (auto paste needs Accessibility)", isError: false))
            return
        }
        let started = Date()
        let attempt: () -> Bool = { [weak self] in
            guard let self else { return true }
            if self.takeId != 0 || !self.settings.autoPaste { return true }
            if Clipboard.changeCount != changeCount {
                self.finishPaste(sent: false, stillCopied: false)
                return true
            }
            // Briefly wait for the stop shortcut's modifiers to be released;
            // still held after that, skip rather than send a modified ⌘V.
            if AutoPaste.modifiersHeld {
                if Date().timeIntervalSince(started) < 1.5 { return false }
                self.finishPaste(sent: false, stillCopied: true)
                return true
            }
            guard let target, target.isFocused else {
                self.finishPaste(sent: false, stillCopied: true)
                return true
            }
            // The focus lookup can take a moment: re-check what it may have outlasted.
            if Clipboard.changeCount != changeCount || AutoPaste.modifiersHeld {
                self.finishPaste(sent: false, stillCopied: Clipboard.changeCount == changeCount)
                return true
            }
            self.finishPaste(sent: AutoPaste.sendCmdV(), stillCopied: true)
            return true
        }
        if attempt() { return }
        let timer = Timer(timeInterval: 0.025, repeats: true) { [weak self] t in
            if attempt() {
                t.invalidate()
                if self?.pasteTimer === t { self?.pasteTimer = nil }
            }
        }
        RunLoop.main.add(timer, forMode: .common)
        pasteTimer = timer
    }

    private func finishPaste(sent: Bool, stillCopied: Bool) {
        if sent {
            overlay.show(.result(true))
            return
        }
        lastNotice = stillCopied ? "Copied — press ⌘V to paste" : "Clipboard changed — copy the transcript from Recent"
        log.info("Auto paste skipped (\(stillCopied ? "focus changed" : "clipboard changed")).")
        overlay.show(.message(lastNotice!, isError: !stillCopied))
    }

    private func cancelPendingPaste() {
        pasteTimer?.invalidate()
        pasteTimer = nil
    }

    private func onTakeFailed(_ id: Int, _ message: String) {
        lastTakeFailure = message
        if message == DictationEngine.signInMessage { signedIn = false }
        log.info("Take \(id) failed: \(message)")
        guard id == takeId else { return }
        lastNotice = message
        endTakeUI(hideOverlay: false)
        overlay.show(.message(message, isError: true))
        unloadIfOnDemand()
    }

    private func onTakeDiscarded(_ id: Int) {
        log.info("Take \(id) discarded.")
        guard id == takeId else { return }
        endTakeUI(hideOverlay: true)
        unloadIfOnDemand()
    }

    private func onEngineFailed(_ message: String) {
        if message == DictationEngine.signInMessage { signedIn = false }
        if takeId != 0 { return } // reported through onTakeFailed
        if lastTakeFailure == message { lastTakeFailure = nil; return }
        log.info("Engine failed: \(message)")
        lastNotice = message
    }

    private func checkIdle() {
        guard takeId == 0, settings.engine == .unloadWhenIdle, engine.state == .ready else { return }
        if Date().timeIntervalSince(lastActivity) >= Double(settings.idleUnloadMinutes * 60) {
            log.info("Unloading Claude after idle period.")
            engine.unload()
        }
    }

    private func statusText(_ state: EngineState) -> String {
        switch state {
        case .ready: return "Ready"
        case .starting: return "Starting Claude…"
        case .recording: return "Listening"
        case .finalizing: return "Transcribing…"
        case .faulted: return "Needs attention"
        case .stopped: return accountBusy ? "Waiting for Claude sign-in" : "Sleeping (starts on shortcut)"
        }
    }

    // MARK: - Shortcut

    /// A global key monitor added before Accessibility is granted never receives
    /// events, so re-arm the Fn monitor once macOS reports trust.
    private func waitForAccessibility() {
        trustTimer?.invalidate()
        trustTimer = Timer.scheduledTimer(withTimeInterval: 2, repeats: true) { [weak self] timer in
            guard let self, Accessibility.isTrusted else { return }
            timer.invalidate()
            self.trustTimer = nil
            guard self.settings.hotkey.isHold else { return }
            self.fnMonitor.stop()
            self.fnMonitor.start()
            self.hotkeyReady = true
            self.log.info("Accessibility granted; Fn hold armed.")
            self.overlay.show(.message(self.launchHint(), isError: false))
        }
    }

    /// A take started with the old shortcut could not be finished with the new
    /// one (e.g. an Fn release after switching to a toggle), so it is cancelled.
    private func endTakeForShortcutChange(_ choice: HotkeyChoice) {
        pendingHoldStart?.cancel()
        pendingHoldStart = nil
        if takeId != 0 && choice != settings.hotkey { onCancel() }
    }

    private func applyShortcut(_ choice: HotkeyChoice, announceFailure: Bool) {
        if choice.isHold {
            endTakeForShortcutChange(choice)
            hotkeys.unregisterMain()
            fnMonitor.start()
            hotkeyReady = Accessibility.isTrusted
            if !hotkeyReady {
                Accessibility.requestOnce()
                waitForAccessibility()
            }
            settings.hotkey = choice
            save()
            return
        }
        // Register the replacement first: on failure the current binding stays intact.
        if hotkeys.register(choice) {
            endTakeForShortcutChange(choice)
            trustTimer?.invalidate()
            trustTimer = nil
            fnMonitor.stop()
            hotkeyReady = true
            settings.hotkey = choice
            save()
        } else {
            log.info("Shortcut unavailable: \(choice.label)")
            if announceFailure { overlay.show(.message("\(choice.label) is in use by another app", isError: true)) }
            if settings.hotkey == choice { hotkeyReady = false }
        }
    }

    // MARK: - Menu

    func menuNeedsUpdate(_ menu: NSMenu) {
        menu.removeAllItems()
        menu.addItem(header("Murmur · \(statusText(engine.state))"))
        menu.addItem(header(hotkeyReady ? launchHint() : "Shortcut unavailable — choose another below"))
        if claudePath == nil { menu.addItem(header("Claude Code not found (~/.local/bin/claude)")) }
        if let notice = lastNotice, !notice.isEmpty { menu.addItem(header(notice)) }
        if Date().timeIntervalSince(signInCheckedAt) > 30 { refreshSignIn() }
        let setup = setupItems()
        if !setup.isEmpty {
            menu.addItem(.separator())
            menu.addItem(header("Finish setting up Murmur"))
            setup.forEach(menu.addItem)
            menu.addItem(.separator())
        }
        menu.addItem(item(takeId == 0 ? "Start dictation" : "Stop dictation") { [weak self] in self?.onHotkey() })
        if takeId != 0 { menu.addItem(item("Cancel dictation") { [weak self] in self?.onCancel() }) }
        menu.addItem(choice("Auto paste", settings.autoPaste) { [weak self] in
            guard let self else { return }
            self.settings.autoPaste.toggle()
            self.cancelPendingPaste()
            self.save()
            if self.settings.autoPaste && !Accessibility.isTrusted { Accessibility.requestOnce() }
        })
        menu.addItem(.separator())

        let recent = submenu("Recent")
        if settings.keepHistory {
            let items = history.items
            if !history.isLoaded { recent.submenu!.addItem(header("Loading… (allow Keychain access if macOS asks)")) }
            else if items.isEmpty { recent.submenu!.addItem(header("Nothing yet")) }
            for entry in items.prefix(12) { recent.submenu!.addItem(copyItem(entry.text, ago(entry.time))) }
            if !items.isEmpty {
                recent.submenu!.addItem(.separator())
                recent.submenu!.addItem(item("Clear history") { [weak self] in self?.history.clear(); self?.log.info("History cleared.") })
            }
        } else {
            recent.submenu!.addItem(header("History is off"))
            if let last = lastTranscript { recent.submenu!.addItem(copyItem(last, "last")) }
        }
        menu.addItem(recent)
        menu.addItem(.separator())

        let shortcut = submenu("Shortcut")
        for option in HotkeyChoice.allCases {
            shortcut.submenu!.addItem(choice(option.label, settings.hotkey == option && hotkeyReady) { [weak self] in
                self?.applyShortcut(option, announceFailure: true)
            })
        }
        if settings.hotkey.isHold {
            shortcut.submenu!.addItem(.separator())
            shortcut.submenu!.addItem(header("Set Keyboard › “Press 🌐 key to” › Do Nothing"))
            if !Accessibility.isTrusted {
                shortcut.submenu!.addItem(item("Allow Accessibility for Fn…") { Accessibility.openSettings() })
            }
        }
        menu.addItem(shortcut)

        let engineMenu = submenu("Claude engine")
        engineMenu.submenu!.addItem(choice("Always ready (instant start)", settings.engine == .alwaysReady) { [weak self] in self?.changeEngine(.alwaysReady) })
        engineMenu.submenu!.addItem(choice("Sleep after \(settings.idleUnloadMinutes) min idle", settings.engine == .unloadWhenIdle) { [weak self] in self?.changeEngine(.unloadWhenIdle) })
        engineMenu.submenu!.addItem(choice("Start on demand (least memory)", settings.engine == .onDemand) { [weak self] in self?.changeEngine(.onDemand) })
        engineMenu.submenu!.addItem(.separator())
        engineMenu.submenu!.addItem(item("Restart engine") { [weak self] in self?.restartEngine() })
        menu.addItem(engineMenu)

        let options = submenu("Options")
        options.submenu!.addItem(choice("Overlay at bottom", settings.placement == .bottomCenter) { [weak self] in self?.changePlacement(.bottomCenter) })
        options.submenu!.addItem(choice("Overlay at top", settings.placement == .topCenter) { [weak self] in self?.changePlacement(.topCenter) })
        options.submenu!.addItem(.separator())
        options.submenu!.addItem(choice("Esc cancels recording", settings.escapeCancels) { [weak self] in
            guard let self else { return }
            self.settings.escapeCancels.toggle()
            self.save()
            self.setCancelKey(self.takeId != 0)
        })
        let paste = submenu("Paste destination")
        paste.submenu!.addItem(choice("App focused when transcription finishes", settings.pasteInto == .currentWindow) { [weak self] in
            self?.cancelPendingPaste(); self?.settings.pasteInto = .currentWindow; self?.save()
        })
        paste.submenu!.addItem(choice("App where dictation started", settings.pasteInto == .originalWindow) { [weak self] in
            self?.cancelPendingPaste(); self?.settings.pasteInto = .originalWindow; self?.save()
        })
        options.submenu!.addItem(paste)
        options.submenu!.addItem(choice("Keep recent history", settings.keepHistory) { [weak self] in
            guard let self else { return }
            self.settings.keepHistory.toggle()
            if !self.settings.keepHistory { self.history.clear() }
            self.save()
        })
        options.submenu!.addItem(choice("Open at login", LoginItem.isEnabled) { [weak self] in
            do { try LoginItem.set(!LoginItem.isEnabled) } catch { self?.log.error("Login item change failed.", error) }
        })
        menu.addItem(options)

        let account = submenu("Account")
        account.submenu!.addItem(item("Set up Claude (first run)…") { [weak self] in self?.requestAccount(login: false) })
        account.submenu!.addItem(item("Sign in to Claude…") { [weak self] in self?.requestAccount(login: true) })
        if accountBusy {
            account.submenu!.addItem(.separator())
            account.submenu!.addItem(item("I'm done — resume Murmur") { [weak self] in self?.resumeFromMenu() })
        }
        menu.addItem(account)

        let permissions = submenu("Permissions")
        permissions.submenu!.addItem(item("Microphone…") {
            if let url = URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_Microphone") { NSWorkspace.shared.open(url) }
        })
        permissions.submenu!.addItem(choice("Accessibility (auto paste, Fn)…", Accessibility.isTrusted) { Accessibility.request(); Accessibility.openSettings() })
        menu.addItem(permissions)

        menu.addItem(item("Open logs folder") { [weak self] in
            guard let self else { return }
            NSWorkspace.shared.open(URL(fileURLWithPath: self.appDir))
        })
        menu.addItem(.separator())
        menu.addItem(item("Quit Murmur") { NSApp.terminate(nil) })
    }

    private func copyItem(_ text: String, _ age: String) -> NSMenuItem {
        let flat = text.replacingOccurrences(of: "\n", with: " ").replacingOccurrences(of: "\r", with: " ").trimmingCharacters(in: .whitespaces)
        let preview = flat.count <= 46 ? flat : String(flat.prefix(45)).trimmingCharacters(in: .whitespaces) + "…"
        return item("\(preview)   \(age)") { [weak self] in
            let ok = Clipboard.set(text) != nil
            self?.overlay.show(ok ? .result(true) : .message("Couldn't copy", isError: true))
        }
    }

    private func changeEngine(_ mode: EngineMode) {
        settings.engine = mode
        save()
        lastActivity = Date()
        unloadWhenReady = false
        if mode == .alwaysReady {
            warmEngine()
        } else if mode == .onDemand && takeId == 0 {
            let state = engine.state
            if state == .starting { unloadWhenReady = true } else if state != .stopped { engine.unload() }
        }
    }

    private func changePlacement(_ placement: OverlayPlacement) {
        settings.placement = placement
        save()
        overlay.placeAtTop = placement == .topCenter
    }

    private func restartEngine() {
        guard !accountBusy else { return }
        if takeId != 0 { engine.cancelTake(takeId) }
        endTakeUI(hideOverlay: true)
        claudePath = ClaudeLocator.find()
        let closing = engine.dispose()
        createEngine()
        // The new engine shares the profile: it waits for the old child before starting.
        engine.adoptClosingChildren(closing)
        if settings.engine != .onDemand { warmEngine() }
        log.info("Engine restarted from menu.")
    }

    private func save() {
        do { try settings.save(path: settingsPath) } catch { log.error("Settings save failed.", error) }
    }

    // MARK: - Account

    /// Suspends the engine (child closed, takes refused) so the Terminal session
    /// and the engine never share the profile at the same time.
    private func requestAccount(login: Bool) {
        guard !accountBusy else { return }
        guard claudePath != nil else {
            overlay.show(.message("Claude Code not found", isError: true))
            return
        }
        if takeId != 0 { engine.cancelTake(takeId) }
        endTakeUI(hideOverlay: true)
        accountPending = true
        accountLogin = login
        engine.suspend() // continues in onSuspended
    }

    private func onSuspended(childClosed: Bool) {
        guard accountPending, let claude = claudePath else { return }
        accountPending = false
        guard childClosed else {
            // Never run two Claude processes on Murmur's profile at once.
            log.error("Claude Code did not close in time; account window not opened.")
            accountFirstRun = false
            lastNotice = "Claude Code was still closing. Try again."
            overlay.show(.message("Claude Code was still closing — try again", isError: true))
            engine.resume()
            if settings.engine != .onDemand { warmEngine() }
            return
        }
        do {
            let session = try ProfileSession(root: claudeRoot, exportCommand: Bundle.main.executablePath ?? "/usr/bin/true")
            let marker = (session.sessionDirectory as NSString).appendingPathComponent("account.done")
            let script = (session.sessionDirectory as NSString).appendingPathComponent("Claude sign-in.command")
            try AccountScript.write(to: script, claude: claude, session: session, login: accountLogin, marker: marker)
            accountSession = session
            accountMarker = marker
            let config = NSWorkspace.OpenConfiguration()
            config.activates = true
            let terminal = URL(fileURLWithPath: "/System/Applications/Utilities/Terminal.app")
            let firstRun = accountFirstRun
            accountFirstRun = false
            NSWorkspace.shared.open([URL(fileURLWithPath: script)], withApplicationAt: terminal, configuration: config) { [weak self] _, error in
                DispatchQueue.main.async {
                    guard let self else { return }
                    if let error {
                        self.log.error("Could not open Terminal.", error)
                        self.finishAccount()
                    } else if firstRun {
                        self.settings.signInOffered = true
                        self.save()
                    }
                }
            }
            accountTimer = Timer.scheduledTimer(withTimeInterval: 1, repeats: true) { [weak self] _ in
                guard let self, let marker = self.accountMarker else { return }
                if FileManager.default.fileExists(atPath: marker) { self.finishAccount() }
            }
            log.info(accountLogin ? "Opened Claude sign-in." : "Opened Claude first-time setup.")
        } catch {
            log.error("Could not prepare Claude account window.", error)
            lastNotice = "Could not open Claude: \(error)"
            engine.resume()
            if settings.engine != .onDemand { warmEngine() }
        }
    }

    /// Manual escape hatch. Refused while the Terminal script (and so its Claude)
    /// is still running: Murmur would otherwise start a second Claude on the profile.
    private func resumeFromMenu() {
        if let marker = accountMarker, !FileManager.default.fileExists(atPath: marker),
           AccountScript.isRunning(pidFile: AccountScript.pidFile(forMarker: marker)) {
            overlay.show(.message("Claude is still open in Terminal — finish or close that window first", isError: true))
            return
        }
        finishAccount()
    }

    private func finishAccount() {
        accountTimer?.invalidate()
        accountTimer = nil
        if let marker = accountMarker { try? FileManager.default.removeItem(atPath: marker) }
        if let session = accountSession {
            try? FileManager.default.removeItem(atPath: (session.sessionDirectory as NSString).appendingPathComponent("Claude sign-in.command"))
            session.dispose()
        }
        accountSession = nil
        accountMarker = nil
        accountPending = false
        lastNotice = nil
        log.info("Claude account window finished.")
        refreshSignIn()
        engine.resume()
        if settings.engine != .onDemand { warmEngine() }
    }

    // MARK: - Menu helpers

    private func header(_ title: String) -> NSMenuItem {
        let i = NSMenuItem(title: title, action: nil, keyEquivalent: "")
        i.isEnabled = false
        return i
    }

    private func item(_ title: String, _ action: @escaping () -> Void) -> NSMenuItem {
        let i = ClosureMenuItem(title: title, action: action)
        return i
    }

    private func choice(_ title: String, _ on: Bool, _ action: @escaping () -> Void) -> NSMenuItem {
        let i = item(title, action)
        i.state = on ? .on : .off
        return i
    }

    private func submenu(_ title: String) -> NSMenuItem {
        let i = NSMenuItem(title: title, action: nil, keyEquivalent: "")
        let sub = NSMenu(title: title)
        sub.autoenablesItems = false
        i.submenu = sub
        return i
    }

    private func ago(_ date: Date) -> String {
        let age = Date().timeIntervalSince(date)
        if age < 60 { return "now" }
        if age < 3600 { return "\(Int(age / 60))m" }
        if age < 86400 { return "\(Int(age / 3600))h" }
        return "\(Int(age / 86400))d"
    }
}

final class ClosureMenuItem: NSMenuItem {
    private let handler: () -> Void

    init(title: String, action: @escaping () -> Void) {
        handler = action
        super.init(title: title, action: #selector(fire), keyEquivalent: "")
        target = self
    }

    required init(coder: NSCoder) { fatalError("unused") }

    @objc private func fire() { handler() }
}

/// Builds the Terminal script that runs Claude against Murmur's own profile.
enum AccountScript {
    static func write(to path: String, claude: String, session: ProfileSession, login: Bool, marker: String) throws {
        let q = ProfileSession.shellQuote
        var lines = ["#!/bin/zsh",
                     "# Murmur: Claude sign-in/setup for Murmur's own profile (your normal Claude login is untouched).",
                     // The trap body is itself quoted: the marker path contains "Application Support".
                     "trap \(q("touch " + q(marker))) EXIT",
                     "trap 'exit 130' HUP INT TERM",
                     "echo $$ > \(q(pidFile(forMarker: marker)))",
                     "for v in ${(k)parameters[(I)(CLAUDE|ANTHROPIC|CODEX|MURMUR)*]}; do unset $v; done"]
        for (key, value) in session.environment.sorted(by: { $0.key < $1.key }) {
            guard let value else { continue }
            if key.hasPrefix("MURMUR_") || key == "VISUAL" || key == "EDITOR" { continue }
            lines.append("export \(key)=\(q(value))")
        }
        lines.append("cd \(q(session.workspace)) || exit 1")
        lines.append("clear")
        if login {
            lines.append("echo 'Signing in to Claude for Murmur…'")
            lines.append("\(q(claude)) auth login")
        } else {
            lines.append("echo 'Complete any Claude prompts (theme, trust), then type /exit.'")
            lines.append(([q(claude)] + session.arguments.map(q)).joined(separator: " "))
        }
        lines.append("echo")
        lines.append("echo 'Done. You can close this window — Murmur will resume.'")
        try Data((lines.joined(separator: "\n") + "\n").utf8).write(to: URL(fileURLWithPath: path))
        chmod(path, 0o700)
    }

    static func pidFile(forMarker marker: String) -> String {
        ((marker as NSString).deletingLastPathComponent as NSString).appendingPathComponent("account.pid")
    }

    /// Hangs up the sign-in script's children (Claude) and then the script itself,
    /// as closing its Terminal window would. Bounded; escalates to SIGKILL.
    static func stop(pidFile: String, timeout: TimeInterval) {
        guard isRunning(pidFile: pidFile),
              let text = try? String(contentsOfFile: pidFile, encoding: .utf8),
              let pid = pid_t(text.trimmingCharacters(in: .whitespacesAndNewlines)), pid > 1 else { return }
        let signalChildren = { (signal: String) in
            let pkill = Process()
            pkill.executableURL = URL(fileURLWithPath: "/usr/bin/pkill")
            pkill.arguments = ["-" + signal, "-P", String(pid)]
            try? pkill.run()
            pkill.waitUntilExit()
        }
        signalChildren("HUP")
        kill(pid, SIGHUP)
        let deadline = Date().addingTimeInterval(timeout)
        while kill(pid, 0) == 0 && Date() < deadline { usleep(50_000) }
        if kill(pid, 0) == 0 {
            signalChildren("KILL")
            kill(pid, SIGKILL)
        }
    }

    /// True while the sign-in script's shell is alive (Claude runs inside it).
    static func isRunning(pidFile: String) -> Bool {
        guard let text = try? String(contentsOfFile: pidFile, encoding: .utf8),
              let pid = pid_t(text.trimmingCharacters(in: .whitespacesAndNewlines)), pid > 1 else { return false }
        return kill(pid, 0) == 0 || errno == EPERM
    }
}
