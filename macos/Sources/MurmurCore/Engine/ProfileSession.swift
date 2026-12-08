import Foundation

/// One owned Claude profile session; faked in tests.
public protocol EngineSession: AnyObject {
    var workspace: String { get }
    var exportPath: String { get }
    var arguments: [String] { get }
    /// Child-only overrides; nil removes an inherited variable. Includes MURMUR_CLEAR_PROMPT=1.
    var environment: [String: String?] { get }
    func dispose()
}

public enum ProfileError: Error, CustomStringConvertible {
    case notOwned(String)
    case link(String)
    case badMarker

    public var description: String {
        switch self {
        case .notOwned: return "Existing data directory has no Murmur ownership marker; refusing to use it."
        case .link: return "A Murmur data path contains a symbolic link; refusing to use it."
        case .badMarker: return "Invalid Murmur ownership marker."
        }
    }
}

/// Murmur's own Claude profile (CLAUDE_CONFIG_DIR), a stable workspace and a
/// fresh per-launch session folder (settings, temp files, handoff). The user's existing Claude profile is never read, copied or used.
public final class ProfileSession: EngineSession {
    static let ownerMarker = "Murmur profile v1"
    static let profileFiles = [".claude.json", ".credentials.json", "settings.json", "settings.local.json"]

    public let root: String
    public let profileDirectory: String
    public let sessionDirectory: String
    public let workspace: String
    public let exportPath: String
    public let arguments: [String]
    public let environment: [String: String?]
    private var disposed = false

