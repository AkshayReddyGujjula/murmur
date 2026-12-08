import AppKit
import Carbon.HIToolbox
import MurmurCore

/// System-wide shortcuts via Carbon RegisterEventHotKey (no Accessibility
/// permission needed). Plain Escape is registered only while a take is active.
final class Hotkeys {
    var onPressed: (() -> Void)?
    var onCancel: (() -> Void)?

    private var mainRef: EventHotKeyRef?
    private var escapeRef: EventHotKeyRef?
    private var fnEscapeRef: EventHotKeyRef?
    private var handler: EventHandlerRef?
    private static let signature: OSType = 0x4D52_4D52 // 'MRMR'
    private static let mainId: UInt32 = 1
    private static let escapeId: UInt32 = 2
    private static let fnEscapeId: UInt32 = 3

    init() {
        var spec = EventTypeSpec(eventClass: OSType(kEventClassKeyboard), eventKind: UInt32(kEventHotKeyPressed))
        let selfPtr = Unmanaged.passUnretained(self).toOpaque()
        InstallEventHandler(GetApplicationEventTarget(), { _, event, userData in
            guard let event, let userData else { return OSStatus(eventNotHandledErr) }
            var id = EventHotKeyID()
            GetEventParameter(event, EventParamName(kEventParamDirectObject), EventParamType(typeEventHotKeyID), nil,
                              MemoryLayout<EventHotKeyID>.size, nil, &id)
            let me = Unmanaged<Hotkeys>.fromOpaque(userData).takeUnretainedValue()
            DispatchQueue.main.async {
                if id.id == Hotkeys.mainId { me.onPressed?() } else if id.id == Hotkeys.escapeId || id.id == Hotkeys.fnEscapeId { me.onCancel?() }
            }
            return noErr
        }, 1, &spec, selfPtr, &handler)
    }

    /// Registers a toggle shortcut. Returns false if it could not be registered.
    /// Hold-style choices (Fn) are handled by FnHoldMonitor; this clears the toggle.
    @discardableResult
    func register(_ choice: HotkeyChoice) -> Bool {
        guard let (modifiers, key) = Hotkeys.describe(choice) else {
            unregisterMain()
            return true
        }
        var ref: EventHotKeyRef?
        let status = RegisterEventHotKey(key, modifiers, EventHotKeyID(signature: Hotkeys.signature, id: Hotkeys.mainId),
                                         GetApplicationEventTarget(), 0, &ref)
        guard status == noErr, let ref else { return false }
        unregisterMain()
        mainRef = ref
        return true
    }

    func unregisterMain() {
        if let mainRef { UnregisterEventHotKey(mainRef) }
        mainRef = nil
    }

    /// Hot keys match modifiers exactly, so Esc pressed while Fn is held (a
    /// push-to-talk take) needs its own Fn+Esc registration.
    @discardableResult
    func setCancelActive(_ active: Bool) -> Bool {
        if active {
            if escapeRef != nil { return true }
            var ref: EventHotKeyRef?
            let status = RegisterEventHotKey(UInt32(kVK_Escape), 0, EventHotKeyID(signature: Hotkeys.signature, id: Hotkeys.escapeId),
                                             GetApplicationEventTarget(), 0, &ref)
            guard status == noErr else { return false }
            escapeRef = ref
            var fnRef: EventHotKeyRef?
            if RegisterEventHotKey(UInt32(kVK_Escape), UInt32(kEventKeyModifierFnMask),
                                   EventHotKeyID(signature: Hotkeys.signature, id: Hotkeys.fnEscapeId),
                                   GetApplicationEventTarget(), 0, &fnRef) == noErr { fnEscapeRef = fnRef }
            return true
        }
        if let escapeRef { UnregisterEventHotKey(escapeRef) }
        if let fnEscapeRef { UnregisterEventHotKey(fnEscapeRef) }
        escapeRef = nil
        fnEscapeRef = nil
        return true
    }

    static func describe(_ choice: HotkeyChoice) -> (UInt32, UInt32)? {
        let space = UInt32(kVK_Space)
        switch choice {
        case .optionSpace: return (UInt32(optionKey), space)
        case .ctrlSpace: return (UInt32(controlKey), space)
        case .ctrlOptionSpace: return (UInt32(controlKey | optionKey), space)
        case .cmdShiftSpace: return (UInt32(cmdKey | shiftKey), space)
        case .fnHold: return nil
        }
    }

    deinit {
        unregisterMain()
        setCancelActive(false)
        if let handler { RemoveEventHandler(handler) }
    }
}

/// Push-to-talk on the Fn/Globe key. Needs Accessibility (global key monitor).
final class FnHoldMonitor {
    var onDown: (() -> Void)?
    var onUp: (() -> Void)?
    /// Esc pressed while Fn is held. Fallback for when the Fn+Esc hot key does
    /// not match; a global monitor observes but cannot consume the key.
    var onEscape: (() -> Void)?
    private var global: Any?
    private var local: Any?
    private var globalKeys: Any?
    private var isDown = false

    var isRunning: Bool { global != nil }

    func start() {
        guard global == nil else { return }
        global = NSEvent.addGlobalMonitorForEvents(matching: .flagsChanged) { [weak self] e in self?.handle(e) }
        globalKeys = NSEvent.addGlobalMonitorForEvents(matching: .keyDown) { [weak self] e in
            guard let self, self.isDown, e.keyCode == UInt16(kVK_Escape) else { return }
            self.onEscape?()
        }
        local = NSEvent.addLocalMonitorForEvents(matching: .flagsChanged) { [weak self] e in self?.handle(e); return e }
    }

    func stop() {
        if let global { NSEvent.removeMonitor(global) }
        if let local { NSEvent.removeMonitor(local) }
        if let globalKeys { NSEvent.removeMonitor(globalKeys) }
        global = nil
        local = nil
        globalKeys = nil
        isDown = false
    }

    private func handle(_ event: NSEvent) {
        guard event.keyCode == UInt16(kVK_Function) else {
            // Another modifier joined Fn (e.g. Fn+Ctrl shortcuts): treat as not dictation.
            return
        }
        let down = event.modifierFlags.contains(.function)
        if down == isDown { return }
        isDown = down
        if down { onDown?() } else { onUp?() }
    }
}
