import XCTest
@testable import MurmurCore

/// Opt-in check against the real Claude CLI (MURMUR_LIVE_CLAUDE=/path/to/claude).
/// Uses a throwaway profile in a temp folder: no credentials, no microphone,
/// never sends a key. Verifies the parser recognises the CLI's first screen.
final class LiveStartupTests: XCTestCase {
    func testRealClaudeFirstScreenIsRecognised() throws {
        guard let claude = ProcessInfo.processInfo.environment["MURMUR_LIVE_CLAUDE"] else {
            throw XCTSkip("Set MURMUR_LIVE_CLAUDE to run")
        }
        let root = NSTemporaryDirectory() + "murmur-live-" + UUID().uuidString
        defer { try? FileManager.default.removeItem(atPath: root) }
        let session = try ProfileSession(root: root, exportCommand: "/usr/bin/true")
        let screen = TerminalScreen(columns: OwnedTerminal.terminalColumns, rows: OwnedTerminal.terminalRows)
        let terminal = OwnedTerminal()
        terminal.onOutput = { text in screen.feed(text) { _ = terminal.tryWrite($0) } }
        try terminal.start(executable: claude, arguments: session.arguments, workingDirectory: session.workspace, environment: session.environment)
        defer { terminal.dispose(); session.dispose() }
        var reading = ScreenReading()
        let deadline = Date().addingTimeInterval(30)
        while Date() < deadline {
            RunLoop.current.run(until: Date().addingTimeInterval(0.2))
            reading = ScreenParser.read(screen.snapshot())
            if reading.kind != .unknown { break }
        }
        print("---- live snapshot ----\n\(screen.snapshot())\n---- kind: \(reading.kind) ----")
        XCTAssertNotEqual(reading.kind, .unknown)
    }
}
