import XCTest
@testable import MurmurCore

/// Scripted stand-in for the Claude child: renders Claude-like screens and
/// reacts to held spaces and Ctrl+G the way the real CLI does.
final class FakeClaude: TerminalHost {
    var onOutput: ((String) -> Void)?
    var onClosed: ((String) -> Void)?

    let exportPath: String
    var showReadyOnStart = true
    var startupScreen: String? = nil
    var listenOnSpace = true
    var clearAfterExport = true
    var exportEnabled = true
    /// Exported instead of the visible composer (a scrolled long prompt shows only part of it).
    var exportText: String? = nil
    private(set) var composer = ""
    private(set) var listening = false
    private(set) var started = false
    private(set) var disposed = false
    private(set) var writes: [String] = []
    private let lock = NSLock()

    init(exportPath: String) { self.exportPath = exportPath }

    func start(executable: String, arguments: [String], workingDirectory: String, environment: [String: String?]) throws {
        started = true
        if let startupScreen { emitRaw(startupScreen) } else if showReadyOnStart { render() }
    }

    func tryWrite(_ text: String) -> Bool {
        lock.lock()
        writes.append(text)
        lock.unlock()
        if disposed { return false }
        if text == " " && listenOnSpace && !listening {
            listening = true
            render()
        } else if text == "\u{07}" && exportEnabled {
            try? Data((exportText ?? composer).utf8).write(to: URL(fileURLWithPath: exportPath))
            if clearAfterExport { composer = "" }
            render()
        }
        return true
    }

    /// Simulated reaping delay after dispose, like a child that ignores HUP.
    var exitDelay: TimeInterval = 0
    private var disposedAt: Date?
    func dispose() { disposed = true; disposedAt = Date() }
    func waitForExit(timeout: TimeInterval) -> Bool {
        guard let disposedAt else { return false }
        let gone = disposedAt.addingTimeInterval(exitDelay)
        if gone.timeIntervalSinceNow > timeout { return false }
        Thread.sleep(until: gone)
        return true
    }

    // Test controls
    func becomeReady() { render() }
    func stopListening(with text: String) {
        listening = false
        composer = text
        render()
    }
    func setComposer(_ text: String) {
        composer = text
        render()
    }
    func close() { onClosed?("closed") }
    /// Claude Code 2.1.326+ scrolled long prompt: labeled top border, no prompt glyph.
    func showScrolled(top: String, body: String) {
        listening = false
        composer = ""
        let rule = String(repeating: "─", count: 60)
        emitRaw([" Claude Code v2.1.339", "", "─── \(top) " + rule, "  " + body, rule,
                 "  ⏵⏵ auto mode on (shift+tab to cycle)"].joined(separator: "\r\n"))
    }

    var spaceCount: Int {
        lock.lock(); defer { lock.unlock() }
        return writes.filter { $0 == " " }.count
    }

    func render() {
        let rule = String(repeating: "─", count: 60)
        var lines = [" Claude Code v2.1.316", "", ""]
        lines.append(listening ? String(repeating: " ", count: 50) + "listening…" : "")
        lines.append(rule)
        lines.append("❯ " + (listening && composer.isEmpty ? "▁" : composer))
        lines.append(rule)
        lines.append("  hold space to speak")
        emitRaw(lines.joined(separator: "\r\n"))
    }

    func emitRaw(_ body: String) { onOutput?("\u{1b}[2J\u{1b}[H" + body) }
}

final class FakeSession: EngineSession {
    let directory: String
    var workspace: String { directory }
    var exportPath: String { directory + "/handoff.txt" }
    var arguments: [String] { [] }
    var environment: [String: String?] { ["MURMUR_CLEAR_PROMPT": "1"] }
    private(set) var disposed = false

    init() {
        directory = NSTemporaryDirectory() + "murmur-test-" + UUID().uuidString
        try? FileManager.default.createDirectory(atPath: directory, withIntermediateDirectories: true)
    }

    func dispose() {
        disposed = true
        try? FileManager.default.removeItem(atPath: directory)
    }
}

final class EngineTests: XCTestCase {
    private var engine: DictationEngine!
    private var fakes: [FakeClaude] = []
    private var configure: ((FakeClaude) -> Void)?
    private var events: [String] = []
    private let lock = NSLock()

