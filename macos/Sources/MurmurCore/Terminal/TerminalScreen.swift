import Foundation

// Bounded in-memory VT screen for the owned Claude child.
//
// Hosts the hidden pseudoterminal's output in memory so terminal escape queries
// (DSR, DA, ...) are answered from grid state and the visible grid can be read
// back as a plain-text snapshot for ScreenParser.
//
// Supported: printable characters, CR, LF (FF/VT treated as LF), BS, TAB;
// cursor CUU/CUD/CUF/CUB, CUP/HVP, CHA, VPA; ED/EL; save/restore cursor
// (CSI s/u, ESC 7/8); scroll on LF past the bottom and on reverse index.
// Replies (via the reply callback, never rendered): CSI 6n, CSI 5n, primary and
// secondary DA, kitty keyboard query (CSI ? u), OSC 10/11 colour queries.
// Ignored: SGR and modes, all other OSC payloads, APC/DCS/SOS/PM, charsets, SS3.
//
// Line wrap is deferred: printing in the last column sets a wrap-pending flag;
// the next printable wraps first. CR cancels it; LF consumes it.
//
// Not supported: scrollback, alternate screen, scroll regions, wide/combining
// cells (each Unicode scalar is one cell), line/char insert/delete.
//
// Boundedness: grid capped at 240x80; unfinished CSI/OSC capped at
// maxPendingLength and swallowed when overlong.
public final class TerminalScreen {
    public static let maxColumns = 240
    public static let maxRows = 80
    public static let maxPendingLength = 1024

    private enum State { case ground, esc, csi, osc, oscEsc, skipSt, skipStEsc }

    private let lock = NSLock()
    private let columns: Int
    private let rows: Int
    private var grid: [[Unicode.Scalar]]
    private var cursorRow = 0
    private var cursorCol = 0
    private var savedRow = 0
    private var savedCol = 0
    private var wrapPending = false
    private var savedWrap = false
    private var state = State.ground
    private var csi = String.UnicodeScalarView()
    private var osc = String.UnicodeScalarView()
    private var csiOverflow = false
    private var oscOverflow = false
    private var escCharsetPending = false

    private static let space: Unicode.Scalar = " "

    public init(columns: Int, rows: Int) {
        precondition(columns >= 1 && columns <= TerminalScreen.maxColumns, "columns")
        precondition(rows >= 1 && rows <= TerminalScreen.maxRows, "rows")
        self.columns = columns
        self.rows = rows
        grid = Array(repeating: Array(repeating: TerminalScreen.space, count: columns), count: rows)
    }

    /// Feeds one decoded chunk. Parser state persists across calls. Replies are
    /// collected under the lock and delivered after it is released.
    public func feed(_ chunk: String, reply: (String) -> Void) {
        var replies: [String] = []
        lock.lock()
        for scalar in chunk.unicodeScalars {
            if let answer = consume(scalar) { replies.append(answer) }
        }
        lock.unlock()
        for answer in replies { reply(answer) }
    }

    /// Visible grid: rows joined with "\n", trailing spaces trimmed per line,
    /// trailing blank lines trimmed.
    public func snapshot() -> String {
        lock.lock()
        defer { lock.unlock() }
        var lines: [String] = []
        var lastUsed = -1
        for r in 0..<rows {
            var end = columns
            while end > 0 && grid[r][end - 1] == TerminalScreen.space { end -= 1 }
            if end > 0 { lastUsed = r }
            var view = String.UnicodeScalarView()
            view.append(contentsOf: grid[r][0..<end])
            lines.append(String(view))
        }
        if lastUsed < 0 { return "" }
        return lines[0...lastUsed].joined(separator: "\n")
    }

    // MARK: - State machine (caller holds lock)

    private func consume(_ ch: Unicode.Scalar) -> String? {
        switch state {
        case .esc: return consumeEsc(ch)
        case .csi: return consumeCsi(ch)
        case .osc: return consumeOsc(ch)
        case .oscEsc: return consumeOscEsc(ch)
        case .skipSt: return consumeSkipSt(ch, sawEsc: false)
        case .skipStEsc: return consumeSkipSt(ch, sawEsc: true)
        case .ground: return consumeGround(ch)
        }
    }

