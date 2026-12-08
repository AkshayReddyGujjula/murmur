import AppKit
import MurmurCore

// Invoked by the owned Claude child as VISUAL/EDITOR on Ctrl+G: copy the unsent
// prompt to the session handoff file and empty the prompt. Must run before any UI.
let arguments = CommandLine.arguments
if arguments.count >= 3 && arguments[1] == "--export-prompt" {
    exit(PromptHandoff.runExportCommand(promptPath: arguments[2]))
}

final class AppDelegate: NSObject, NSApplicationDelegate {
    private var controller: AppController?

    func applicationDidFinishLaunching(_ notification: Notification) {
        // One Murmur per user: all instances would share the same profile.
        let mine = ProcessInfo.processInfo.processIdentifier
        if let bundleId = Bundle.main.bundleIdentifier,
           NSRunningApplication.runningApplications(withBundleIdentifier: bundleId).contains(where: { $0.processIdentifier != mine }) {
            DistributedNotificationCenter.default().postNotificationName(.murmurReveal, object: nil, userInfo: nil, deliverImmediately: true)
            NSApp.terminate(nil)
            return
        }
        DistributedNotificationCenter.default().addObserver(self, selector: #selector(reveal), name: .murmurReveal, object: nil)
        let background = arguments.contains("--background") || isLoginLaunch()
        let controller = AppController()
        self.controller = controller
        controller.start(background: background)
    }

    func applicationWillTerminate(_ notification: Notification) {
        controller?.shutdown()
    }

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        controller?.reveal()
        return false
    }

    @objc private func reveal() { controller?.reveal() }

    private func isLoginLaunch() -> Bool {
        guard let event = NSAppleEventManager.shared().currentAppleEvent else { return false }
        return event.eventID == kAEOpenApplication &&
            event.paramDescriptor(forKeyword: keyAEPropData)?.enumCodeValue == keyAELaunchedAsLogInItem
    }
}

extension Notification.Name {
    static let murmurReveal = Notification.Name("io.github.akshayreddygujjula.murmur.reveal")
}

signal(SIGPIPE, SIG_IGN)
let app = NSApplication.shared
app.setActivationPolicy(.accessory)
let delegate = AppDelegate()
app.delegate = delegate
app.run()