    private func makeEngine(_ tweak: ((inout EngineOptions) -> Void)? = nil) {
        var options = EngineOptions(claudePath: "/bin/false")
        options.readyTimeoutMs = 1_000
        options.listenTimeoutMs = 300
        options.finalizeTimeoutMs = 2_000
        options.exportTimeoutMs = 500
        options.stableMs = 60
        options.noSpeechMs = 200
        options.screenUnavailableTimeoutMs = 500
        options.clearComposerTimeoutMs = 200
        options.pollMs = 10
        options.completionPollMs = 5
        options.holdRepeatMs = 10
        tweak?(&options)
        var session: FakeSession?
        engine = DictationEngine(options: options, terminals: { [unowned self] in
            let fake = FakeClaude(exportPath: session!.exportPath)
            self.configure?(fake)
            self.lock.lock(); self.fakes.append(fake); self.lock.unlock()
            return fake
        }, sessions: {
            let s = FakeSession()
            session = s
            return s
        })
        engine.onStateChanged = { [unowned self] s in self.record("state:\(s)") }
        engine.onTakeRecording = { [unowned self] id in self.record("recording:\(id)") }
        engine.onTakeTranscript = { [unowned self] id, text in self.record("transcript:\(id):\(text)") }
        engine.onTakeFailed = { [unowned self] id, message in self.record("failed:\(id):\(message)") }
        engine.onTakeDiscarded = { [unowned self] id in self.record("discarded:\(id)") }
        engine.onFailed = { [unowned self] message in self.record("engineFailed:\(message)") }
    }

    override func tearDown() {
        engine?.dispose()
        engine = nil
        fakes = []
        events = []
        super.tearDown()
    }

    private func record(_ e: String) {
        lock.lock(); events.append(e); lock.unlock()
    }

    private func snapshot() -> [String] {
        lock.lock(); defer { lock.unlock() }
        return events
    }

    private var fake: FakeClaude {
        lock.lock(); defer { lock.unlock() }
        return fakes.last!
    }

    private var fakeCount: Int {
        lock.lock(); defer { lock.unlock() }
        return fakes.count
    }

    private func waitFor(_ description: String, timeout: TimeInterval = 3, _ condition: () -> Bool) {
        let deadline = Date().addingTimeInterval(timeout)
        while Date() < deadline {
            if condition() { return }
            RunLoop.current.run(until: Date().addingTimeInterval(0.005))
        }
        XCTFail("Timed out waiting for \(description). Events: \(snapshot())")
    }

    private func waitEvent(_ prefix: String, timeout: TimeInterval = 3) {
        waitFor(prefix, timeout: timeout) { snapshot().contains { $0.hasPrefix(prefix) } }
    }

    // MARK: -

    func testWarmReachesReadyWithoutSendingKeys() {
        makeEngine()
        engine.warm()
        waitFor("ready") { engine.state == .ready }
        XCTAssertTrue(fake.writes.isEmpty, "no keys during startup")
    }

    func testFullTakeDeliversTranscriptAndReturnsToReady() {
        makeEngine()
        let id = engine.beginTake()
        waitEvent("recording:\(id)")
        XCTAssertEqual(engine.state, .recording)
        waitFor("held spaces") { fake.spaceCount >= 3 }
        engine.endTake(id)
        waitFor("finalizing") { engine.state == .finalizing }
        let spaces = fake.spaceCount
        fake.stopListening(with: "Hello from the Mac.")
        waitEvent("transcript:\(id):Hello from the Mac.")
        waitFor("ready") { engine.state == .ready }
        XCTAssertLessThanOrEqual(fake.spaceCount, spaces + 1, "hold stops on end")
        XCTAssertFalse(FileManager.default.fileExists(atPath: fake.exportPath), "handoff deleted")
        XCTAssertEqual(fakeCount, 1, "no recycle")
    }

    func testTranscriptWaitsForStableText() {
        makeEngine { $0.stableMs = 150 }
        let id = engine.beginTake()
        waitEvent("recording:\(id)")
        engine.endTake(id)
        waitFor("finalizing") { engine.state == .finalizing }
        fake.stopListening(with: "Partial")
        RunLoop.current.run(until: Date().addingTimeInterval(0.08))
        fake.setComposer("Partial and complete.")
        waitEvent("transcript:\(id):")
        XCTAssertTrue(snapshot().contains("transcript:\(id):Partial and complete."))
    }

    func testScrolledComposerExportsFullTextWithoutRecycling() {
        let full = String(repeating: "a long dictated sentence for murmur ", count: 70).trimmingCharacters(in: .whitespaces)
        configure = { $0.exportText = full }
        makeEngine()
        let id = engine.beginTake()
        waitEvent("recording:\(id)")
        engine.endTake(id)
        waitFor("finalizing") { engine.state == .finalizing }
        fake.showScrolled(top: "↑ 9 more", body: "the last visible words of a long take")
        waitEvent("transcript:\(id):")
        XCTAssertTrue(snapshot().contains("transcript:\(id):\(full)"), "full export delivered")
        XCTAssertFalse(snapshot().contains { $0.hasPrefix("failed:") }, "not reported unavailable")
        waitFor("ready") { engine.state == .ready }
        XCTAssertEqual(fakeCount, 1, "no recycle")
    }

