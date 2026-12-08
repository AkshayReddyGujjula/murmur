import CryptoKit
import XCTest
@testable import MurmurCore

final class HandoffTests: XCTestCase {
    private var session: String!

    override func setUp() {
        super.setUp()
        session = NSTemporaryDirectory() + "murmur-handoff-" + UUID().uuidString
        try! FileManager.default.createDirectory(atPath: session + "/tmp", withIntermediateDirectories: true)
    }

    override func tearDown() {
        try? FileManager.default.removeItem(atPath: session)
        super.tearDown()
    }

    func testCopiesBytesExactly() throws {
        let prompt = session + "/tmp/prompt.md"
        let bytes = Data([0xEF, 0xBB, 0xBF] + Array("Héllo ❯ world\r\n  ".utf8))
        try bytes.write(to: URL(fileURLWithPath: prompt))
        XCTAssertEqual(PromptHandoff.export(promptPath: prompt, sessionDirectory: session, destination: session + "/handoff.txt"), 0)
        XCTAssertEqual(FileManager.default.contents(atPath: session + "/handoff.txt"), bytes)
        XCTAssertEqual(FileManager.default.contents(atPath: prompt), bytes, "source untouched")
        let leftovers = try FileManager.default.contentsOfDirectory(atPath: session).filter { $0.hasSuffix(".staging") }
        XCTAssertTrue(leftovers.isEmpty)
    }

    func testRejections() throws {
        let prompt = session + "/tmp/prompt.md"
        try Data("hi".utf8).write(to: URL(fileURLWithPath: prompt))
        let dest = session + "/handoff.txt"
        XCTAssertEqual(PromptHandoff.export(promptPath: "relative", sessionDirectory: session, destination: dest), 10)
        XCTAssertEqual(PromptHandoff.export(promptPath: prompt, sessionDirectory: nil, destination: dest), 11)
        XCTAssertEqual(PromptHandoff.export(promptPath: prompt, sessionDirectory: session + "/missing", destination: session + "/missing/x"), 13)
        XCTAssertEqual(PromptHandoff.export(promptPath: "/etc/hosts", sessionDirectory: session, destination: dest), 14)
        XCTAssertEqual(PromptHandoff.export(promptPath: prompt, sessionDirectory: session, destination: session + "/../x"), 12)
        XCTAssertEqual(PromptHandoff.export(promptPath: prompt, sessionDirectory: session, destination: prompt), 15)
        try Data("x".utf8).write(to: URL(fileURLWithPath: dest))
        XCTAssertEqual(PromptHandoff.export(promptPath: prompt, sessionDirectory: session, destination: dest), 17)
    }

    func testRejectsSymlinkAndInvalidUTF8AndLargeInput() throws {
        let link = session + "/tmp/link.md"
        try FileManager.default.createSymbolicLink(atPath: link, withDestinationPath: "/etc/hosts")
        XCTAssertEqual(PromptHandoff.export(promptPath: link, sessionDirectory: session, destination: session + "/a.txt"), 16)

        let bad = session + "/tmp/bad.md"
        try Data([0x66, 0xFF, 0x67]).write(to: URL(fileURLWithPath: bad))
        XCTAssertEqual(PromptHandoff.export(promptPath: bad, sessionDirectory: session, destination: session + "/b.txt"), 20)

        let big = session + "/tmp/big.md"
        try Data(repeating: 0x61, count: PromptHandoff.maxInputBytes + 1).write(to: URL(fileURLWithPath: big))
        XCTAssertEqual(PromptHandoff.export(promptPath: big, sessionDirectory: session, destination: session + "/c.txt"), 19)
    }

    func testExportCommandClearsPromptWhenAsked() throws {
        let prompt = session + "/tmp/prompt.md"
        try Data("dictated".utf8).write(to: URL(fileURLWithPath: prompt))
        let env = ["MURMUR_SESSION_DIRECTORY": session!, "MURMUR_HANDOFF_PATH": session + "/handoff.txt", "MURMUR_CLEAR_PROMPT": "1"]
        XCTAssertEqual(PromptHandoff.runExportCommand(promptPath: prompt, environment: env), 0)
        XCTAssertEqual(FileManager.default.contents(atPath: prompt)?.count, 0)
        XCTAssertEqual(String(data: FileManager.default.contents(atPath: session + "/handoff.txt")!, encoding: .utf8), "dictated")
    }
}

