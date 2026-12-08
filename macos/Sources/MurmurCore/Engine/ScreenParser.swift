import Foundation

public enum ScreenKind: Equatable { case unknown, ready, listening, needsSignIn, needsSetup }

public struct ScreenReading: Equatable {
    public var kind: ScreenKind = .unknown
    public var hasComposer = false
    /// Composer content, single-space joined and trimmed. Never nil; "" when empty.
    public var composerText = ""
    /// Labels on the composer's borders when Claude scrolls a long prompt
    /// (e.g. "↑ 3 more|"); "" when the prompt fits. composerText then holds only
    /// the visible window, so callers compare both to detect change.
    public var composerScrollMarker = ""

    public static let missing = ScreenReading()
}

/// Reads Claude Code's terminal UI from a TerminalScreen snapshot.
public enum ScreenParser {
    private static let promptGlyph: Character = "\u{276F}"   // ❯
    private static let ruleGlyph: Character = "\u{2500}"     // ─
    private static let cursorGlyph = "\u{2581}"              // ▁

    // Claude Code 2.1.326+ labels the composer borders of a long, scrolled
    // prompt: "─── ↑ 3 more ─────…" on top, "─── ↓ 2 more ───…" below. Only
    // labels carrying the scroll arrow and a count are composer borders, so
    // titled dialog separators ("── Sign in ──") never are.
    private static let minLabelRuleRun = 2
    private static let maxBorderLabelLength = 40
    private static let scrollUpGlyph: Character = "\u{2191}"   // ↑
    private static let scrollDownGlyph: Character = "\u{2193}" // ↓
    /// composerText when a scrolled composer shows no visible words: text is
    /// still out of view, so the composer is not empty. Never delivered.
    static let hiddenTextPlaceholder = "\u{2026}"

    public static func read(_ snapshot: String?) -> ScreenReading {
        var reading = ScreenReading()
        guard let snapshot else { return reading }
        // components(separatedBy:) splits at the UTF-16 level, so CRLF yields a trailing "\r".
        let lines = snapshot.components(separatedBy: "\n").map(trimLine)
        let (start, end) = parseComposer(lines, into: &reading)
        reading.kind = detectKind(lines, hasComposer: reading.hasComposer, composerStart: start, composerEnd: end)
        return reading
    }

    /// Version from the welcome banner, or nil. Diagnostic only. Searches only
    /// above the first border or prompt so dictated text never counts.
    public static func claudeVersion(_ snapshot: String?) -> String? {
        guard let snapshot else { return nil }
        let marker = "Claude Code v"
        for raw in snapshot.components(separatedBy: "\n") {
            let line = trimLine(raw)
            if isRule(line) || labeledRule(line) != nil || promptRemainder(line) != nil { return nil }
            guard let range = line.range(of: marker) else { continue }
            let version = line[range.upperBound...].prefix(24).prefix { $0.isASCII && ($0.isNumber || $0 == ".") }
            return version.isEmpty ? nil : String(version)
        }
        return nil
    }

    /// Structural summary for logs when the composer cannot be found. Lists row
    /// numbers of borders and prompt glyphs only; never screen text.
    public static func describe(_ snapshot: String?) -> String {
        guard let snapshot else { return "no screen" }
        let lines = snapshot.components(separatedBy: "\n").map(trimLine)
        var rules: [String] = [], labeled: [String] = [], prompts: [String] = []
        for (i, line) in lines.enumerated() {
            if isRule(line) { rules.append(String(i)) } else if labeledRule(line) != nil { labeled.append(String(i)) }
            if promptRemainder(line) != nil { prompts.append(String(i)) }
        }
        return "rows=\(lines.count) rules=[\(rules.joined(separator: ","))] labeled=[\(labeled.joined(separator: ","))] prompts=[\(prompts.joined(separator: ","))]"
    }

    private static func trimLine(_ line: String) -> String {
        var s = Substring(line)
        while let last = s.last, last == "\r" || last == " " || last == "\t" { s = s.dropLast() }
        return String(s)
    }

    private static func isRule(_ line: String) -> Bool {
        let value = line.trimmingCharacters(in: .whitespaces)
        return !value.isEmpty && value.allSatisfy { $0 == ruleGlyph }
    }

    /// The label of a rule run, short label, rule run line; nil otherwise.
    private static func labeledRule(_ line: String) -> String? {
        let value = Array(line.trimmingCharacters(in: .whitespaces))
        let lead = value.prefix { $0 == ruleGlyph }.count
        let trail = value[lead...].reversed().prefix { $0 == ruleGlyph }.count
        guard lead >= minLabelRuleRun, trail >= minLabelRuleRun else { return nil }
        let middle = String(value[lead..<(value.count - trail)]).trimmingCharacters(in: .whitespaces)
        guard !middle.isEmpty, middle.count <= maxBorderLabelLength, !middle.contains(ruleGlyph) else { return nil }
        return middle
    }

