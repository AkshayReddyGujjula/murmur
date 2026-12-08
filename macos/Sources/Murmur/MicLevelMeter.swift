import AVFoundation
import MurmurCore

/// Microphone level for the on-screen waveform only. Nothing is stored or sent.
/// Runs only while Claude is actually listening.
final class MicLevelMeter {
    var onLevel: ((Float) -> Void)?
    var onError: ((String) -> Void)?
    private var engine: AVAudioEngine?
    private let queue = DispatchQueue(label: "murmur.meter")

    var isRunning: Bool { engine != nil }

    func start() {
        guard engine == nil else { return }
        guard AVCaptureDevice.authorizationStatus(for: .audio) == .authorized else {
            onError?("Microphone access is off for Murmur")
            return
        }
        let engine = AVAudioEngine()
        let input = engine.inputNode
        let format = input.outputFormat(forBus: 0)
        guard format.sampleRate > 0, format.channelCount > 0 else {
            onError?("No microphone input")
            return
        }
        input.installTap(onBus: 0, bufferSize: 1024, format: format) { [weak self] buffer, _ in
            guard let data = buffer.floatChannelData?[0] else { return }
            let rms = LevelMath.rms(UnsafeBufferPointer(start: data, count: Int(buffer.frameLength)))
            self?.onLevel?(LevelMath.toMeter(rms))
        }
        do {
            try engine.start()
            self.engine = engine
        } catch {
            input.removeTap(onBus: 0)
            onError?("Microphone meter unavailable")
        }
    }

    func stop() {
        guard let engine else { return }
        engine.inputNode.removeTap(onBus: 0)
        engine.stop()
        self.engine = nil
    }
}