final class SettingsTests: XCTestCase {
    func testRoundTripAndDefaults() throws {
        let path = NSTemporaryDirectory() + "murmur-settings-" + UUID().uuidString
        defer { try? FileManager.default.removeItem(atPath: path) }
        XCTAssertEqual(AppSettings.load(path: path), AppSettings())
        XCTAssertEqual(AppSettings().hotkey, .fnHold)
        var s = AppSettings()
        s.hotkey = .optionSpace
        s.engine = .onDemand
        s.autoPaste = true
        s.pasteInto = .originalWindow
        s.placement = .topCenter
        s.historyLimit = 9999
        s.signInOffered = true
        try s.save(path: path)
        let loaded = AppSettings.load(path: path)
        XCTAssertEqual(loaded, s)
        XCTAssertEqual(loaded.historyLimit, 200)
    }

    func testCorruptAndUnknownKeys() throws {
        let path = NSTemporaryDirectory() + "murmur-settings-" + UUID().uuidString
        defer { try? FileManager.default.removeItem(atPath: path) }
        try Data("garbage\nHotkey=Nope\nAutoPaste=yes\nFoo=bar\n# c\nIdleUnloadMinutes=0\n".utf8).write(to: URL(fileURLWithPath: path))
        let s = AppSettings.load(path: path)
        XCTAssertEqual(s.hotkey, .fnHold)
        XCTAssertTrue(s.autoPaste)
        XCTAssertEqual(s.idleUnloadMinutes, 1)
    }
}

/// Returns nil like a denied Keychain prompt; counts lookups.
final class DeniedKeyStore: HistoryKeyStore {
    private(set) var lookups = 0
    func loadOrCreateKey() -> SymmetricKey? { lookups += 1; return nil }
    func deleteKey() {}
}

final class HistoryTests: XCTestCase {
    func testBackgroundLoadMergesEarlyTakesWithoutOverwriting() throws {
        let path = NSTemporaryDirectory() + "murmur-history-" + UUID().uuidString
        defer { try? FileManager.default.removeItem(atPath: path) }
        let store = StaticKeyStore(key: SymmetricKey(size: .bits256))
        let first = TranscriptHistory(path: path, limit: 10, keys: store)
        first.add("older take")
        first.flush()

        let h = TranscriptHistory(path: path, limit: 10, keys: store, loadNow: false)
        XCTAssertFalse(h.isLoaded)
        h.add("early take")
        h.flush()
        XCTAssertEqual(TranscriptHistory(path: path, limit: 10, keys: store).items.map(\.text), ["early take", "older take"],
                       "the first save merges the stored history instead of overwriting it")
        let done = expectation(description: "loaded")
        h.loadInBackground { done.fulfill() }
        wait(for: [done], timeout: 3)
        XCTAssertTrue(h.isLoaded)
        XCTAssertEqual(h.items.map(\.text), ["early take", "older take"])
        XCTAssertEqual(TranscriptHistory(path: path, limit: 10, keys: store).items.map(\.text), ["early take", "older take"])
    }

    func testDeniedKeyNeverOverwritesStoredHistory() throws {
        let path = NSTemporaryDirectory() + "murmur-history-" + UUID().uuidString
        defer { try? FileManager.default.removeItem(atPath: path) }
        let store = StaticKeyStore(key: SymmetricKey(size: .bits256))
        let first = TranscriptHistory(path: path, limit: 10, keys: store)
        first.add("kept")
        first.flush()
        let before = try Data(contentsOf: URL(fileURLWithPath: path))

        let denied = TranscriptHistory(path: path, limit: 10, keys: DeniedKeyStore())
        denied.add("new")
        denied.flush()
        XCTAssertEqual(try Data(contentsOf: URL(fileURLWithPath: path)), before, "file untouched without the key")
        XCTAssertEqual(TranscriptHistory(path: path, limit: 10, keys: store).items.map(\.text), ["kept"])
    }

