import Foundation

/// Asks Claude Code whether Murmur's own profile is signed in
/// (`claude auth status`). The composer appears even when signed out, so the
/// screen alone cannot tell. Only `loggedIn` is read; the output is never logged.
public enum ClaudeAuth {
    /// true/false from the status JSON; nil when the output is not recognised.
    public static func parseLoggedIn(_ output: Data) -> Bool? {
        guard let object = try? JSONSerialization.jsonObject(with: output) as? [String: Any] else { return nil }
        return object["loggedIn"] as? Bool
    }

    /// Environment for the status check: Murmur's profile only, with inherited
    /// Claude/Anthropic credentials removed.
    public static func environment(profileDirectory: String, base: [String: String] = ProcessInfo.processInfo.environment) -> [String: String] {
        var env = base.filter { key, _ in
            let upper = key.uppercased()
            return !["CLAUDE", "ANTHROPIC", "CODEX", "MURMUR"].contains { upper.hasPrefix($0) }
        }
        env["CLAUDE_CONFIG_DIR"] = profileDirectory
        env["DISABLE_AUTOUPDATER"] = "1"
        env["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"] = "1"
        return env
    }

    /// Runs the check off the main thread and calls back on the main queue.
    /// The data root gets the same ownership and link checks as the engine's
    /// session (nil when they fail). A profile Murmur has not created yet is
    /// reported signed out without launching Claude, which would otherwise
    /// create it outside those checks.
    public static func check(claude: String, root: String, timeout: TimeInterval = 10,
                             completion: @escaping (Bool?) -> Void) {
        DispatchQueue.global(qos: .utility).async {
            let result: Bool?
            do {
                if let profile = try ProfileSession.existingProfile(root: root) {
                    result = run(claude: claude, profileDirectory: profile, timeout: timeout)
                } else {
                    result = false
                }
            } catch {
                result = nil
            }
            DispatchQueue.main.async { completion(result) }
        }
    }

    static func run(claude: String, profileDirectory: String, timeout: TimeInterval) -> Bool? {
        let process = Process()
        process.executableURL = URL(fileURLWithPath: claude)
        process.arguments = ["auth", "status"]
        process.environment = environment(profileDirectory: profileDirectory)
        process.currentDirectoryURL = URL(fileURLWithPath: profileDirectory)
        let pipe = Pipe()
        process.standardOutput = pipe
        process.standardError = FileHandle.nullDevice
        process.standardInput = FileHandle.nullDevice

        // Output is collected by a dispatch handler, so nothing blocks on a pipe
        // a descendant might keep open; the result is parsed from what arrived.
        let lock = NSLock()
        var output = Data()
        let reader = pipe.fileHandleForReading
        reader.readabilityHandler = { handle in
            let chunk = handle.availableData
            lock.lock()
            if output.count < 65_536 { output.append(chunk) }
            lock.unlock()
        }
        let exited = DispatchSemaphore(value: 0)
        process.terminationHandler = { _ in exited.signal() }
        do { try process.run() } catch {
            reader.readabilityHandler = nil
            return nil
        }

        var timedOut = false
        if exited.wait(timeout: .now() + timeout) == .timedOut {
            timedOut = true
            process.terminate()
            if exited.wait(timeout: .now() + 1) == .timedOut {
                kill(process.processIdentifier, SIGKILL)
                _ = exited.wait(timeout: .now() + 1)
            }
        }
        // Let the last chunk arrive, then stop reading for good.
        let settle = Date().addingTimeInterval(0.3)
        while Date() < settle {
            lock.lock(); let done = parseLoggedIn(output) != nil; lock.unlock()
            if done { break }
            usleep(20_000)
        }
        reader.readabilityHandler = nil
        try? reader.close()
        if timedOut { return nil }
        lock.lock(); defer { lock.unlock() }
        return parseLoggedIn(output)
    }
}
