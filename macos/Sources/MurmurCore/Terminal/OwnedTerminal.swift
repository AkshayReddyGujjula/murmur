import Darwin
import Foundation

/// Adapter seam over OwnedTerminal so the engine can be tested with fakes.
public protocol TerminalHost: AnyObject {
    var onOutput: ((String) -> Void)? { get set }
    var onClosed: ((String) -> Void)? { get set }
    func start(executable: String, arguments: [String], workingDirectory: String, environment: [String: String?]) throws
    func tryWrite(_ text: String) -> Bool
    func dispose()
    /// Blocks up to `timeout` until the disposed child has been reaped. True when gone.
    func waitForExit(timeout: TimeInterval) -> Bool
}

public extension TerminalHost {
    func waitForExit(timeout: TimeInterval) -> Bool { true }
}

public enum OwnedTerminalError: Error, CustomStringConvertible {
    case executableMissing(String)
    case workingDirectoryMissing(String)
    case alreadyStarted
    case forkFailed(Int32)

    public var description: String {
        switch self {
        case .executableMissing: return "Executable not found"
        case .workingDirectoryMissing: return "Working directory not found"
        case .alreadyStarted: return "Terminal already started"
        case .forkFailed(let code): return "forkpty failed (\(code))"
        }
    }
}

/// One child process in its own pseudoterminal session. Owns only that child:
/// dispose signals the child's process group (the child is a session leader),
/// never anything found by name or enumeration.
public final class OwnedTerminal: TerminalHost {
    public static let terminalColumns = 120
    public static let terminalRows = 40
    private static let maxQueuedWrites = 256

    public var onOutput: ((String) -> Void)?
    public var onClosed: ((String) -> Void)?

    private let lock = NSLock()
    private let ioQueue = DispatchQueue(label: "murmur.terminal.io")
    private let writeQueue = DispatchQueue(label: "murmur.terminal.write")
    private var master: Int32 = -1
    private var pid: pid_t = 0
    private var readSource: DispatchSourceRead?
    private var exitSource: DispatchSourceProcess?
    private var pendingBytes: [UInt8] = []
    private var queuedWrites = 0
    private var closedRaised = false
    private var disposed = false
    private let reapedSignal = DispatchSemaphore(value: 0)

    public init() {}

    public var processIdentifier: pid_t {
        lock.lock(); defer { lock.unlock() }
        return pid
    }

    public func start(executable: String, arguments: [String], workingDirectory: String, environment: [String: String?]) throws {
        guard FileManager.default.isExecutableFile(atPath: executable) else { throw OwnedTerminalError.executableMissing(executable) }
        var isDir: ObjCBool = false
        guard FileManager.default.fileExists(atPath: workingDirectory, isDirectory: &isDir), isDir.boolValue else {
            throw OwnedTerminalError.workingDirectoryMissing(workingDirectory)
        }
        lock.lock()
        if pid != 0 || disposed {
            lock.unlock()
            throw OwnedTerminalError.alreadyStarted
        }
        lock.unlock()

        // Everything the child touches is allocated before fork: between fork
        // and exec only async-signal-safe calls are made.
        let env = OwnedTerminal.mergedEnvironment(overrides: environment)
        let argv = CStringArray([executable] + arguments)
        let envp = CStringArray(env.map { "\($0.key)=\($0.value)" }.sorted())
        let path = strdup(executable)!
        let cwd = strdup(workingDirectory)!
        defer { free(path); free(cwd) }
        let maxFd = min(Int32(getdtablesize()), 4096)

        var size = winsize(ws_row: UInt16(OwnedTerminal.terminalRows), ws_col: UInt16(OwnedTerminal.terminalColumns), ws_xpixel: 0, ws_ypixel: 0)
        var fd: Int32 = -1
        let child = forkpty(&fd, nil, nil, &size)
        if child < 0 { throw OwnedTerminalError.forkFailed(errno) }
        if child == 0 {
            var i: Int32 = 3
            while i < maxFd { close(i); i += 1 }
            var mask = sigset_t()
            sigemptyset(&mask)
            sigprocmask(SIG_SETMASK, &mask, nil)
            signal(SIGPIPE, SIG_DFL)
            if chdir(cwd) != 0 { _exit(126) }
            execve(path, argv.pointers, envp.pointers)
            _exit(127)
        }

        let flags = fcntl(fd, F_GETFL)
        _ = fcntl(fd, F_SETFL, flags | O_NONBLOCK)
        _ = fcntl(fd, F_SETFD, FD_CLOEXEC)

        lock.lock()
        master = fd
        pid = child
        lock.unlock()

        let read = DispatchSource.makeReadSource(fileDescriptor: fd, queue: ioQueue)
        read.setEventHandler { [weak self] in self?.drain() }
        // The descriptor is closed only after the read source has stopped (no
        // drain in flight) and queued writes have finished, so a recycled fd
        // number is never read or written by this terminal.
        let writes = writeQueue
        read.setCancelHandler { writes.async { close(fd) } }
        let exit = DispatchSource.makeProcessSource(identifier: child, eventMask: .exit, queue: ioQueue)
        exit.setEventHandler { [weak self] in
            self?.drain()
            self?.raiseClosed("Child exited")
        }
        lock.lock()
        readSource = read
        exitSource = exit
        lock.unlock()
        read.resume()
        exit.resume()
    }

    public func tryWrite(_ text: String) -> Bool {
        let bytes = Array(text.utf8)
        lock.lock()
        if disposed || master < 0 || queuedWrites >= OwnedTerminal.maxQueuedWrites {
            lock.unlock()
            return false
        }
        queuedWrites += 1
        let fd = master
        lock.unlock()
        writeQueue.async { [weak self] in
            OwnedTerminal.writeAll(fd: fd, bytes: bytes, isLive: { self?.isLive ?? false })
            guard let self else { return }
            self.lock.lock()
            self.queuedWrites -= 1
            self.lock.unlock()
        }
        return true
    }

