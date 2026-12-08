import CryptoKit
import Foundation
import Security

public struct HistoryEntry: Equatable {
    public let time: Date
    public let text: String
}

/// Supplies the symmetric key that encrypts history at rest.
public protocol HistoryKeyStore {
    func loadOrCreateKey() -> SymmetricKey?
    func deleteKey()
}

/// Key kept in the user's login Keychain (macOS equivalent of Windows DPAPI).
public struct KeychainKeyStore: HistoryKeyStore {
    let service: String
    let account = "history-key"

    public init(service: String = "io.github.akshayreddygujjula.murmur") { self.service = service }

    public func loadOrCreateKey() -> SymmetricKey? {
        let query: [String: Any] = [kSecClass as String: kSecClassGenericPassword, kSecAttrService as String: service,
                                    kSecAttrAccount as String: account, kSecReturnData as String: true]
        var item: CFTypeRef?
        let status = SecItemCopyMatching(query as CFDictionary, &item)
        if status == errSecSuccess, let data = item as? Data, data.count == 32 {
            return SymmetricKey(data: data)
        }
        // Only a missing key is replaced. A denied or cancelled Keychain prompt
        // must not delete the existing key (that would lose the saved history).
        guard status == errSecItemNotFound || (status == errSecSuccess && (item as? Data)?.count != 32) else { return nil }
        let key = SymmetricKey(size: .bits256)
        let data = key.withUnsafeBytes { Data($0) }
        let add: [String: Any] = [kSecClass as String: kSecClassGenericPassword, kSecAttrService as String: service,
                                  kSecAttrAccount as String: account, kSecValueData as String: data,
                                  kSecAttrAccessible as String: kSecAttrAccessibleAfterFirstUnlockThisDeviceOnly]
        SecItemDelete([kSecClass as String: kSecClassGenericPassword, kSecAttrService as String: service,
                       kSecAttrAccount as String: account] as CFDictionary)
        return SecItemAdd(add as CFDictionary, nil) == errSecSuccess ? key : nil
    }

    public func deleteKey() {
        SecItemDelete([kSecClass as String: kSecClassGenericPassword, kSecAttrService as String: service,
                       kSecAttrAccount as String: account] as CFDictionary)
    }
}

/// Fixed key for tests.
public struct StaticKeyStore: HistoryKeyStore {
    let key: SymmetricKey
    public init(key: SymmetricKey) { self.key = key }
    public func loadOrCreateKey() -> SymmetricKey? { key }
    public func deleteKey() {}
}

/// Recent transcripts, newest first, encrypted with AES-GCM. Corrupt -> empty, never throws.
///
/// All file reads, writes and deletes run in order on one serial queue, off the
/// caller's thread (a Keychain prompt for the key can take as long as the user
/// does). Nothing is written until the existing file has been read and merged,
/// so a denied or slow Keychain prompt can never overwrite older history.
public final class TranscriptHistory {
    private static let magic = Data("MURH1".utf8)
    private let path: String
    private let keys: HistoryKeyStore
    private let io = DispatchQueue(label: "murmur.history.io")
    private let lock = NSLock()
    // Guarded by lock.
    private var entries: [HistoryEntry] = []
    private var storedLimit: Int
    /// The file on disk (if any) has been merged into entries, or deliberately discarded.
    private var fileMerged = false
    private var clears = 0
    // Touched only on io, so key lookup is single-flight.
    private var cachedKey: SymmetricKey?

    public var limit: Int {
        get { lock.lock(); defer { lock.unlock() }; return storedLimit }
        set {
            lock.lock()
            storedLimit = min(max(newValue, 1), 200)
            let trimmed = entries.count > storedLimit
            if trimmed { entries.removeLast(entries.count - storedLimit) }
            lock.unlock()
            if trimmed { io.async { self.persistOnQueue() } }
        }
    }

    /// With `loadNow: false`, call loadInBackground() so a Keychain prompt never blocks launch.
    public init(path: String, limit: Int, keys: HistoryKeyStore = KeychainKeyStore(), loadNow: Bool = true) {
        self.path = path
        self.keys = keys
        storedLimit = min(max(limit, 1), 200)
        if loadNow { io.sync { mergeFileOnQueue() } }
    }

