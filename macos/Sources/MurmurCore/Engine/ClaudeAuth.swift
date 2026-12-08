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
    /// A profile that does not exist yet is reported as signed out without
    /// launching Claude (which would otherwise create it outside Murmur's checks).
    public static func check(claude: String, profileDirectory: String, timeout: TimeInterval = 10,
                             completion: @escaping (Bool?) -> Void) {
        DispatchQueue.global(qos: .utility).async {
            let result = run(claude: claude, profileDirectory: profileDirectory, timeout: timeout)
            DispatchQueue.main.async { completion(result) }
        }
    }

    private static func run(claude: String, profileDirectory: String, timeout: TimeInterval) -> Bool? {
        var isDir: ObjCBool = false
        guard FileManager.default.fileExists(atPath: profileDirectory, isDirectory: &isDir), isDir.boolValue else { return false }
        let process = Process()
        process.executableURL = URL(fileURLWithPath: claude)
        process.arguments = ["auth", "status"]
        process.environment = environment(profileDirectory: profileDirectory)
        process.currentDirectoryURL = URL(fileURLWithPath: profileDirectory)
        let pipe = Pipe()
        process.standardOutput = pipe
        process.standardError = FileHandle.nullDevice
        process.standardInput = FileHandle.nullDevice
        do { try process.run() } catch { return nil }
        // Read concurrently so a full pipe can never stall the child.
        var output = Data()
        let reader = DispatchQueue(label: "murmur.auth.read")
        let group = DispatchGroup()
        group.enter()
        reader.async {
            output = pipe.fileHandleForReading.readDataToEndOfFile()
            group.leave()
        }
        let deadline = Date().addingTimeInterval(timeout)
        while process.isRunning && Date() < deadline { usleep(50_000) }
        if process.isRunning {
            process.terminate()
            return nil
        }
        _ = group.wait(timeout: .now() + 1)
        return parseLoggedIn(output)
    }
}