    private static func isScrollBorder(_ line: String, _ arrow: Character) -> Bool {
        guard let label = labeledRule(line), label.contains(arrow) else { return false }
        return label.contains { $0.isASCII && $0.isNumber }
    }

    // Composer borders start at column 0 in every captured layout; an indented
    // row of rule glyphs is dictated text in the body.
    private static func isTopBorder(_ line: String) -> Bool {
        line.first == ruleGlyph && (isRule(line) || isScrollBorder(line, scrollUpGlyph))
    }

    private static func isBottomBorder(_ line: String) -> Bool {
        line.first == ruleGlyph && (isRule(line) || isScrollBorder(line, scrollDownGlyph))
    }

    /// Index just after the prompt glyph if the first non-blank character is ❯.
    private static func promptRemainder(_ line: String) -> Substring? {
        guard let idx = line.firstIndex(where: { $0 != " " && $0 != "\t" }), line[idx] == promptGlyph else { return nil }
        return line[line.index(after: idx)...]
    }

    private static func findLine(_ lines: [String], from start: Int, step: Int, top: Bool) -> Int? {
        var j = start
        while j >= 0 && j < lines.count {
            if top ? isTopBorder(lines[j]) : isBottomBorder(lines[j]) { return j }
            j += step
        }
        return nil
    }

    private static func scrollMarker(_ top: String, _ bottom: String) -> String {
        let above = labeledRule(top) ?? "", below = labeledRule(bottom) ?? ""
        return above.isEmpty && below.isEmpty ? "" : above + "|" + below
    }

    private static func parseComposer(_ lines: [String], into reading: inout ScreenReading) -> (Int, Int) {
        // Prefer the lowest composer on screen: it is the actual input area.
        var i = lines.count - 1
        while i >= 0 {
            defer { i -= 1 }
            let top: Int
            if let remainder = promptRemainder(lines[i]) {
                guard let found = findLine(lines, from: i - 1, step: -1, top: true) else { continue }
                top = found
                if !isScrollBorder(lines[top], scrollUpGlyph) {
                    guard let bottom = findLine(lines, from: i + 1, step: 1, top: false) else { continue }
                    setComposer(&reading, first: String(remainder), body: lines[(i + 1)..<bottom],
                                marker: scrollMarker(lines[top], lines[bottom]))
                    return (i, bottom - 1)
                }
                // Under a scrolled top border the real prompt line is out of
                // view: this glyph is dictated text in the body.
            } else if isScrollBorder(lines[i], scrollUpGlyph) {
                top = i
            } else {
                continue
            }

            // A scrolled long prompt: the whole body between the labeled top
            // border and the next bottom border is composer text.
            guard let bottom = findLine(lines, from: top + 1, step: 1, top: false) else { continue }
            setComposer(&reading, first: "", body: lines[(top + 1)..<bottom],
                        marker: scrollMarker(lines[top], lines[bottom]))
            return (top + 1, bottom - 1)
        }
        return (-1, -1)
    }

    private static func setComposer(_ reading: inout ScreenReading, first: String, body: ArraySlice<String>, marker: String) {
        let parts = ([first] + body).map { $0.trimmingCharacters(in: .whitespaces) }.filter { !$0.isEmpty }
        var text = parts.joined(separator: " ").trimmingCharacters(in: .whitespaces)
        if text == cursorGlyph { text = "" }
        if text.isEmpty && !marker.isEmpty { text = hiddenTextPlaceholder }
        reading.hasComposer = true
        reading.composerText = text
        reading.composerScrollMarker = marker
    }

    private static func detectKind(_ lines: [String], hasComposer: Bool, composerStart: Int, composerEnd: Int) -> ScreenKind {
        // Dictated text can contain any of these phrases; only lines outside the
        // composer block count as status.
        let status = lines.enumerated().filter { !(composerStart >= 0 && $0.offset >= composerStart && $0.offset <= composerEnd) }.map { $0.element }
        func any(_ phrases: [String]) -> Bool {
            status.contains { line in phrases.contains { line.range(of: $0, options: .caseInsensitive) != nil } }
        }
        if any(["listening\u{2026}", "listening..."]) { return .listening }
        if any(["/login", "Not logged in", "Invalid API key", "Please run"]) { return .needsSignIn }
        if any(["Do you trust", "Yes, proceed", "Yes, I trust this folder", "Choose the text style", "Press Enter to continue"]) { return .needsSetup }
        return hasComposer ? .ready : .unknown
    }
}
