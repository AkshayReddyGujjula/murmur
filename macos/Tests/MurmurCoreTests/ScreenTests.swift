import XCTest
@testable import MurmurCore

final class ScreenParserTests: XCTestCase {
    private func fixture(_ name: String) throws -> String {
        let url = try XCTUnwrap(Bundle.module.url(forResource: name, withExtension: "txt", subdirectory: "Fixtures"))
        return try String(contentsOf: url, encoding: .utf8)
    }

    func testReadyFixtures() throws {
        for name in ["ready", "ready-plain"] {
            let r = ScreenParser.read(try fixture(name))
            XCTAssertEqual(r.kind, .ready, name)
            XCTAssertTrue(r.hasComposer, name)
            XCTAssertEqual(r.composerText, "", name)
        }
    }

    func testListeningFixtureTreatsCursorGlyphAsEmpty() throws {
        let r = ScreenParser.read(try fixture("listening"))
        XCTAssertEqual(r.kind, .listening)
        XCTAssertTrue(r.hasComposer)
        XCTAssertEqual(r.composerText, "")
    }

    func testFinalizedFixtureJoinsMultilineComposer() throws {
        let r = ScreenParser.read(try fixture("finalized"))
        XCTAssertEqual(r.kind, .ready)
        XCTAssertTrue(r.composerText.hasPrefix("This is the beginning of the murmur dictation text. Today"))
        XCTAssertTrue(r.composerText.hasSuffix("This is the final sentence of the murmur dictation test."))
        XCTAssertFalse(r.composerText.contains("  "))
        XCTAssertTrue(r.composerText.contains("application for Windows."))
    }

    func testCRLFAndTrailingSpaces() throws {
        let crlf = try fixture("finalized").replacingOccurrences(of: "\n", with: " \r\n")
        let r = ScreenParser.read(crlf)
        XCTAssertEqual(r.kind, .ready)
        XCTAssertTrue(r.composerText.hasSuffix("murmur dictation test."))
    }

    func testSignInAndSetup() {
        XCTAssertEqual(ScreenParser.read("Not logged in · Please run /login").kind, .needsSignIn)
        XCTAssertEqual(ScreenParser.read("Invalid API key").kind, .needsSignIn)
        XCTAssertEqual(ScreenParser.read("Do you trust the files in this folder?\n❯ 1. Yes, proceed").kind, .needsSetup)
        XCTAssertEqual(ScreenParser.read("Choose the text style that looks best").kind, .needsSetup)
        XCTAssertEqual(ScreenParser.read("Press Enter to continue").kind, .needsSetup)
    }

    func testDictatedPhrasesInsideComposerDoNotChangeKind() {
        let rule = String(repeating: "─", count: 40)
        let screen = "\(rule)\n❯ I was listening... please run /login and Do you trust me\n\(rule)\n  hold space to speak"
        let r = ScreenParser.read(screen)
        XCTAssertEqual(r.kind, .ready)
        XCTAssertEqual(r.composerText, "I was listening... please run /login and Do you trust me")
    }

    func testBlankLinesInsideComposerAreSkipped() {
        let rule = String(repeating: "─", count: 10)
        let r = ScreenParser.read("\n\n\(rule)\n\n❯   first  \n\n   second\n\(rule)\n\n")
        XCTAssertEqual(r.composerText, "first second")
    }

    func testNoRulesMeansNoComposer() {
        let r = ScreenParser.read("❯ hello")
        XCTAssertFalse(r.hasComposer)
        XCTAssertEqual(r.kind, .unknown)
        XCTAssertEqual(ScreenParser.read(nil).kind, .unknown)
    }

    func testLowestComposerWins() {
        let rule = String(repeating: "─", count: 10)
        let r = ScreenParser.read("\(rule)\n❯ old\n\(rule)\n\(rule)\n❯ new\n\(rule)")
        XCTAssertEqual(r.composerText, "new")
    }
}

final class TerminalScreenTests: XCTestCase {
    private func feed(_ s: TerminalScreen, _ text: String) -> [String] {
        var replies: [String] = []
        s.feed(text) { replies.append($0) }
        return replies
    }

    func testPrintAndNewlines() {
        let s = TerminalScreen(columns: 10, rows: 3)
        _ = feed(s, "ab\r\ncd")
        XCTAssertEqual(s.snapshot(), "ab\ncd")
    }

    func testCursorPositioningAndErase() {
        let s = TerminalScreen(columns: 10, rows: 3)
        _ = feed(s, "hello\u{1b}[1;3Hxy\u{1b}[2;1Hzz\u{1b}[1;1H\u{1b}[K")
        XCTAssertEqual(s.snapshot(), "\nzz")
        _ = feed(s, "\u{1b}[2J")
        XCTAssertEqual(s.snapshot(), "")
    }