    private func consumeGround(_ ch: Unicode.Scalar) -> String? {
        switch ch.value {
        case 0x1B:
            state = .esc
            escCharsetPending = false
        case 0x9B:
            state = .csi
            csi.removeAll()
        case 0x9D:
            state = .osc
            osc.removeAll()
        case 0x0D:
            cursorCol = 0
            wrapPending = false
        case 0x0A, 0x0B, 0x0C:
            wrapPending = false
            lineFeed()
        case 0x08:
            if wrapPending { wrapPending = false } else if cursorCol > 0 { cursorCol -= 1 }
        case 0x09:
            if wrapPending {
                wrapPending = false
                cursorCol = 0
                lineFeed()
            }
            cursorCol = ((cursorCol / 8) + 1) * 8
            if cursorCol >= columns {
                cursorCol = columns - 1
                wrapPending = true
            }
        case 0x07, 0x0E, 0x0F:
            break
        default:
            if ch.value < 0x20 || ch.value == 0x7F { return nil }
            put(ch)
        }
        return nil
    }

    private func consumeEsc(_ ch: Unicode.Scalar) -> String? {
        if escCharsetPending {
            escCharsetPending = false
            state = .ground
            return nil
        }
        switch ch {
        case "[":
            state = .csi
            csi.removeAll()
        case "]":
            state = .osc
            osc.removeAll()
        case "P", "X", "^", "_":
            state = .skipSt
        case "7":
            savedRow = cursorRow
            savedCol = cursorCol
            savedWrap = wrapPending
            state = .ground
        case "8":
            cursorRow = clamp(savedRow, 0, rows - 1)
            cursorCol = clamp(savedCol, 0, columns - 1)
            wrapPending = savedWrap
            state = .ground
        case "M":
            wrapPending = false
            if cursorRow > 0 { cursorRow -= 1 } else { scrollDown() }
            state = .ground
        case "c":
            clearAll()
            state = .ground
        case "(", ")", "#", "%", "O":
            // Swallow exactly one follow-up byte (charset designator or SS3 key).
            escCharsetPending = true
        default:
            state = .ground
        }
        return nil
    }

    private func consumeCsi(_ ch: Unicode.Scalar) -> String? {
        if ch.value >= 0x40 && ch.value <= 0x7E {
            let drop = csiOverflow
            let seq = drop ? "" : String(csi)
            csi.removeAll()
            csiOverflow = false
            state = .ground
            return drop ? nil : dispatchCsi(seq, final: ch)
        }
        if !csiOverflow {
            if csi.count >= TerminalScreen.maxPendingLength { csiOverflow = true } else { csi.append(ch) }
        }
        return nil
    }

    private func consumeOsc(_ ch: Unicode.Scalar) -> String? {
        if ch.value == 0x07 { return finishOsc() }
        if ch.value == 0x1B {
            state = .oscEsc
            return nil
        }
        if !oscOverflow {
            if osc.count >= TerminalScreen.maxPendingLength { oscOverflow = true } else { osc.append(ch) }
        }
        return nil
    }

    private func finishOsc() -> String? {
        let drop = oscOverflow
        let payload = drop ? "" : String(osc)
        osc.removeAll()
        oscOverflow = false
        state = .ground
        return drop ? nil : dispatchOsc(payload)
    }

    private func consumeOscEsc(_ ch: Unicode.Scalar) -> String? {
        if ch == "\\" { return finishOsc() }
        // Not ST: the ESC starts a fresh sequence and the partial OSC is dropped.
        osc.removeAll()
        oscOverflow = false
        state = .esc
        escCharsetPending = false
        return consumeEsc(ch)
    }

    private func consumeSkipSt(_ ch: Unicode.Scalar, sawEsc: Bool) -> String? {
        if sawEsc {
            state = ch == "\\" ? .ground : .skipSt
            return nil
        }
        if ch.value == 0x1B { state = .skipStEsc } else if ch.value == 0x07 { state = .ground }
        return nil
    }