    func testScrollMarkerChangeRestartsSettling() {
        configure = { $0.exportText = "the whole long take" }
        makeEngine { $0.stableMs = 300 }
        let id = engine.beginTake()
        waitEvent("recording:\(id)")
        engine.endTake(id)
        waitFor("finalizing") { engine.state == .finalizing }
        let started = Date()
        fake.showScrolled(top: "↑ 9 more", body: "the same visible words")
        RunLoop.current.run(until: started.addingTimeInterval(0.2))
        fake.showScrolled(top: "↑ 10 more", body: "the same visible words")
        RunLoop.current.run(until: started.addingTimeInterval(0.4))
        XCTAssertFalse(fake.writes.contains("\u{07}"), "hidden-line change restarts settling")
        waitEvent("transcript:\(id):the whole long take")
        waitFor("ready") { engine.state == .ready }
        XCTAssertEqual(fakeCount, 1)
    }

    func testDisposeWaitsForChildClosedEarlierByUnload() {
        configure = { $0.exitDelay = 0.3 }
        makeEngine()
        engine.warm()
        waitFor("ready") { engine.state == .ready }
        engine.unload()
        waitFor("unloaded") { engine.state == .stopped }
        let started = Date()
        engine.dispose(waitForChild: 2)
        XCTAssertGreaterThanOrEqual(Date().timeIntervalSince(started), 0.2, "quit waited for the unloaded child")
    }

    func testBeginDuringStartingStartsWhenReady() {
        configure = { $0.showReadyOnStart = false }
        makeEngine()
        engine.warm()
        waitFor("starting") { engine.state == .starting }
        let id = engine.beginTake()
        RunLoop.current.run(until: Date().addingTimeInterval(0.05))
        XCTAssertEqual(fake.spaceCount, 0)
        fake.becomeReady()
        waitEvent("recording:\(id)")
    }

    func testEndDuringStartingDiscards() {
        configure = { $0.showReadyOnStart = false }
        makeEngine()
        let id = engine.beginTake()
        waitFor("starting") { engine.state == .starting }
        engine.endTake(id)
        waitEvent("discarded:\(id)")
        fake.becomeReady()
        waitFor("ready") { engine.state == .ready }
        XCTAssertEqual(fake.spaceCount, 0)
    }

    func testListenTimeout() {
        configure = { $0.listenOnSpace = false }
        makeEngine()
        let id = engine.beginTake()
        waitEvent("failed:\(id):Microphone did not start")
        waitFor("ready") { engine.state == .ready }
    }

    func testNoSpeech() {
        makeEngine()
        let id = engine.beginTake()
        waitEvent("recording:\(id)")
        engine.endTake(id)
        waitFor("finalizing") { engine.state == .finalizing }
        fake.stopListening(with: "")
        waitEvent("failed:\(id):No speech detected")
        XCTAssertEqual(engine.state, .ready)
    }

    func testCancelDiscardsFinalizedText() {
        makeEngine()
        let id = engine.beginTake()
        waitEvent("recording:\(id)")
        engine.cancelTake(id)
        waitFor("finalizing") { engine.state == .finalizing }
        fake.stopListening(with: "secret words")
        waitEvent("discarded:\(id)")
        // The cancelled text is exported and dropped so the composer is clean.
        waitFor("discard export") { fake.writes.contains("\u{07}") }
        waitFor("ready") { engine.state == .ready && fake.composer.isEmpty }
        XCTAssertFalse(snapshot().contains { $0.hasPrefix("transcript:") })
    }

    func testClosedMidTake() {
        makeEngine()
        let id = engine.beginTake()
        waitEvent("recording:\(id)")
        fake.close()
        waitEvent("failed:\(id):Claude closed unexpectedly")
        waitFor("faulted") { engine.state == .faulted }
        // Next take restarts the child.
        let next = engine.beginTake()
        waitEvent("recording:\(next)")
        XCTAssertEqual(fakeCount, 2)
    }

    func testSignInNeededFaults() {
        configure = { $0.startupScreen = "Not logged in · Please run /login" }
        makeEngine()
        let id = engine.beginTake()
        waitEvent("failed:\(id):\(DictationEngine.signInMessage)")
        waitFor("faulted") { engine.state == .faulted }
    }

    func testSetupNeededFaults() {
        configure = { $0.startupScreen = "Do you trust the files in this folder?\r\n❯ 1. Yes, proceed" }
        makeEngine()
        engine.warm()
        waitEvent("engineFailed:\(DictationEngine.setupMessage)")
        waitFor("faulted") { engine.state == .faulted }
    }

    func testStartupTimeout() {
        configure = { $0.showReadyOnStart = false }
        makeEngine { $0.readyTimeoutMs = 100 }
        engine.warm()
        waitEvent("engineFailed:Claude did not start")
    }

