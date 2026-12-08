import AppKit
import ApplicationServices
import Carbon.HIToolbox

enum Clipboard {
    /// Returns the pasteboard change count after writing, or nil on failure.
    static func set(_ text: String) -> Int? {
        let pb = NSPasteboard.general
        for _ in 0..<3 {
            pb.clearContents()
            if pb.setString(text, forType: .string) { return pb.changeCount }
            usleep(30_000)
        }
        return nil
    }

    static var changeCount: Int { NSPasteboard.general.changeCount }
}

enum Accessibility {
    static var isTrusted: Bool { AXIsProcessTrusted() }

    /// Shows the system prompt that deep-links to Privacy & Security > Accessibility.
    @discardableResult
    static func request() -> Bool {
        let key = kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String
        return AXIsProcessTrustedWithOptions([key: true] as CFDictionary)
    }

    static func openSettings() {
        if let url = URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility") {
            NSWorkspace.shared.open(url)
        }
    }
}

enum AutoPaste {
    static var frontmostPid: pid_t? { NSWorkspace.shared.frontmostApplication?.processIdentifier }

    static var modifiersHeld: Bool {
        let flags = CGEventSource.flagsState(.combinedSessionState)
        return !flags.intersection([.maskCommand, .maskControl, .maskAlternate, .maskShift, .maskSecondaryFn]).isEmpty
    }

    /// Posts Cmd+V to the focused app. Requires Accessibility.
    static func sendCmdV() -> Bool {
        guard Accessibility.isTrusted, let source = CGEventSource(stateID: .combinedSessionState) else { return false }
        let v = CGKeyCode(kVK_ANSI_V)
        guard let down = CGEvent(keyboardEventSource: source, virtualKey: v, keyDown: true),
              let up = CGEvent(keyboardEventSource: source, virtualKey: v, keyDown: false) else { return false }
        down.flags = .maskCommand
        up.flags = .maskCommand
        down.post(tap: .cghidEventTap)
        up.post(tap: .cghidEventTap)
        return true
    }
}
