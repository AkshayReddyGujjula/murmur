import Foundation

public enum EngineState: Equatable { case stopped, starting, ready, recording, finalizing, faulted }

public struct EngineOptions {
    public var claudePath: String
    public var readyTimeoutMs = 45_000
    public var listenTimeoutMs = 8_000
    public var finalizeTimeoutMs = 90_000
    public var exportTimeoutMs = 15_000
    public var stableMs = 700
    public var noSpeechMs = 5_000
    public var screenUnavailableTimeoutMs = 10_000
    public var clearComposerTimeoutMs = 3_000
    public var pollMs = 100
    public var completionPollMs = 50
    public var holdRepeatMs = 50

    public init(claudePath: String) { self.claudePath = claudePath }
}

/// Drives one owned Claude Code child through dictation takes.
///
/// Single serial queue acts as the engine thread/inbox: public methods only post
/// work and never block; timers post back into the same queue and are filtered
/// by a generation counter so stale ticks are ignored. Every take has an id so a
/// late result from a cancelled or older take is never delivered as current.
/// Callbacks are raised on the engine queue; UI code must hop to the main thread.
public final class DictationEngine {
    public static let signInMessage = "Sign in needed \u{2014} open the Murmur menu and choose Sign in"
    public static let setupMessage = "Claude needs one-time setup \u{2014} open the Murmur menu and choose Account, then Set up Claude (first run)"
    public static let suspendedMessage = "Finish the Claude sign-in window first"
    public static let stillClosingMessage = "Claude Code is still closing. Try again"
    private static let maxExportBytes = 1_048_576

    // MARK: Events (set before first use)
    public var onStateChanged: ((EngineState) -> Void)?
    public var onTakeRecording: ((Int) -> Void)?
    public var onTakeTranscript: ((Int, String) -> Void)?
    public var onTakeFailed: ((Int, String) -> Void)?
    public var onTakeDiscarded: ((Int) -> Void)?
    /// Failures not necessarily tied to a take (e.g. sign-in needed while warming).
    public var onFailed: ((String) -> Void)?
    public var onDiagnostic: ((String) -> Void)?
    public var onWarning: ((String) -> Void)?
    /// Called once suspended. `false` means the old Claude child did not exit in
    /// time, so its profile must not be opened by another Claude process yet.
    public var onSuspended: ((Bool) -> Void)?

    private let options: EngineOptions
    private let makeTerminal: () -> TerminalHost
    private let makeSession: () throws -> EngineSession
    private let queue = DispatchQueue(label: "murmur.engine")
    private let queueKey = DispatchSpecificKey<Bool>()
    private let idLock = NSLock()
    private var nextTakeId = 0
    private let stateLock = NSLock()
    private var _state = EngineState.stopped

    private var disposed = false
    private var suspended = false
    private var generation = 0
    private var terminal: TerminalHost?
    private var session: EngineSession?
    private var screen: TerminalScreen?
    private var closingTerminals: [TerminalHost] = []
    private var pollItem: DispatchWorkItem?
    private var holdItem: DispatchWorkItem?

    private enum Phase { case none, listening, recording, finalWait, cancelQuiet, exportWait, clearWait, discard, discardClearWait }
    private enum ExportPurpose { case transcript, discard }
    private final class Take {
        let id: Int
        var ended = false
        init(id: Int) { self.id = id }
    }

    private var phase = Phase.none
    private var exportPurpose = ExportPurpose.transcript
    private var pipelineTake: Take?
    private var pendingTake: Take?
    private var beginAfterDiscard = false
    private var lastComposer = ""
    private var startDeadline: UInt64 = 0
    private var listenDeadline: UInt64 = 0
    private var finalDeadline: UInt64 = 0
    private var exportDeadline: UInt64 = 0
    private var cancelDeadline: UInt64 = 0
    private var clearDeadline: UInt64 = 0
    private var stableSince: UInt64 = 0
    private var emptySince: UInt64? = nil
    private var missingComposerSince: UInt64? = nil
    private var exportRequestDate: Date? = nil

    public init(options: EngineOptions, terminals: @escaping () -> TerminalHost, sessions: @escaping () throws -> EngineSession) {
        self.options = options
        makeTerminal = terminals
        makeSession = sessions
        queue.setSpecific(key: queueKey, value: true)
    }