    public var isLoaded: Bool {
        lock.lock(); defer { lock.unlock() }
        return fileMerged
    }

    public var items: [HistoryEntry] {
        lock.lock(); defer { lock.unlock() }
        return entries
    }

    /// Reads stored history in the background, merging takes added meanwhile, then
    /// calls `done` on the main queue. If the key is unavailable (prompt denied),
    /// the next save retries the read before writing anything.
    public func loadInBackground(_ done: @escaping () -> Void = {}) {
        io.async {
            self.mergeFileOnQueue()
            DispatchQueue.main.async(execute: done)
        }
    }

    public func add(_ text: String) {
        guard !text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return }
        lock.lock()
        entries.insert(HistoryEntry(time: Date(), text: text), at: 0)
        if entries.count > storedLimit { entries.removeLast(entries.count - storedLimit) }
        lock.unlock()
        io.async { self.persistOnQueue() }
    }

    /// Forgets every transcript. The file is gone from disk when this returns, even
    /// while a Keychain prompt holds up a save: writes happen under the same lock
    /// and re-read the entries, so a save that resumes later cannot restore them.
    public func clear() {
        lock.lock()
        entries.removeAll()
        clears += 1
        fileMerged = true // the old file is discarded, never merged back
        try? FileManager.default.removeItem(atPath: path)
        lock.unlock()
    }

    public static func deleteFile(path: String) { try? FileManager.default.removeItem(atPath: path) }

    /// Waits for queued reads and writes (tests).
    func flush() { io.sync {} }

    // MARK: - io queue only

    /// A denied lookup is not cached, so the next save asks again.
    private func key() -> SymmetricKey? {
        if let cachedKey { return cachedKey }
        cachedKey = keys.loadOrCreateKey()
        return cachedKey
    }

    private func mergeFileOnQueue() {
        lock.lock()
        let skip = fileMerged
        let clearsAtStart = clears
        lock.unlock()
        if skip { return }
        var stored: [HistoryEntry] = []
        if let data = FileManager.default.contents(atPath: path) {
            guard data.count > TranscriptHistory.magic.count, data.prefix(TranscriptHistory.magic.count) == TranscriptHistory.magic else {
                return markMerged([], clearsAtStart) // corrupt: start empty
            }
            guard let key = key() else { return } // key unavailable: stay unmerged, write nothing
            stored = TranscriptHistory.decode(data.dropFirst(TranscriptHistory.magic.count), key: key)
        }
        markMerged(stored, clearsAtStart)
    }

    private func markMerged(_ stored: [HistoryEntry], _ clearsAtStart: Int) {
        lock.lock()
        if clears == clearsAtStart && !fileMerged {
            entries = Array((entries + stored).prefix(storedLimit))
            fileMerged = true
        }
        lock.unlock()
    }

    private static func decode(_ sealed: Data, key: SymmetricKey) -> [HistoryEntry] {
        guard let box = try? AES.GCM.SealedBox(combined: sealed),
              let plain = try? AES.GCM.open(box, using: key),
              let list = try? JSONSerialization.jsonObject(with: plain) as? [[String: Any]] else { return [] }
        return list.compactMap { item in
            guard let t = item["t"] as? Double, let text = item["x"] as? String else { return nil }
            return HistoryEntry(time: Date(timeIntervalSince1970: t), text: text)
        }
    }

    private func persistOnQueue() {
        // The key may need a Keychain prompt, so get it before taking the lock, and
        // before merging: one answer then covers both reading old history and writing.
        guard let key = key() else { return }
        mergeFileOnQueue()
        // Snapshot and write under the lock so clear() (which deletes under the
        // same lock) is never undone by a write that started before it.
        lock.lock()
        defer { lock.unlock() }
        guard fileMerged else { return }
        if entries.isEmpty {
            try? FileManager.default.removeItem(atPath: path)
            return
        }
        let list = entries.map { ["t": $0.time.timeIntervalSince1970, "x": $0.text] as [String: Any] }
        guard let plain = try? JSONSerialization.data(withJSONObject: list),
              let sealed = try? AES.GCM.seal(plain, using: key).combined else { return }
        var out = TranscriptHistory.magic
        out.append(sealed)
        try? out.write(to: URL(fileURLWithPath: path), options: [.atomic])
        chmod(path, 0o600)
    }
}
