import Darwin
import Foundation

/// Copies Claude's unsent prompt file (handed to us as VISUAL on Ctrl+G) to the
/// handoff path inside the owned session directory. Byte-preserving; never
/// edits or deletes the source; never logs transcript content.
///
/// Status: 0 success, nonzero failure.
///   10/11/12  prompt/session/destination path not absolute or malformed
///   13        session directory missing
///   14        prompt or destination escapes the session
///   15        source and destination are identical
///   16        symbolic link inside the session chain
///   17        destination already exists / publish conflict
///   18        source open or read failed
///   19        input larger than 1 MiB
///   20        input is not strict UTF-8
///   21        staging write or publish failure
public enum PromptHandoff {
    public static let maxInputBytes = 1_048_576

    public static func export(promptPath: String?, sessionDirectory: String?, destination: String?) -> Int32 {
        guard let prompt = canonical(promptPath) else { return 10 }
        guard let sessionRaw = canonical(sessionDirectory) else { return 11 }
        guard let dest = canonical(destination) else { return 12 }

        var isDir: ObjCBool = false
        guard FileManager.default.fileExists(atPath: sessionRaw, isDirectory: &isDir), isDir.boolValue else { return 13 }
        // Resolve system links like /var -> /private/var on the session root only;
        // apply the same prefix mapping to the other two paths.
        let session = realpathString(sessionRaw) ?? sessionRaw
        let promptFull = remap(prompt, from: sessionRaw, to: session)
        let destFull = remap(dest, from: sessionRaw, to: session)

        guard isStrictlyInside(promptFull, session), isStrictlyInside(destFull, session) else { return 14 }
        if promptFull == destFull { return 15 }
        if chainHasLink(session: session, path: promptFull) || chainHasLink(session: session, path: destFull) { return 16 }

        var st = stat()
        if lstat(destFull, &st) == 0 { return 17 }

        // Read with a hard cap, refusing to follow a final symlink.
        let fd = open(promptFull, O_RDONLY | O_NOFOLLOW)
        if fd < 0 { return 18 }
        defer { close(fd) }
        if fstat(fd, &st) != 0 { return 18 }
        if st.st_size < 0 || st.st_size > maxInputBytes { return 19 }
        var raw = [UInt8](repeating: 0, count: Int(st.st_size))
        var offset = 0
        while offset < raw.count {
            let n = raw[offset...].withUnsafeMutableBytes { read(fd, $0.baseAddress, $0.count) }
            if n <= 0 { break }
            offset += n
        }
        if offset < raw.count { return 18 }
        var extra: UInt8 = 0
        if read(fd, &extra, 1) > 0 { return 19 }

        if String(validatingUTF8Bytes: raw) == nil { return 20 }

        // Stage a unique sibling with O_EXCL, then publish with a non-overwriting rename.
        let staging = destFull + "." + UUID().uuidString.lowercased() + ".staging"
        let out = open(staging, O_WRONLY | O_CREAT | O_EXCL | O_NOFOLLOW, 0o600)
        if out < 0 { return 21 }
        var written = 0
        var ok = true
        while written < raw.count {
            let n = raw[written...].withUnsafeBytes { write(out, $0.baseAddress, $0.count) }
            if n <= 0 { ok = false; break }
            written += n
        }
        if ok && fsync(out) != 0 { ok = false }
        close(out)
        if !ok {
            unlink(staging)
            return 21
        }
        if renamex_np(staging, destFull, UInt32(RENAME_EXCL)) != 0 {
            let conflict = errno == EEXIST
            unlink(staging)
            return conflict ? 17 : 21
        }
        return 0
    }

    /// Entry point for `Murmur --export-prompt <file>`, run by Claude as VISUAL.
    public static func runExportCommand(promptPath: String, environment: [String: String] = ProcessInfo.processInfo.environment) -> Int32 {
        let code = export(promptPath: promptPath,
                          sessionDirectory: environment["MURMUR_SESSION_DIRECTORY"],
                          destination: environment["MURMUR_HANDOFF_PATH"])
        if code == 0 && environment["MURMUR_CLEAR_PROMPT"] == "1" {
            // Empty the prompt so the composer is clean for the next take.
            let fd = open(promptPath, O_WRONLY | O_TRUNC | O_NOFOLLOW)
            if fd >= 0 { close(fd) }
        }
        return code
    }

    // MARK: - Helpers

    static func canonical(_ path: String?) -> String? {
        guard let path, path.hasPrefix("/"), !path.contains("\0") else { return nil }
        let parts = path.split(separator: "/", omittingEmptySubsequences: true)
        if parts.contains(where: { $0 == ".." }) { return nil }
        let clean = "/" + parts.filter { $0 != "." }.joined(separator: "/")
        return clean
    }

    static func isStrictlyInside(_ path: String, _ root: String) -> Bool {
        let prefix = root.hasSuffix("/") ? root : root + "/"
        return path.hasPrefix(prefix) && path.count > prefix.count
    }

    private static func remap(_ path: String, from: String, to: String) -> String {
        if from == to { return path }
        let prefix = from.hasSuffix("/") ? from : from + "/"
        guard path.hasPrefix(prefix) else {
            // The prompt may already be expressed via the resolved root.
            return path
        }
        return to + "/" + path.dropFirst(prefix.count)
    }

    private static func realpathString(_ path: String) -> String? {
        guard let resolved = realpath(path, nil) else { return nil }
        defer { free(resolved) }
        return String(cString: resolved)
    }

    /// True if any existing component between the session root and the path's
    /// parent (inclusive of the final component when it exists) is a symlink.
    private static func chainHasLink(session: String, path: String) -> Bool {
        var current = path
        while current.count > session.count {
            var st = stat()
            if lstat(current, &st) == 0 && (st.st_mode & S_IFMT) == S_IFLNK { return true }
            current = (current as NSString).deletingLastPathComponent
        }
        return false
    }
}

extension String {
    /// Strict UTF-8 decode; nil on any invalid sequence.
    init?(validatingUTF8Bytes bytes: [UInt8]) {
        var iterator = bytes.makeIterator()
        var decoder = UTF8()
        var scalars = String.UnicodeScalarView()
        loop: while true {
            switch decoder.decode(&iterator) {
            case .scalarValue(let s): scalars.append(s)
            case .emptyInput: break loop
            case .error: return nil
            }
        }
        self = String(scalars)
    }
}
