import Darwin
import Foundation

/// The Terminal script that runs Claude sign-in or first-time setup on Murmur's
/// own profile. Murmur cannot own a Terminal process, so the script reports its
/// shell PID, and only runs while an "armed" file exists (quitting disarms it).
public struct AccountScript {
    public let sessionDirectory: String
    public var script: String { file("Claude sign-in.command") }
    public var doneMarker: String { file("account.done") }
    var pidFile: String { file("account.pid") }
    var armedFile: String { file("account.armed") }

    public init(sessionDirectory: String) { self.sessionDirectory = sessionDirectory }

    private func file(_ name: String) -> String { (sessionDirectory as NSString).appendingPathComponent(name) }

    public func write(claude: String, session: ProfileSession, login: Bool) throws {
        let q = ProfileSession.shellQuote
        try Data().write(to: URL(fileURLWithPath: armedFile))
        var lines = ["#!/bin/zsh",
                     "# Murmur: Claude sign-in/setup for Murmur's own profile (your normal Claude login is untouched).",
                     // PID first, then the armed check: Murmur disarms before reading the PID,
                     // so a window that opens after Murmur quit always exits here.
                     "echo $$ > \(q(pidFile))",
                     "[ -e \(q(armedFile)) ] || { echo 'Murmur is not running. You can close this window.'; exit 0; }",
                     // The trap body is itself quoted: the marker path contains "Application Support".
                     "trap \(q("touch " + q(doneMarker))) EXIT",
                     "trap 'exit 130' HUP INT TERM",
                     "for v in ${(k)parameters[(I)(CLAUDE|ANTHROPIC|CODEX|MURMUR)*]}; do unset $v; done"]
        for (key, value) in session.environment.sorted(by: { $0.key < $1.key }) {
            guard let value else { continue }
            if key.hasPrefix("MURMUR_") || key == "VISUAL" || key == "EDITOR" { continue }
            lines.append("export \(key)=\(q(value))")
        }
        lines.append("cd \(q(session.workspace)) || exit 1")
        lines.append("clear")
        if login {
            lines.append("echo 'Signing in to Claude for Murmur…'")
            lines.append("\(q(claude)) auth login")
        } else {
            lines.append("echo 'Complete any Claude prompts (theme, trust), then type /exit.'")
            lines.append(([q(claude)] + session.arguments.map(q)).joined(separator: " "))
        }
        lines.append("echo")
        lines.append("echo 'Done. You can close this window — Murmur will resume.'")
        try Data((lines.joined(separator: "\n") + "\n").utf8).write(to: URL(fileURLWithPath: script))
        chmod(script, 0o700)
    }

    /// The script's shell, only if that PID is still running this very script
    /// (a stale PID reused by another process never matches).
    var runningPid: pid_t? {
        guard let text = try? String(contentsOfFile: pidFile, encoding: .utf8),
              let pid = pid_t(text.trimmingCharacters(in: .whitespacesAndNewlines)), pid > 1,
              let args = AccountScript.arguments(of: pid) else { return nil }
        return args.dropFirst().contains(script) ? pid : nil
    }

    public var isRunning: Bool { runningPid != nil }

    /// Disarms the script, then hangs up its children (Claude) and the script, as
    /// closing its Terminal window would. Bounded; escalates to SIGKILL.
    public func stop(timeout: TimeInterval) {
        try? FileManager.default.removeItem(atPath: armedFile)
        guard let pid = runningPid else { return }
        AccountScript.signalChildren(of: pid, "HUP")
        kill(pid, SIGHUP)
        let deadline = Date().addingTimeInterval(timeout)
        while runningPid == pid && Date() < deadline { usleep(50_000) }
        if runningPid == pid {
            AccountScript.signalChildren(of: pid, "KILL")
            kill(pid, SIGKILL)
        }
    }

    public func removeFiles() {
        for path in [script, pidFile, armedFile, doneMarker] { try? FileManager.default.removeItem(atPath: path) }
    }

    private static func signalChildren(of pid: pid_t, _ signal: String) {
        let pkill = Process()
        pkill.executableURL = URL(fileURLWithPath: "/usr/bin/pkill")
        pkill.arguments = ["-" + signal, "-P", String(pid)]
        pkill.standardOutput = FileHandle.nullDevice
        pkill.standardError = FileHandle.nullDevice
        guard (try? pkill.run()) != nil else { return }
        pkill.waitUntilExit()
    }

    /// argv of a process (KERN_PROCARGS2), or nil if it is gone or not ours.
    static func arguments(of pid: pid_t) -> [String]? {
        var mib: [Int32] = [CTL_KERN, KERN_PROCARGS2, pid]
        var size = 0
        guard sysctl(&mib, 3, nil, &size, nil, 0) == 0, size > MemoryLayout<Int32>.size else { return nil }
        var buffer = [UInt8](repeating: 0, count: size)
        guard sysctl(&mib, 3, &buffer, &size, nil, 0) == 0, size > MemoryLayout<Int32>.size else { return nil }
        let argc = buffer.withUnsafeBytes { Int($0.load(as: Int32.self)) }
        var index = MemoryLayout<Int32>.size
        while index < size && buffer[index] != 0 { index += 1 } // executable path
        while index < size && buffer[index] == 0 { index += 1 } // padding
        var args: [String] = []
        while args.count < argc && index < size {
            let start = index
            while index < size && buffer[index] != 0 { index += 1 }
            args.append(String(decoding: buffer[start..<index], as: UTF8.self))
            index += 1
        }
        return args
    }
}