    public var state: EngineState {
        stateLock.lock(); defer { stateLock.unlock() }
        return _state
    }

    // MARK: - Public API (non-blocking)

    public func warm() { post { self.handleWarm() } }

    @discardableResult
    public func beginTake() -> Int {
        idLock.lock()
        nextTakeId += 1
        let id = nextTakeId
        idLock.unlock()
        post { self.handleBeginTake(id) }
        return id
    }

    public func endTake(_ id: Int? = nil) { post { self.handleEndTake(id) } }
    public func cancelTake(_ id: Int? = nil) { post { self.handleCancelTake(id) } }
    public func suspend() { post { self.handleSuspend() } }
    public func resume() { post { self.suspended = false } }
    public func unload() { post { self.handleUnload() } }

    /// Closes the owned child. Blocks briefly unless called from the engine queue.
    /// Stops everything. With `waitForChild`, also blocks (bounded) until the
    /// Claude child is reaped, so quitting never leaves it running.
    /// Returns children that may still be exiting, for a replacement engine to adopt.
    @discardableResult
    public func dispose(waitForChild: TimeInterval = 0) -> [TerminalHost] {
        var hosts: [TerminalHost] = []
        let work = {
            if self.disposed { return }
            self.stopAllTimers()
            self.generation += 1
            self.phase = .none
            self.pendingTake = nil
            self.pipelineTake = nil
            self.beginAfterDiscard = false
            self.cleanupResources()
            self.setState(.stopped)
            self.disposed = true
            hosts = self.closingTerminals
            self.closingTerminals = []
        }
        if DispatchQueue.getSpecific(key: queueKey) == true { work() } else { queue.sync(execute: work) }
        guard waitForChild > 0 else { return hosts.filter { !$0.waitForExit(timeout: 0) } }
        // Includes children closed earlier by unload, suspend or recycle whose
        // reaping may still be pending.
        let deadline = Date().addingTimeInterval(waitForChild)
        for host in hosts where !host.waitForExit(timeout: max(0, deadline.timeIntervalSinceNow)) {
            onDiagnostic?("Claude child did not exit within \(waitForChild) s")
            break
        }
        return hosts.filter { !$0.waitForExit(timeout: 0) }
    }

    /// Children of a replaced engine on the same profile: no new child starts
    /// until they have exited.
    public func adoptClosingChildren(_ hosts: [TerminalHost]) {
        guard !hosts.isEmpty else { return }
        post { self.closingTerminals.append(contentsOf: hosts) }
    }

    // MARK: - Inbox

    private func post(_ work: @escaping () -> Void) {
        queue.async {
            if self.disposed { return }
            work()
        }
    }

    private func now() -> UInt64 { DispatchTime.now().uptimeNanoseconds / 1_000_000 }

    // MARK: - Handlers

    private func handleWarm() {
        if suspended { return }
        if state == .stopped || state == .faulted { startChild() }
    }

    private func handleBeginTake(_ id: Int) {
        let request = Take(id: id)
        if suspended {
            failRequest(request, DictationEngine.suspendedMessage, raiseLegacy: true)
            return
        }
        if let previous = pendingTake, !previous.ended {
            pendingTake = nil
            endTakeDiscarded(previous)
        }
        if hasLivePipelineTake {
            endPipelineTakeDiscarded()
            if phase == .listening || phase == .recording {
                cancelActiveTake()
            } else if phase == .discard || phase == .discardClearWait {
                beginAfterDiscard = false
            }
        }
        pendingTake = request
        switch state {
        case .stopped, .faulted: startChild()
        case .starting: break
        case .ready where phase == .none: startPendingTake()
        default: break
        }
    }

    private func handleEndTake(_ id: Int?) {
        if let id {
            if let pending = pendingTake, !pending.ended, pending.id == id {
                pendingTake = nil
                endTakeDiscarded(pending)
                return
            }
            guard let active = pipelineTake, !active.ended, active.id == id else { return }
            endActiveTake()
            return
        }
        if hasLivePipelineTake {
            endActiveTake()
            return
        }
        if let queued = pendingTake, !queued.ended {
            pendingTake = nil
            endTakeDiscarded(queued)
        }
    }