    /// - Parameters:
    ///   - root: owned data root, e.g. ~/Library/Application Support/Murmur/claude
    ///   - exportCommand: absolute path of the Murmur binary used as VISUAL/EDITOR
    public init(root: String, exportCommand: String, baseEnvironment: [String: String] = ProcessInfo.processInfo.environment) throws {
        let fm = FileManager.default
        let root = (root as NSString).standardizingPath
        try ProfileSession.validateOwnedRoot(root)
        if !fm.fileExists(atPath: root) { try ProfileSession.createOwnedRoot(root) }
        try ProfileSession.validateOwnedRoot(root)
        // Everything below lives inside the root; never create it unmarked.
        guard fm.fileExists(atPath: (root as NSString).appendingPathComponent(".murmur-owned-root")) else {
            throw ProfileError.notOwned(root)
        }

        self.root = root
        profileDirectory = ProfileSession.profileDirectory(root: root)
        let sessions = (root as NSString).appendingPathComponent("sessions")
        sessionDirectory = (sessions as NSString).appendingPathComponent(UUID().uuidString.replacingOccurrences(of: "-", with: "").lowercased())
        // One stable workspace: Claude's folder-trust answer persists across launches,
        // so first-time setup is needed once. Per-launch files live in sessionDirectory.
        workspace = (root as NSString).appendingPathComponent("workspace")
        exportPath = (sessionDirectory as NSString).appendingPathComponent("handoff.txt")
        try ProfileSession.rejectLinks(profileDirectory)
        try ProfileSession.rejectLinks(workspace)
        let profileIsNew = !fm.fileExists(atPath: profileDirectory)
        try ProfileSession.rejectLinkedProfileFiles(profileDirectory)
        try fm.createDirectory(atPath: profileDirectory, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        try fm.createDirectory(atPath: workspace, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        try fm.createDirectory(atPath: sessionDirectory, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        if profileIsNew { ProfileSession.seedNewProfile(profileDirectory, trusted: workspace) }

        let settings = (sessionDirectory as NSString).appendingPathComponent("settings.json")
        let mcp = (sessionDirectory as NSString).appendingPathComponent("mcp.json")
        try Data(#"{"voice":{"enabled":true,"mode":"hold","autoSubmit":false},"language":"en","editorMode":"normal"}"#.utf8)
            .write(to: URL(fileURLWithPath: settings))
        try Data(#"{"mcpServers":{}}"#.utf8).write(to: URL(fileURLWithPath: mcp))

        arguments = ["--safe-mode", "--setting-sources", "", "--settings", settings,
                     "--strict-mcp-config", "--mcp-config", mcp, "--tools", "",
                     "--session-id", UUID().uuidString.lowercased()]
        environment = ProfileSession.environmentForChild(profile: profileDirectory, session: sessionDirectory,
                                                         export: exportPath, exportCommand: exportCommand,
                                                         base: baseEnvironment)
    }

    static func environmentForChild(profile: String, session: String, export: String, exportCommand: String,
                                    base: [String: String]) -> [String: String?] {
        var overrides: [String: String?] = [:]
        for name in base.keys {
            let upper = name.uppercased()
            if ["CLAUDE", "ANTHROPIC", "CODEX", "MURMUR"].contains(where: { upper.hasPrefix($0) }) {
                overrides[name] = .some(nil)
            }
        }
        overrides["CLAUDE_CONFIG_DIR"] = profile
        overrides["CLAUDE_CODE_TMPDIR"] = session
        overrides["TMPDIR"] = session + "/"
        overrides["DISABLE_AUTOUPDATER"] = "1"
        overrides["CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC"] = "1"
        overrides["MURMUR_SESSION_DIRECTORY"] = session
        overrides["MURMUR_HANDOFF_PATH"] = export
        overrides["MURMUR_CLEAR_PROMPT"] = "1"
        let visual = shellQuote(exportCommand) + " --export-prompt"
        overrides["VISUAL"] = visual
        overrides["EDITOR"] = visual
        overrides["TERM"] = "xterm-256color"
        overrides["COLORTERM"] = .some(nil)
        overrides["LANG"] = base["LANG"] ?? "en_US.UTF-8"
        // A GUI app launched by launchd has a minimal PATH; Claude spawns helpers.
        let path = base["PATH"] ?? ""
        let extras = ["/opt/homebrew/bin", "/usr/local/bin", "/usr/bin", "/bin", "/usr/sbin", "/sbin",
                      (NSHomeDirectory() as NSString).appendingPathComponent(".local/bin")]
        var parts = path.split(separator: ":").map(String.init)
        for extra in extras where !parts.contains(extra) { parts.append(extra) }
        overrides["PATH"] = parts.joined(separator: ":")
        return overrides
    }

    /// A brand-new owned profile skips Claude's theme picker and folder-trust prompt
    /// for Murmur's own empty workspace (safe mode, no tools), so a new user only has
    /// to sign in. An existing profile is never modified.
    /// Same checks as init, without creating anything: the profile directory of
    /// an existing owned root, or nil when Murmur has not created it yet.
    public static func existingProfile(root: String) throws -> String? {
        let fm = FileManager.default
        let root = (root as NSString).standardizingPath
        try validateOwnedRoot(root)
        let profile = profileDirectory(root: root)
        try rejectLinks(profile)
        guard fm.fileExists(atPath: root), fm.fileExists(atPath: profile) else { return nil }
        try rejectLinkedProfileFiles(profile)
        return profile
    }

    /// Builds the root beside its final path and renames it into place, so it never
    /// exists without its marker (a concurrent sign-in check would refuse it).
    static func createOwnedRoot(_ root: String) throws {
        let fm = FileManager.default
        let parent = (root as NSString).deletingLastPathComponent
        try fm.createDirectory(atPath: parent, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        let staging = root + ".new-" + UUID().uuidString
        try fm.createDirectory(atPath: staging, withIntermediateDirectories: false, attributes: [.posixPermissions: 0o700])
        defer { try? fm.removeItem(atPath: staging) }
        let marker = (staging as NSString).appendingPathComponent(".murmur-owned-root")
        try Data((ownerMarker + "\n").utf8).write(to: URL(fileURLWithPath: marker), options: .withoutOverwriting)
        if rename(staging, root) != 0 {
            let error = errno
            // Losing a race to another Murmur is fine (the root is validated next).
            guard fm.fileExists(atPath: root) else { throw POSIXError(POSIXErrorCode(rawValue: error) ?? .EIO) }
        }
    }

    /// An existing root must carry Murmur's ownership marker; no links on the path.
    static func validateOwnedRoot(_ root: String) throws {
        let fm = FileManager.default
        try rejectLinks(root)
        let marker = (root as NSString).appendingPathComponent(".murmur-owned-root")
        if fm.fileExists(atPath: root) && !fm.fileExists(atPath: marker) { throw ProfileError.notOwned(root) }
        if fm.fileExists(atPath: marker) {
            try rejectLinks(marker)
            let data = (try? Data(contentsOf: URL(fileURLWithPath: marker))) ?? Data()
            guard data.count <= 128, String(decoding: data, as: UTF8.self).split(separator: "\n").first.map(String.init) == ownerMarker else {
                throw ProfileError.badMarker
            }
        }
    }

    /// Linked config or credential files could point Claude at another profile.
    static func rejectLinkedProfileFiles(_ profile: String) throws {
        for name in profileFiles {
            var info = stat()
            let file = (profile as NSString).appendingPathComponent(name)
            if lstat(file, &info) == 0 && (info.st_mode & S_IFMT) == S_IFLNK { throw ProfileError.link(file) }
        }
    }

    /// Murmur's CLAUDE_CONFIG_DIR under an owned data root.
    public static func profileDirectory(root: String) -> String {
        ((root as NSString).standardizingPath as NSString).appendingPathComponent("profile")
    }

    static func seedNewProfile(_ profileDirectory: String, trusted workspace: String) {
        let config = (profileDirectory as NSString).appendingPathComponent(".claude.json")
        // Claude keys trust by the canonical cwd (e.g. /private/var, not /var).
        let canonical = realpath(workspace, nil).map { resolved in defer { free(resolved) }; return String(cString: resolved) } ?? workspace
        let seed: [String: Any] = ["hasCompletedOnboarding": true, "theme": "dark",
                                   "projects": [canonical: ["hasTrustDialogAccepted": true]]]
        guard let data = try? JSONSerialization.data(withJSONObject: seed, options: [.withoutEscapingSlashes]) else { return }
        // withoutOverwriting fails if it exists, including a concurrent launch: Claude owns it from here.
        try? data.write(to: URL(fileURLWithPath: config), options: .withoutOverwriting)
    }

    public static func shellQuote(_ value: String) -> String {
        if !value.isEmpty && value.allSatisfy({ $0.isLetter || $0.isNumber || "/._-+@%".contains($0) }) { return value }
        return "'" + value.replacingOccurrences(of: "'", with: "'\\''") + "'"
    }

    /// Fails if any existing component of the path is a symbolic link.
    static func rejectLinks(_ path: String) throws {
        var current = (path as NSString).standardizingPath
        while current != "/" && !current.isEmpty {
            var info = stat()
            if lstat(current, &info) == 0 && (info.st_mode & S_IFMT) == S_IFLNK {
                // /var, /tmp and /etc are system links on macOS; allow those roots only.
                if !["/var", "/tmp", "/etc"].contains(current) { throw ProfileError.link(current) }
            }
            current = (current as NSString).deletingLastPathComponent
        }
    }

    /// Removes only the exact files this session created; preserves the profile (auth).
    public func dispose() {
        if disposed { return }
        disposed = true
        let fm = FileManager.default
        guard (try? ProfileSession.rejectLinks(sessionDirectory)) != nil else { return }
        for name in ["handoff.txt", "settings.json", "mcp.json"] {
            try? fm.removeItem(atPath: (sessionDirectory as NSString).appendingPathComponent(name))
        }
        rmdir(sessionDirectory)
    }

    /// Deletes stale handoff files left by a crash in old session folders.
    public static func pruneStaleHandoffs(root: String) {
        let fm = FileManager.default
        let sessions = (root as NSString).appendingPathComponent("sessions")
        guard fm.fileExists(atPath: (root as NSString).appendingPathComponent(".murmur-owned-root")),
              (try? rejectLinks(sessions)) != nil,
              let entries = try? fm.contentsOfDirectory(atPath: sessions) else { return }
        for entry in entries {
            let dir = (sessions as NSString).appendingPathComponent(entry)
            var info = stat()
            guard lstat(dir, &info) == 0, (info.st_mode & S_IFMT) == S_IFDIR else { continue }
            for file in (try? fm.contentsOfDirectory(atPath: dir)) ?? [] where file == "handoff.txt" || (file.hasPrefix("handoff.txt") && file.hasSuffix(".staging")) {
                try? fm.removeItem(atPath: (dir as NSString).appendingPathComponent(file))
            }
        }
    }
}