    func testRecyclesWhenComposerNotCleared() {
        configure = { $0.clearAfterExport = false }
        makeEngine()
        let id = engine.beginTake()
        waitEvent("recording:\(id)")
        engine.endTake(id)
        waitFor("finalizing") { engine.state == .finalizing }
        fake.stopListening(with: "Keep me")
        waitEvent("transcript:\(id):Keep me")
        waitFor("recycled child") { fakeCount == 2 }
        XCTAssertTrue(fakes[0].disposed)
        waitFor("ready again") { engine.state == .ready }
    }

    func testLeftoverComposerIsDiscardedBeforeRecording() {
        makeEngine()
        engine.warm()
        waitFor("ready") { engine.state == .ready }
        fake.setComposer("stale text")
        let id = engine.beginTake()
        waitEvent("recording:\(id)")
        XCTAssertTrue(fake.writes.first == "\u{07}", "stale composer exported first")
        XCTAssertFalse(snapshot().contains { $0.hasPrefix("transcript:") })
    }

    func testExportTimeoutRecycles() {
        configure = { $0.exportEnabled = false }
        makeEngine { $0.exportTimeoutMs = 100 }
        let id = engine.beginTake()
        waitEvent("recording:\(id)")
        engine.endTake(id)
        waitFor("finalizing") { engine.state == .finalizing }
        fake.stopListening(with: "words")
        waitEvent("failed:\(id):Could not export the transcript")
        waitFor("recycled") { fakeCount >= 2 }
    }

    func testStaleIdsAreIgnored() {
        makeEngine()
        let first = engine.beginTake()
        waitEvent("recording:\(first)")
        let second = engine.beginTake()
        waitEvent("discarded:\(first)")
        engine.endTake(first) // stale; must not end the queued second take
        fake.stopListening(with: "")
        waitEvent("recording:\(second)")
        engine.endTake(first) // still stale
        RunLoop.current.run(until: Date().addingTimeInterval(0.05))
        XCTAssertEqual(engine.state, .recording)
    }

    func testUnloadStopsChild() {
        makeEngine()
        engine.warm()
        waitFor("ready") { engine.state == .ready }
        engine.unload()
        waitFor("stopped") { engine.state == .stopped }
        XCTAssertTrue(fake.disposed)
    }

    func testSuspendReportsWhetherOldChildExited() {
        makeEngine()
        engine.warm()
        waitFor("ready") { engine.state == .ready }
        engine.onSuspended = { [unowned self] closed in self.record("suspended:\(closed)") }
        engine.suspend()
        waitEvent("suspended:true")
    }

    func testSuspendReportsAChildThatWouldNotExit() {
        configure = { $0.exitDelay = 10 }
        makeEngine()
        engine.warm()
        waitFor("ready") { engine.state == .ready }
        engine.onSuspended = { [unowned self] closed in self.record("suspended:\(closed)") }
        engine.suspend()
        waitEvent("suspended:false", timeout: 6)
    }

    func testRestartRefusedWhileOldChildIsAlive() {
        configure = { $0.exitDelay = 10 }
        makeEngine()
        engine.warm()
        waitFor("ready") { engine.state == .ready }
        engine.suspend()
        waitFor("stopped") { engine.state == .stopped }
        engine.resume()
        engine.warm()
        waitEvent("engineFailed:\(DictationEngine.stillClosingMessage)", timeout: 6)
        XCTAssertEqual(fakeCount, 1, "no second Claude started on the same profile")
    }

    func testReplacementEngineWaitsForReplacedChild() {
        configure = { $0.exitDelay = 10 }
        makeEngine()
        engine.warm()
        waitFor("ready") { engine.state == .ready }
        let closing = engine.dispose()
        XCTAssertEqual(closing.count, 1, "old child still exiting is handed over")
        makeEngine()
        engine.adoptClosingChildren(closing)
        engine.warm()
        waitEvent("engineFailed:\(DictationEngine.stillClosingMessage)", timeout: 6)
        XCTAssertEqual(fakeCount, 1, "no second Claude on the same profile")
    }

    func testReplacementEngineStartsOnceReplacedChildExited() {
        configure = { $0.exitDelay = 0.3 }
        makeEngine()
        engine.warm()
        waitFor("ready") { engine.state == .ready }
        let closing = engine.dispose()
        makeEngine()
        engine.adoptClosingChildren(closing)
        engine.warm()
        waitFor("ready", timeout: 4) { engine.state == .ready }
        XCTAssertEqual(fakeCount, 2)
    }

    func testSuspendRefusesTakesUntilResume() {
        makeEngine()
        engine.warm()
        waitFor("ready") { engine.state == .ready }
        engine.suspend()
        waitFor("stopped") { engine.state == .stopped }
        let id = engine.beginTake()
        waitEvent("failed:\(id):\(DictationEngine.suspendedMessage)")
        engine.resume()
        let next = engine.beginTake()
        waitEvent("recording:\(next)")
    }
}