    private func endActiveTake() {
        switch phase {
        case .discard, .discardClearWait:
            beginAfterDiscard = false
            endPipelineTakeDiscarded()
            return
        case .listening, .recording:
            startFinalWait()
            return
        case .finalWait, .cancelQuiet, .exportWait, .clearWait:
            return
        case .none:
            break
        }
        if state == .starting {
            endPipelineTakeDiscarded()
            return
        }
        stopHold()
        phase = .none
        generation += 1
        setState(.ready)
        endPipelineTakeDiscarded()
        startPendingTake()
    }

    private func handleCancelTake(_ id: Int?) {
        if let id {
            if let pending = pendingTake, !pending.ended, pending.id == id {
                pendingTake = nil
                endTakeDiscarded(pending)
                return
            }
            guard let active = pipelineTake, !active.ended, active.id == id else { return }
            cancelActiveTakeRequest()
            return
        }
        if hasLivePipelineTake {
            cancelActiveTakeRequest()
            return
        }
        if let queued = pendingTake, !queued.ended {
            pendingTake = nil
            endTakeDiscarded(queued)
        }
    }

    private func cancelActiveTakeRequest() {
        if state == .starting {
            beginAfterDiscard = false
            endPipelineTakeDiscarded()
            return
        }
        switch phase {
        case .listening, .recording, .finalWait:
            cancelActiveTake()
        case .cancelQuiet:
            return
        case .exportWait:
            stopHold()
            exportPurpose = .discard
            beginAfterDiscard = false
        case .clearWait:
            backToReadyDiscarding()
        case .discard, .discardClearWait:
            beginAfterDiscard = false
            endPipelineTakeDiscarded()
        case .none:
            if state == .recording || state == .finalizing { backToReadyDiscarding() }
        }
    }

    private func backToReadyDiscarding() {
        stopHold()
        phase = .none
        generation += 1
        setState(.ready)
        endPipelineTakeDiscarded()
        startPendingTake()
    }

    private func handleSuspend() {
        dropEverything()
        cleanupResources()
        setState(.stopped)
        suspended = true
        // The account window uses the same profile: let the old child exit first
        // (bounded; the reaper escalates to SIGKILL within about 1.5 s).
        let deadline = Date().addingTimeInterval(2.5)
        for host in closingTerminals { _ = host.waitForExit(timeout: max(0, deadline.timeIntervalSinceNow)) }
        closingTerminals.removeAll { $0.waitForExit(timeout: 0) }
        onSuspended?(closingTerminals.isEmpty)
    }

    private func handleUnload() {
        dropEverything()
        cleanupResources()
        setState(.stopped)
    }

    private func dropEverything() {
        stopAllTimers()
        phase = .none
        beginAfterDiscard = false
        generation += 1
        if let pending = pendingTake { pendingTake = nil; endTakeDiscarded(pending) }
        if let pipeline = pipelineTake { pipelineTake = nil; endTakeDiscarded(pipeline) }
    }

    private func handleOutput(_ host: TerminalHost, _ text: String) {
        guard host === terminal, let screen else { return }
        screen.feed(text) { reply in _ = self.terminal?.tryWrite(reply) }
    }

    private func handleClosed(_ host: TerminalHost) {
        guard host === terminal else { return }
        let active = phase != .none || pendingTake != nil || beginAfterDiscard || hasLivePipelineTake
        stopAllTimers()
        generation += 1
        phase = .none
        beginAfterDiscard = false
        if active { onFailed?("Claude closed unexpectedly") }
        endAllLiveTakesFailure("Claude closed unexpectedly")
        pipelineTake = nil
        pendingTake = nil
        cleanupResources()
        setState(.faulted)
    }

    private func handlePoll(_ gen: Int) {
        guard gen == generation else { return }
        if state == .starting {
            pollStartup(gen)
            return
        }
        if phase == .listening || phase == .recording, checkHoldGuard() { return }
        switch phase {
        case .recording: armPoll(gen)
        case .listening: pollListen(gen)
        case .finalWait: pollFinalize(gen)
        case .cancelQuiet: pollCancelQuiet(gen)
        case .exportWait, .discard: pollExport(gen)
        case .clearWait: pollClear(gen)
        case .discardClearWait: pollDiscardClear(gen)
        case .none: break
        }
    }