    func testEncryptedRoundTripLimitAndCorruption() throws {
        let path = NSTemporaryDirectory() + "murmur-history-" + UUID().uuidString
        defer { try? FileManager.default.removeItem(atPath: path) }
        let keys = StaticKeyStore(key: SymmetricKey(size: .bits256))
        let history = TranscriptHistory(path: path, limit: 2, keys: keys)
        history.add("first secret")
        history.add("   ")
        history.add("second")
        history.add("third")
        history.flush()
        XCTAssertEqual(history.items.map(\.text), ["third", "second"])
        let raw = try Data(contentsOf: URL(fileURLWithPath: path))
        XCTAssertNil(raw.range(of: Data("second".utf8)), "encrypted at rest")

        XCTAssertEqual(TranscriptHistory(path: path, limit: 5, keys: keys).items.map(\.text), ["third", "second"])
        XCTAssertTrue(TranscriptHistory(path: path, limit: 5, keys: StaticKeyStore(key: SymmetricKey(size: .bits256))).items.isEmpty, "wrong key -> empty")

        try Data("junk".utf8).write(to: URL(fileURLWithPath: path))
        XCTAssertTrue(TranscriptHistory(path: path, limit: 5, keys: keys).items.isEmpty)
        history.clear()
        history.flush()
        XCTAssertFalse(FileManager.default.fileExists(atPath: path))
    }

    func testClearDuringPendingSaveNeverRestoresTranscripts() throws {
        let path = NSTemporaryDirectory() + "murmur-history-" + UUID().uuidString
        defer { try? FileManager.default.removeItem(atPath: path) }
        let gate = GatedKeyStore(key: SymmetricKey(size: .bits256))
        gate.block = true
        let h = TranscriptHistory(path: path, limit: 10, keys: gate, loadNow: false)
        h.loadInBackground() // no file yet: merged without needing the key
        h.flush()
        h.add("secret take")   // save waits on the key
        XCTAssertTrue(gate.entered.wait(timeout: .now() + 2) == .success)
        h.clear()
        gate.release.signal()
        h.flush()
        XCTAssertFalse(FileManager.default.fileExists(atPath: path), "cleared history stays deleted")
        XCTAssertTrue(h.items.isEmpty)
    }

    func testClearDeletesFileImmediatelyWhileKeychainPromptIsPending() throws {
        let path = NSTemporaryDirectory() + "murmur-history-" + UUID().uuidString
        defer { try? FileManager.default.removeItem(atPath: path) }
        let key = SymmetricKey(size: .bits256)
        let first = TranscriptHistory(path: path, limit: 10, keys: StaticKeyStore(key: key))
        first.add("old take")
        first.flush()
        let gate = GatedKeyStore(key: key)
        gate.block = true
        let h = TranscriptHistory(path: path, limit: 10, keys: gate, loadNow: false)
        h.loadInBackground() // existing file: waits on the Keychain "prompt"
        XCTAssertTrue(gate.entered.wait(timeout: .now() + 2) == .success)
        h.clear()
        // Before the prompt is answered (or if the app quits now), the file is already gone.
        XCTAssertFalse(FileManager.default.fileExists(atPath: path))
        XCTAssertTrue(TranscriptHistory(path: path, limit: 10, keys: StaticKeyStore(key: key)).items.isEmpty)
        gate.release.signal()
        h.flush()
        XCTAssertFalse(FileManager.default.fileExists(atPath: path))
        XCTAssertTrue(h.items.isEmpty)
    }