    private func dispatchCsi(_ seq: String, final: Unicode.Scalar) -> String? {
        let first = seq.unicodeScalars.first
        let privateMark = first == "?" || first == ">"
        let args = privateMark ? String(seq.unicodeScalars.dropFirst()) : seq
        switch final {
        case "A": move(-arg(args, 0, 1), 0)
        case "B": move(arg(args, 0, 1), 0)
        case "C": move(0, arg(args, 0, 1))
        case "D": move(0, -arg(args, 0, 1))
        case "H", "f":
            wrapPending = false
            cursorRow = clamp(arg(args, 0, 1) - 1, 0, rows - 1)
            cursorCol = clamp(arg(args, 1, 1) - 1, 0, columns - 1)
        case "G":
            wrapPending = false
            cursorCol = clamp(arg(args, 0, 1) - 1, 0, columns - 1)
        case "d":
            wrapPending = false
            cursorRow = clamp(arg(args, 0, 1) - 1, 0, rows - 1)
        case "J":
            wrapPending = false
            eraseDisplay(arg(args, 0, 0))
        case "K":
            wrapPending = false
            eraseLine(arg(args, 0, 0))
        case "s":
            savedRow = cursorRow
            savedCol = cursorCol
            savedWrap = wrapPending
        case "u":
            if privateMark && first == "?" { return "\u{1b}[?0u" }
            cursorRow = clamp(savedRow, 0, rows - 1)
            cursorCol = clamp(savedCol, 0, columns - 1)
            wrapPending = savedWrap
        case "n":
            let which = arg(args, 0, 0)
            if which == 5 { return "\u{1b}[0n" }
            if which == 6 { return "\u{1b}[\(cursorRow + 1);\(cursorCol + 1)R" }
        case "c":
            if privateMark && first == ">" { return "\u{1b}[>0;0;0c" }
            return "\u{1b}[?62c"
        default:
            break
        }
        return nil
    }

    private func dispatchOsc(_ payload: String) -> String? {
        if payload == "10;?" || payload == "10; ?" { return "\u{1b}]10;rgb:0000/0000/0000\u{1b}\\" }
        if payload == "11;?" || payload == "11; ?" { return "\u{1b}]11;rgb:0000/0000/0000\u{1b}\\" }
        return nil
    }

    private func put(_ ch: Unicode.Scalar) {
        if wrapPending {
            wrapPending = false
            cursorCol = 0
            lineFeed()
        }
        grid[cursorRow][cursorCol] = ch
        if cursorCol == columns - 1 { wrapPending = true } else { cursorCol += 1 }
    }

    private func lineFeed() {
        if cursorRow < rows - 1 {
            cursorRow += 1
        } else {
            grid.removeFirst()
            grid.append(Array(repeating: TerminalScreen.space, count: columns))
        }
    }

    private func scrollDown() {
        grid.removeLast()
        grid.insert(Array(repeating: TerminalScreen.space, count: columns), at: 0)
    }

    private func move(_ dRow: Int, _ dCol: Int) {
        wrapPending = false
        cursorRow = clamp(cursorRow + dRow, 0, rows - 1)
        cursorCol = clamp(cursorCol + dCol, 0, columns - 1)
    }

    private func eraseDisplay(_ mode: Int) {
        switch mode {
        case 1:
            for r in 0..<cursorRow { clearRow(r, 0, columns) }
            clearRow(cursorRow, 0, cursorCol + 1)
        case 2, 3:
            clearAll()
        default:
            clearRow(cursorRow, cursorCol, columns)
            if cursorRow + 1 < rows { for r in (cursorRow + 1)..<rows { clearRow(r, 0, columns) } }
        }
    }

    private func eraseLine(_ mode: Int) {
        switch mode {
        case 1: clearRow(cursorRow, 0, cursorCol + 1)
        case 2: clearRow(cursorRow, 0, columns)
        default: clearRow(cursorRow, cursorCol, columns)
        }
    }

    private func clearRow(_ row: Int, _ from: Int, _ to: Int) {
        guard from < to else { return }
        for c in from..<to { grid[row][c] = TerminalScreen.space }
    }

    private func clearAll() {
        for r in 0..<rows { clearRow(r, 0, columns) }
        cursorRow = 0
        cursorCol = 0
        wrapPending = false
    }

    /// nth ';' or ':' separated CSI argument; missing, zero or non-numeric -> default.
    private func arg(_ args: String, _ index: Int, _ defaultValue: Int) -> Int {
        let parts = args.split(omittingEmptySubsequences: false, whereSeparator: { $0 == ";" || $0 == ":" })
        guard index < parts.count, !parts[index].isEmpty else { return defaultValue }
        var value = 0
        for d in parts[index].unicodeScalars {
            guard d.value >= 48 && d.value <= 57 else { return defaultValue }
            value = value * 10 + Int(d.value - 48)
            if value > 9999 { return 9999 }
        }
        return value == 0 ? defaultValue : value
    }

    private func clamp(_ value: Int, _ lo: Int, _ hi: Int) -> Int { min(max(value, lo), hi) }
}
