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
public final class TranscriptHistory {
    private static let magic = Data("MURH1".utf8)
    private let path: String
    private let keys: HistoryKeyStore
    private var entries: [HistoryEntry] = []
    private let lock = NSLock()
    /// False until the stored file has been read; nothing is written before
    /// then, so an early add can never overwrite older history.
    private var loaded = false
    private var clears = 0
    private var cachedKey: SymmetricKey?

    public var limit: Int {
        didSet {
            limit = min(max(limit, 1), 200)
            lock.lock()
            let trimmed = entries.count > limit
            if trimmed { entries.removeLast(entries.count - limit) }
            lock.unlock()
            if trimmed { persist() }
        }
    }

    /// With `loadNow: false`, call loadInBackground(): reading the key may show
    /// a Keychain prompt (e.g. after an ad-hoc rebuild) that must not block launch.
    public init(path: String, limit: Int, keys: HistoryKeyStore = KeychainKeyStore(), loadNow: Bool = true) {
        self.path = path
        self.keys = keys
        self.limit = min(max(limit, 1), 200)
        if loadNow {
            entries = load()
            loaded = true
        }
    }

    public var isLoaded: Bool {
        lock.lock(); defer { lock.unlock() }
        return loaded
    }

    /// Reads stored history off the calling thread, merging any takes added
    /// meanwhile (newest first), then calls `done` on the main queue.
    public func loadInBackground(_ done: @escaping () -> Void = {}) {
        lock.lock()
        let clearsAtStart = clears
        lock.unlock()
        DispatchQueue.global(qos: .utility).async {
            let stored = self.load()
            self.lock.lock()
            let pending = self.entries
            self.entries = Array((pending + (self.clears == clearsAtStart ? stored : [])).prefix(self.limit))
            self.loaded = true
            self.lock.unlock()
            if !pending.isEmpty { self.persist() }
            DispatchQueue.main.async(execute: done)
        }
    }

    public var items: [HistoryEntry] {
        lock.lock(); defer { lock.unlock() }
        return entries
    }

    public func add(_ text: String) {
        guard !text.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return }
        lock.lock()
        entries.insert(HistoryEntry(time: Date(), text: text), at: 0)
        if entries.count > limit { entries.removeLast(entries.count - limit) }
        lock.unlock()
        persist()
    }

    public func clear() {
        lock.lock()
        entries.removeAll()
        clears += 1
        lock.unlock()
        try? FileManager.default.removeItem(atPath: path)
    }

    public static func deleteFile(path: String) { try? FileManager.default.removeItem(atPath: path) }

    private func load() -> [HistoryEntry] {
        guard let data = FileManager.default.contents(atPath: path), data.count > TranscriptHistory.magic.count,
              data.prefix(TranscriptHistory.magic.count) == TranscriptHistory.magic,
              let key = key(),
              let box = try? AES.GCM.SealedBox(combined: data.dropFirst(TranscriptHistory.magic.count)),
              let plain = try? AES.GCM.open(box, using: key),
              let list = try? JSONSerialization.jsonObject(with: plain) as? [[String: Any]] else { return [] }
        var result: [HistoryEntry] = []
        for item in list {
            guard let t = item["t"] as? Double, let text = item["x"] as? String else { continue }
            result.append(HistoryEntry(time: Date(timeIntervalSince1970: t), text: text))
        }
        return Array(result.prefix(limit))
    }

    private func key() -> SymmetricKey? {
        lock.lock()
        if let cachedKey { lock.unlock(); return cachedKey }
        lock.unlock()
        let found = keys.loadOrCreateKey()
        lock.lock()
        if cachedKey == nil { cachedKey = found }
        lock.unlock()
        return found
    }

    private func persist() {
        lock.lock()
        let ready = loaded
        lock.unlock()
        guard ready else { return }
        let snapshot = items
        let list = snapshot.map { ["t": $0.time.timeIntervalSince1970, "x": $0.text] as [String: Any] }
        guard let plain = try? JSONSerialization.data(withJSONObject: list),
              let key = key(),
              let sealed = try? AES.GCM.seal(plain, using: key).combined else { return }
        var out = TranscriptHistory.magic
        out.append(sealed)
        let url = URL(fileURLWithPath: path)
        try? out.write(to: url, options: [.atomic])
        chmod(path, 0o600)
    }
}
