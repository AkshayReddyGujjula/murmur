using System;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Murmur.App.Core
{
    public enum PasswordCheckResult
    {
        NotPassword,
        IsPassword,
        Unknown
    }

    // What became of one try to put the caret back; see UiaPasswordCheck.TryMoveCaret.
    internal enum CaretMove { Unreadable, Timeout, OtherBox, Selection, NotFound, Interrupted, AtBoxEnd, Selected, CtrlEnd }

    public struct UiaTextTailResult
    {
        public bool Supported;
        public bool HasSelection;
        public string TailText;
        public bool TimedOut;
        public bool IsPassword;
        public bool IdentityVerified;
        public string ElementRuntimeId;
        public string TextAfter;           // the first characters after the caret; null unless asked for and read

        // What the focused element is, read in the same probe; never its value or name. Zero or
        // false when not read. See LiveTypingGuard.EvaluateEditable.
        public int ControlTypeId;
        public bool IsEnabledKnown;
        public bool IsEnabled;
        public bool TextPatternPresent;    // also true when the pattern exists but its caret could not be read
        public bool ValuePatternPresent;   // present, and its read-only state was read
        public bool ValueIsReadOnly;
        public bool EditableKnown;
        public bool IsEditable;

        public UiaTextTailResult(bool supported, bool hasSelection, string tailText, bool timedOut)
            : this(supported, hasSelection, tailText, timedOut, false, false)
        {
        }

        public UiaTextTailResult(bool supported, bool hasSelection, string tailText, bool timedOut,
            bool isPassword, bool identityVerified)
            : this(supported, hasSelection, tailText, timedOut, isPassword, identityVerified, "")
        {
        }

        public UiaTextTailResult(bool supported, bool hasSelection, string tailText, bool timedOut,
            bool isPassword, bool identityVerified, string elementRuntimeId)
        {
            Supported = supported;
            HasSelection = hasSelection;
            TailText = tailText ?? "";
            TimedOut = timedOut;
            IsPassword = isPassword;
            IdentityVerified = identityVerified;
            ElementRuntimeId = elementRuntimeId ?? "";
            TextAfter = null;
            ControlTypeId = 0;
            IsEnabledKnown = false;
            IsEnabled = false;
            TextPatternPresent = false;
            ValuePatternPresent = false;
            ValueIsReadOnly = false;
            EditableKnown = false;
            IsEditable = false;
        }
    }

    // Queries UI Automation (CUIAutomation.GetFocusedElement -> CurrentIsPassword) via direct
    // COM interop on UIAutomationCore without referencing managed System.Windows.Automation.
    // Password checks and caret tail reads run on separate lazy background MTA workers bounded
    // by short timeouts so a hung UIA provider can never freeze the tray UI thread, and a slow
    // tail read can never block or poison a password check (or vice versa).
    internal static class UiaPasswordCheck
    {
        internal const int DefaultTimeoutMilliseconds = 150;
        internal const int DefaultTailTimeoutMilliseconds = 60;
        internal const int LiveBurstCacheMilliseconds = 250;
        internal const int TakeBurstCacheMilliseconds = 5000;
        internal const int UiaValuePatternId = 10002;
        internal const int UiaTextPatternId = 10014;
        internal const int ControlTypeComboBox = 50003;
        internal const int ControlTypeEdit = 50004;
        internal const int ControlTypeDocument = 50030;
        internal const int MaxTailChars = 512;
        internal const int MaxTextAfterChars = 64;
        internal const int MaxWindowTitleChars = 256;

        // Test seam: when non-null, replaces the real COM call (still runs through the timeout
        // and cache logic so tests can verify caching and hung-provider timeouts deterministically).
        internal static Func<IntPtr, IntPtr, PasswordCheckResult> ProbeOverride { get; set; }
        internal static Func<IntPtr, IntPtr, int, UiaTextTailResult> TailProbeOverride { get; set; }
        internal static Func<string, Func<string, string, bool>, Func<bool>, CaretMove> CaretMoveOverride { get; set; }
        internal static Func<long> ClockOverride { get; set; }
        internal static Func<IntPtr, string> WindowTitleOverride { get; set; }

        private const uint GA_ROOT = 2;

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetWindowTextLengthW", ExactSpelling = true)]
        private static extern int GetWindowTextLengthNative(IntPtr hwnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetWindowTextW", ExactSpelling = true)]
        private static extern int GetWindowTextNative(IntPtr hwnd, StringBuilder text, int maxCount);

        // Bounded, never-throwing window title read for context vocabulary (ephemeral only).
        internal static string GetWindowTitleSafe(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return "";
            try
            {
                Func<IntPtr, string> probe = WindowTitleOverride;
                if (probe != null)
                {
                    string custom = probe(hwnd);
                    if (String.IsNullOrEmpty(custom)) return "";
                    return custom.Length > MaxWindowTitleChars ? custom.Substring(0, MaxWindowTitleChars) : custom;
                }
                int length = GetWindowTextLengthNative(hwnd);
                if (length <= 0) return "";
                int capacity = (length > MaxWindowTitleChars ? MaxWindowTitleChars : length) + 1;
                StringBuilder buffer = new StringBuilder(capacity);
                int copied = GetWindowTextNative(hwnd, buffer, capacity);
                if (copied <= 0) return "";
                string title = buffer.ToString();
                if (title.Length > MaxWindowTitleChars) title = title.Substring(0, MaxWindowTitleChars);
                return title;
            }
            catch
            {
                return "";
            }
        }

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

            [PreserveSig]
            int ElementFromHandle(IntPtr hwnd, out IUIAutomationElement element);

            void _ElementFromPoint();

            [PreserveSig]
            int GetFocusedElement(out IUIAutomationElement element);
        }

        [ComImport]
        [Guid("D22108AA-8AC5-49A5-837B-37BBB3D7591E")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationElement
        {
            void _SetFocus();

            [PreserveSig]
            int GetRuntimeId([MarshalAs(UnmanagedType.SafeArray, SafeArraySubType = VarEnum.VT_I4)] out int[] runtimeId);

            void _02(); void _03(); void _04();
            void _05(); void _06(); void _07(); void _08(); void _09();
            void _10(); void _11(); void _12();

            [PreserveSig]
            int GetCurrentPattern(int patternId, [MarshalAs(UnmanagedType.IUnknown)] out object pattern);

            void _14(); void _15(); void _16();

            [PreserveSig] int get_CurrentProcessId(out int retVal);
            [PreserveSig] int get_CurrentControlType(out int retVal);
            void _19(); void _20(); void _21(); void _22(); void _23(); void _24();
            [PreserveSig] int get_CurrentIsEnabled(out int retVal);
            void _26(); void _27();
            void _28(); void _29(); void _30(); void _31();
            [PreserveSig] int get_CurrentIsPassword(out int retVal);
            [PreserveSig] int get_CurrentNativeWindowHandle(out IntPtr retVal);
        }

        [ComImport]
        [Guid("A94CD8B1-0844-4CD6-9D2D-640537AB39E9")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationValuePattern
        {
            void _SetValue();
            void _get_CurrentValue();

            [PreserveSig]
            int get_CurrentIsReadOnly(out int retVal);
        }

        [ComImport]
        [Guid("32EBA289-3583-42C9-9C59-3B6D9A1E9B6A")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationTextPattern
        {
            void _RangeFromPoint();
            void _RangeFromChild();

            [PreserveSig]
            int GetSelection(out IUIAutomationTextRangeArray ranges);

            void _GetVisibleRanges();

            [PreserveSig]
            int get_DocumentRange(out IUIAutomationTextRange range);
        }

        [ComImport]
        [Guid("CE4AE76A-E717-4C98-81EA-47371D028EB6")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationTextRangeArray
        {
            [PreserveSig]
            int get_Length(out int length);

            [PreserveSig]
            int GetElement(int index, out IUIAutomationTextRange element);
        }

        [ComImport]
        [Guid("A543CC6A-F4AE-494B-8239-C814481187A8")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IUIAutomationTextRange
        {
            [PreserveSig]
            int Clone(out IUIAutomationTextRange clone);

            void _Compare();

            [PreserveSig]
            int CompareEndpoints(int endpoint, IUIAutomationTextRange other, int otherEndpoint, out int result);

            void _ExpandToEnclosingUnit();
            void _FindAttribute();
            void _FindText();
            void _GetAttributeValue();
            void _GetBoundingRectangles();
            void _GetEnclosingElement();

            [PreserveSig]
            int GetText(int maxLength, [MarshalAs(UnmanagedType.BStr)] out string text);

            void _Move();

            [PreserveSig]
            int MoveEndpointByUnit(int endpoint, int unit, int count, out int moved);

            [PreserveSig]
            int MoveEndpointByRange(int endpoint, IUIAutomationTextRange other, int otherEndpoint);

            [PreserveSig]
            int Select();
        }

        private sealed class ProbeRequest
        {
            public readonly IntPtr Window;
            public readonly IntPtr Focus;
            public readonly Func<IntPtr, IntPtr, PasswordCheckResult> CustomProbe;
            public readonly long AskedAtMs = NowMs();
            public readonly int Take = takeCount;         // made under Sync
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

        private sealed class TailRequest
        {
            public readonly IntPtr Window;
            public readonly IntPtr Focus;
            public readonly int MaxChars;
            public readonly bool WithTextAfter;
            public readonly Func<IntPtr, IntPtr, int, UiaTextTailResult> CustomProbe;
            public Func<IUIAutomation, CaretMove> Move;   // set: moves the caret instead of reading
            public CaretMove Moved;
            public bool Completed;
            public UiaTextTailResult Result;
            public bool Started;                          // the worker has taken it

            public TailRequest(IntPtr window, IntPtr focus, int maxChars, bool withTextAfter, Func<IntPtr, IntPtr, int, UiaTextTailResult> customProbe)
            {
                Window = window;
                Focus = focus;
                MaxChars = maxChars;
                WithTextAfter = withTextAfter;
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
        private static readonly AutoResetEvent WakeTailWorker = new AutoResetEvent(false);

        private static Thread workerThread;
        private static ProbeRequest activeRequest;
        private static bool workerBusy;

        private static Thread tailWorkerThread;
        private static TailRequest activeTailRequest;
        private static int liveTailWaiters;
        private static bool tailWorkerBusy;

        private static IntPtr cachedWindow;
        private static IntPtr cachedFocus;
        private static long cachedAtMs;
        private static PasswordCheckResult cachedResult;
        private static bool hasCache;
        private static int takeCount;
        private static long askedAgainAtMs;
        private const int AskAgainMilliseconds = 1000;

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

        // While typing: asks again in the background when the answer is half as old as it may get, so that the next words
        // do not have to wait for a slow app. Only for the control the last answer was about.
        internal static void RenewTakeCache(IntPtr window)
        {
            lock (Sync)
            {
                if (!hasCache || workerBusy || cachedWindow != window || NowMs() - cachedAtMs < TakeBurstCacheMilliseconds / 2) return;
                StartProbeLocked(new ProbeRequest(cachedWindow, cachedFocus, ProbeOverride));
            }
        }

        // A new take: an answer to a question of the last one may be about another box of the same page.
        internal static void ForgetTakeAnswers()
        {
            lock (Sync)
            {
                takeCount++;
                askedAgainAtMs = NowMs() - AskAgainMilliseconds;
                hasCache = false;
            }
        }

        // Whether the app has said lately, and in this take, that no password box has the focus. If not, it is asked
        // again, once a second at most.
        internal static bool HasTakeAnswer(IntPtr window, IntPtr focus)
        {
            lock (Sync)
            {
                long now = NowMs();
                if (hasCache && cachedWindow == window && now - cachedAtMs < TakeBurstCacheMilliseconds) return true;
                if (!workerBusy && now - askedAgainAtMs >= AskAgainMilliseconds)
                {
                    askedAgainAtMs = now;
                    StartProbeLocked(new ProbeRequest(window, focus, ProbeOverride));
                }
                return false;
            }
        }

        private static void StartProbeLocked(ProbeRequest request)
        {
            EnsureWorkerLocked();
            activeRequest = request;
            workerBusy = true;
            WakeWorker.Set();
        }

        internal static PasswordCheckResult CheckForeground(IntPtr window, IntPtr focus, bool allowCache)
        {
            return CheckForeground(window, focus, allowCache, DefaultTimeoutMilliseconds);
        }

        internal static PasswordCheckResult CheckForeground(IntPtr window, IntPtr focus, bool allowCache, int timeoutMs)
        {
            return CheckForeground(window, focus, allowCache, timeoutMs, LiveBurstCacheMilliseconds);
        }

        internal static PasswordCheckResult CheckForeground(IntPtr window, IntPtr focus, bool allowCache, int timeoutMs, int cacheWindowMs)
        {
            return CheckForegroundCore(window, focus, allowCache, timeoutMs, true, cacheWindowMs);
        }

        private static PasswordCheckResult CheckForegroundCore(IntPtr window, IntPtr focus, bool allowCache, int timeoutMs, bool allowRetryAfterBusy, int cacheWindowMs)
        {
            if (window == IntPtr.Zero) return PasswordCheckResult.NotPassword;
            long now = NowMs();
            if (allowCache && cacheWindowMs > 0)
            {
                lock (Sync)
                {
                    if (hasCache && cachedWindow == window && cachedFocus == focus
                        && cachedResult == PasswordCheckResult.NotPassword
                        && now - cachedAtMs >= 0 && now - cachedAtMs < cacheWindowMs)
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
                    request = new ProbeRequest(window, focus, ProbeOverride);
                    StartProbeLocked(request);
                    started = true;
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
                // We waited for an earlier hung call to finish; retry at most once for our own target. Its answer counts
                // where a kept one does.
                return allowRetryAfterBusy ? CheckForegroundCore(window, focus, allowCache, wait, false, cacheWindowMs) : PasswordCheckResult.Unknown;
            }

            PasswordCheckResult result = request.Result;
            long completedAt = NowMs();
            lock (Sync)
            {
                if (request.Take != takeCount) return result; // a new take has begun: not kept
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
                        // Kept also when nobody waits for it any more; it is as old as its question.
                        if (req.Take == takeCount)
                        {
                            hasCache = req.Result == PasswordCheckResult.NotPassword;
                            cachedWindow = req.Window;
                            cachedFocus = req.Focus;
                            cachedAtMs = req.AskedAtMs;
                            cachedResult = req.Result;
                        }
                        Monitor.PulseAll(Sync);
                    }
                    req.Signal();
                }
            }
        }

        // Tail reads run on their own MTA worker so a hung tail provider can never make a
        // password check look busy (or vice versa).
        private static void EnsureTailWorkerLocked()
        {
            if (tailWorkerThread != null && tailWorkerThread.IsAlive) return;
            tailWorkerThread = new Thread(TailWorkerLoop);
            tailWorkerThread.Name = "Murmur.UiaTailRead";
            tailWorkerThread.IsBackground = true;
            tailWorkerThread.SetApartmentState(ApartmentState.MTA);
            tailWorkerThread.Start();
        }

        private static void TailWorkerLoop()
        {
            IUIAutomation uia = null;
            while (true)
            {
                WakeTailWorker.WaitOne();
                TailRequest req;
                lock (Sync) { req = activeTailRequest; }
                if (req == null) continue;
                try
                {
                    if (req.CustomProbe != null)
                    {
                        req.Result = req.CustomProbe(req.Window, req.Focus, req.MaxChars);
                    }
                    else
                    {
                        if (uia == null) uia = (IUIAutomation)new CUIAutomation();
                        if (req.Move != null) req.Moved = req.Move(uia);
                        else req.Result = QueryTailBeforeCaret(uia, req.Window, req.Focus, req.MaxChars, req.WithTextAfter);
                    }
                }
                catch
                {
                    req.Result = UnsupportedTail();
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
                        if (activeTailRequest == req) activeTailRequest = null;
                        tailWorkerBusy = false;
                        Monitor.PulseAll(Sync);
                    }
                    req.Signal();
                }
            }
        }

        private static UiaTextTailResult UnsupportedTail()
        {
            return new UiaTextTailResult(false, false, "", false);
        }

        private static UiaTextTailResult TimedOutTail()
        {
            return new UiaTextTailResult(false, false, "", true);
        }

        internal static UiaTextTailResult TryReadTailBeforeCaret(IntPtr window, IntPtr focus, int maxChars)
        {
            return TryReadTailBeforeCaret(window, focus, maxChars, DefaultTailTimeoutMilliseconds);
        }

        internal static UiaTextTailResult TryReadTailBeforeCaret(IntPtr window, IntPtr focus, int maxChars, int timeoutMs)
        {
            return TryReadTailBeforeCaret(window, focus, maxChars, timeoutMs, false);
        }

        internal static bool IsUiaTailBusy
        {
            get { lock (Sync) { return tailWorkerBusy || liveTailWaiters > 0; } }
        }

        // False when the worker was not free or had no answer in time.
        private static bool RunOnTailWorker(TailRequest request, int wait, bool lowPriority)
        {
            Stopwatch elapsed = Stopwatch.StartNew();
            lock (Sync)
            {
                if (lowPriority && (tailWorkerBusy || liveTailWaiters > 0)) return false;
                if (!lowPriority) liveTailWaiters++;
                try
                {
                    while (tailWorkerBusy)
                    {
                        int remaining = wait - (int)elapsed.ElapsedMilliseconds;
                        if (remaining <= 0 || !Monitor.Wait(Sync, remaining)) return false;
                    }
                    if (elapsed.ElapsedMilliseconds >= wait) return false;
                    EnsureTailWorkerLocked();
                    activeTailRequest = request;
                    request.Started = true;
                    tailWorkerBusy = true;
                    WakeTailWorker.Set();
                }
                finally
                {
                    if (!lowPriority) liveTailWaiters--;
                }
            }

            int requestWait = wait - (int)elapsed.ElapsedMilliseconds;
            if (requestWait <= 0) requestWait = 1;
            return request.Wait(requestWait);
        }

        // withTextAfter also reads the text after the caret and keeps both sides inside the box: in Chrome a
        // range grown from the caret runs on into the page. That costs several more calls into the editor, so
        // reads made while typing, which only compare the end of the text, never ask for it.
        internal static UiaTextTailResult TryReadTailBeforeCaret(IntPtr window, IntPtr focus, int maxChars, int timeoutMs,
            bool lowPriority, bool withTextAfter = false)
        {
            bool answersLater;
            return TryReadTailBeforeCaret(window, focus, maxChars, timeoutMs, lowPriority, withTextAfter, 0, null, out answersLater);
        }

        // For callers that cannot wait: an answer that takes longer than timeoutMs, but no more than lateMs after that,
        // goes to late on a pool thread. Asking again instead would get a slow box no further, as each question starts
        // at the beginning. answersLater: late will be called, exactly once, also when no answer came (TimedOut).
        internal static UiaTextTailResult TryReadTailBeforeCaret(IntPtr window, IntPtr focus, int maxChars, int timeoutMs,
            bool lowPriority, bool withTextAfter, int lateMs, Action<UiaTextTailResult> late, out bool answersLater)
        {
            answersLater = false;
            if (window == IntPtr.Zero) return UnsupportedTail();
            if (maxChars <= 0) return UnsupportedTail();
            int boundedMax = maxChars > MaxTailChars ? MaxTailChars : maxChars;
            int wait = timeoutMs > 0 ? timeoutMs : DefaultTailTimeoutMilliseconds;
            TailRequest request = new TailRequest(window, focus, boundedMax, withTextAfter, TailProbeOverride);
            if (RunOnTailWorker(request, wait, lowPriority)) return CheckedTail(request, boundedMax, withTextAfter);
            if (late != null)
            {
                answersLater = true;
                ThreadPool.QueueUserWorkItem(delegate
                {
                    bool answered = request.Started ? request.Wait(lateMs) : RunOnTailWorker(request, lateMs, false);
                    late(answered ? CheckedTail(request, boundedMax, withTextAfter) : TimedOutTail());
                });
            }
            return TimedOutTail();
        }

        private static UiaTextTailResult CheckedTail(TailRequest request, int boundedMax, bool withTextAfter)
        {
            UiaTextTailResult result = request.Result;
            if (result.ElementRuntimeId == null) result.ElementRuntimeId = "";
            LiveTargetEditableState editable = LiveTypingGuard.EvaluateEditable(result, null, null);
            result.EditableKnown = editable != LiveTargetEditableState.Unknown;
            result.IsEditable = editable == LiveTargetEditableState.Editable;
            if (!withTextAfter || result.IsPassword) result.TextAfter = null;
            if (result.IsPassword)
            {
                // Never surface text read from a password control to callers.
                result.Supported = false;
                result.HasSelection = false;
                result.TailText = "";
                return result;
            }
            if (result.TailText == null) result.TailText = "";
            if (result.TailText.Length > boundedMax) result.TailText = result.TailText.Substring(0, boundedMax);
            return result;
        }

        internal static bool EditorIdentityMatches(string expectedRuntimeId, string actualRuntimeId)
        {
            return String.IsNullOrEmpty(expectedRuntimeId)
                || String.Equals(expectedRuntimeId, actualRuntimeId, StringComparison.Ordinal);
        }

        internal static bool ProcessMatchesWindow(int elementPid, uint windowPid)
        {
            if (elementPid <= 0 || windowPid == 0) return true;
            return (uint)elementPid == windowPid;
        }

        internal static T ResolveTailElement<T>(Func<T> getFocused, Func<IntPtr, T> fromHandle,
            IntPtr window, IntPtr focus, Func<T, bool> matchesWindow, Action<T> release) where T : class
        {
            bool identityVerified;
            return ResolveTailElement(getFocused, fromHandle, window, focus, matchesWindow, release, out identityVerified);
        }

        internal static T ResolveTailElement<T>(Func<T> getFocused, Func<IntPtr, T> fromHandle,
            IntPtr window, IntPtr focus, Func<T, bool> matchesWindow, Action<T> release, out bool identityVerified) where T : class
        {
            identityVerified = false;
            T element = null;
            if (getFocused != null)
            {
                try { element = getFocused(); }
                catch { element = null; }
            }
            if (element != null)
            {
                if (matchesWindow != null)
                {
                    bool matches = false;
                    try { matches = matchesWindow(element); }
                    catch { matches = false; }
                    if (!matches)
                    {
                        if (release != null)
                        {
                            try { release(element); }
                            catch { }
                        }
                        // A focused element from a different window is never silently replaced
                        // by a handle-derived element.
                        return null;
                    }
                    identityVerified = true;
                }
                return element;
            }
            // Fallback to the focused handle is only for a missing focused element.
            // Only an explicit child focus HWND (focus != window) proves the logical
            // editor identity; a top-level window handle can resolve to a frame/browser root.
            if (focus != IntPtr.Zero && focus != window && fromHandle != null)
            {
                try { element = fromHandle(focus); }
                catch { element = null; }
                if (element != null) identityVerified = true;
            }
            // A bare top-level window fallback is allowed for inspection/refusal only and
            // never counts as identity-verified logical editor access.
            if (element == null && window != IntPtr.Zero && fromHandle != null)
            {
                try { element = fromHandle(window); }
                catch { element = null; }
            }
            return element;
        }

        private static IUIAutomationElement ResolveTailElement(IUIAutomation uia, IntPtr window, IntPtr focus, out bool identityVerified)
        {
            return ResolveTailElement<IUIAutomationElement>(
                delegate
                {
                    IUIAutomationElement focused = null;
                    int hr = uia.GetFocusedElement(out focused);
                    return hr == 0 ? focused : null;
                },
                delegate(IntPtr handle)
                {
                    IUIAutomationElement byHandle = null;
                    int hr = uia.ElementFromHandle(handle, out byHandle);
                    return hr == 0 ? byHandle : null;
                },
                window, focus,
                delegate(IUIAutomationElement element) { return MatchesWindow(element, window); },
                delegate(IUIAutomationElement element) { ReleaseComObject(element); },
                out identityVerified);
        }

        private static bool MatchesWindow(IUIAutomationElement element, IntPtr window)
        {
            if (element == null || window == IntPtr.Zero) return false;
            int elementPid;
            int hrPid;
            try { hrPid = element.get_CurrentProcessId(out elementPid); }
            catch { return false; }
            if (hrPid != 0 || elementPid <= 0) return false;
            uint windowPid;
            uint threadId;
            try { threadId = GetWindowThreadProcessId(window, out windowPid); }
            catch { return false; }
            if (threadId == 0 || windowPid == 0) return false;
            if (!ProcessMatchesWindow(elementPid, windowPid)) return false;
            IntPtr native;
            int hrHandle;
            try { hrHandle = element.get_CurrentNativeWindowHandle(out native); }
            catch { return false; }
            if (hrHandle == 0 && native != IntPtr.Zero)
            {
                if (native == window) return true;
                IntPtr elementRoot = GetAncestor(native, GA_ROOT);
                IntPtr windowRoot = GetAncestor(window, GA_ROOT);
                if (elementRoot != IntPtr.Zero && windowRoot != IntPtr.Zero && elementRoot != windowRoot) return false;
            }
            return true;
        }

        private static UiaTextTailResult PasswordTail(bool identityVerified)
        {
            UiaTextTailResult result = new UiaTextTailResult(false, false, "", false);
            result.IsPassword = true;
            result.IdentityVerified = identityVerified;
            return result;
        }

        private static string ReadElementRuntimeId(IUIAutomationElement element)
        {
            try
            {
                int[] id;
                if (element.GetRuntimeId(out id) != 0 || id == null) return "";
                return String.Join(",", Array.ConvertAll(id, part => part.ToString(CultureInfo.InvariantCulture)));
            }
            catch
            {
                return "";
            }
        }

        internal static UiaTextTailResult ReadTailForSelectionCount(int hrLength, int count, bool identityVerified,
            string runtimeId, Func<UiaTextTailResult> readSingleSelection)
        {
            if (hrLength != 0 || count <= 0) return UnsupportedTail();
            if (count > 1) return new UiaTextTailResult(true, true, "", false, false, identityVerified, runtimeId);
            return readSingleSelection();
        }

        // Grows one end of the range (0: start, 1: end) and pulls it back when it left the box.
        private static bool Grow(IUIAutomationTextRange range, int endpoint, int chars, IUIAutomationTextRange box)
        {
            int moved, beyond;
            if (range.MoveEndpointByUnit(endpoint, 0, chars, out moved) != 0) return false;
            if (box == null) return true;
            return range.CompareEndpoints(endpoint, box, endpoint, out beyond) == 0
                && ((chars < 0 ? beyond >= 0 : beyond <= 0) || range.MoveEndpointByRange(endpoint, box, endpoint) == 0);
        }

        private static string ReadTextAfter(IUIAutomationTextRange caret, IUIAutomationTextRange box)
        {
            IUIAutomationTextRange ahead = null;
            try
            {
                string text;
                if (caret.Clone(out ahead) != 0 || ahead == null || !Grow(ahead, 1, MaxTextAfterChars, box)
                    || ahead.GetText(MaxTextAfterChars, out text) != 0) return null;
                return text ?? "";
            }
            finally
            {
                ReleaseComObject(ahead);
            }
        }

        private static UiaTextTailResult ReadSingleSelectionTail(IUIAutomationTextPattern pattern, IUIAutomationTextRangeArray ranges, int maxChars,
            bool withTextAfter, bool identityVerified, string runtimeId)
        {
            IUIAutomationTextRange range, box = null;
            int hrElement = ranges.GetElement(0, out range);
            try
            {
                if (hrElement != 0 || range == null) return UnsupportedTail();
                string selected;
                if (range.GetText(1, out selected) != 0) return UnsupportedTail();
                if (!String.IsNullOrEmpty(selected))
                    return new UiaTextTailResult(true, true, "", false, false, identityVerified, runtimeId);

                string textAfter = null;
                if (withTextAfter && pattern.get_DocumentRange(out box) == 0 && box != null) textAfter = ReadTextAfter(range, box);
                // Expand only the start endpoint. The end stays at the caret.
                if (!Grow(range, 0, -maxChars, box)) return UnsupportedTail();
                string tail;
                if (range.GetText(maxChars, out tail) != 0) return UnsupportedTail();
                UiaTextTailResult result = new UiaTextTailResult(true, false, tail, false, false, identityVerified, runtimeId);
                result.TextAfter = textAfter;
                return result;
            }
            finally
            {
                ReleaseComObject(box);
                ReleaseComObject(range);
            }
        }

        private const int CaretMoveMs = 150;
        private const int MaxSearchAhead = 4096, MaxSearchBehind = 2048;

        // Puts the caret back to where after begins, the text that followed the dictation. Changes no text,
        // and success is no proof: the caller reads again before anything is typed. isPlace judges the text
        // before and after the place, mayMove is asked last. A place at the very end of the box is only
        // reported, as text typed after a Select there can get lost (Lexical, ProseMirror). Not on the UI thread.
        internal static CaretMove TryMoveCaret(IntPtr window, IntPtr focus, string editorRuntimeId, string after,
            Func<string, string, bool> isPlace, Func<bool> mayMove)
        {
            if (CaretMoveOverride != null) return CaretMoveOverride(after, isPlace, mayMove);
            Stopwatch elapsed = Stopwatch.StartNew();
            TailRequest request = new TailRequest(window, focus, 0, false, null);
            // A slow editor may answer long after the caller has given up.
            request.Move = uia => MoveCaret(uia, window, focus, editorRuntimeId, after, isPlace,
                () => elapsed.ElapsedMilliseconds < CaretMoveMs && mayMove());
            return RunOnTailWorker(request, CaretMoveMs, false) ? request.Moved : CaretMove.Timeout;
        }

        private static CaretMove MoveCaret(IUIAutomation uia, IntPtr window, IntPtr focus, string editorRuntimeId, string after,
            Func<string, string, bool> isPlace, Func<bool> mayMove)
        {
            bool identityVerified;
            IUIAutomationElement element = ResolveTailElement(uia, window, focus, out identityVerified);
            if (element == null) return CaretMove.Unreadable;
            object patternObject = null;
            try
            {
                int isPassword;
                if (element.get_CurrentIsPassword(out isPassword) != 0 || isPassword != 0) return CaretMove.Unreadable;
                if (!identityVerified || !String.Equals(ReadElementRuntimeId(element), editorRuntimeId, StringComparison.Ordinal)) return CaretMove.OtherBox;
                element.GetCurrentPattern(UiaTextPatternId, out patternObject);
                IUIAutomationTextPattern pattern = patternObject as IUIAutomationTextPattern;
                return pattern == null ? CaretMove.Unreadable : MoveCaret(pattern, after, isPlace, mayMove);
            }
            finally
            {
                ReleaseComObject(patternObject);
                ReleaseComObject(element);
            }
        }

        private static CaretMove MoveCaret(IUIAutomationTextPattern pattern, string after, Func<string, string, bool> isPlace, Func<bool> mayMove)
        {
            IUIAutomationTextRangeArray ranges = null;
            IUIAutomationTextRange caret = null, box = null, place = null, before = null;
            try
            {
                int count, fromEnd;
                string text;
                if (pattern.GetSelection(out ranges) != 0 || ranges == null || ranges.get_Length(out count) != 0 || count == 0) return CaretMove.Unreadable;
                if (count > 1) return CaretMove.Selection;
                if (ranges.GetElement(0, out caret) != 0 || caret == null || caret.GetText(1, out text) != 0
                    || pattern.get_DocumentRange(out box) != 0 || box == null) return CaretMove.Unreadable;
                if (!String.IsNullOrEmpty(text)) return CaretMove.Selection;
                if (!FindPlace(caret, box, after, out place, out fromEnd)
                    || place.Clone(out before) != 0 || before == null || !Grow(before, 0, -MaxTailChars, box) || before.GetText(-1, out text) != 0
                    || !isPlace(text, ReadTextAfter(place, box))) return CaretMove.NotFound;
                if (fromEnd == 0) return CaretMove.AtBoxEnd;
                if (!mayMove()) return CaretMove.Interrupted;
                return place.Select() == 0 ? CaretMove.Selected : CaretMove.Unreadable;
            }
            finally
            {
                ReleaseComObject(before);
                ReleaseComObject(place);
                ReleaseComObject(box);
                ReleaseComObject(caret);
                ReleaseComObject(ranges);
            }
        }

        // place becomes an empty range where after begins. Text that ran to the end of the box is counted back
        // from there; a longer one must stand exactly once around the caret.
        private static bool FindPlace(IUIAutomationTextRange caret, IUIAutomationTextRange box, string after, out IUIAutomationTextRange place, out int fromEnd)
        {
            fromEnd = -1;
            string ahead;
            if (after.Length < MaxTextAfterChars)
            {
                if (box.Clone(out place) != 0 || place == null || place.MoveEndpointByRange(0, box, 1) != 0
                    || !Grow(place, 0, -(after.Length + 32), box) || place.GetText(-1, out ahead) != 0) return false;
                fromEnd = LiveSeal.CharsFromEnd(ahead ?? "", after);
                return fromEnd >= 0 && place.MoveEndpointByRange(0, box, 1) == 0 && Step(place, -fromEnd);
            }
            string behind;
            int offset;
            return caret.Clone(out place) == 0 && place != null && place.MoveEndpointByRange(1, box, 1) == 0 && place.GetText(MaxSearchAhead, out ahead) == 0
                && place.MoveEndpointByRange(1, caret, 1) == 0 && Grow(place, 0, -MaxSearchBehind, box) && place.GetText(-1, out behind) == 0
                && LiveSeal.FindOnce(behind ?? "", ahead ?? "", after, out offset)
                && place.MoveEndpointByRange(0, caret, 0) == 0 && Step(place, offset);
        }

        // Moves an empty range by that many characters of text. Editors count an emoji or a line end
        // differently, so the text between the two places decides.
        private static bool Step(IUIAutomationTextRange range, int chars)
        {
            int endpoint = chars < 0 ? 0 : 1, left = chars;
            for (int i = 0; i < 4 && left != 0; i++)
            {
                int moved;
                string covered;
                if (range.MoveEndpointByUnit(endpoint, 0, left, out moved) != 0 || range.GetText(-1, out covered) != 0) return false;
                int length = (covered ?? "").Length;
                left = chars < 0 ? chars + length : chars - length;
            }
            return left == 0 && range.MoveEndpointByRange(1 - endpoint, range, endpoint) == 0;
        }

        private static UiaTextTailResult QueryTailBeforeCaret(IUIAutomation uia, IntPtr window, IntPtr focus, int maxChars, bool withTextAfter)
        {
            if (maxChars <= 0) return UnsupportedTail();
            IUIAutomationElement element = null;
            try
            {
                // Focused element first: browser, Electron and WinForms RichTextBox expose the
                // caret's text element here even when ElementFromHandle yields the top frame.
                bool identityVerified;
                element = ResolveTailElement(uia, window, focus, out identityVerified);
                if (element == null) return UnsupportedTail();

                // Password state must be read from this exact logical UIA element before any
                // text is extracted from it.
                int isPassword;
                int hrPassword;
                try { hrPassword = element.get_CurrentIsPassword(out isPassword); }
                catch { return PasswordTail(identityVerified); }
                if (hrPassword != 0 || isPassword != 0) return PasswordTail(identityVerified);
                UiaTextTailResult traits = ReadElementTraits(element);
                bool textPatternPresent;
                UiaTextTailResult tail = ReadElementTail(element, maxChars, withTextAfter, identityVerified, out textPatternPresent);
                // An unreadable tail still says what the element is. Every reader of the text checks
                // Supported first, so the identity alone authorizes nothing.
                tail.IdentityVerified = identityVerified;
                tail.ControlTypeId = traits.ControlTypeId;
                tail.IsEnabledKnown = traits.IsEnabledKnown;
                tail.IsEnabled = traits.IsEnabled;
                tail.TextPatternPresent = textPatternPresent;
                tail.ValuePatternPresent = traits.ValuePatternPresent;
                tail.ValueIsReadOnly = traits.ValueIsReadOnly;
                return tail;
            }
            finally
            {
                if (element != null) ReleaseComObject(element);
            }
        }

        private static UiaTextTailResult ReadElementTail(IUIAutomationElement element, int maxChars, bool withTextAfter, bool identityVerified,
            out bool textPatternPresent)
        {
            textPatternPresent = false;
            object patternObject = null;
            try
            {
                int hrPattern = element.GetCurrentPattern(UiaTextPatternId, out patternObject);
                IUIAutomationTextPattern pattern = patternObject as IUIAutomationTextPattern;
                if (hrPattern != 0 || pattern == null) return UnsupportedTail();
                textPatternPresent = true;
                string runtimeId = ReadElementRuntimeId(element);
                IUIAutomationTextRangeArray ranges;
                int hrSelection = pattern.GetSelection(out ranges);
                if (hrSelection != 0 || ranges == null) return UnsupportedTail();
                try
                {
                    int count;
                    int hrLength = ranges.get_Length(out count);
                    return ReadTailForSelectionCount(hrLength, count, identityVerified, runtimeId,
                        delegate { return ReadSingleSelectionTail(pattern, ranges, maxChars, withTextAfter, identityVerified, runtimeId); });
                }
                finally
                {
                    ReleaseComObject(ranges);
                }
            }
            finally
            {
                ReleaseComObject(patternObject); // one wrapper, whichever interface it was used through
            }
        }

        // Control type, enabled and read-only state only. A failed read leaves its field unknown.
        private static UiaTextTailResult ReadElementTraits(IUIAutomationElement element)
        {
            UiaTextTailResult traits = UnsupportedTail();
            object patternObject = null;
            try
            {
                int value;
                if (element.get_CurrentControlType(out value) == 0) traits.ControlTypeId = value;
                if (element.get_CurrentIsEnabled(out value) == 0)
                {
                    traits.IsEnabledKnown = true;
                    traits.IsEnabled = value != 0;
                }
                if (element.GetCurrentPattern(UiaValuePatternId, out patternObject) == 0)
                {
                    IUIAutomationValuePattern pattern = patternObject as IUIAutomationValuePattern;
                    if (pattern != null && pattern.get_CurrentIsReadOnly(out value) == 0)
                    {
                        traits.ValuePatternPresent = true;
                        traits.ValueIsReadOnly = value != 0;
                    }
                }
            }
            catch
            {
            }
            finally
            {
                ReleaseComObject(patternObject);
            }
            return traits;
        }

        private static void ReleaseComObject(object value)
        {
            try
            {
                if (value != null && Marshal.IsComObject(value)) Marshal.ReleaseComObject(value);
            }
            catch
            {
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

    // Detects an open IME composition string (e.g. a CJK candidate window) so live speculative
    // backspace patching can back off instead of corrupting pinyin/kana composition.
    public static class ImeState
    {
        private const int GCS_COMPSTR = 8;

        [DllImport("imm32.dll")]
        private static extern IntPtr ImmGetContext(IntPtr hWnd);

        [DllImport("imm32.dll", CharSet = CharSet.Unicode)]
        private static extern int ImmGetCompositionStringW(IntPtr hIMC, int dwIndex, IntPtr lpBuf, int dwBufLen);

        [DllImport("imm32.dll")]
        private static extern bool ImmReleaseContext(IntPtr hWnd, IntPtr hIMC);

        // Test seam: when non-null, replaces the imm32 query.
        public static Func<IntPtr, bool> ProbeOverride { get; set; }

        // Older seam alias kept for callers/tests using the explicit name.
        public static Func<IntPtr, bool> IsComposingOverride
        {
            get { return ProbeOverride; }
            set { ProbeOverride = value; }
        }

        public static bool IsComposing(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero) return false;
            Func<IntPtr, bool> probe = ProbeOverride;
            if (probe != null)
            {
                try { return probe(hwnd); }
                catch { return false; }
            }
            try
            {
                IntPtr context = ImmGetContext(hwnd);
                if (context == IntPtr.Zero) return false;
                try
                {
                    return ImmGetCompositionStringW(context, GCS_COMPSTR, IntPtr.Zero, 0) > 0;
                }
                finally
                {
                    ImmReleaseContext(hwnd, context);
                }
            }
            catch
            {
                return false;
            }
        }
    }
}