    func testDenyThenAllowOnTheNextPromptSavesTheTake() throws {
        let path = NSTemporaryDirectory() + "murmur-history-" + UUID().uuidString
        defer { try? FileManager.default.removeItem(atPath: path) }
        let key = SymmetricKey(size: .bits256)
        let first = TranscriptHistory(path: path, limit: 10, keys: StaticKeyStore(key: key))
        first.add("old take")
        first.flush()
        let h = TranscriptHistory(path: path, limit: 10, keys: FlakyKeyStore(key: key, denials: 1), loadNow: false)
        h.loadInBackground() // denied
        h.add("new take")    // allowed on this prompt
        h.flush()
        XCTAssertEqual(TranscriptHistory(path: path, limit: 10, keys: StaticKeyStore(key: key)).items.map(\.text),
                       ["new take", "old take"])
    }

    func testDeniedThenGrantedMergesInsteadOfOverwriting() throws {
        let path = NSTemporaryDirectory() + "murmur-history-" + UUID().uuidString
        defer { try? FileManager.default.removeItem(atPath: path) }
        let key = SymmetricKey(size: .bits256)
        let first = TranscriptHistory(path: path, limit: 10, keys: StaticKeyStore(key: key))
        first.add("old take")
        first.flush()

        let gate = GatedKeyStore(key: key)
        gate.deny = true
        let h = TranscriptHistory(path: path, limit: 10, keys: gate, loadNow: false)
        h.loadInBackground()
        h.flush()
        XCTAssertFalse(h.isLoaded, "denied: not merged")
        h.add("new take")
        h.flush()
        gate.deny = false       // user allows on a later prompt
        h.add("newer take")
        h.flush()
        XCTAssertEqual(TranscriptHistory(path: path, limit: 10, keys: StaticKeyStore(key: key)).items.map(\.text),
                       ["newer take", "new take", "old take"])
    }
}

/// Key store that can deny, or block until released (a pending Keychain prompt).
/// Denies the first `denials` lookups, then returns the key.
final class FlakyKeyStore: HistoryKeyStore {
    let key: SymmetricKey
    var denials: Int
    init(key: SymmetricKey, denials: Int) { self.key = key; self.denials = denials }
    func loadOrCreateKey() -> SymmetricKey? {
        if denials > 0 { denials -= 1; return nil }
        return key
    }
    func deleteKey() {}
}

final class GatedKeyStore: HistoryKeyStore {
    let key: SymmetricKey
    var deny = false
    var block = false
    let entered = DispatchSemaphore(value: 0)
    let release = DispatchSemaphore(value: 0)
    init(key: SymmetricKey) { self.key = key }
    func loadOrCreateKey() -> SymmetricKey? {
        if block { block = false; entered.signal(); release.wait() }
        return deny ? nil : key
    }
    func deleteKey() {}
}

final class MotionTests: XCTestCase {
    func testLevelMath() {
        XCTAssertEqual(LevelMath.toMeter(0), 0)
        XCTAssertEqual(LevelMath.toMeter(1), 1)
        XCTAssertEqual(LevelMath.toMeter(0.1), 2.0 / 3.0, accuracy: 0.001)
        let samples: [Float] = [0.5, -0.5, 0.5, -0.5]
        samples.withUnsafeBufferPointer { XCTAssertEqual(LevelMath.rms($0), 0.5, accuracy: 0.0001) }
    }

    func testWaveHistoryRisesFastFallsSlowly() {
        let w = WaveHistory(bars: 4)
        w.push(1)
        XCTAssertEqual(w.snapshot().last!, 0.65, accuracy: 0.001)
        w.push(0)
        XCTAssertEqual(w.snapshot().last!, 0.65 * 0.78, accuracy: 0.001)
        XCTAssertEqual(w.snapshot().count, 4)
    }

    func testSpring() {
        XCTAssertEqual(OverlayMotion.spring(0), 0)
        XCTAssertEqual(OverlayMotion.spring(1), 1)
        XCTAssertLessThan(OverlayMotion.spring(0.3), 1.02)
    }
}

