import AppKit
import MurmurCore

enum OverlayMode: Equatable {
    case hidden
    case starting
    case recording
    case working
    /// Compact green tick (true) or red X (false).
    case result(Bool)
    /// Text pill: launch hints and actionable errors.
    case message(String, isError: Bool)
}

/// Click-through, non-activating floating pill. Never takes focus, never shows
/// in the Dock or app switcher. The animation timer runs only while visible.
final class OverlayPanel {
    private let panel: NSPanel
    private let view: OverlayView
    private var timer: Timer?
    private var hideWork: DispatchWorkItem?
    private let wave = WaveHistory(bars: OverlayMotion.bars)
    private var nextWaveSample: TimeInterval = 0
    private let levelLock = NSLock()
    private var pendingLevel: Float = 0

    var placeAtTop = false { didSet { if isShowing { reposition() } } }
    private(set) var isShowing = false

    private static let panelSize = NSSize(width: 460, height: 64)

    init() {
        panel = NSPanel(contentRect: NSRect(origin: .zero, size: OverlayPanel.panelSize),
                        styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: true)
        panel.isOpaque = false
        panel.backgroundColor = .clear
        panel.hasShadow = false
        panel.ignoresMouseEvents = true
        panel.level = .statusBar
        panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary, .stationary, .ignoresCycle]
        panel.isReleasedWhenClosed = false
        panel.hidesOnDeactivate = false
        panel.becomesKeyOnlyIfNeeded = true
        view = OverlayView(frame: NSRect(origin: .zero, size: OverlayPanel.panelSize))
        panel.contentView = view
    }

    /// Thread-safe; called from the audio thread.
    func pushLevel(_ level: Float) {
        levelLock.lock()
        pendingLevel = max(pendingLevel, level)
        levelLock.unlock()
    }

    func show(_ mode: OverlayMode) {
        dispatchPrecondition(condition: .onQueue(.main))
        hideWork?.cancel()
        hideWork = nil
        guard mode != .hidden else {
            stopTimer()
            panel.orderOut(nil)
            view.mode = .hidden
            isShowing = false
            return
        }
        view.animate = !NSWorkspace.shared.accessibilityDisplayShouldReduceMotion
        let target = OverlayView.measure(mode)
        let current = view.currentPillSize()
        view.fromSize = isShowing && current.width > 0 ? current : NSSize(width: target.width * 0.82, height: target.height * 0.92)
        view.targetSize = target
        view.wasHidden = !isShowing
        view.mode = mode
        view.started = CACurrentMediaTime()
        if mode == .recording {
            wave.reset()
            view.motion.clear()
            levelLock.lock(); pendingLevel = 0; levelLock.unlock()
        }
        reposition()
        view.needsDisplay = true
        panel.orderFrontRegardless()
        isShowing = true
        startTimer()

        let hideAfter: TimeInterval?
        switch mode {
        case .result: hideAfter = 1.1
        case .message(_, let isError): hideAfter = isError ? 3.5 : 2.2
        default: hideAfter = nil
        }
        if let hideAfter {
            let work = DispatchWorkItem { [weak self] in self?.show(.hidden) }
            hideWork = work
            DispatchQueue.main.asyncAfter(deadline: .now() + hideAfter, execute: work)
        }
    }

    private func reposition() {
        let mouse = NSEvent.mouseLocation
        let screen = NSScreen.screens.first { NSMouseInRect(mouse, $0.frame, false) } ?? NSScreen.main ?? NSScreen.screens.first
        guard let area = screen?.visibleFrame else { return }
        let size = OverlayPanel.panelSize
        let margin: CGFloat = 22
        let x = area.midX - size.width / 2
        let y = placeAtTop ? area.maxY - margin - size.height : area.minY + margin
        panel.setFrame(NSRect(x: x.rounded(), y: y.rounded(), width: size.width, height: size.height), display: false)
    }

    private func startTimer() {
        guard timer == nil else { return }
        let t = Timer(timeInterval: 1.0 / 60.0, repeats: true) { [weak self] _ in self?.tick() }
        RunLoop.main.add(t, forMode: .common)
        timer = t
    }

    private func stopTimer() {
        timer?.invalidate()
        timer = nil
    }

    private func tick() {
        let now = CACurrentMediaTime()
        if view.mode == .recording {
            // Sample the meter into the bar history at ~30 Hz.
            if now >= nextWaveSample {
                levelLock.lock()
                let level = pendingLevel
                pendingLevel = 0
                levelLock.unlock()
                wave.push(level)
                nextWaveSample = now + 1.0 / 30.0
            }
            view.motion.step(target: wave.snapshot(), elapsed: now - view.lastFrame)
        }
        view.lastFrame = now
        view.needsDisplay = true
    }
}