    private func handleHold(_ gen: Int) {
        guard gen == generation, phase == .listening || phase == .recording else { return }
        if checkHoldGuard() { return }
        _ = writeSpace()
        armHold(gen)
    }

    private func checkHoldGuard() -> Bool {
        guard phase == .listening || phase == .recording else { return false }
        let reading = readScreen()
        if reading.kind == .needsSignIn { failFaulted(DictationEngine.signInMessage, raiseOnlyIfTake: true); return true }
        if reading.kind == .needsSetup { failFaulted(DictationEngine.setupMessage, raiseOnlyIfTake: true); return true }
        return false
    }

    /// Ends everything with a failure and faults the engine (child disposed).
    private func failFaulted(_ message: String, raiseOnlyIfTake: Bool = false) {
        stopAllTimers()
        stopHold()
        phase = .none
        beginAfterDiscard = false
        generation += 1
        if !raiseOnlyIfTake || hasLivePipelineTake || hasLivePendingTake { onFailed?(message) }
        endAllLiveTakesFailure(message)
        pipelineTake = nil
        pendingTake = nil
        cleanupResources()
        setState(.faulted)
    }

    // MARK: - Startup

    private func startChild() {
        stopAllTimers()
        cleanupResources()
        phase = .none
        generation += 1
        let gen = generation
        beginAfterDiscard = false
        setState(.starting)
        // Never run two Claude processes on Murmur's profile: let earlier children
        // be reaped first (the reaper escalates to SIGKILL within about 1.5 s).
        let deadline = Date().addingTimeInterval(2.5)
        for host in closingTerminals { _ = host.waitForExit(timeout: max(0, deadline.timeIntervalSinceNow)) }
        closingTerminals.removeAll { $0.waitForExit(timeout: 0) }
        guard closingTerminals.isEmpty else {
            onDiagnostic?("Start refused: previous Claude child has not exited.")
            failFaulted(DictationEngine.stillClosingMessage)
            return
        }
        do {
            let session = try makeSession()
            self.session = session
            let host = makeTerminal()
            terminal = host
            screen = TerminalScreen(columns: OwnedTerminal.terminalColumns, rows: OwnedTerminal.terminalRows)
            host.onOutput = { [weak self, weak host] text in
                guard let self, let host else { return }
                self.post { self.handleOutput(host, text) }
            }
            host.onClosed = { [weak self, weak host] _ in
                guard let self, let host else { return }
                self.post { self.handleClosed(host) }
            }
            try host.start(executable: options.claudePath, arguments: session.arguments,
                           workingDirectory: session.workspace, environment: session.environment)
            startDeadline = now() + UInt64(options.readyTimeoutMs)
            armPoll(gen)
        } catch {
            onDiagnostic?("Start failed: \(error)")
            failFaulted("Claude did not start")
        }
    }

    private func pollStartup(_ gen: Int) {
        let reading = readScreen()
        switch reading.kind {
        case .ready:
            logClaudeVersion()
            setState(.ready)
            startPendingTake()
        case .needsSignIn:
            failFaulted(DictationEngine.signInMessage)
        case .needsSetup:
            failFaulted(DictationEngine.setupMessage)
        default:
            if now() >= startDeadline { failFaulted("Claude did not start") } else { armPoll(gen) }
        }
    }

    private static func promptFailureMessage(_ kind: ScreenKind) -> String {
        switch kind {
        case .needsSignIn: return signInMessage
        case .needsSetup: return setupMessage
        default: return "Claude did not start"
        }
    }

    // MARK: - Take pipeline

    private func beginHold() {
        guard state == .ready else { return }
        let reading = readScreen()
        if reading.kind != .ready || !reading.hasComposer {
            failFaulted(DictationEngine.promptFailureMessage(reading.kind))
            return
        }
        if !reading.composerText.isEmpty {
            startDiscard(beginAfter: true)
            return
        }
        stopHold()
        phase = .listening
        generation += 1
        let gen = generation
        listenDeadline = now() + UInt64(options.listenTimeoutMs)
        lastComposer = ""
        stableSince = 0
        emptySince = nil
        if !writeSpace() {
            failTake("Microphone did not start", attemptDiscard: true)
            return
        }
        armHold(gen)
        armPoll(gen)
    }