    func testDeferredWrapAdvancesOneRow() {
        let s = TerminalScreen(columns: 4, rows: 3)
        _ = feed(s, "abcd\r\nef")
        XCTAssertEqual(s.snapshot(), "abcd\nef")
        _ = feed(s, "ghi")
        XCTAssertEqual(s.snapshot(), "abcd\nefgh\ni")
    }

    func testScrollsAtBottom() {
        let s = TerminalScreen(columns: 5, rows: 2)
        _ = feed(s, "1\r\n2\r\n3")
        XCTAssertEqual(s.snapshot(), "2\n3")
    }

    func testQueriesReplyAndAreNotRendered() {
        let s = TerminalScreen(columns: 20, rows: 5)
        let replies = feed(s, "ab\u{1b}[6n\u{1b}[c\u{1b}[>c\u{1b}[5n\u{1b}[?u\u{1b}]11;?\u{07}")
        XCTAssertEqual(replies, ["\u{1b}[1;3R", "\u{1b}[?62c", "\u{1b}[>0;0;0c", "\u{1b}[0n", "\u{1b}[?0u", "\u{1b}]11;rgb:0000/0000/0000\u{1b}\\"])
        XCTAssertEqual(s.snapshot(), "ab")
    }

    func testSequencesSplitAcrossChunksAndIgnoredPayloads() {
        let s = TerminalScreen(columns: 20, rows: 5)
        _ = feed(s, "\u{1b}[3")
        _ = feed(s, "1mred\u{1b}[0m \u{1b}]0;title\u{07}\u{1b}]8;;http://x\u{1b}\\link\u{1b}]8;;\u{1b}\\\u{1b}Pdcs\u{1b}\\\u{1b}(B!")
        XCTAssertEqual(s.snapshot(), "red link!")
    }

    func testOverlongCsiIsSwallowed() {
        let s = TerminalScreen(columns: 20, rows: 5)
        _ = feed(s, "\u{1b}[" + String(repeating: "1", count: 5000) + "mok")
        XCTAssertEqual(s.snapshot(), "ok")
    }

    func testUnicodeGlyphs() {
        let s = TerminalScreen(columns: 20, rows: 3)
        _ = feed(s, "───\r\n❯ ▁\r\n───")
        XCTAssertEqual(ScreenParser.read(s.snapshot()).composerText, "")
    }

    func testUTF8PrefixDecoderKeepsIncompleteTail() {
        let bytes = Array("a❯".utf8)
        let (text, rest) = OwnedTerminal.decodeUTF8Prefix(Array(bytes.dropLast()))
        XCTAssertEqual(text, "a")
        XCTAssertEqual(rest.count, 2)
        let (full, none) = OwnedTerminal.decodeUTF8Prefix(rest + [bytes.last!])
        XCTAssertEqual(full, "❯")
        XCTAssertTrue(none.isEmpty)
    }
}

/// Claude Code 2.1.326+ scrolls a long prompt: the top border reads "↑ N more"
/// and the prompt glyph leaves the view. Mirrors tests/App/EngineTests.cs.
final class ScrolledComposerTests: XCTestCase {
    private let rule = String(repeating: "─", count: 60)

    private func fixture(_ name: String) throws -> String {
        let url = try XCTUnwrap(Bundle.module.url(forResource: name, withExtension: "txt", subdirectory: "Fixtures"))
        return try String(contentsOf: url, encoding: .utf8)
    }

    private func labeled(_ label: String) -> String { label.isEmpty ? rule : "─── \(label) " + rule }

    private func scrolled(_ top: String, _ bottom: String, _ body: String) -> String {
        "working\n" + labeled(top) + "\n  " + body + "\n" + labeled(bottom) + "\n  ⏵⏵ auto mode on (shift+tab to cycle)\n"
    }

    func testRealCaptures() throws {
        let legacy = ScreenParser.read(try fixture("scrolled-legacy"))
        XCTAssertEqual(legacy.kind, .ready)
        XCTAssertTrue(legacy.hasComposer)
        XCTAssertEqual(legacy.composerScrollMarker, "")
        XCTAssertTrue(legacy.composerText.hasPrefix("recordings without failing"))

        let first = ScreenParser.read(try fixture("scrolled-first"))
        XCTAssertEqual(first.kind, .ready)
        XCTAssertTrue(first.hasComposer)
        XCTAssertEqual(first.composerScrollMarker, "↑ 1 more|")
        XCTAssertTrue(first.composerText.hasPrefix("failing this is a long dictated sentence"))
        XCTAssertFalse(first.composerText.contains("auto mode"))

        let deep = ScreenParser.read(try fixture("scrolled-deep"))
        XCTAssertEqual(deep.kind, .ready)
        XCTAssertTrue(deep.hasComposer)
        XCTAssertEqual(deep.composerScrollMarker, "↑ 25 more|")
        XCTAssertGreaterThan(deep.composerText.count, 1500)
        XCTAssertEqual(ScreenParser.claudeVersion(try fixture("scrolled-deep")), "2.1.327")
        XCTAssertNil(ScreenParser.claudeVersion("no banner"))

        let described = ScreenParser.describe(try fixture("scrolled-deep"))
        XCTAssertFalse(described.contains("dictated") || described.contains("Claude"), "no screen text in diagnostics")
        XCTAssertTrue(described.contains("labeled=[22]"))
    }