final class ClaudeAuthTests: XCTestCase {
    func testParsesLoggedIn() {
        XCTAssertEqual(ClaudeAuth.parseLoggedIn(Data(#"{"loggedIn": true, "authMethod": "claude.ai"}"#.utf8)), true)
        XCTAssertEqual(ClaudeAuth.parseLoggedIn(Data(#"{"loggedIn": false, "authMethod": "none"}"#.utf8)), false)
        XCTAssertNil(ClaudeAuth.parseLoggedIn(Data("Logged in as someone".utf8)))
        XCTAssertNil(ClaudeAuth.parseLoggedIn(Data(#"{"other": 1}"#.utf8)))
    }

    func testEnvironmentUsesOnlyMurmursProfile() {
        let env = ClaudeAuth.environment(profileDirectory: "/m/profile",
                                         base: ["CLAUDE_CONFIG_DIR": "/Users/me/.claude", "ANTHROPIC_API_KEY": "k",
                                                "CLAUDE_CODE_OAUTH_TOKEN": "t", "PATH": "/usr/bin"])
        XCTAssertEqual(env["CLAUDE_CONFIG_DIR"], "/m/profile")
        XCTAssertNil(env["ANTHROPIC_API_KEY"])
        XCTAssertNil(env["CLAUDE_CODE_OAUTH_TOKEN"])
        XCTAssertEqual(env["PATH"], "/usr/bin")
    }

    func testMissingProfileIsSignedOutWithoutLaunchingClaude() {
        let done = expectation(description: "checked")
        ClaudeAuth.check(claude: "/nonexistent/claude", root: NSTemporaryDirectory() + "nope-" + UUID().uuidString) { result in
            XCTAssertEqual(result, false)
            done.fulfill()
        }
        wait(for: [done], timeout: 3)
    }

    func testUnownedRootIsNeverChecked() throws {
        let root = NSTemporaryDirectory() + "murmur-unowned-" + UUID().uuidString
        try FileManager.default.createDirectory(atPath: root + "/profile", withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(atPath: root) }
        let done = expectation(description: "checked")
        ClaudeAuth.check(claude: "/usr/bin/true", root: root) { result in
            XCTAssertNil(result, "a root without Murmur's ownership marker is refused")
            done.fulfill()
        }
        wait(for: [done], timeout: 3)
    }

    /// An owned root with a profile, plus a fake CLI written from `body`.
    private func ownedRoot(fake body: String) throws -> (root: String, claude: String) {
        let root = NSTemporaryDirectory() + "murmur-auth-" + UUID().uuidString
        try ProfileSession(root: root, exportCommand: "/x").dispose()
        let claude = root + "-claude"
        try Data(("#!/bin/sh\n" + body + "\n").utf8).write(to: URL(fileURLWithPath: claude))
        chmod(claude, 0o755)
        addTeardownBlock { try? FileManager.default.removeItem(atPath: root); try? FileManager.default.removeItem(atPath: claude) }
        return (root, claude)
    }

    private func checkResult(_ claude: String, _ root: String, timeout: TimeInterval = 10) -> Bool?? {
        var outcome: Bool?? = .none
        let done = expectation(description: "checked")
        ClaudeAuth.check(claude: claude, root: root, timeout: timeout) { outcome = .some($0); done.fulfill() }
        wait(for: [done], timeout: timeout + 5)
        return outcome
    }

    func testRunsStatusAgainstMurmursProfile() throws {
        // Signed in only when invoked as `auth status` against this root's own profile directory.
        let (root, claude) = try ownedRoot(fake: """
        case "$CLAUDE_CONFIG_DIR" in "$(dirname "$0")"/murmur-auth-*/profile) ;; *) echo '{"loggedIn": false}'; exit 0;; esac
        [ "$1 $2" = "auth status" ] && echo '{"loggedIn": true}'
        """)
        XCTAssertEqual(checkResult(claude, root), .some(true))
    }

    func testValidOutputCountsEvenIfADescendantKeepsStdoutOpen() throws {
        let (root, claude) = try ownedRoot(fake: #"echo '{"loggedIn": false}'; (sleep 5 &) ; exit 0"#)
        let started = Date()
        XCTAssertEqual(checkResult(claude, root), .some(false))
        XCTAssertLessThan(Date().timeIntervalSince(started), 3)
    }

    func testTimeoutKillsAStuckCheck() throws {
        let (root, claude) = try ownedRoot(fake: "trap '' TERM; echo $$ > \"$0.pid\"; sleep 30")
        let started = Date()
        XCTAssertEqual(checkResult(claude, root, timeout: 0.5), .some(nil))
        XCTAssertLessThan(Date().timeIntervalSince(started), 4)
        let pid = pid_t((try? String(contentsOfFile: claude + ".pid", encoding: .utf8))?.trimmingCharacters(in: .whitespacesAndNewlines) ?? "") ?? 0
        try? FileManager.default.removeItem(atPath: claude + ".pid")
        XCTAssertGreaterThan(pid, 0)
        XCTAssertNotEqual(kill(pid, 0), 0, "stuck check was killed")
    }
}

final class ProfileTests: XCTestCase {
    func testNewRootAppearsWithItsMarkerAndNoStagingLeftovers() throws {
        let parent = NSTemporaryDirectory() + "murmur-parent-" + UUID().uuidString
        defer { try? FileManager.default.removeItem(atPath: parent) }
        let root = parent + "/claude"
        let session = try ProfileSession(root: root, exportCommand: "/x")
        session.dispose()
        XCTAssertTrue(FileManager.default.fileExists(atPath: root + "/.murmur-owned-root"))
        XCTAssertEqual(try FileManager.default.contentsOfDirectory(atPath: parent), ["claude"])
        XCTAssertNoThrow(try ProfileSession.existingProfile(root: root))
    }

    func testCreatesOwnedRootAndIsolatedEnvironment() throws {
        let root = NSTemporaryDirectory() + "murmur-profile-" + UUID().uuidString
        defer { try? FileManager.default.removeItem(atPath: root) }
        let base = ["CLAUDE_CODE_OAUTH_TOKEN": "x", "ANTHROPIC_API_KEY": "y", "PATH": "/usr/bin", "HOME": "/Users/me"]
        let s = try ProfileSession(root: root, exportCommand: "/Applications/Murmur Mac.app/Contents/MacOS/Murmur", baseEnvironment: base)
        XCTAssertTrue(FileManager.default.fileExists(atPath: root + "/.murmur-owned-root"))
        XCTAssertTrue(FileManager.default.fileExists(atPath: s.workspace))
        XCTAssertEqual(s.environment["CLAUDE_CODE_OAUTH_TOKEN"], .some(nil))
        XCTAssertEqual(s.environment["ANTHROPIC_API_KEY"], .some(nil))
        XCTAssertEqual(s.environment["CLAUDE_CONFIG_DIR"], .some(s.profileDirectory))
        XCTAssertEqual(s.environment["MURMUR_CLEAR_PROMPT"], .some("1"))
        XCTAssertEqual(s.environment["VISUAL"], .some("'/Applications/Murmur Mac.app/Contents/MacOS/Murmur' --export-prompt"))
        XCTAssertTrue(s.arguments.contains("--safe-mode"))
        let settings = s.arguments[s.arguments.firstIndex(of: "--settings")! + 1]
        let json = try String(contentsOfFile: settings, encoding: .utf8)
        XCTAssertTrue(json.contains(#""mode":"hold""#) && json.contains(#""autoSubmit":false"#))
        s.dispose()
        XCTAssertFalse(FileManager.default.fileExists(atPath: s.sessionDirectory))
        XCTAssertTrue(FileManager.default.fileExists(atPath: s.profileDirectory), "profile (auth) preserved")
    }

    func testSeedsOnlyANewProfile() throws {
        let root = NSTemporaryDirectory() + "murmur-profile-" + UUID().uuidString
        defer { try? FileManager.default.removeItem(atPath: root) }
        let s = try ProfileSession(root: root, exportCommand: "/x")
        defer { s.dispose() }
        let config = s.profileDirectory + "/.claude.json"
        let seeded = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(contentsOf: URL(fileURLWithPath: config))) as? [String: Any])
        XCTAssertEqual(seeded["hasCompletedOnboarding"] as? Bool, true)
        let projects = try XCTUnwrap(seeded["projects"] as? [String: [String: Bool]])
        let canonical = try XCTUnwrap(URL(fileURLWithPath: s.workspace).resolvingSymlinksInPath().path.replacingOccurrences(of: "/var/", with: "/private/var/"))
        XCTAssertEqual(projects[canonical]?["hasTrustDialogAccepted"], true, "trusts only Murmur's canonical workspace")
        XCTAssertEqual(projects.count, 1)

        try Data(#"{"userID":"kept"}"#.utf8).write(to: URL(fileURLWithPath: config))
        let again = try ProfileSession(root: root, exportCommand: "/x")
        again.dispose()
        XCTAssertEqual(try String(contentsOfFile: config, encoding: .utf8), #"{"userID":"kept"}"#, "existing profile untouched")
    }

    func testRefusesLinkedProfileFilesAndSeedsOnlyNewProfiles() throws {
        let root = NSTemporaryDirectory() + "murmur-profile-" + UUID().uuidString
        defer { try? FileManager.default.removeItem(atPath: root) }
        let first = try ProfileSession(root: root, exportCommand: "/x")
        first.dispose()
        let config = first.profileDirectory + "/.claude.json"
        try FileManager.default.removeItem(atPath: config)
        let again = try ProfileSession(root: root, exportCommand: "/x")
        again.dispose()
        XCTAssertFalse(FileManager.default.fileExists(atPath: config), "an existing profile is never seeded")

        let elsewhere = root + "-other.json"
        defer { try? FileManager.default.removeItem(atPath: elsewhere) }
        try Data("{}".utf8).write(to: URL(fileURLWithPath: elsewhere))
        try FileManager.default.createSymbolicLink(atPath: config, withDestinationPath: elsewhere)
        XCTAssertThrowsError(try ProfileSession(root: root, exportCommand: "/x"))
    }

    func testRefusesUnownedExistingRoot() throws {
        let root = NSTemporaryDirectory() + "murmur-profile-" + UUID().uuidString
        try FileManager.default.createDirectory(atPath: root, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(atPath: root) }
        XCTAssertThrowsError(try ProfileSession(root: root, exportCommand: "/x"))
    }
}

final class OwnedTerminalSmokeTests: XCTestCase {
    /// Launches only /bin/cat (never Claude) in a real pseudoterminal.
    func testEchoesThroughPtyAndDisposes() throws {
        let terminal = OwnedTerminal()
        var output = ""
        let lock = NSLock()
        let closed = expectation(description: "closed or disposed")
        closed.isInverted = true
        terminal.onOutput = { lock.lock(); output += $0; lock.unlock() }
        terminal.onClosed = { _ in closed.fulfill() }
        try terminal.start(executable: "/bin/cat", arguments: [], workingDirectory: NSTemporaryDirectory(),
                           environment: ["TERM": "xterm-256color"])
        XCTAssertTrue(terminal.tryWrite("ping ❯\n"))
        let deadline = Date().addingTimeInterval(3)
        while Date() < deadline {
            lock.lock(); let done = output.contains("ping ❯"); lock.unlock()
            if done { break }
            RunLoop.current.run(until: Date().addingTimeInterval(0.01))
        }
        lock.lock(); XCTAssertTrue(output.contains("ping ❯"), output); lock.unlock()
        let pid = terminal.processIdentifier
        terminal.dispose()
        wait(for: [closed], timeout: 0.2) // dispose never raises Closed
        let gone = Date().addingTimeInterval(3)
        while Date() < gone && kill(pid, 0) == 0 { usleep(20_000) }
        XCTAssertNotEqual(kill(pid, 0), 0, "child terminated")
        XCTAssertFalse(terminal.tryWrite("x"))
    }

    func testDisposeReapsChildAndGroupThatIgnoreHangup() throws {
        let terminal = OwnedTerminal()
        var output = ""
        let lock = NSLock()
        terminal.onOutput = { text in lock.lock(); output += text; lock.unlock() }
        // The leader and a background group member both ignore HUP and TERM.
        try terminal.start(executable: "/bin/sh", arguments: ["-c", "trap '' HUP TERM; sleep 30 & echo $!; wait"],
                           workingDirectory: NSTemporaryDirectory(), environment: [:])
        let deadline = Date().addingTimeInterval(3)
        var member: pid_t = 0
        while Date() < deadline && member == 0 {
            RunLoop.current.run(until: Date().addingTimeInterval(0.02))
            lock.lock(); member = pid_t(output.trimmingCharacters(in: .whitespacesAndNewlines)) ?? 0; lock.unlock()
        }
        XCTAssertGreaterThan(member, 0)
        let leader = terminal.processIdentifier
        terminal.dispose()
        XCTAssertTrue(terminal.waitForExit(timeout: 3), "reaped within the quit budget")
        XCTAssertNotEqual(kill(leader, 0), 0, "leader gone")
        RunLoop.current.run(until: Date().addingTimeInterval(0.1))
        XCTAssertNotEqual(kill(member, 0), 0, "group member gone")
    }

    func testClosedRaisedWhenChildExits() throws {
        let terminal = OwnedTerminal()
        let closed = expectation(description: "closed")
        terminal.onClosed = { _ in closed.fulfill() }
        try terminal.start(executable: "/usr/bin/true", arguments: [], workingDirectory: "/", environment: [:])
        wait(for: [closed], timeout: 3)
        terminal.dispose()
    }
}

final class AccountScriptTests: XCTestCase {
    private var root = ""
    private var session: ProfileSession!
    private var account: AccountScript!
    private var ran = ""

    override func setUpWithError() throws {
        root = NSTemporaryDirectory() + "murmur-account-" + UUID().uuidString
        session = try ProfileSession(root: root, exportCommand: "/x")
        account = AccountScript(sessionDirectory: session.sessionDirectory)
        ran = root + "/claude-ran"
        let claude = root + "/fake-claude"
        try Data("#!/bin/sh\ntouch \"\(ran)\"\nexec sleep 30\n".utf8).write(to: URL(fileURLWithPath: claude))
        chmod(claude, 0o755)
        try account.write(claude: claude, session: session, login: true)
    }

    override func tearDown() {
        account?.stop(timeout: 0.5)
        try? FileManager.default.removeItem(atPath: root)
        super.tearDown()
    }

    /// Runs the script like Terminal does (kernel shebang: argv = zsh, script).
    private func launch() throws -> Process {
        let p = Process()
        p.executableURL = URL(fileURLWithPath: account.script)
        p.standardOutput = FileHandle.nullDevice
        p.standardError = FileHandle.nullDevice
        try p.run()
        return p
    }

    private func waitUntil(_ timeout: TimeInterval = 3, _ condition: () -> Bool) -> Bool {
        let deadline = Date().addingTimeInterval(timeout)
        while !condition() && Date() < deadline { usleep(20_000) }
        return condition()
    }

    func testQuitStopsARunningSignIn() throws {
        let p = try launch()
        XCTAssertTrue(waitUntil { FileManager.default.fileExists(atPath: self.ran) && self.account.isRunning })
        account.stop(timeout: 1.5)
        XCTAssertTrue(waitUntil { !p.isRunning })
        XCTAssertFalse(account.isRunning)
    }

    func testStalePidOfAnotherProcessIsNeverSignalled() throws {
        let other = Process()
        other.executableURL = URL(fileURLWithPath: "/bin/sleep")
        other.arguments = ["30"]
        try other.run()
        defer { other.terminate() }
        try Data("\(other.processIdentifier)\n".utf8).write(to: URL(fileURLWithPath: account.sessionDirectory + "/account.pid"))
        XCTAssertFalse(account.isRunning, "a reused PID does not match the script")
        account.stop(timeout: 0.3)
        usleep(200_000)
        XCTAssertTrue(other.isRunning, "unrelated process untouched")
    }

    func testWindowOpenedAfterQuitDoesNothing() throws {
        account.stop(timeout: 0.5) // quit before Terminal started the script
        let p = try launch()
        p.waitUntilExit()
        XCTAssertEqual(p.terminationStatus, 0)
        XCTAssertFalse(FileManager.default.fileExists(atPath: ran), "Claude never started")
    }
}
