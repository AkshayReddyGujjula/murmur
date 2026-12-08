import Foundation

public enum LevelMath {
    /// RMS of float samples, clamped 0...1.
    public static func rms(_ samples: UnsafeBufferPointer<Float>) -> Float {
        guard !samples.isEmpty else { return 0 }
        var sum: Double = 0
        for s in samples { sum += Double(s) * Double(s) }
        return Float(min(1, max(0, (sum / Double(samples.count)).squareRoot())))
    }

    /// dBFS -60...0 mapped to 0...1, clamped.
    public static func toMeter(_ rms: Float) -> Float {
        if rms.isNaN || rms <= 0.001 { return 0 }
        if rms >= 1 { return 1 }
        let db = 20 * log10(Double(rms))
        if db <= -60 { return 0 }
        if db >= 0 { return 1 }
        return Float((db + 60) / 60)
    }
}

/// Bar history with fast rise and slow fall.
public final class WaveHistory {
    private static let riseRate: Float = 0.65
    private static let fallRate: Float = 0.22
    private var values: [Float]
    private var latest: Float = 0
    private let lock = NSLock()

    public init(bars: Int) { values = Array(repeating: 0, count: min(max(bars, 1), 256)) }

    public func push(_ level: Float) {
        var target = level.isNaN ? 0 : level
        target = min(max(target, 0), 1)
        lock.lock()
        let rate = target >= latest ? WaveHistory.riseRate : WaveHistory.fallRate
        latest = min(max(latest + (target - latest) * rate, 0), 1)
        values.removeFirst()
        values.append(latest)
        lock.unlock()
    }

    public func reset() {
        lock.lock()
        for i in values.indices { values[i] = 0 }
        latest = 0
        lock.unlock()
    }

    public func snapshot() -> [Float] {
        lock.lock(); defer { lock.unlock() }
        return values
    }
}

/// Pill geometry and animation curves, matching the Windows overlay.
public enum OverlayMotion {
    public static let bars = 27
    public static let recordingWidth: Double = 132
    public static let height: Double = 36 * 1.05 * 1.10

    /// Damped spring from 0 to 1 with ~1% overshoot over 0.6 s.
    public static func spring(_ t: Double) -> Double {
        if t <= 0 { return 0 }
        if t >= 0.6 { return 1 }
        return 1 - exp(-16.4 * t) * (cos(11.45 * t) + 16.4 / 11.45 * sin(11.45 * t))
    }

    public static func ease(_ value: Double) -> Double {
        let t = max(0, min(1, value))
        return t * t * (3 - 2 * t)
    }

    public static func barWidth(span: Double) -> Double { span / 95 * 1.28 }

    public static func visualEnergy(_ level: Float) -> Double {
        if level.isNaN || level <= 0.08 { return 0 }
        let normalised = min(1, Double(level - 0.08) / 0.92)
        return min(1, 0.975 * 1.35 * pow(normalised, 1.5))
    }

    public static func barHeight(height h: Double, energy: Double, contour: Double) -> Double {
        let scale = h / height
        let minimum = 2 * scale
        let maximum = h - 4 * scale
        return minimum + (maximum - minimum) * max(0, min(1, energy * contour))
    }
}

/// Per-bar critically damped follower used for smooth bar motion.
public final class WaveMotion {
    public private(set) var values = [Float](repeating: 0, count: OverlayMotion.bars)
    private var velocity = [Float](repeating: 0, count: OverlayMotion.bars)

    public init() {}

    public func clear() {
        for i in values.indices { values[i] = 0; velocity[i] = 0 }
    }

    public func step(target: [Float], elapsed: Double) {
        var remaining = min(0.08, max(0, elapsed))
        while remaining > 0 {
            let dt = Float(min(0.008, remaining))
            for i in values.indices {
                let goal = i < target.count ? target[i] : 0
                velocity[i] += ((goal - values[i]) * 900 - velocity[i] * 46) * dt
                values[i] = max(0, min(1, values[i] + velocity[i] * dt))
            }
            remaining -= Double(dt)
        }
    }
}