    public func dispose() {
        lock.lock()
        if disposed {
            lock.unlock()
            return
        }
        disposed = true
        let child = pid
        let read = readSource
        let exit = exitSource
        readSource = nil
        exitSource = nil
        let fd = master
        lock.unlock()

        exit?.cancel()
        if let read { read.cancel() } else if fd >= 0 { writeQueue.async { close(fd) } }
        if child > 0 {
            kill(-child, SIGHUP)
            kill(child, SIGTERM)
        }
        guard child > 0 else { reapedSignal.signal(); return }
        // Reap in the background, escalating to SIGKILL if the leader does not
        // exit promptly. Callers that must not outlive the child (quit) use
        // waitForExit. The group id stays reserved while any member lives, so
        // the final group kill reaches only leftovers that ignored HUP.
        let signal = reapedSignal
        // Wall-clock deadline at user-initiated QoS: sleeps on a utility queue
        // are coalesced (30 × 50 ms measured 5 s), which would outlast quit.
        DispatchQueue.global(qos: .userInitiated).async {
            var status: Int32 = 0
            var reaped = false
            let deadline = DispatchTime.now() + .milliseconds(1_500)
            while DispatchTime.now() < deadline {
                if waitpid(child, &status, WNOHANG) == child { reaped = true; break }
                usleep(25_000)
            }
            if !reaped {
                kill(-child, SIGKILL)
                kill(child, SIGKILL)
                _ = waitpid(child, &status, 0)
            }
            kill(-child, SIGKILL)
            signal.signal()
        }
    }

    public func waitForExit(timeout: TimeInterval) -> Bool {
        lock.lock()
        let started = disposed
        lock.unlock()
        guard started else { return false }
        guard reapedSignal.wait(timeout: .now() + timeout) == .success else { return false }
        reapedSignal.signal() // later waiters see it too
        return true
    }

    deinit { dispose() }

    // MARK: - Internals

    private var isLive: Bool {
        lock.lock(); defer { lock.unlock() }
        return !disposed
    }

    private func drain() {
        lock.lock()
        let fd = master
        let live = !disposed
        lock.unlock()
        guard live, fd >= 0 else { return }
        var buffer = [UInt8](repeating: 0, count: 16384)
        while true {
            let n = buffer.withUnsafeMutableBytes { Darwin.read(fd, $0.baseAddress, $0.count) }
            if n > 0 {
                pendingBytes.append(contentsOf: buffer[0..<n])
                emitDecoded()
                continue
            }
            if n == 0 || (errno != EAGAIN && errno != EINTR) {
                // EOF / EIO: the slave side is gone.
                if n == 0 || errno == EIO { raiseClosed("Terminal closed") }
                return
            }
            if errno == EAGAIN { return }
        }
    }

    private func emitDecoded() {
        let (text, rest) = OwnedTerminal.decodeUTF8Prefix(pendingBytes)
        pendingBytes = rest
        if !text.isEmpty { onOutput?(text) }
    }

    private func raiseClosed(_ reason: String) {
        lock.lock()
        if closedRaised || disposed {
            lock.unlock()
            return
        }
        closedRaised = true
        lock.unlock()
        onClosed?(reason)
    }

    private static func writeAll(fd: Int32, bytes: [UInt8], isLive: () -> Bool) {
        var offset = 0
        var spins = 0
        while offset < bytes.count && isLive() {
            let n = bytes[offset...].withUnsafeBytes { Darwin.write(fd, $0.baseAddress, $0.count) }
            if n > 0 {
                offset += n
                continue
            }
            if n < 0 && (errno == EAGAIN || errno == EINTR) && spins < 200 {
                spins += 1
                usleep(5_000)
                continue
            }
            return
        }
    }

    /// Decodes the longest valid UTF-8 prefix, keeping an incomplete trailing
    /// sequence (up to 3 bytes) for the next chunk. Invalid bytes become U+FFFD.
    static func decodeUTF8Prefix(_ bytes: [UInt8]) -> (String, [UInt8]) {
        var cut = bytes.count
        // Look back at most 3 bytes for the start of an incomplete sequence.
        var i = bytes.count - 1
        var back = 0
        while i >= 0 && back < 3 {
            let b = bytes[i]
            if b & 0xC0 == 0x80 { i -= 1; back += 1; continue }
            let need: Int
            if b & 0xE0 == 0xC0 { need = 2 } else if b & 0xF0 == 0xE0 { need = 3 } else if b & 0xF8 == 0xF0 { need = 4 } else { need = 1 }
            if bytes.count - i < need { cut = i }
            break
        }
        let text = String(decoding: bytes[0..<cut], as: UTF8.self)
        return (text, Array(bytes[cut...]))
    }

    public static func mergedEnvironment(overrides: [String: String?], base: [String: String] = ProcessInfo.processInfo.environment) -> [String: String] {
        var env = base
        for (key, value) in overrides {
            if let value { env[key] = value } else { env.removeValue(forKey: key) }
        }
        return env
    }
}

/// NULL-terminated C string array that outlives a fork.
final class CStringArray {
    let pointers: UnsafeMutablePointer<UnsafeMutablePointer<CChar>?>
    private let count: Int

    init(_ strings: [String]) {
        count = strings.count
        pointers = .allocate(capacity: strings.count + 1)
        for (i, s) in strings.enumerated() { pointers[i] = strdup(s) }
        pointers[strings.count] = nil
    }

    deinit {
        for i in 0..<count { free(pointers[i]) }
        pointers.deallocate()
    }
}