private final class OverlayView: NSView {
    var mode = OverlayMode.hidden
    var fromSize = NSSize.zero
    var targetSize = NSSize.zero
    var started: CFTimeInterval = 0
    var lastFrame: CFTimeInterval = 0
    var wasHidden = true
    var animate = true
    let motion = WaveMotion()

    private static let height = CGFloat(OverlayMotion.height)
    private static let font = NSFont.systemFont(ofSize: 12.5, weight: .medium)
    private static let red = NSColor(srgbRed: 1, green: 69 / 255, blue: 58 / 255, alpha: 1)
    private static let errorText = NSColor(srgbRed: 1, green: 101 / 255, blue: 90 / 255, alpha: 1)
    private static let green = NSColor(srgbRed: 68 / 255, green: 215 / 255, blue: 138 / 255, alpha: 1)

    override var isFlipped: Bool { false }

    static func measure(_ mode: OverlayMode) -> NSSize {
        switch mode {
        case .recording: return NSSize(width: OverlayMotion.recordingWidth, height: height)
        case .starting, .working: return NSSize(width: 110, height: height)
        case .result: return NSSize(width: height, height: height)
        case .message(let text, let isError):
            let w = (text as NSString).size(withAttributes: [.font: font]).width + 32
            return NSSize(width: min(max(w, isError ? 80 : 96), 420), height: height)
        case .hidden: return .zero
        }
    }

    func currentPillSize() -> NSSize {
        guard targetSize.width > 0 else { return .zero }
        let p = animate ? CGFloat(OverlayMotion.spring(CACurrentMediaTime() - started)) : 1
        return NSSize(width: fromSize.width + (targetSize.width - fromSize.width) * p,
                      height: fromSize.height + (targetSize.height - fromSize.height) * p)
    }