    private func pollListen(_ gen: Int) {
        let reading = readScreen()
        switch reading.kind {
        case .needsSignIn: failFaulted(DictationEngine.signInMessage, raiseOnlyIfTake: true)
        case .needsSetup: failFaulted(DictationEngine.setupMessage, raiseOnlyIfTake: true)
        case .listening:
            phase = .recording
            setState(.recording)
            if let take = pipelineTake, !take.ended { onTakeRecording?(take.id) }
            armPoll(gen)
        default:
            if now() >= listenDeadline { failTake("Microphone did not start", attemptDiscard: true) } else { armPoll(gen) }
        }
    }

    private func startFinalWait() {
        stopHold()
        phase = .finalWait
        generation += 1
        let gen = generation
        setState(.finalizing)
        finalDeadline = now() + UInt64(options.finalizeTimeoutMs)
        let reading = readScreen()
        lastComposer = composerSignature(reading)
        stableSince = now()
        emptySince = nil
        missingComposerSince = nil
        if reading.hasComposer && reading.kind != .listening && reading.composerText.isEmpty { emptySince = now() }
        armPoll(gen)
    }

    private func pollFinalize(_ gen: Int) {
        let reading = readScreen()
        if reading.kind == .needsSignIn { failFaulted(DictationEngine.signInMessage); return }
        if reading.kind == .needsSetup { failFaulted(DictationEngine.setupMessage); return }
        if checkMissingComposer(reading, cancelling: false) { return }
        if reading.kind == .listening {
            emptySince = nil
            if now() >= finalDeadline { failTake("Dictation did not finish", attemptDiscard: true) } else { armPoll(gen) }
            return
        }
        let text = reading.composerText
        if !text.isEmpty {
            emptySince = nil
            let signature = composerSignature(reading)
            if signature != lastComposer {
                lastComposer = signature
                stableSince = now()
            } else if now() - stableSince >= UInt64(options.stableMs) {
                startTranscriptExport()
                return
            }
        } else if reading.hasComposer {
            lastComposer = ""
            if let since = emptySince {
                if now() - since >= UInt64(options.noSpeechMs) {
                    failTake("No speech detected", attemptDiscard: false)
                    return
                }
            } else {
                emptySince = now()
            }
        } else {
            // A missing composer during a redraw says nothing about silence.
            emptySince = nil
        }
        if now() >= finalDeadline {
            failTake("Dictation did not finish", attemptDiscard: true)
            return
        }
        armPoll(gen)
    }

    private func startTranscriptExport() {
        stopHold()
        phase = .exportWait
        exportPurpose = .transcript
        generation += 1
        let gen = generation
        let (ok, deleteFailed) = startExportRequest()
        if !ok {
            if deleteFailed {
                endPipelineTakeFailure("Could not export the transcript")
                recycleChild("Recycled Claude after the transcript export could not start")
            } else {
                failTake("Could not export the transcript", attemptDiscard: false)
            }
            return
        }
        armPoll(gen)
    }

    private func startExportRequest() -> (ok: Bool, deleteFailed: Bool) {
        guard let session, let terminal else { return (false, false) }
        let path = session.exportPath
        if FileManager.default.fileExists(atPath: path) {
            do { try FileManager.default.removeItem(atPath: path) } catch { return (false, true) }
        }
        exportRequestDate = Date()
        exportDeadline = now() + UInt64(options.exportTimeoutMs)
        return (terminal.tryWrite("\u{07}"), false)
    }

