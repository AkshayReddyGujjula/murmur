using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Murmur.App.Core
{
    public enum PasswordCheckResult
    {
        NotPassword,
        IsPassword,
        Unknown
    }

    // Queries UI Automation (CUIAutomation.GetFocusedElement -> CurrentIsPassword) via direct
    // COM interop on UIAutomationCore without referencing managed System.Windows.Automation.
    // Runs on a single lazy background MTA thread bounded by a short timeout so a hung UIA
    // provider can never freeze the tray UI thread.
    internal static class UiaPasswordCheck
    {
        internal const int DefaultTimeoutMilliseconds = 150;
        internal const int LiveBurstCacheMilliseconds = 250;

        // Test seam: when non-null, replaces the real COM call (still runs through the timeout
        // and cache logic so tests can verify caching and hung-provider timeouts deterministically).
        internal static Func<IntPtr, IntPtr, PasswordCheckResult> ProbeOverride { get; set; }
        internal static Func<long> ClockOverride { get; set; }

        [ComImport]
        [Guid("FF48DBA4-60EF-4201-AA87-54103EEF594E")]
        private class CUIAutomation
        {
        }

        [ComImport]
        [Guid("30CBE57D-D9D0-452A-AB13-7AC5AC4825EE")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomation
        {
            void _CompareElements();
            void _CompareRuntimeIds();
            void _GetRootElement();
            void _ElementFromHandle();
            void _ElementFromPoint();

            [PreserveSig]
            int GetFocusedElement(out IUIAutomationElement element);
        }

        [ComImport]
        [Guid("D22108AA-8AC5-49A5-837B-37BBB3D7591E")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationElement
        {
            void _00(); void _01(); void _02(); void _03(); void _04();
            void _05(); void _06(); void _07(); void _08(); void _09();
            void _10(); void _11(); void _12(); void _13(); void _14();
            void _15(); void _16();
            [PreserveSig] int get_CurrentProcessId(out int retVal);
            void _18(); void _19(); void _20(); void _21(); void _22();
            void _23(); void _24(); void _25(); void _26(); void _27();
            void _28(); void _29(); void _30(); void _31();
            [PreserveSig] int get_CurrentIsPassword(out int retVal);
            [PreserveSig] int get_CurrentNativeWindowHandle(out IntPtr retVal);
        }

        private sealed class ProbeRequest
        {
            public readonly IntPtr Window;
            public readonly IntPtr Focus;
            public readonly Func<IntPtr, IntPtr, PasswordCheckResult> CustomProbe;
            public bool Completed;
            public PasswordCheckResult Result = PasswordCheckResult.Unknown;

            public ProbeRequest(IntPtr window, IntPtr focus, Func<IntPtr, IntPtr, PasswordCheckResult> customProbe)
            {
                Window = window;
                Focus = focus;
                CustomProbe = customProbe;
            }

            public bool Wait(int timeoutMs)
            {
                lock (this)
                {
                    if (Completed) return true;
                    return Monitor.Wait(this, timeoutMs) && Completed;
                }
            }

            public void Signal()
            {
                lock (this)
                {
                    Completed = true;
                    Monitor.PulseAll(this);
                }
            }
        }

        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static readonly object Sync = new object();
        private static readonly AutoResetEvent WakeWorker = new AutoResetEvent(false);

        private static Thread workerThread;
        private static ProbeRequest activeRequest;
        private static bool workerBusy;

        private static IntPtr cachedWindow;
        private static IntPtr cachedFocus;
        private static long cachedAtMs;
        private static PasswordCheckResult cachedResult;
        private static bool hasCache;

        private static long NowMs()
        {
            Func<long> custom = ClockOverride;
            return custom != null ? custom() : Clock.ElapsedMilliseconds;
        }

        internal static void ResetCacheForTests()
        {
            lock (Sync)
            {
                hasCache = false;
                cachedWindow = IntPtr.Zero;
                cachedFocus = IntPtr.Zero;
                cachedAtMs = 0;
                cachedResult = PasswordCheckResult.NotPassword;
            }
        }

        internal static PasswordCheckResult CheckForeground(IntPtr window, IntPtr focus, bool allowCache)
        {
            return CheckForeground(window, focus, allowCache, DefaultTimeoutMilliseconds);
        }

        internal static PasswordCheckResult CheckForeground(IntPtr window, IntPtr focus, bool allowCache, int timeoutMs)
        {
            return CheckForegroundCore(window, focus, allowCache, timeoutMs, true);
        }

        private static PasswordCheckResult CheckForegroundCore(IntPtr window, IntPtr focus, bool allowCache, int timeoutMs, bool allowRetryAfterBusy)
        {
            if (window == IntPtr.Zero) return PasswordCheckResult.NotPassword;
            long now = NowMs();
            if (allowCache)
            {
                lock (Sync)
                {
                    if (hasCache && cachedWindow == window && cachedFocus == focus
                        && cachedResult == PasswordCheckResult.NotPassword
                        && now - cachedAtMs >= 0 && now - cachedAtMs < LiveBurstCacheMilliseconds)
                    {
                        return cachedResult;
                    }
                }
            }

            ProbeRequest request;
            bool started = false;
            lock (Sync)
            {
                if (workerBusy)
                {
                    // Previous UIA call is still stuck in a hung provider; wait at most
                    // timeoutMs for it to clear, otherwise report Unknown without spawning
                    // unbounded worker threads.
                    request = activeRequest;
                }
                else
                {
                    EnsureWorkerLocked();
                    request = new ProbeRequest(window, focus, ProbeOverride);
                    activeRequest = request;
                    workerBusy = true;
                    started = true;
                    WakeWorker.Set();
                }
            }

            if (request == null) return PasswordCheckResult.Unknown;

            int wait = timeoutMs > 0 ? timeoutMs : DefaultTimeoutMilliseconds;
            if (!request.Wait(wait))
            {
                // Timed out: invalidate cache and report Unknown so live typing stops safely.
                lock (Sync) { hasCache = false; }
                return PasswordCheckResult.Unknown;
            }

            if (!started)
            {
                // We waited for an earlier hung call to finish; retry at most once for our own target.
                return allowRetryAfterBusy ? CheckForegroundCore(window, focus, false, wait, false) : PasswordCheckResult.Unknown;
            }

            PasswordCheckResult result = request.Result;
            long completedAt = NowMs();
            lock (Sync)
            {
                if (result == PasswordCheckResult.NotPassword)
                {
                    cachedWindow = window;
                    cachedFocus = focus;
                    cachedAtMs = completedAt;
                    cachedResult = result;
                    hasCache = true;
                }
                else
                {
                    hasCache = false;
                }
            }
            return result;
        }

        private static void EnsureWorkerLocked()
        {
            if (workerThread != null && workerThread.IsAlive) return;
            workerThread = new Thread(WorkerLoop);
            workerThread.Name = "Murmur.UiaPasswordCheck";
            workerThread.IsBackground = true;
            workerThread.SetApartmentState(ApartmentState.MTA);
            workerThread.Start();
        }

        private static void WorkerLoop()
        {
            IUIAutomation uia = null;
            while (true)
            {
                WakeWorker.WaitOne();
                ProbeRequest req;
                lock (Sync) { req = activeRequest; }
                if (req == null) continue;

                try
                {
                    if (req.CustomProbe != null)
                    {
                        req.Result = req.CustomProbe(req.Window, req.Focus);
                    }
                    else
                    {
                        if (uia == null) uia = (IUIAutomation)new CUIAutomation();
                        req.Result = QueryFocusedPassword(uia);
                    }
                }
                catch
                {
                    req.Result = PasswordCheckResult.Unknown;
                    if (uia != null)
                    {
                        try { Marshal.ReleaseComObject(uia); }
                        catch { }
                        uia = null;
                    }
                }
                finally
                {
                    lock (Sync)
                    {
                        if (activeRequest == req) activeRequest = null;
                        workerBusy = false;
                    }
                    req.Signal();
                }
            }
        }

        private static PasswordCheckResult QueryFocusedPassword(IUIAutomation uia)
        {
            IUIAutomationElement element = null;
            int hr = uia.GetFocusedElement(out element);
            if (hr != 0)
            {
                // UIA_E_ELEMENTNOTAVAILABLE (0x80040201) or no focus on desktop.
                return hr == unchecked((int)0x80040201) ? PasswordCheckResult.NotPassword : PasswordCheckResult.Unknown;
            }
            if (element == null) return PasswordCheckResult.NotPassword;
            try
            {
                int isPassword;
                int hrPwd = element.get_CurrentIsPassword(out isPassword);
                if (hrPwd != 0) return PasswordCheckResult.Unknown;
                return isPassword != 0 ? PasswordCheckResult.IsPassword : PasswordCheckResult.NotPassword;
            }
            finally
            {
                try { Marshal.ReleaseComObject(element); }
                catch { }
            }
        }
    }
}