    func testDictatedStatusPhrasesStayComposerText() {
        let r = ScreenParser.read(scrolled("↑ 4 more", "", "please run /login, I was listening... Press Enter to continue"))
        XCTAssertEqual(r.kind, .ready)
        XCTAssertEqual(r.composerText, "please run /login, I was listening... Press Enter to continue")
        let listening = ScreenParser.read("working\n  listening...\n" + labeled("↑ 2 more") + "\n  words\n" + rule + "\n")
        XCTAssertEqual(listening.kind, .listening)
    }

    func testBorderLabels() {
        let bottom = ScreenParser.read("working\n" + rule + "\n❯ first words\n  more words\n" + labeled("↓ 3 more") + "\n")
        XCTAssertEqual(bottom.composerText, "first words more words")
        XCTAssertEqual(bottom.composerScrollMarker, "|↓ 3 more")
        let both = ScreenParser.read(scrolled("↑ 2 more", "↓ 1 more", "middle words"))
        XCTAssertEqual(both.composerText, "middle words")
        XCTAssertEqual(both.composerScrollMarker, "↑ 2 more|↓ 1 more")
        let noBottom = ScreenParser.read("working\n" + labeled("↑ 2 more") + "\n  words\n")
        XCTAssertFalse(noBottom.hasComposer)
        XCTAssertEqual(noBottom.kind, .unknown)
        XCTAssertFalse(ScreenParser.read("working\n  ── just words\n  more\n").hasComposer)
    }

    func testTitledSeparatorsAreNotComposers() {
        let signIn = ScreenParser.read("working\n── Sign in ──\nNot logged in. Please run /login\n" + rule + "\n")
        XCTAssertEqual(signIn.kind, .needsSignIn)
        XCTAssertFalse(signIn.hasComposer)
        XCTAssertFalse(ScreenParser.read("working\n── Sign in ──\n" + rule + "\n").hasComposer)
        let trust = ScreenParser.read("── Trust 1 ──\nDo you trust the files in this folder?\n" + rule + "\n")
        XCTAssertEqual(trust.kind, .needsSetup)
        XCTAssertFalse(trust.hasComposer)
        let downAsTop = ScreenParser.read("working\n" + labeled("↓ 2 more") + "\n  Please run /login\n" + rule + "\n")
        XCTAssertFalse(downAsTop.hasComposer)
        XCTAssertEqual(downAsTop.kind, .needsSignIn)
    }

    func testHiddenTextIsNeverEmpty() {
        XCTAssertFalse(ScreenParser.read(scrolled("↑ 3 more", "", "")).composerText.isEmpty)
        XCTAssertFalse(ScreenParser.read(scrolled("↑ 3 more", "", "▁")).composerText.isEmpty)
    }

    func testBodyGlyphsStayBodyText() {
        let glyph = ScreenParser.read("working\n" + labeled("↑ 5 more") + "\n  please run the numbers\n❯ and then more words\n" + rule + "\n")
        XCTAssertEqual(glyph.kind, .ready)
        XCTAssertTrue(glyph.composerText.hasPrefix("please run the numbers"))
        let ruleRow = ScreenParser.read("working\n" + labeled("↑ 5 more") + "\n  first words\n  ──\n  Please run the numbers\n" + rule + "\n")
        XCTAssertEqual(ruleRow.kind, .ready)
        XCTAssertTrue(ruleRow.composerText.hasSuffix("Please run the numbers"))
    }

    func testVersionOnlyFromBanner() {
        XCTAssertNil(ScreenParser.claudeVersion("working\n" + rule + "\n❯ Claude Code v9.9.9\n" + rule + "\n"))
        XCTAssertNil(ScreenParser.claudeVersion(scrolled("↑ 2 more", "", "Claude Code v9.9.9")))
        XCTAssertEqual(ScreenParser.read(nil).composerScrollMarker, "")
    }

    func testTrustSetupPhrase() {
        XCTAssertEqual(ScreenParser.read("Yes, I trust this folder\n").kind, .needsSetup)
    }
}