    override func draw(_ dirtyRect: NSRect) {
        NSColor.clear.set()
        dirtyRect.fill()
        guard mode != .hidden else { return }
        let seconds = CACurrentMediaTime() - started
        let size = currentPillSize()
        let pill = NSRect(x: (bounds.width - size.width) / 2, y: (bounds.height - size.height) / 2,
                          width: size.width, height: size.height)
        let opacity = CGFloat(animate && wasHidden ? OverlayMotion.ease(seconds / 0.10) : 1)

        let path = NSBezierPath(roundedRect: pill, xRadius: pill.height / 2, yRadius: pill.height / 2)
        NSColor.black.withAlphaComponent(opacity).setFill()
        path.fill()
        let border = NSBezierPath(roundedRect: pill.insetBy(dx: 0.5, dy: 0.5), xRadius: (pill.height - 1) / 2, yRadius: (pill.height - 1) / 2)
        NSColor(white: 42 / 255, alpha: opacity).setStroke()
        border.lineWidth = 1
        border.stroke()

        NSGraphicsContext.saveGraphicsState()
        path.addClip()
        let scale = pill.height / OverlayView.height
        let cy = pill.midY
        switch mode {
        case .recording:
            let pulse = animate ? 1 + 0.08 * sin(seconds * 4) : 1
            let r = 2.7 * scale * pulse
            OverlayView.red.withAlphaComponent(opacity).setFill()
            NSBezierPath(ovalIn: NSRect(x: pill.minX + 16 * scale - r, y: cy - r, width: r * 2, height: r * 2)).fill()
            let left = pill.minX + 26 * scale
            let span = pill.width - 26 * scale - 10 * scale
            guard span > 0 else { break }
            let bar = max(1, CGFloat(OverlayMotion.barWidth(span: Double(span))))
            let step = (span - bar) / CGFloat(OverlayMotion.bars - 1)
            NSColor.white.withAlphaComponent(opacity).setFill()
            let values = motion.values
            for i in 0..<OverlayMotion.bars {
                let energy = OverlayMotion.visualEnergy(values[i])
                let contour = 0.60 + 0.40 * (0.5 + 0.5 * sin(Double(i) * 2.399 + (animate ? seconds * 1.4 : 0)))
                let h = CGFloat(OverlayMotion.barHeight(height: Double(pill.height), energy: energy, contour: contour))
                let x = left + CGFloat(i) * step
                NSBezierPath(roundedRect: NSRect(x: x, y: cy - h / 2, width: bar, height: h), xRadius: bar / 2, yRadius: bar / 2).fill()
            }
        case .starting, .working:
            for i in 0..<3 {
                var beat = animate ? 0.5 + 0.5 * sin(seconds * .pi * 2 / 1.15 - Double(i) * 0.7) : 0.7
                beat *= beat
                let r = (1.65 + 0.45 * beat) * scale
                let y = cy + (animate ? 2.2 * beat * scale : 0)
                NSColor.white.withAlphaComponent(opacity * (0.35 + 0.65 * beat)).setFill()
                let x = pill.midX + CGFloat(i - 1) * 9 * scale
                NSBezierPath(ovalIn: NSRect(x: x - r, y: y - r, width: r * 2, height: r * 2)).fill()
            }
        case .result(let success):
            let progress = animate ? OverlayMotion.ease((seconds - 0.10) / 0.22) : 1
            let unit = scale
            let stroke = NSBezierPath()
            stroke.lineWidth = 2 * unit
            stroke.lineCapStyle = .round
            stroke.lineJoinStyle = .round
            (success ? OverlayView.green : OverlayView.errorText).withAlphaComponent(opacity).setStroke()
            let cx = pill.midX
            if success {
                let a = NSPoint(x: cx - 6 * unit, y: cy), b = NSPoint(x: cx - 1.5 * unit, y: cy - 4.5 * unit), c = NSPoint(x: cx + 7 * unit, y: cy + 5 * unit)
                line(stroke, a, b, min(1, progress / 0.35))
                if progress > 0.35 { line(stroke, b, c, (progress - 0.35) / 0.65) }
            } else {
                line(stroke, NSPoint(x: cx - 5 * unit, y: cy + 5 * unit), NSPoint(x: cx + 5 * unit, y: cy - 5 * unit), progress)
                line(stroke, NSPoint(x: cx + 5 * unit, y: cy + 5 * unit), NSPoint(x: cx - 5 * unit, y: cy - 5 * unit), progress)
            }
            stroke.stroke()
        case .message(let text, let isError):
            let style = NSMutableParagraphStyle()
            style.alignment = .center
            style.lineBreakMode = .byTruncatingTail
            let attrs: [NSAttributedString.Key: Any] = [.font: OverlayView.font, .paragraphStyle: style,
                                                        .foregroundColor: (isError ? OverlayView.errorText : .white).withAlphaComponent(opacity)]
            let textHeight = (text as NSString).size(withAttributes: attrs).height
            let rect = NSRect(x: pill.minX + 14, y: cy - textHeight / 2, width: max(0, pill.width - 28), height: textHeight)
            (text as NSString).draw(with: rect, options: [.usesLineFragmentOrigin, .truncatesLastVisibleLine], attributes: attrs)
        case .hidden:
            break
        }
        NSGraphicsContext.restoreGraphicsState()
    }

    private func line(_ path: NSBezierPath, _ a: NSPoint, _ b: NSPoint, _ progress: Double) {
        guard progress > 0 else { return }
        let p = CGFloat(min(1, progress))
        path.move(to: a)
        path.line(to: NSPoint(x: a.x + (b.x - a.x) * p, y: a.y + (b.y - a.y) * p))
    }
}
