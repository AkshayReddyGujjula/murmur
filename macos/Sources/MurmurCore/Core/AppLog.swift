import Foundation

/// Thread-safe line log, rolled to <name>.old.log beyond 512 KiB. Never logs transcript text.
public final class AppLog {
    private let path: String
    private let lock = NSLock()
    private let formatter: ISO8601DateFormatter = {
        let f = ISO8601DateFormatter()
        f.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        return f
    }()

    public init(path: String) { self.path = path }

    public func info(_ message: String) { write("INFO", message) }
    public func error(_ message: String, _ error: Error? = nil) {
        write("ERROR", error.map { "\(message) \(String(describing: $0))" } ?? message)
    }

    private func write(_ level: String, _ message: String) {
        let flat = message.replacingOccurrences(of: "\r", with: " ").replacingOccurrences(of: "\n", with: " ")
        let line = "\(formatter.string(from: Date())) \(level) \(flat)\n"
        lock.lock()
        defer { lock.unlock() }
        let fm = FileManager.default
        if let size = (try? fm.attributesOfItem(atPath: path))?[.size] as? Int, size > 512 * 1024 {
            let old = (path as NSString).deletingPathExtension + ".old.log"
            try? fm.removeItem(atPath: old)
            try? fm.moveItem(atPath: path, toPath: old)
        }
        if !fm.fileExists(atPath: path) { fm.createFile(atPath: path, contents: nil, attributes: [.posixPermissions: 0o600]) }
        guard let handle = FileHandle(forWritingAtPath: path) else { return }
        handle.seekToEndOfFile()
        handle.write(Data(line.utf8))
        try? handle.close()
    }
}
