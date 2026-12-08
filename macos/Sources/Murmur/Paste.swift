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

    private static var prompted = false

    /// Automatic prompts (launch, auto paste, Fn) ask at most once per launch,
    /// so an untrusted build never nags after every take. The Permissions menu
    /// item uses request() to ask on demand.
    static func requestOnce() {
        guard !prompted, !isTrusted else { return }
        prompted = true
        request()
    }

    static func openSettings() {
        if let url = URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_Accessibility") {
            NSWorkspace.shared.open(url)
        }
    }
}

/// The focused window of the frontmost app, compared by Accessibility element
/// identity (the macOS counterpart of the Windows foreground window handle), so
/// a different window of the same app is never pasted into.
struct PasteTarget {
    let pid: pid_t
    let window: AXUIElement

    static func current() -> PasteTarget? {
        guard let app = NSWorkspace.shared.frontmostApplication else { return nil }
        let element = AXUIElementCreateApplication(app.processIdentifier)
        // A hung app must not stall the menu-bar app's main thread for the 6 s default.
        AXUIElementSetMessagingTimeout(element, 0.25)
        var value: CFTypeRef?
        guard AXUIElementCopyAttributeValue(element, kAXFocusedWindowAttribute as CFString, &value) == .success,
              let value, CFGetTypeID(value) == AXUIElementGetTypeID() else { return nil }
        return PasteTarget(pid: app.processIdentifier, window: value as! AXUIElement)
    }

    /// False when the focus moved to another app or window, or cannot be read.
    var isFocused: Bool {
        guard let now = PasteTarget.current() else { return false }
        return now.pid == pid && CFEqual(now.window, window)
    }
}

enum AutoPaste {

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
