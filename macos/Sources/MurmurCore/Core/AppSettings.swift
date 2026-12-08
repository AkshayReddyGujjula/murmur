import Foundation

public enum HotkeyChoice: String, CaseIterable {
    case optionSpace = "OptionSpace"
    case ctrlSpace = "CtrlSpace"
    case ctrlOptionSpace = "CtrlOptionSpace"
    case cmdShiftSpace = "CmdShiftSpace"
    /// Push-to-talk: hold Fn/Globe to record, release to finish.
    case fnHold = "FnHold"

    public var label: String {
        switch self {
        case .optionSpace: return "⌥ Space"
        case .ctrlSpace: return "⌃ Space"
        case .ctrlOptionSpace: return "⌃⌥ Space"
        case .cmdShiftSpace: return "⇧⌘ Space"
        case .fnHold: return "Hold Fn / 🌐"
        }
    }

    public var isHold: Bool { self == .fnHold }
}

public enum EngineMode: String, CaseIterable { case alwaysReady = "AlwaysReady", unloadWhenIdle = "UnloadWhenIdle", onDemand = "OnDemand" }
public enum OverlayPlacement: String, CaseIterable { case bottomCenter = "BottomCenter", topCenter = "TopCenter" }
public enum PasteDestination: String, CaseIterable { case currentWindow = "CurrentWindow", originalWindow = "OriginalWindow" }

/// key=value settings file. Missing, corrupt or unknown keys fall back to defaults; never throws on load.
public struct AppSettings: Equatable {
    public var hotkey = HotkeyChoice.fnHold
    public var engine = EngineMode.alwaysReady
    public var idleUnloadMinutes = 15 { didSet { idleUnloadMinutes = min(max(idleUnloadMinutes, 1), 240) } }
    public var placement = OverlayPlacement.bottomCenter
    public var keepHistory = true
    public var historyLimit = 25 { didSet { historyLimit = min(max(historyLimit, 1), 200) } }
    public var autoPaste = false
    public var pasteInto = PasteDestination.currentWindow
    public var escapeCancels = true
    /// The first-run sign-in window has been opened once; never opened again automatically.
    public var signInOffered = false

    public init() {}

    public static func load(path: String) -> AppSettings {
        var result = AppSettings()
        guard let data = FileManager.default.contents(atPath: path), data.count <= 65_536 else { return result }
        let text = String(decoding: data, as: UTF8.self)
        for raw in text.components(separatedBy: .newlines) {
            let line = raw.trimmingCharacters(in: .whitespaces)
            guard !line.isEmpty, !line.hasPrefix("#"), !line.hasPrefix(";"), let eq = line.firstIndex(of: "=") else { continue }
            let key = line[..<eq].trimmingCharacters(in: .whitespaces).lowercased()
            let value = line[line.index(after: eq)...].trimmingCharacters(in: .whitespaces)
            switch key {
            case "hotkey": if let v = enumValue(HotkeyChoice.self, value) { result.hotkey = v }
            case "engine": if let v = enumValue(EngineMode.self, value) { result.engine = v }
            case "idleunloadminutes": if let v = Int(value) { result.idleUnloadMinutes = v }
            case "placement": if let v = enumValue(OverlayPlacement.self, value) { result.placement = v }
            case "keephistory": if let v = bool(value) { result.keepHistory = v }
            case "historylimit": if let v = Int(value) { result.historyLimit = v }
            case "autopaste": if let v = bool(value) { result.autoPaste = v }
            case "pasteinto": if let v = enumValue(PasteDestination.self, value) { result.pasteInto = v }
            case "escapecancels": if let v = bool(value) { result.escapeCancels = v }
            case "signinoffered": if let v = bool(value) { result.signInOffered = v }
            default: continue
            }
        }
        return result
    }

    /// Atomic write (temp file + rename).
    public func save(path: String) throws {
        let lines = [
            "Hotkey=\(hotkey.rawValue)",
            "Engine=\(engine.rawValue)",
            "IdleUnloadMinutes=\(idleUnloadMinutes)",
            "Placement=\(placement.rawValue)",
            "KeepHistory=\(keepHistory)",
            "HistoryLimit=\(historyLimit)",
            "AutoPaste=\(autoPaste)",
            "PasteInto=\(pasteInto.rawValue)",
            "EscapeCancels=\(escapeCancels)",
            "SignInOffered=\(signInOffered)",
        ]
        try Data((lines.joined(separator: "\n") + "\n").utf8).write(to: URL(fileURLWithPath: path), options: .atomic)
    }

    private static func enumValue<T: RawRepresentable & CaseIterable>(_ type: T.Type, _ value: String) -> T? where T.RawValue == String {
        T.allCases.first { $0.rawValue.caseInsensitiveCompare(value) == .orderedSame }
    }

    private static func bool(_ value: String) -> Bool? {
        switch value.lowercased() {
        case "true", "1", "yes", "on": return true
        case "false", "0", "no", "off": return false
        default: return nil
        }
    }
}