    private func pollExport(_ gen: Int) {
        guard let session else {
            if exportPurpose == .transcript {
                failTake("Could not export the transcript", attemptDiscard: false)
            } else {
                handleDiscardExportFailure("Recycled Claude after the discard export could not start", raiseFailure: false)
            }
            return
        }
        let path = session.exportPath
        if FileManager.default.fileExists(atPath: path), isFreshHandoff(path), let text = readExport(path) {
            let deleted = (try? FileManager.default.removeItem(atPath: path)) != nil || !FileManager.default.fileExists(atPath: path)
            if exportPurpose == .transcript {
                let trimmed = text.trimmingCharacters(in: .whitespacesAndNewlines)
                if trimmed.isEmpty { endPipelineTakeFailure("No speech detected") } else { endPipelineTakeTranscript(trimmed) }
                if !deleted {
                    recycleChild("Recycled Claude after the handoff file could not be deleted")
                    return
                }
                phase = .clearWait
                clearDeadline = now() + UInt64(options.clearComposerTimeoutMs)
                generation += 1
                armPoll(generation)
                return
            }
            if !deleted {
                onDiagnostic?("Handoff cleanup incomplete")
                onWarning?("Could not remove temporary dictated text; see Murmur logs.")
                handleDiscardExportFailure("Recycled Claude after the discard handoff could not be deleted", raiseFailure: false)
                return
            }
            completeDiscard()
            return
        }
        if now() >= exportDeadline {
            if exportPurpose == .transcript {
                recycleChild("Recycled Claude after the transcript export timed out")
                endPipelineTakeFailure("Could not export the transcript")
            } else {
                handleDiscardExportFailure("Recycled Claude after the discard export timed out", raiseFailure: false)
            }
            return
        }
        armPoll(gen)
    }

    private func handleDiscardExportFailure(_ diagnostic: String, raiseFailure: Bool) {
        if beginAfterDiscard {
            restartPendingTakeOnFreshChild(diagnostic)
            return
        }
        if raiseFailure { onFailed?("Could not export the transcript") }
        recycleChild(diagnostic)
        endPipelineTakeDiscarded()
    }

    private func checkMissingComposer(_ reading: ScreenReading, cancelling: Bool) -> Bool {
        if reading.hasComposer || reading.kind == .listening {
            missingComposerSince = nil
            return false
        }
        let since = missingComposerSince ?? now()
        missingComposerSince = since
        if now() - since < UInt64(options.screenUnavailableTimeoutMs) { return false }
        onDiagnostic?("Composer not found on screen: " + ScreenParser.describe(screen?.snapshot()))
        if cancelling { endPipelineTakeDiscarded() } else { endPipelineTakeFailure("Claude input became unavailable; try again") }
        recycleChild("Recycled Claude after the composer disappeared")
        return true
    }

    private func restartPendingTakeOnFreshChild(_ diagnostic: String) {
        beginAfterDiscard = false
        let take = pipelineTake
        pipelineTake = nil
        if let take, !take.ended {
            if pendingTake == nil { pendingTake = take } else { endTakeDiscarded(take) }
        }
        phase = .none
        generation += 1
        recycleChild(diagnostic)
    }

    private func pollClear(_ gen: Int) {
        let reading = readScreen()
        if reading.kind == .needsSignIn { failFaulted(DictationEngine.signInMessage); return }
        if reading.kind == .needsSetup { failFaulted(DictationEngine.setupMessage); return }
        if reading.kind == .ready && reading.hasComposer && reading.composerText.isEmpty {
            phase = .none
            generation += 1
            setState(.ready)
            startPendingTake()
            return
        }
        if now() >= clearDeadline {
            recycleChild("Recycled Claude after the export left the composer non-empty")
            return
        }
        armPoll(gen)
    }

    private func pollDiscardClear(_ gen: Int) {
        let reading = readScreen()
        if reading.kind == .needsSignIn { failFaulted(DictationEngine.signInMessage); return }
        if reading.kind == .needsSetup { failFaulted(DictationEngine.setupMessage); return }
        if reading.kind == .ready && reading.hasComposer && reading.composerText.isEmpty {
            let beginAfter = beginAfterDiscard
            beginAfterDiscard = false
            phase = .none
            generation += 1
            setState(.ready)
            if beginAfter && hasLivePipelineTake { beginHold() } else { startPendingTake() }
            return
        }
        if now() >= clearDeadline {
            restartPendingTakeOnFreshChild("Recycled Claude after the composer discard did not clear")
            return
        }
        armPoll(gen)
    }

    private func recycleChild(_ diagnostic: String) {
        onDiagnostic?(diagnostic)
        phase = .none
        generation += 1
        startChild()
    }

    private func startDiscard(beginAfter: Bool) {
        stopHold()
        phase = .discard
        beginAfterDiscard = beginAfter
        exportPurpose = .discard
        generation += 1
        let gen = generation
        setState(.ready)
        let (ok, deleteFailed) = startExportRequest()
        if !ok {
            if beginAfter {
                restartPendingTakeOnFreshChild("Recycled Claude after the composer discard could not start")
            } else {
                handleDiscardExportFailure("Recycled Claude after the discard export could not start", raiseFailure: deleteFailed)
            }
            return
        }
        armPoll(gen)
    }

