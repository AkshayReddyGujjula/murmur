import AppKit
import AVFoundation
import ServiceManagement

enum LoginItem {
    static var isEnabled: Bool { SMAppService.mainApp.status == .enabled }

    static func set(_ enabled: Bool) throws {
        if enabled { try SMAppService.mainApp.register() } else { try SMAppService.mainApp.unregister() }
    }
}

enum ClaudeLocator {
    /// Finds the native Claude Code executable. Login-shell lookup is a last resort.
    static func find() -> String? {
        let home = NSHomeDirectory()
        let candidates = [home + "/.local/bin/claude", home + "/.claude/local/claude",
                          "/opt/homebrew/bin/claude", "/usr/local/bin/claude"]
        if let hit = candidates.first(where: { FileManager.default.isExecutableFile(atPath: $0) }) {
            return (hit as NSString).resolvingSymlinksInPath
        }
        let process = Process()
        process.executableURL = URL(fileURLWithPath: "/bin/zsh")
        process.arguments = ["-lc", "command -v claude"]
        let pipe = Pipe()
        process.standardOutput = pipe
        process.standardError = FileHandle.nullDevice
        do { try process.run() } catch { return nil }
        let deadline = Date().addingTimeInterval(3)
        while process.isRunning && Date() < deadline { usleep(20_000) }
        if process.isRunning { process.terminate(); return nil }
        let out = String(decoding: pipe.fileHandleForReading.readDataToEndOfFile(), as: UTF8.self)
            .trimmingCharacters(in: .whitespacesAndNewlines)
        return out.hasPrefix("/") && FileManager.default.isExecutableFile(atPath: out) ? (out as NSString).resolvingSymlinksInPath : nil
    }
}

enum StatusIcon {
    /// Five symmetric waveform bars; recording adds a red dot.
    static func image(recording: Bool) -> NSImage {
        let size = NSSize(width: 18, height: 18)
        let image = NSImage(size: size, flipped: false) { _ in
            let heights: [CGFloat] = [5, 9, 13, 9, 5]
            let bar: CGFloat = 2
            let gap: CGFloat = 1.6
            let total = CGFloat(heights.count) * bar + CGFloat(heights.count - 1) * gap
            var x = (size.width - total) / 2
            (recording ? NSColor.labelColor : NSColor.black).setFill()
            for h in heights {
                NSBezierPath(roundedRect: NSRect(x: x, y: (size.height - h) / 2, width: bar, height: h), xRadius: 1, yRadius: 1).fill()
                x += bar + gap
            }
            if recording {
                NSColor(srgbRed: 1, green: 69 / 255, blue: 58 / 255, alpha: 1).setFill()
                NSBezierPath(ovalIn: NSRect(x: 13, y: 12, width: 5, height: 5)).fill()
            }
            return true
        }
        image.isTemplate = !recording
        return image
    }
}

/// System Settings › Keyboard › "Press 🌐 key to". Fn hold needs "Do Nothing",
/// otherwise macOS also opens the emoji picker or Apple Dictation.
enum GlobeKey {
    private static let domain = "com.apple.HIToolbox" as CFString
    private static let key = "AppleFnUsageType" as CFString

    /// 0 is "Do Nothing"; a missing value is the macOS default, which is not.
    static var doesNothing: Bool {
        (CFPreferencesCopyAppValue(key, domain) as? Int) == 0
    }

    enum Outcome { case applied, savedNotApplied, failed }

    /// Writes the same preference System Settings writes, then asks macOS to
    /// apply it. Runs off the main thread with deadlines; `done` runs on main.
    /// Only called after the user confirms.
    static func setDoNothing(_ done: @escaping (Outcome) -> Void) {
        DispatchQueue.global(qos: .userInitiated).async {
            let outcome: Outcome
            if !run("/usr/bin/defaults", ["write", "com.apple.HIToolbox", "AppleFnUsageType", "-int", "0"]) {
                outcome = .failed
            } else {
                let activate = "/System/Library/PrivateFrameworks/SystemAdministration.framework/Resources/activateSettings"
                let applied = FileManager.default.isExecutableFile(atPath: activate) && run(activate, ["-u"])
                CFPreferencesAppSynchronize(domain)
                outcome = applied ? .applied : .savedNotApplied
            }
            DispatchQueue.main.async { done(outcome) }
        }
    }

    /// Runs a system tool for at most `timeout` seconds; true on exit status 0.
    private static func run(_ path: String, _ arguments: [String], timeout: TimeInterval = 5) -> Bool {
        let process = Process()
        process.executableURL = URL(fileURLWithPath: path)
        process.arguments = arguments
        process.standardOutput = FileHandle.nullDevice
        process.standardError = FileHandle.nullDevice
        let exited = DispatchSemaphore(value: 0)
        process.terminationHandler = { _ in exited.signal() }
        do { try process.run() } catch { return false }
        if exited.wait(timeout: .now() + timeout) == .timedOut {
            process.terminate()
            _ = exited.wait(timeout: .now() + 1)
            return false
        }
        return process.terminationStatus == 0
    }
}

enum Microphone {
    static var status: AVAuthorizationStatus { AVCaptureDevice.authorizationStatus(for: .audio) }

    static func openSettings() {
        if let url = URL(string: "x-apple.systempreferences:com.apple.preference.security?Privacy_Microphone") {
            NSWorkspace.shared.open(url)
        }
    }
}