    private func completeDiscard() {
        if beginAfterDiscard && hasLivePipelineTake {
            phase = .discardClearWait
            clearDeadline = now() + UInt64(options.clearComposerTimeoutMs)
            generation += 1
            setState(.ready)
            armPoll(generation)
            return
        }
        beginAfterDiscard = false
        endPipelineTakeDiscarded()
        phase = .none
        generation += 1
        setState(.ready)
        startPendingTake()
    }

    private func cancelActiveTake() {
        stopHold()
        phase = .cancelQuiet
        generation += 1
        let gen = generation
        setState(.finalizing)
        let reading = readScreen()
        lastComposer = composerSignature(reading)
        stableSince = now()
        emptySince = nil
        missingComposerSince = nil
        if reading.hasComposer && reading.kind != .listening && reading.composerText.isEmpty { emptySince = now() }
        cancelDeadline = now() + UInt64(max(options.finalizeTimeoutMs, options.noSpeechMs))
        armPoll(gen)
    }

    private func pollCancelQuiet(_ gen: Int) {
        let reading = readScreen()
        if checkMissingComposer(reading, cancelling: true) { return }
        let listening = reading.kind == .listening
        let text = reading.composerText
        if reading.hasComposer && !listening && text.isEmpty {
            lastComposer = ""
            stableSince = now()
            if let since = emptySince {
                if now() - since >= UInt64(options.noSpeechMs) {
                    endPipelineTakeDiscarded()
                    phase = .none
                    generation += 1
                    setState(.ready)
                    startPendingTake()
                    return
                }
            } else {
                emptySince = now()
            }
        } else if reading.hasComposer && !listening {
            emptySince = nil
            let signature = composerSignature(reading)
            if signature != lastComposer {
                lastComposer = signature
                stableSince = now()
            } else if now() - stableSince >= UInt64(options.stableMs) {
                startCancelledExport()
                return
            }
        } else {
            emptySince = nil
            if listening {
                lastComposer = ""
                stableSince = now()
            }
        }
        if now() >= cancelDeadline {
            endPipelineTakeDiscarded()
            recycleChild("Recycled Claude after a cancelled take did not settle")
            return
        }
        armPoll(gen)
    }

    private func startCancelledExport() {
        stopHold()
        phase = .exportWait
        exportPurpose = .discard
        generation += 1
        let gen = generation
        let (ok, deleteFailed) = startExportRequest()
        if !ok {
            handleDiscardExportFailure("Recycled Claude after the discard export could not start", raiseFailure: deleteFailed)
            return
        }
        armPoll(gen)
    }

    private func failTake(_ message: String, attemptDiscard: Bool) {
        stopAllTimers()
        stopHold()
        phase = .none
        generation += 1
        if let take = pipelineTake {
            if !take.ended {
                take.ended = true
                onFailed?(message)
                onTakeFailed?(take.id, message)
            }
        } else {
            onFailed?(message)
        }
        setState(.ready)
        if attemptDiscard && !readScreen().composerText.isEmpty {
            startDiscard(beginAfter: false)
            return
        }
        startPendingTake()
    }

    private func startPendingTake() {
        guard let take = pendingTake else { return }
        if suspended {
            pendingTake = nil
            failRequest(take, DictationEngine.suspendedMessage, raiseLegacy: true)
            return
        }
        guard state == .ready, phase == .none else { return }
        pendingTake = nil
        if hasLivePipelineTake { endPipelineTakeDiscarded() }
        pipelineTake = take
        beginHold()
    }

    // MARK: - Helpers

    private func readScreen() -> ScreenReading {
        guard let screen else { return .missing }
        return ScreenParser.read(screen.snapshot())
    }

    /// Visible composer text plus Claude's scroll labels: when a long prompt is
    /// scrolled, a change above the visible window still resets settling.
    private func composerSignature(_ reading: ScreenReading) -> String {
        reading.composerScrollMarker.isEmpty ? reading.composerText : reading.composerScrollMarker + "\n" + reading.composerText
    }

    private func logClaudeVersion() {
        if let version = ScreenParser.claudeVersion(screen?.snapshot()) { onDiagnostic?("Claude Code \(version) ready.") }
    }

    private func writeSpace() -> Bool { terminal?.tryWrite(" ") ?? false }

    private func readExport(_ path: String) -> String? {
        for _ in 0..<5 {
            guard let attrs = try? FileManager.default.attributesOfItem(atPath: path),
                  let size = attrs[.size] as? Int else { usleep(20_000); continue }
            if size > DictationEngine.maxExportBytes { return nil }
            guard let data = FileManager.default.contents(atPath: path) else { usleep(20_000); continue }
            if data.count != size { usleep(20_000); continue }
            guard var text = String(data: data, encoding: .utf8) else { return nil }
            if text.hasPrefix("\u{FEFF}") { text.removeFirst() }
            return text
        }
        return nil
    }

    private func isFreshHandoff(_ path: String) -> Bool {
        guard let requested = exportRequestDate,
              let written = (try? FileManager.default.attributesOfItem(atPath: path))?[.modificationDate] as? Date else { return false }
        return written >= requested.addingTimeInterval(-2)
    }

    private func cleanupResources() {
        let t = terminal, s = session
        terminal = nil
        session = nil
        screen = nil
        t?.onOutput = nil
        t?.onClosed = nil
        t?.dispose()
        s?.dispose()
        // Remember closed children until reaped, so dispose(waitForChild:) covers them.
        closingTerminals.removeAll { $0.waitForExit(timeout: 0) }
        if let t { closingTerminals.append(t) }
    }

    private func armPoll(_ gen: Int) {
        let normal = max(1, options.pollMs)
        let completing = phase == .finalWait || (phase == .exportWait && exportPurpose == .transcript)
        let delay = completing ? min(normal, max(1, options.completionPollMs)) : normal
        pollItem?.cancel()
        let item = DispatchWorkItem { [weak self] in
            guard let self, !self.disposed else { return }
            self.handlePoll(gen)
        }
        pollItem = item
        queue.asyncAfter(deadline: .now() + .milliseconds(delay), execute: item)
    }

    private func armHold(_ gen: Int) {
        holdItem?.cancel()
        let item = DispatchWorkItem { [weak self] in
            guard let self, !self.disposed else { return }
            self.handleHold(gen)
        }
        holdItem = item
        queue.asyncAfter(deadline: .now() + .milliseconds(max(1, options.holdRepeatMs)), execute: item)
    }

    private func stopHold() {
        holdItem?.cancel()
        holdItem = nil
    }

    private func stopAllTimers() {
        pollItem?.cancel()
        pollItem = nil
        stopHold()
    }

    private var hasLivePipelineTake: Bool { pipelineTake.map { !$0.ended } ?? false }
    private var hasLivePendingTake: Bool { pendingTake.map { !$0.ended } ?? false }

    private func setState(_ next: EngineState) {
        stateLock.lock()
        let changed = _state != next
        _state = next
        stateLock.unlock()
        if changed { onStateChanged?(next) }
    }

    private func endPipelineTakeTranscript(_ text: String) {
        guard let take = pipelineTake, !take.ended else { return }
        take.ended = true
        onTakeTranscript?(take.id, text)
    }

    private func endPipelineTakeFailure(_ message: String) {
        guard let take = pipelineTake, !take.ended else { return }
        take.ended = true
        onFailed?(message)
        onTakeFailed?(take.id, message)
    }

    private func endPipelineTakeDiscarded() {
        if let take = pipelineTake { endTakeDiscarded(take) }
    }

    private func endTakeDiscarded(_ take: Take) {
        guard !take.ended else { return }
        take.ended = true
        onTakeDiscarded?(take.id)
    }

    private func endAllLiveTakesFailure(_ message: String) {
        for take in [pipelineTake, pendingTake].compactMap({ $0 }) where !take.ended {
            take.ended = true
            onTakeFailed?(take.id, message)
        }
    }

    private func failRequest(_ take: Take, _ message: String, raiseLegacy: Bool) {
        guard !take.ended else { return }
        take.ended = true
        if raiseLegacy { onFailed?(message) }
        onTakeFailed?(take.id, message)
    }
}
