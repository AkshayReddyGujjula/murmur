using System;
using System.Diagnostics;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using Murmur.App.Audio;

namespace Murmur.Tests.App
{
    internal static class AudioTests
    {
        private sealed class FakeMic : IMicNative
        {
            private readonly object gate = new object();
            private readonly string label;
            private readonly List<string> events;
            private AutoResetEvent callback;

            public readonly List<int> ThreadIds = new List<int>();
            public readonly ManualResetEventSlim OpenEntered = new ManualResetEventSlim(false);
            public readonly ManualResetEventSlim OpenRelease = new ManualResetEventSlim(true);
            public readonly ManualResetEventSlim CloseEntered = new ManualResetEventSlim(false);
            public readonly ManualResetEventSlim CloseRelease = new ManualResetEventSlim(true);

            public IntPtr Handle = new IntPtr(1);
            public int OpenResult;
            public int PrepareFailAt;
            public int AddBufferFailAt;
            public int StartResult;
            public int UnprepareStillPlaying;
            public bool EmitOnAdd;
            public short[] ResetPartial;
            private readonly Queue<IntPtr> queued = new Queue<IntPtr>();
            public int OpenCalls;
            public int PrepareCalls;
            public int AddCalls;
            public int StartCalls;
            public int ResetCalls;
            public int UnprepareCalls;
            public int CloseCalls;
            public int CloseResult;

            public FakeMic(string label, List<string> events)
            {
                this.label = label;
                this.events = events;
            }

            private void Record(string name)
            {
                lock (gate)
                {
                    ThreadIds.Add(Thread.CurrentThread.ManagedThreadId);
                }
                if (events != null)
                {
                    lock (events)
                    {
                        events.Add(label + ":" + name);
                    }
                }
            }

            public int Open(out IntPtr handle, AutoResetEvent callbackEvent)
            {
                Record("Open");
                lock (gate)
                {
                    OpenCalls++;
                    callback = callbackEvent;
                }
                OpenEntered.Set();
                OpenRelease.Wait(5000);
                lock (gate)
                {
                    if (OpenResult == 0)
                    {
                        handle = Handle;
                        return 0;
                    }
                    handle = IntPtr.Zero;
                    return OpenResult;
                }
            }

            public int PrepareHeader(IntPtr handle, IntPtr headerPtr, int headerSize)
            {
                Record("Prepare");
                lock (gate)
                {
                    PrepareCalls++;
                    if (PrepareFailAt > 0 && PrepareCalls == PrepareFailAt)
                    {
                        return 9;
                    }
                    return 0;
                }
            }

            public int AddBuffer(IntPtr handle, IntPtr headerPtr, int headerSize)
            {
                Record("AddBuffer");
                int call;
                bool emit;
                lock (gate)
                {
                    AddCalls++;
                    call = AddCalls;
                    emit = EmitOnAdd;
                    if (AddBufferFailAt > 0 && call == AddBufferFailAt)
                    {
                        return 5;
                    }
                }
                if (emit)
                {
                    FillDone(headerPtr, 0x2000);
                }
                else
                {
                    // Like the real driver: a requeued buffer is no longer done.
                    WAVEHDR header = (WAVEHDR)Marshal.PtrToStructure(headerPtr, typeof(WAVEHDR));
                    header.dwBytesRecorded = 0;
                    header.dwFlags = header.dwFlags & ~0x1u;
                    Marshal.StructureToPtr(header, headerPtr, false);
                    lock (gate) { queued.Enqueue(headerPtr); }
                }
                return 0;
            }

            // Completes the oldest queued buffers in order, each filled with its own sample
            // value, then signals the callback once.
            public void CompleteQueued(params short[] samples)
            {
                lock (gate)
                {
                    for (int i = 0; i < samples.Length; i++) CompleteLocked(queued.Dequeue(), samples[i], 512);
                    callback.Set();
                }
            }

            private static void CompleteLocked(IntPtr headerPtr, short sample, int count)
            {
                WAVEHDR header = (WAVEHDR)Marshal.PtrToStructure(headerPtr, typeof(WAVEHDR));
                for (int i = 0; i < count; i++) Marshal.WriteInt16(header.lpData, i * 2, sample);
                header.dwBytesRecorded = (uint)(count * 2);
                header.dwFlags = header.dwFlags | 0x1;
                Marshal.StructureToPtr(header, headerPtr, false);
            }

            public int Start(IntPtr handle)
            {
                Record("Start");
                lock (gate)
                {
                    StartCalls++;
                    return StartResult;
                }
            }

            public int Reset(IntPtr handle)
            {
                Record("Reset");
                lock (gate)
                {
                    ResetCalls++;
                    // waveInReset hands back every queued buffer, the oldest one partly filled.
                    while (queued.Count > 0)
                    {
                        IntPtr headerPtr = queued.Dequeue();
                        short[] partial = ResetPartial;
                        ResetPartial = null;
                        if (partial != null) CompleteLocked(headerPtr, partial[0], partial.Length);
                        else CompleteLocked(headerPtr, 0, 0);
                    }
                    return 0;
                }
            }

            public int UnprepareHeader(IntPtr handle, IntPtr headerPtr, int headerSize)
            {
                Record("Unprepare");
                lock (gate)
                {
                    UnprepareCalls++;
                    if (UnprepareStillPlaying > 0)
                    {
                        UnprepareStillPlaying--;
                        return MeterTeardown.StillPlaying;
                    }
                    return 0;
                }
            }

            public int Close(IntPtr handle)
            {
                Record("Close");
                lock (gate)
                {
                    CloseCalls++;
                }
                CloseEntered.Set();
                CloseRelease.Wait(5000);
                return CloseResult;
            }

            private void FillDone(IntPtr headerPtr, short sample)
            {
                AutoResetEvent eventHandle;
                lock (gate)
                {
                    eventHandle = callback;
                }
                if (eventHandle == null || headerPtr == IntPtr.Zero)
                {
                    return;
                }

                WAVEHDR header = (WAVEHDR)Marshal.PtrToStructure(headerPtr, typeof(WAVEHDR));
                for (int i = 0; i + 1 < (int)header.dwBufferLength; i += 2)
                {
                    Marshal.WriteInt16(header.lpData, i, sample);
                }
                header.dwBytesRecorded = header.dwBufferLength;
                header.dwFlags = header.dwFlags | 0x1;
                Marshal.StructureToPtr(header, headerPtr, false);
                try
                {
                    eventHandle.Set();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        private static void Check(bool ok, string name)
        {
            if (!ok)
            {
                throw new Exception(name);
            }
        }

        private static bool Near(float a, float b, float tol)
        {
            return Math.Abs((double)a - (double)b) <= (double)tol;
        }

        private static void WaitUntil(Func<bool> condition, string name)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(3);
            while (DateTime.UtcNow < deadline)
            {
                if (condition())
                {
                    return;
                }
                Thread.Sleep(5);
            }
            throw new Exception("timed out waiting for " + name);
        }

        private static void LongUptimePublishesFirstLevel()
        {
            FakeMic fake = new FakeMic("long uptime", null);
            fake.EmitOnAdd = true;
            int levels = 0;
            using (MicLevelMeter meter = new MicLevelMeter(delegate { return fake; }, delegate { return int.MinValue + 100; }))
            {
                meter.Level += delegate { Interlocked.Increment(ref levels); };
                meter.Start();
                WaitUntil(delegate { return levels > 0; }, "negative TickCount still publishes first level");
            }
            WaitUntil(delegate { return fake.CloseCalls == 1; }, "long uptime test releases device");
        }

        private static void RepeatedShutdownDrainsCallback(bool dispose)
        {
            FakeMic fake = new FakeMic("shutdown barrier", null);
            fake.EmitOnAdd = true;
            using (ManualResetEvent entered = new ManualResetEvent(false))
            using (ManualResetEvent release = new ManualResetEvent(false))
            using (ManualResetEvent secondEntered = new ManualResetEvent(false))
            using (ManualResetEvent secondDone = new ManualResetEvent(false))
            {
                MicLevelMeter meter = new MicLevelMeter(delegate { return fake; });
                meter.Level += delegate { entered.Set(); release.WaitOne(3000); };
                Thread first = new Thread(delegate() { if (dispose) meter.Dispose(); else meter.Stop(); });
                Thread second = new Thread(delegate() {
                    secondEntered.Set();
                    if (dispose) meter.Dispose(); else meter.Stop();
                    secondDone.Set();
                });
                first.IsBackground = second.IsBackground = true;
                try
                {
                    meter.Start();
                    Check(entered.WaitOne(2000), "shutdown barrier has an in-flight callback");
                    first.Start();
                    WaitUntil(delegate { return !meter.IsRunning; }, "first shutdown sets logical state");
                    second.Start();
                    Check(secondEntered.WaitOne(2000), "second shutdown starts");
                    Check(!secondDone.WaitOne(100), "repeated shutdown also drains in-flight callback");
                }
                finally
                {
                    release.Set();
                    if ((first.ThreadState & System.Threading.ThreadState.Unstarted) == 0) first.Join(2000);
                    if ((second.ThreadState & System.Threading.ThreadState.Unstarted) == 0) second.Join(2000);
                    meter.Dispose();
                }
            }
            WaitUntil(delegate { return fake.CloseCalls == 1; }, "shutdown barrier releases device");
        }

        private static void FailedCloseCannotOpenAnotherDevice()
        {
            FakeMic fake = new FakeMic("failed close", null);
            fake.CloseResult = 33;
            fake.CloseRelease.Reset();
            int errors = 0;
            MicLevelMeter meter = new MicLevelMeter(delegate { return fake; });
            meter.Error += delegate { Interlocked.Increment(ref errors); };
            try
            {
                meter.Start();
                WaitUntil(delegate { return fake.StartCalls == 1; }, "failed-close initial capture");
                meter.Stop();
                Check(fake.CloseEntered.Wait(2000), "failed close is pending");
                meter.Start();
                fake.CloseRelease.Set();
                WaitUntil(delegate { return errors > 0 && !meter.IsRunning; }, "failed close rejects queued restart");
                meter.Start();
                Check(!meter.IsRunning, "failed-close meter stays stopped");
                Check(fake.OpenCalls == 1, "failed close never overlaps another device");
            }
            finally { meter.Dispose(); fake.CloseRelease.Set(); }
        }

        private static void RestartBurstStaysBounded()
        {
            FakeMic fake = new FakeMic("burst", null);
            fake.CloseRelease.Reset();
            MicLevelMeter meter = new MicLevelMeter(delegate { return fake; });
            try
            {
                meter.Start();
                WaitUntil(delegate { return fake.StartCalls == 1; }, "burst initial capture");
                meter.Stop();
                Check(fake.CloseEntered.Wait(2000), "burst teardown is blocked");
                int before;
                using (Process own = Process.GetCurrentProcess()) before = own.Threads.Count;
                for (int i = 0; i < 24; i++) { meter.Start(); meter.Stop(); }
                Thread.Sleep(100);
                int after;
                using (Process own = Process.GetCurrentProcess()) after = own.Threads.Count;
                Check(after - before < 6, "restart burst must not accumulate waiting worker threads (grew " + (after - before) + ")");
                Check(fake.OpenCalls == 1, "restart burst cannot overlap the blocked device");
            }
            finally { meter.Dispose(); fake.CloseRelease.Set(); }
        }

        private static void BlockedOpenDoesNotBlockStartOrStop()
        {
            FakeMic fake = new FakeMic("open", null);
            fake.OpenRelease.Reset();
            MicLevelMeter meter = new MicLevelMeter(delegate { return fake; });

            DateTime started = DateTime.UtcNow;
            meter.Start();
            double startMs = (DateTime.UtcNow - started).TotalMilliseconds;
            Check(startMs < 1000, "Start returns while the driver open is blocked (took " + startMs + " ms)");
            Check(fake.OpenEntered.Wait(2000), "worker reached the blocked open");
            Check(meter.IsRunning, "meter is running while the open is pending");

            DateTime stopping = DateTime.UtcNow;
            meter.Stop();
            double stopMs = (DateTime.UtcNow - stopping).TotalMilliseconds;
            Check(stopMs < 1000, "Stop returns while the driver open is blocked (took " + stopMs + " ms)");
            Check(!meter.IsRunning, "Stop clears running before the driver open returns");

            fake.OpenRelease.Set();
            WaitUntil(delegate { return fake.CloseCalls == 1; }, "device close after a cancelled open");
            Check(fake.PrepareCalls == 0, "cancelled open never prepares buffers");
            Check(fake.StartCalls == 0, "cancelled open never starts capture");
            meter.Dispose();
        }

        private static void CancelledOpenCanRestart()
        {
            FakeMic fake = new FakeMic("cancel", null);
            fake.OpenRelease.Reset();
            int levels = 0;
            int errors = 0;
            MicLevelMeter meter = new MicLevelMeter(delegate { return fake; });
            meter.Level += delegate { Interlocked.Increment(ref levels); };
            meter.Error += delegate { Interlocked.Increment(ref errors); };

            meter.Start();
            Check(fake.OpenEntered.Wait(2000), "worker reached the open to cancel");
            meter.Stop();
            fake.OpenRelease.Set();
            WaitUntil(delegate { return fake.CloseCalls == 1; }, "cancelled open released");
            Check(errors == 0, "cancelled open does not report a driver error");

            fake.EmitOnAdd = true;
            meter.Start();
            WaitUntil(delegate { return fake.StartCalls == 1 && levels > 0; }, "restart after a cancelled open captures");
            Check(fake.OpenCalls == 2, "restart opens a fresh session, got " + fake.OpenCalls);
            meter.Stop();
            WaitUntil(delegate { return fake.CloseCalls == 2; }, "restarted session released");
            meter.Dispose();
        }

        private static void DisposeDuringOpen()
        {
            FakeMic fake = new FakeMic("dispose-open", null);
            fake.OpenRelease.Reset();
            int levels = 0;
            int errors = 0;
            MicLevelMeter meter = new MicLevelMeter(delegate { return fake; });
            meter.Level += delegate { Interlocked.Increment(ref levels); };
            meter.Error += delegate { Interlocked.Increment(ref errors); };

            meter.Start();
            Check(fake.OpenEntered.Wait(2000), "worker reached the open to dispose");
            meter.Dispose();
            Check(!meter.IsRunning, "dispose clears running while the open is pending");
            fake.OpenRelease.Set();
            WaitUntil(delegate { return fake.CloseCalls == 1; }, "dispose closes the opened device");
            Check(fake.PrepareCalls == 0, "dispose during open never prepares buffers");
            Check(fake.StartCalls == 0, "dispose during open never starts capture");
            Thread.Sleep(60);
            Check(levels == 0 && errors == 0, "dispose during open emits no callbacks");
        }

        private static void RestartWaitsForOldTeardown()
        {
            List<string> events = new List<string>();
            FakeMic first = new FakeMic("first", events);
            first.CloseRelease.Reset();
            FakeMic second = new FakeMic("second", events);
            Queue<FakeMic> queue = new Queue<FakeMic>();
            queue.Enqueue(first);
            queue.Enqueue(second);
            MicLevelMeter meter = new MicLevelMeter(delegate { return queue.Dequeue(); });

            meter.Start();
            WaitUntil(delegate { return first.StartCalls == 1; }, "first capture starts");

            DateTime stopping = DateTime.UtcNow;
            meter.Stop();
            double stopMs = (DateTime.UtcNow - stopping).TotalMilliseconds;
            Check(stopMs < 1000, "Stop returns while the driver close is blocked (took " + stopMs + " ms)");
            Check(first.CloseEntered.Wait(2000), "worker reached the blocked close");

            meter.Start();
            Check(meter.IsRunning, "restart is accepted while the old driver is closing");
            Thread.Sleep(100);
            Check(second.OpenCalls == 0, "restart does not open while the old session still releases the driver");

            first.CloseRelease.Set();
            WaitUntil(delegate { return second.StartCalls == 1; }, "restart opens after the old close");

            int closeIndex = -1;
            int openIndex = -1;
            lock (events)
            {
                for (int i = 0; i < events.Count; i++)
                {
                    if (events[i] == "first:Close")
                    {
                        closeIndex = i;
                    }
                    if (events[i] == "second:Open")
                    {
                        openIndex = i;
                    }
                }
            }
            Check(closeIndex >= 0, "old session recorded its close");
            Check(openIndex > closeIndex, "old close completes before the new open");

            meter.Stop();
            WaitUntil(delegate { return second.CloseCalls == 1; }, "second session released");
            meter.Dispose();
        }

        private static void SingleOwnerAndNoLevelsAfterStop()
        {
            FakeMic fake = new FakeMic("owner", null);
            fake.EmitOnAdd = true;
            int levels = 0;
            MicLevelMeter meter = new MicLevelMeter(delegate { return fake; });
            meter.Level += delegate { Interlocked.Increment(ref levels); };

            meter.Start();
            WaitUntil(delegate { return levels > 0; }, "capture emits a level");

            DateTime stopping = DateTime.UtcNow;
            meter.Stop();
            double stopMs = (DateTime.UtcNow - stopping).TotalMilliseconds;
            Check(stopMs < 1000, "Stop returns promptly during capture (took " + stopMs + " ms)");
            int afterStop = levels;
            Thread.Sleep(150);
            Check(levels == afterStop, "no level events after Stop returned (got " + levels + " after " + afterStop + ")");
            Check(!meter.IsRunning, "meter is stopped");

            WaitUntil(delegate { return fake.CloseCalls == 1; }, "meter device closes after stop");
            Check(fake.ThreadIds.Count > 0, "fake driver saw native calls");
            int owner = fake.ThreadIds[0];
            for (int i = 0; i < fake.ThreadIds.Count; i++)
            {
                Check(fake.ThreadIds[i] == owner, "all native calls use one owner thread");
            }
            Check(owner != Thread.CurrentThread.ManagedThreadId, "native calls never use the caller thread");
            meter.Dispose();
        }

        private static void NoCallbacksAfterDispose()
        {
            FakeMic fake = new FakeMic("dispose", null);
            fake.EmitOnAdd = true;
            int levels = 0;
            int errors = 0;
            MicLevelMeter meter = new MicLevelMeter(delegate { return fake; });
            meter.Level += delegate { Interlocked.Increment(ref levels); };
            meter.Error += delegate { Interlocked.Increment(ref errors); };

            meter.Start();
            WaitUntil(delegate { return levels > 0; }, "capture emits a level before dispose");
            meter.Dispose();
            int afterDispose = levels;
            Thread.Sleep(150);
            Check(levels == afterDispose, "no level events after Dispose returned");
            Check(errors == 0, "dispose during capture emits no error");
            WaitUntil(delegate { return fake.CloseCalls == 1; }, "dispose releases the device");
        }

        private static void OpenFaultReportsOnce()
        {
            FakeMic fake = new FakeMic("open-fault", null);
            fake.OpenResult = 100;
            int errors = 0;
            MicLevelMeter meter = new MicLevelMeter(delegate { return fake; });
            meter.Error += delegate { Interlocked.Increment(ref errors); };

            meter.Start();
            WaitUntil(delegate { return errors == 1 && !meter.IsRunning; }, "open failure is reported");
            Thread.Sleep(60);
            Check(errors == 1, "open failure reports exactly one error");
            Check(fake.PrepareCalls == 0, "failed open never prepares buffers");
            Check(fake.StartCalls == 0, "failed open never starts capture");
            Check(fake.CloseCalls == 0, "failed open without a handle does not close");
            meter.Dispose();
        }

        private static void PrepareFaultCleansUp()
        {
            FakeMic fake = new FakeMic("prepare-fault", null);
            fake.PrepareFailAt = 2;
            int errors = 0;
            MicLevelMeter meter = new MicLevelMeter(delegate { return fake; });
            meter.Error += delegate { Interlocked.Increment(ref errors); };

            meter.Start();
            WaitUntil(delegate { return errors == 1 && fake.CloseCalls == 1 && !meter.IsRunning; }, "prepare failure cleanup");
            Check(fake.PrepareCalls == 2, "prepare failure stops at the failed header");
            Check(fake.AddCalls == 1, "only the prepared header was queued");
            Check(fake.UnprepareCalls == 1, "only actually prepared headers are unprepared");
            Check(fake.ResetCalls == 1, "prepare failure still resets the device");
            Check(fake.StartCalls == 0, "prepare failure never starts capture");
            Thread.Sleep(60);
            Check(errors == 1, "prepare failure reports exactly one error");
            meter.Dispose();
        }

        private static void StartFaultCleansUp()
        {
            FakeMic fake = new FakeMic("start-fault", null);
            fake.StartResult = 7;
            int errors = 0;
            MicLevelMeter meter = new MicLevelMeter(delegate { return fake; });
            meter.Error += delegate { Interlocked.Increment(ref errors); };

            meter.Start();
            WaitUntil(delegate { return errors == 1 && fake.CloseCalls == 1 && !meter.IsRunning; }, "start failure cleanup");
            Check(fake.PrepareCalls == 4, "start failure prepared all buffers");
            Check(fake.AddCalls == 4, "start failure queued all buffers");
            Check(fake.UnprepareCalls == 4, "start failure unprepares all prepared buffers");
            Check(fake.ResetCalls == 1, "start failure resets the device");
            Thread.Sleep(60);
            Check(errors == 1, "start failure reports exactly one error");
            meter.Dispose();
        }

        private static void RearmFaultReportsOnceAndCleansUp()
        {
            FakeMic fake = new FakeMic("rearm-fault", null);
            fake.EmitOnAdd = true;
            fake.AddBufferFailAt = 5;
            int errors = 0;
            MicLevelMeter meter = new MicLevelMeter(delegate { return fake; });
            meter.Error += delegate { Interlocked.Increment(ref errors); };

            meter.Start();
            WaitUntil(delegate { return errors == 1 && fake.CloseCalls == 1 && !meter.IsRunning; }, "rearm failure cleanup");
            Check(fake.AddCalls == 5, "rearm failure stops after the first failed add, got " + fake.AddCalls);
            Check(fake.ResetCalls == 1, "rearm failure resets the device");
            Check(fake.UnprepareCalls == 4, "rearm failure unprepares every prepared buffer");
            Thread.Sleep(60);
            Check(errors == 1, "rearm failure reports exactly one error");
            meter.Dispose();
        }

        private static void StartAfterWorkerExit()
        {
            List<string> events = new List<string>();
            FakeMic failed = new FakeMic("failed", events);
            failed.OpenResult = 100;
            FakeMic good = new FakeMic("good", events);
            good.EmitOnAdd = true;
            Queue<FakeMic> queue = new Queue<FakeMic>();
            queue.Enqueue(failed);
            queue.Enqueue(good);
            int levels = 0;
            int errors = 0;
            MicLevelMeter meter = new MicLevelMeter(delegate { return queue.Dequeue(); });
            meter.Level += delegate { Interlocked.Increment(ref levels); };
            meter.Error += delegate { Interlocked.Increment(ref errors); };

            meter.Start();
            WaitUntil(delegate { return errors == 1 && !meter.IsRunning; }, "failed session ends");
            meter.Start();
            WaitUntil(delegate { return good.StartCalls == 1 && levels > 0; }, "start after a worker exit captures");
            Check(failed.CloseCalls == 0, "failed session had no device to close");
            meter.Stop();
            WaitUntil(delegate { return good.CloseCalls == 1; }, "post-failure session released");
            meter.Dispose();
        }

        private sealed class FakeWasapiPacket
        {
            public WasapiPacketStatus Status;
            public byte[] Data;
            public int Frames;
            public bool Silent;
            public int HResult;
        }

        private sealed class FakeWasapiCapture : IWasapiCapture
        {
            private readonly object gate = new object();
            private readonly string label;
            private readonly List<string> events;
            private readonly Queue<FakeWasapiPacket> packets = new Queue<FakeWasapiPacket>();
            private AutoResetEvent callback;

            public readonly List<int> ThreadIds = new List<int>();
            public readonly List<ApartmentState> Apartments = new List<ApartmentState>();
            public readonly ManualResetEventSlim OpenEntered = new ManualResetEventSlim(false);
            public readonly ManualResetEventSlim OpenRelease = new ManualResetEventSlim(true);
            public readonly ManualResetEventSlim CloseEntered = new ManualResetEventSlim(false);
            public readonly ManualResetEventSlim CloseRelease = new ManualResetEventSlim(true);
            public readonly ManualResetEventSlim ReadEntered = new ManualResetEventSlim(false);
            public readonly ManualResetEventSlim ReadRelease = new ManualResetEventSlim(true);

            public AudioFormat Format = new AudioFormat(AudioSampleEncoding.IeeeFloat, 48000, 2, 32, 32, 8, true);
            public int OpenResult;
            public string OpenError;
            public int StartResult;
            public bool BlockReads;
            public int OpenCalls;
            public int StartCalls;
            public int StopCalls;
            public int CloseCalls;

            public FakeWasapiCapture(string label, List<string> events)
            {
                this.label = label;
                this.events = events;
            }

            public void EnqueuePacket(byte[] data, int frames, bool silent)
            {
                AutoResetEvent ev;
                lock (gate)
                {
                    FakeWasapiPacket p = new FakeWasapiPacket();
                    p.Status = WasapiPacketStatus.Data;
                    p.Data = data;
                    p.Frames = frames;
                    p.Silent = silent;
                    packets.Enqueue(p);
                    ev = callback;
                }
                if (ev != null)
                {
                    try { ev.Set(); }
                    catch (ObjectDisposedException) { }
                }
            }

            public void EnqueueInvalidated()
            {
                EnqueueStatus(WasapiPacketStatus.DeviceInvalidated, WasapiNative.AudclntEDeviceInvalidated);
            }

            public void EnqueueStatus(WasapiPacketStatus status, int hresult)
            {
                AutoResetEvent ev;
                lock (gate)
                {
                    FakeWasapiPacket p = new FakeWasapiPacket();
                    p.Status = status;
                    p.HResult = hresult;
                    packets.Enqueue(p);
                    ev = callback;
                }
                if (ev != null)
                {
                    try { ev.Set(); }
                    catch (ObjectDisposedException) { }
                }
            }

            private void Record(string name)
            {
                lock (gate)
                {
                    ThreadIds.Add(Thread.CurrentThread.ManagedThreadId);
                    Apartments.Add(Thread.CurrentThread.GetApartmentState());
                }
                if (events != null)
                {
                    lock (events)
                    {
                        events.Add(label + ":" + name);
                    }
                }
            }

            public int Open(AutoResetEvent callbackEvent, out AudioFormat format, out string error)
            {
                Record("Open");
                lock (gate)
                {
                    OpenCalls++;
                    callback = callbackEvent;
                }
                OpenEntered.Set();
                OpenRelease.Wait(5000);
                lock (gate)
                {
                    if (OpenResult == 0)
                    {
                        format = Format;
                        error = null;
                        return 0;
                    }
                    format = null;
                    error = OpenError ?? "fake WASAPI open failure";
                    return OpenResult;
                }
            }

            public int Start()
            {
                Record("Start");
                AutoResetEvent ev;
                bool hasPackets;
                int result;
                lock (gate)
                {
                    StartCalls++;
                    result = StartResult;
                    ev = callback;
                    hasPackets = packets.Count > 0;
                }
                if (result == 0 && hasPackets && ev != null)
                {
                    try { ev.Set(); }
                    catch (ObjectDisposedException) { }
                }
                return result;
            }

            public WasapiPacketStatus ReadNextPacket(ref byte[] buffer, out int byteCount, out int frameCount, out bool silent, out int hresult)
            {
                Record("Read");
                if (BlockReads)
                {
                    ReadEntered.Set();
                    ReadRelease.Wait(5000);
                }
                byteCount = 0;
                frameCount = 0;
                silent = false;
                hresult = 0;
                FakeWasapiPacket p = null;
                lock (gate)
                {
                    if (packets.Count > 0)
                    {
                        p = packets.Dequeue();
                    }
                }
                if (p == null)
                {
                    return WasapiPacketStatus.Empty;
                }
                if (p.Status != WasapiPacketStatus.Data)
                {
                    hresult = p.HResult;
                    return p.Status;
                }
                frameCount = p.Frames;
                silent = p.Silent;
                if (p.Data != null && p.Data.Length > 0)
                {
                    if (buffer == null || buffer.Length < p.Data.Length)
                    {
                        buffer = new byte[p.Data.Length];
                    }
                    Buffer.BlockCopy(p.Data, 0, buffer, 0, p.Data.Length);
                    byteCount = p.Data.Length;
                }
                return WasapiPacketStatus.Data;
            }

            public void Stop()
            {
                Record("Stop");
                lock (gate)
                {
                    StopCalls++;
                }
            }

            public void Close()
            {
                Record("Close");
                lock (gate)
                {
                    CloseCalls++;
                }
                CloseEntered.Set();
                CloseRelease.Wait(5000);
            }
        }

        private static byte[] BuildWaveFormatEx(ushort tag, ushort channels, uint sampleRate, ushort bitsPerSample, ushort cbSize)
        {
            ushort blockAlign = (ushort)(channels * (bitsPerSample / 8));
            uint avgBytes = sampleRate * blockAlign;
            byte[] blob = new byte[18 + cbSize];
            WriteUInt16(blob, 0, tag);
            WriteUInt16(blob, 2, channels);
            WriteUInt32(blob, 4, sampleRate);
            WriteUInt32(blob, 8, avgBytes);
            WriteUInt16(blob, 12, blockAlign);
            WriteUInt16(blob, 14, bitsPerSample);
            WriteUInt16(blob, 16, cbSize);
            return blob;
        }

        private static byte[] BuildWaveFormatExtensible(ushort channels, uint sampleRate, ushort bitsPerSample, ushort validBits, Guid subFormat)
        {
            byte[] blob = BuildWaveFormatEx(AudioFormat.FormatTagExtensible, channels, sampleRate, bitsPerSample, 22);
            WriteUInt16(blob, 18, validBits);
            WriteUInt32(blob, 20, 3u);
            byte[] guidBytes = subFormat.ToByteArray();
            Buffer.BlockCopy(guidBytes, 0, blob, 24, 16);
            return blob;
        }

        private static void WriteUInt16(byte[] dst, int offset, ushort value)
        {
            dst[offset] = (byte)(value & 0xFF);
            dst[offset + 1] = (byte)((value >> 8) & 0xFF);
        }

        private static void WriteUInt32(byte[] dst, int offset, uint value)
        {
            dst[offset] = (byte)(value & 0xFF);
            dst[offset + 1] = (byte)((value >> 8) & 0xFF);
            dst[offset + 2] = (byte)((value >> 16) & 0xFF);
            dst[offset + 3] = (byte)((value >> 24) & 0xFF);
        }

        private static void TestFormatParsingAndDecoding()
        {
            AudioFormat fmt;
            string err;

            // 1. Plain IEEE float32 stereo 48 kHz
            byte[] f32Blob = BuildWaveFormatEx(AudioFormat.FormatTagIeeeFloat, 2, 48000, 32, 0);
            Check(AudioFormat.TryParse(f32Blob, out fmt, out err), "parse float32: " + err);
            Check(fmt.Encoding == AudioSampleEncoding.IeeeFloat && fmt.SampleRate == 48000 && fmt.Channels == 2 && fmt.BitsPerSample == 32 && !fmt.IsExtensible, "float32 fields match");

            byte[] f32Raw = new byte[16]; // 2 stereo frames
            Buffer.BlockCopy(BitConverter.GetBytes(0.6f), 0, f32Raw, 0, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(-0.2f), 0, f32Raw, 4, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(0.5f), 0, f32Raw, 8, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(0.5f), 0, f32Raw, 12, 4);
            float[] mono = new float[4];
            int decoded = PcmConverter.DecodeAndDownmixToMono(fmt, f32Raw, f32Raw.Length, mono, 4);
            Check(decoded == 2, "float32 decoded 2 frames");
            Check(Near(mono[0], 0.2f, 0.0001f), "stereo float32 downmix frame 0 = 0.2, got " + mono[0]);
            Check(Near(mono[1], 0.5f, 0.0001f), "stereo float32 downmix frame 1 = 0.5, got " + mono[1]);

            // 2. Plain PCM16 mono 44.1 kHz
            byte[] pcm16Blob = BuildWaveFormatEx(AudioFormat.FormatTagPcm, 1, 44100, 16, 0);
            Check(AudioFormat.TryParse(pcm16Blob, out fmt, out err), "parse pcm16: " + err);
            Check(fmt.Encoding == AudioSampleEncoding.Pcm && fmt.SampleRate == 44100 && fmt.Channels == 1 && fmt.BitsPerSample == 16, "pcm16 fields match");
            byte[] pcm16Raw = new byte[4];
            short sPos = 16384; // +0.5
            short sNeg = -16384; // -0.5
            WriteUInt16(pcm16Raw, 0, unchecked((ushort)sPos));
            WriteUInt16(pcm16Raw, 2, unchecked((ushort)sNeg));
            decoded = PcmConverter.DecodeAndDownmixToMono(fmt, pcm16Raw, pcm16Raw.Length, mono, 4);
            Check(decoded == 2 && Near(mono[0], 0.5f, 0.0001f) && Near(mono[1], -0.5f, 0.0001f), "pcm16 decoding matches");

            // 3. Packed PCM24 mono 48 kHz
            byte[] pcm24Blob = BuildWaveFormatEx(AudioFormat.FormatTagPcm, 1, 48000, 24, 0);
            Check(AudioFormat.TryParse(pcm24Blob, out fmt, out err), "parse pcm24: " + err);
            byte[] pcm24Raw = new byte[6];
            // +0.5 in 24-bit signed = 0x400000 -> LE: 00 00 40
            pcm24Raw[0] = 0x00; pcm24Raw[1] = 0x00; pcm24Raw[2] = 0x40;
            // -0.5 in 24-bit signed = -0x400000 = 0xC00000 -> LE: 00 00 C0
            pcm24Raw[3] = 0x00; pcm24Raw[4] = 0x00; pcm24Raw[5] = 0xC0;
            decoded = PcmConverter.DecodeAndDownmixToMono(fmt, pcm24Raw, pcm24Raw.Length, mono, 4);
            Check(decoded == 2 && Near(mono[0], 0.5f, 0.0001f) && Near(mono[1], -0.5f, 0.0001f), "packed pcm24 decoding matches");

            // 4. WAVE_FORMAT_EXTENSIBLE PCM24-in-32 stereo with dirty low padding byte
            byte[] pcm24In32Blob = BuildWaveFormatExtensible(2, 48000, 32, 24, AudioFormat.SubtypePcm);
            Check(AudioFormat.TryParse(pcm24In32Blob, out fmt, out err), "parse extensible pcm24-in-32: " + err);
            Check(fmt.IsExtensible && fmt.Encoding == AudioSampleEncoding.Pcm && fmt.BitsPerSample == 32 && fmt.ValidBitsPerSample == 24, "extensible pcm24-in-32 fields match");
            byte[] raw24In32 = new byte[8];
            // Left = 0x400000FF (valid top 24 bits = +0.5, dirty LSB = 0xFF)
            // Right = 0x000000FF (valid top 24 bits = 0.0, dirty LSB = 0xFF)
            // Average should be +0.25 exact (not polluted by 0xFF padding).
            WriteUInt32(raw24In32, 0, 0x400000FFu);
            WriteUInt32(raw24In32, 4, 0x000000FFu);
            decoded = PcmConverter.DecodeAndDownmixToMono(fmt, raw24In32, raw24In32.Length, mono, 4);
            Check(decoded == 1 && Near(mono[0], 0.25f, 0.000001f), "pcm24-in-32 masks padding LSBs and downmixes, got " + mono[0]);

            // 5. WAVE_FORMAT_EXTENSIBLE float32 4-channel downmix
            byte[] ext4ChBlob = BuildWaveFormatExtensible(4, 48000, 32, 32, AudioFormat.SubtypeIeeeFloat);
            Check(AudioFormat.TryParse(ext4ChBlob, out fmt, out err), "parse extensible 4ch float32: " + err);
            byte[] raw4Ch = new byte[16];
            Buffer.BlockCopy(BitConverter.GetBytes(1.0f), 0, raw4Ch, 0, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(0.5f), 0, raw4Ch, 4, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(-0.5f), 0, raw4Ch, 8, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(0.0f), 0, raw4Ch, 12, 4);
            decoded = PcmConverter.DecodeAndDownmixToMono(fmt, raw4Ch, raw4Ch.Length, mono, 4);
            Check(decoded == 1 && Near(mono[0], 0.25f, 0.0001f), "4-channel downmix average = 0.25, got " + mono[0]);

            // 6. Invalid format blobs rejected cleanly
            Check(!AudioFormat.TryParse((byte[])null, out fmt, out err), "null format rejected");
            Check(!AudioFormat.TryParse(new byte[10], out fmt, out err), "short format rejected");
            byte[] badExt = BuildWaveFormatExtensible(2, 48000, 32, 32, Guid.Empty);
            Check(!AudioFormat.TryParse(badExt, out fmt, out err), "unknown extensible subtype rejected");
            byte[] badTag = BuildWaveFormatEx(0x0055, 2, 48000, 16, 0);
            Check(!AudioFormat.TryParse(badTag, out fmt, out err), "unsupported tag rejected");
        }

        private static short[] ResampleOneShot(PcmResampler resampler, float[] input, bool flush)
        {
            short[] output = new short[resampler.MaxOutputSamples(input.Length) + 64];
            int n = resampler.Process(input, 0, input.Length, output, 0);
            if (flush)
            {
                n += resampler.Flush(output, n);
            }
            short[] exact = new short[n];
            Array.Copy(output, 0, exact, 0, n);
            return exact;
        }

        private static short[] ResampleChunked(PcmResampler resampler, float[] input, int[] chunkPattern, bool flush)
        {
            List<short> all = new List<short>();
            short[] tmp = new short[4096];
            int pos = 0;
            int step = 0;
            while (pos < input.Length)
            {
                int size = chunkPattern[step % chunkPattern.Length];
                if (pos + size > input.Length) size = input.Length - pos;
                int maxOut = resampler.MaxOutputSamples(size);
                if (tmp.Length < maxOut) tmp = new short[maxOut];
                int n = resampler.Process(input, pos, size, tmp, 0);
                for (int i = 0; i < n; i++) all.Add(tmp[i]);
                pos += size;
                step++;
            }
            if (flush)
            {
                int n = resampler.Flush(tmp, 0);
                for (int i = 0; i < n; i++) all.Add(tmp[i]);
            }
            return all.ToArray();
        }

        private static double MeasureRmsSteadyState(short[] samples, int trimEdges)
        {
            int start = trimEdges;
            int end = samples.Length - trimEdges;
            double sum = 0.0;
            for (int i = start; i < end; i++)
            {
                double v = (double)samples[i] / 32768.0;
                sum += v * v;
            }
            return Math.Sqrt(sum / (double)(end - start));
        }

        private static void TestResamplerCorrectness()
        {
            // 1. 1 kHz sine at 48 kHz -> 16 kHz preserves 1 kHz amplitude within tight tolerance.
            int len48 = 48000; // 1.0 s
            float[] sine1k = new float[len48];
            double amp = 0.5;
            for (int i = 0; i < len48; i++)
            {
                sine1k[i] = (float)(amp * Math.Sin(2.0 * Math.PI * 1000.0 * (double)i / 48000.0));
            }
            PcmResampler r48 = new PcmResampler(48000, 16000);
            short[] out1k = ResampleOneShot(r48, sine1k, true);
            Check(out1k.Length == 16000, "48k->16k 1s exact output length 16000, got " + out1k.Length);
            double expectedRms = amp / Math.Sqrt(2.0);
            double actualRms = MeasureRmsSteadyState(out1k, 200);
            double relErr = Math.Abs(actualRms - expectedRms) / expectedRms;
            Check(relErr < 0.01, "1 kHz sine 48k->16k amplitude preserved within 1% (relErr=" + relErr + ")");

            // 2. 10 kHz tone at 48 kHz -> 16 kHz (above 8 kHz Nyquist) attenuated > 40 dB.
            float[] sine10k = new float[len48];
            for (int i = 0; i < len48; i++)
            {
                sine10k[i] = (float)(0.8 * Math.Sin(2.0 * Math.PI * 10000.0 * (double)i / 48000.0));
            }
            r48.Reset();
            short[] out10k = ResampleOneShot(r48, sine10k, true);
            double input10kRms = 0.8 / Math.Sqrt(2.0);
            double output10kRms = MeasureRmsSteadyState(out10k, 200);
            double attenDb = output10kRms <= 1e-9 ? 120.0 : -20.0 * Math.Log10(output10kRms / input10kRms);
            Check(attenDb > 40.0, "10 kHz anti-aliasing attenuation > 40 dB, got " + attenDb + " dB");

            // 3. 44.1 kHz -> 16 kHz length ratio and passband accuracy.
            int len441 = 44100; // 1.0 s
            float[] sine441 = new float[len441];
            for (int i = 0; i < len441; i++)
            {
                sine441[i] = (float)(amp * Math.Sin(2.0 * Math.PI * 1000.0 * (double)i / 44100.0));
            }
            PcmResampler r441 = new PcmResampler(44100, 16000);
            short[] out441 = ResampleOneShot(r441, sine441, true);
            Check(out441.Length == 16000, "44.1k->16k 1s exact output length 16000, got " + out441.Length);
            double rms441 = MeasureRmsSteadyState(out441, 200);
            Check(Math.Abs(rms441 - expectedRms) / expectedRms < 0.01, "1 kHz sine 44.1k->16k preserved within 1%");

            // 4. Streaming in odd-sized packets equals one-shot bit-for-bit (both 48k and 44.1k).
            int[] oddPattern = new int[] { 1, 7, 13, 3, 257, 29, 101, 5, 19 };
            r48.Reset();
            short[] oneShot48 = ResampleOneShot(r48, sine1k, true);
            r48.Reset();
            short[] stream48 = ResampleChunked(r48, sine1k, oddPattern, true);
            Check(oneShot48.Length == stream48.Length, "48k streaming length equals one-shot");
            for (int i = 0; i < oneShot48.Length; i++)
            {
                if (oneShot48[i] != stream48[i])
                {
                    throw new Exception("48k streaming differed from one-shot at sample " + i);
                }
            }

            r441.Reset();
            short[] oneShot441 = ResampleOneShot(r441, sine441, true);
            r441.Reset();
            short[] stream441 = ResampleChunked(r441, sine441, oddPattern, true);
            Check(oneShot441.Length == stream441.Length, "44.1k streaming length equals one-shot");
            for (int i = 0; i < oneShot441.Length; i++)
            {
                if (oneShot441[i] != stream441[i])
                {
                    throw new Exception("44.1k streaming differed from one-shot at sample " + i);
                }
            }

            // 5. 16 kHz passthrough and interpolated fallback (44101 Hz -> 16 kHz).
            PcmResampler r16 = new PcmResampler(16000, 16000);
            float[] passIn = new float[] { 0f, 0.5f, -0.5f, 1.0f, -1.0f };
            short[] passOut = ResampleOneShot(r16, passIn, true);
            Check(passOut.Length == 5 && passOut[0] == 0 && passOut[1] == 16384 && passOut[2] == -16384 && passOut[3] == short.MaxValue && passOut[4] == short.MinValue, "16k passthrough exact");

            PcmResampler rOdd = new PcmResampler(44101, 16000);
            float[] oddTone = new float[44101];
            for (int i = 0; i < oddTone.Length; i++)
            {
                oddTone[i] = (float)(amp * Math.Sin(2.0 * Math.PI * 1000.0 * (double)i / 44101.0));
            }
            short[] outOdd = ResampleOneShot(rOdd, oddTone, true);
            Check(Math.Abs(outOdd.Length - 16000) <= 2, "44101->16k length near 16000, got " + outOdd.Length);
            double rmsOdd = MeasureRmsSteadyState(outOdd, 200);
            Check(Math.Abs(rmsOdd - expectedRms) / expectedRms < 0.02, "44101->16k interpolated fallback preserves 1 kHz");
        }

        private static void TestAudioFastPathEquivalence()
        {
            // 1. PcmConverter fast paths (mono f32, stereo f32, mono/stereo s16, 24-bit, 32-bit, 8-bit)
            // including NaN, +Inf, -Inf and random values match exact channel average.
            Random rng = new Random(12345);
            const int frames = 64;
            float[] monoOut = new float[frames];

            // Stereo float32 with special values
            AudioFormat stF32 = new AudioFormat(AudioSampleEncoding.IeeeFloat, 48000, 2, 32, 32, 8, false);
            byte[] rawStF32 = new byte[frames * 8];
            float[] expectedSt = new float[frames];
            for (int f = 0; f < frames; f++)
            {
                float a = f == 0 ? float.NaN : f == 1 ? float.PositiveInfinity : f == 2 ? float.NegativeInfinity : (float)(rng.NextDouble() * 2.0 - 1.0);
                float b = f == 3 ? float.NaN : f == 4 ? float.PositiveInfinity : (float)(rng.NextDouble() * 2.0 - 1.0);
                Buffer.BlockCopy(BitConverter.GetBytes(a), 0, rawStF32, f * 8, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(b), 0, rawStF32, f * 8 + 4, 4);
                double sum = 0.0;
                if (!float.IsNaN(a) && !float.IsInfinity(a)) sum += a;
                if (!float.IsNaN(b) && !float.IsInfinity(b)) sum += b;
                expectedSt[f] = (float)(sum * 0.5);
            }
            Check(PcmConverter.DecodeAndDownmixToMono(stF32, rawStF32, rawStF32.Length, monoOut, frames) == frames, "stereo f32 frame count");
            for (int f = 0; f < frames; f++)
                Check(monoOut[f] == expectedSt[f], "stereo f32 fast path exact match at " + f);

            // Mono float32 with special values
            AudioFormat moF32 = new AudioFormat(AudioSampleEncoding.IeeeFloat, 48000, 1, 32, 32, 4, false);
            byte[] rawMoF32 = new byte[frames * 4];
            float[] expectedMo = new float[frames];
            for (int f = 0; f < frames; f++)
            {
                float a = f == 0 ? float.NaN : f == 1 ? float.PositiveInfinity : f == 2 ? float.NegativeInfinity : (float)(rng.NextDouble() * 2.0 - 1.0);
                Buffer.BlockCopy(BitConverter.GetBytes(a), 0, rawMoF32, f * 4, 4);
                expectedMo[f] = (!float.IsNaN(a) && !float.IsInfinity(a)) ? a : 0f;
            }
            Check(PcmConverter.DecodeAndDownmixToMono(moF32, rawMoF32, rawMoF32.Length, monoOut, frames) == frames, "mono f32 frame count");
            for (int f = 0; f < frames; f++)
                Check(monoOut[f] == expectedMo[f], "mono f32 fast path exact match at " + f);

            // 2. PcmResampler.FloatToInt16 edge cases
            Check(PcmResampler.FloatToInt16(float.NaN) == 0, "FloatToInt16 NaN -> 0");
            Check(PcmResampler.FloatToInt16(float.PositiveInfinity) == 0, "FloatToInt16 +Inf -> 0");
            Check(PcmResampler.FloatToInt16(float.NegativeInfinity) == 0, "FloatToInt16 -Inf -> 0");
            Check(PcmResampler.FloatToInt16(1.0f) == short.MaxValue, "FloatToInt16 +1 -> MaxValue");
            Check(PcmResampler.FloatToInt16(-1.0f) == short.MinValue, "FloatToInt16 -1 -> MinValue");
            Check(PcmResampler.FloatToInt16(0.99999f) == short.MaxValue, "FloatToInt16 0.99999 -> MaxValue");
            Check(PcmResampler.FloatToInt16(-0.99999f) == short.MinValue, "FloatToInt16 -0.99999 -> MinValue");

            Random roundRng = new Random(13579);
            for (int i = 0; i < 20000; i++)
            {
                float sample = (float)(roundRng.NextDouble() * 2.0 - 1.0);
                short actual = PcmResampler.FloatToInt16(sample);
                double scaled = (double)sample * 32768.0;
                short expected;
                if (scaled >= 32767.0) expected = short.MaxValue;
                else expected = (short)Math.Round(scaled);
                int diff = Math.Abs((int)actual - (int)expected);
                if (diff > 1)
                {
                    throw new Exception("FloatToInt16 differed by " + diff + " at " + sample);
                }
            }

            // 3. TakeAudioBuffer.SnapshotInt16 / SnapshotFloat32 match Snapshot().ToInt16/ToFloat32 across segments
            TakeAudioBuffer buf = new TakeAudioBuffer(1000, 32, TimeSpan.FromMinutes(1), delegate { return DateTime.UtcNow; });
            Check(buf.SnapshotInt16().Length == 0 && buf.SnapshotFloat32().Length == 0, "empty direct snapshots");
            buf.Begin(1);
            short[] src = new short[137];
            for (int i = 0; i < src.Length; i++) src[i] = (short)((i * 513) - 32768);
            buf.Append(src, 0, src.Length);
            TakeAudioSnapshot snap = buf.Snapshot();
            short[] s16A = snap.ToInt16();
            short[] s16B = buf.SnapshotInt16();
            float[] f32A = snap.ToFloat32();
            float[] f32B = buf.SnapshotFloat32();
            Check(s16A.Length == src.Length && s16B.Length == src.Length && f32A.Length == src.Length && f32B.Length == src.Length, "direct snapshot lengths");
            for (int i = 0; i < src.Length; i++)
            {
                Check(s16A[i] == s16B[i] && s16B[i] == src[i], "SnapshotInt16 exact match at " + i);
                Check(f32A[i] == f32B[i], "SnapshotFloat32 exact match at " + i);
            }
            snap.Clear();
            buf.Discard();
        }

        private static void TestFourChannelFloat32AndCombinedRms()
        {
            Random rng = new Random(67890);
            const int frames = 300;
            AudioFormat f4 = new AudioFormat(AudioSampleEncoding.IeeeFloat, 48000, 4, 32, 32, 16, true);
            byte[] raw = new byte[frames * 16];
            float[] expected = new float[frames];
            for (int f = 0; f < frames; f++)
            {
                float[] ch = new float[4];
                for (int c = 0; c < 4; c++)
                {
                    if (f == 0 && c == 0) ch[c] = float.NaN;
                    else if (f == 0 && c == 1) ch[c] = float.PositiveInfinity;
                    else if (f == 1 && c == 2) ch[c] = float.NegativeInfinity;
                    else ch[c] = (float)(rng.NextDouble() * 2.0 - 1.0);
                    Buffer.BlockCopy(BitConverter.GetBytes(ch[c]), 0, raw, f * 16 + c * 4, 4);
                }
                double sum = 0.0;
                for (int c = 0; c < 4; c++)
                {
                    if (!float.IsNaN(ch[c]) && !float.IsInfinity(ch[c])) sum += ch[c];
                }
                expected[f] = (float)(sum * 0.25);
            }

            float[] mono = new float[frames];
            double sumSquares;
            int n = PcmConverter.DecodeAndDownmixToMono(f4, raw, raw.Length, mono, frames, out sumSquares);
            Check(n == frames, "4ch float32 fast path frame count");
            double expectedSumSquares = 0.0;
            for (int f = 0; f < frames; f++)
            {
                Check(mono[f] == expected[f], "4ch float32 fast path exact match at " + f);
                double v = (double)mono[f];
                expectedSumSquares += v * v;
            }
            Check(sumSquares == expectedSumSquares, "4ch float32 combined sum of squares matches second pass");

            // Fast path scratch growth beyond its initial 2048 floats.
            const int largeFrames = 1200;
            AudioFormat f4Large = new AudioFormat(AudioSampleEncoding.IeeeFloat, 48000, 4, 32, 32, 16, true);
            byte[] largeRaw = new byte[largeFrames * 16];
            float[] largeMono = new float[largeFrames];
            double largeSumSquares;
            int largeN = PcmConverter.DecodeAndDownmixToMono(f4Large, largeRaw, largeRaw.Length, largeMono, largeFrames, out largeSumSquares);
            Check(largeN == largeFrames && largeSumSquares == 0.0, "4ch float32 zero packet decodes after scratch growth");

            // Fallback path when a packet exceeds MaxScratchFloats (16384 floats = 4096 frames).
            const int hugeFrames = 5000;
            AudioFormat f4Huge = new AudioFormat(AudioSampleEncoding.IeeeFloat, 48000, 4, 32, 32, 16, true);
            byte[] hugeRaw = new byte[hugeFrames * 16];
            float[] hugeMono = new float[hugeFrames];
            for (int f = 0; f < hugeFrames; f++)
            {
                float sample = (float)((f % 7 - 3) * 0.1);
                byte[] bytes = BitConverter.GetBytes(sample);
                for (int c = 0; c < 4; c++)
                {
                    Buffer.BlockCopy(bytes, 0, hugeRaw, f * 16 + c * 4, 4);
                }
            }
            double hugeSumSquares;
            int hugeN = PcmConverter.DecodeAndDownmixToMono(f4Huge, hugeRaw, hugeRaw.Length, hugeMono, hugeFrames, out hugeSumSquares);
            double expectedHugeSum = 0.0;
            for (int f = 0; f < hugeFrames; f++)
            {
                float expectedSample = (float)((f % 7 - 3) * 0.1);
                Check(hugeMono[f] == expectedSample, "4ch float32 fallback exact match at " + f);
                double v = (double)hugeMono[f];
                expectedHugeSum += v * v;
            }
            Check(hugeN == hugeFrames && hugeSumSquares == expectedHugeSum, "4ch float32 fallback combined sum of squares");

            // Combined sum-of-squares matches a second pass for the other decode paths.
            CheckCombinedSumSquares(new AudioFormat(AudioSampleEncoding.IeeeFloat, 48000, 2, 32, 32, 8, false), 64, 8);
            CheckCombinedSumSquares(new AudioFormat(AudioSampleEncoding.IeeeFloat, 48000, 1, 32, 32, 4, false), 64, 4);
            CheckCombinedSumSquares(new AudioFormat(AudioSampleEncoding.Pcm, 48000, 2, 16, 16, 4, false), 64, 4);
            CheckCombinedSumSquares(new AudioFormat(AudioSampleEncoding.Pcm, 48000, 1, 24, 24, 3, false), 64, 3);
            CheckCombinedSumSquares(new AudioFormat(AudioSampleEncoding.Pcm, 48000, 2, 32, 32, 8, false), 64, 8);
            CheckCombinedSumSquares(new AudioFormat(AudioSampleEncoding.Pcm, 48000, 2, 8, 8, 2, false), 64, 2);
        }

        private static void CheckCombinedSumSquares(AudioFormat format, int frames, int blockAlign)
        {
            Random rng = new Random(24680 + frames + blockAlign);
            byte[] raw = new byte[frames * blockAlign];
            for (int i = 0; i < raw.Length; i++) raw[i] = (byte)rng.Next(256);
            float[] mono = new float[frames];
            double sumSquares;
            int n = PcmConverter.DecodeAndDownmixToMono(format, raw, raw.Length, mono, frames, out sumSquares);
            double expected = 0.0;
            for (int f = 0; f < n; f++)
            {
                double v = (double)mono[f];
                expected += v * v;
            }
            Check(n == frames, "combined decode frame count for " + format.ToString());
            Check(sumSquares == expected, "combined sum of squares matches second pass for " + format.ToString());
        }

        private static void TestWasapiFourChannelCapture()
        {
            FakeWasapiCapture fake = new FakeWasapiCapture("wasapi-4ch", null);
            fake.Format = new AudioFormat(AudioSampleEncoding.IeeeFloat, 48000, 4, 32, 32, 16, true);
            TakeAudioBuffer takeBuf = new TakeAudioBuffer();
            takeBuf.Begin(11);

            int frames = 4800;
            byte[] packet = new byte[frames * 16];
            for (int i = 0; i < frames; i++)
            {
                float s = (float)(0.5 * Math.Sin(2.0 * Math.PI * 1000.0 * (double)i / 48000.0));
                byte[] bytes = BitConverter.GetBytes(s);
                for (int c = 0; c < 4; c++)
                {
                    Buffer.BlockCopy(bytes, 0, packet, i * 16 + c * 4, 4);
                }
            }
            fake.EnqueuePacket(packet, frames, false);

            List<float> levels = new List<float>();
            int tick = 1000;
            MicLevelMeter meter = new MicLevelMeter(
                delegate { return fake; },
                null,
                takeBuf,
                delegate { return tick; });
            meter.Level += delegate(float v) { lock (levels) { levels.Add(v); } };

            try
            {
                meter.Start();
                WaitUntil(delegate { return takeBuf.SampleCount >= 1500 && levels.Count >= 1; }, "4ch WASAPI captures sine and emits level");
                Check(levels[0] > 0.5f, "4ch WASAPI sine level emitted, got " + levels[0]);
                short[] captured = takeBuf.SnapshotInt16();
                double sineRms = MeasureRmsSteadyState(captured, 200);
                Check(sineRms > 0.25, "4ch WASAPI captured audio has expected sine energy, got " + sineRms);
                meter.Stop();
                WaitUntil(delegate { return fake.CloseCalls == 1; }, "4ch WASAPI device closed after Stop");
            }
            finally
            {
                meter.Dispose();
                takeBuf.Discard();
            }
        }

        private static void TestTakeAudioBuffer()
        {
            // Verify default production constants (64 KB segments, 15 min = 28.8 MB cap).
            Check(TakeAudioBuffer.SegmentSamples == 32768, "segment size is 32768 shorts (64 KB)");
            Check(TakeAudioBuffer.MaxSamples == 14400000, "hard cap is 15 minutes at 16 kHz (14,400,000 samples / 28.8 MB)");

            DateTime now = new DateTime(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);
            // Small cap & segment size so we exercise multi-segment chunking and truncation quickly.
            TakeAudioBuffer buf = new TakeAudioBuffer(100, 32, TimeSpan.FromMinutes(10), delegate { return now; });
            List<string> diags = new List<string>();
            buf.Diagnostic += delegate(string line) { diags.Add(line); };

            // Begin + multi-segment append + cap/truncation + single diagnostic
            buf.Begin(1);
            short[] chunk = new short[40];
            for (int i = 0; i < chunk.Length; i++) chunk[i] = (short)(100 + i);
            buf.Append(chunk, 0, 40);
            Check(buf.SampleCount == 40 && !buf.IsTruncated, "first append 40 samples across 2 segments");
            buf.Append(chunk, 0, 40);
            Check(buf.SampleCount == 80 && !buf.IsTruncated, "second append 80 samples");
            buf.Append(chunk, 0, 40); // exceeds cap of 100 -> writes 20, flags truncated once
            Check(buf.SampleCount == 100 && buf.IsTruncated, "cap stops at 100 samples and flags truncated");
            buf.Append(chunk, 0, 40); // beyond cap -> ignored, no duplicate diagnostic
            Check(buf.SampleCount == 100 && diags.Count == 1, "truncation diagnostic fires once");

            // Snapshot exports both s16 and float32 accurately
            short[] s16 = buf.SnapshotInt16();
            float[] f32 = buf.SnapshotFloat32();
            Check(s16.Length == 100 && f32.Length == 100, "snapshot lengths match");
            Check(s16[0] == 100 && s16[39] == 139 && s16[40] == 100 && s16[99] == 119, "snapshot s16 contents match across segments");
            Check(Near(f32[0], 100f / 32768f, 0.00001f), "snapshot float32 matches s16");

            // End stops further appends
            buf.End();
            short[][] segRefs = buf.PeekSegmentsForTest();
            Check(segRefs.Length == 4, "100 samples with 32-sample segments allocated 4 segments");
            bool hadNonZero = false;
            for (int i = 0; i < segRefs[0].Length; i++) if (segRefs[0][i] != 0) { hadNonZero = true; break; }
            Check(hadNonZero, "segment contains audio before Discard");

            // Discard overwrites all segments with zeros
            TakeAudioSnapshot keptSnap = buf.Snapshot();
            buf.Discard();
            Check(buf.SampleCount == 0 && !buf.IsTruncated && buf.TakeId == 0, "Discard resets state");
            for (int s = 0; s < segRefs.Length; s++)
            {
                for (int i = 0; i < segRefs[s].Length; i++)
                {
                    if (segRefs[s][i] != 0) throw new Exception("Discard did not overwrite segment memory with zeros");
                }
            }
            // Existing snapshot was copied so it remains intact until caller clears it
            Check(keptSnap.ToInt16()[0] == 100, "existing snapshot survives buffer Discard");
            keptSnap.Clear();

            // Rescue retention lifecycle: failure keeps audio until next take or 10 minutes
            buf.Begin(2);
            buf.Append(chunk, 0, 30);
            buf.End();
            buf.Append(chunk, 0, 10); // ignored after End
            Check(buf.SampleCount == 30, "Append ignored after End");
            buf.KeepForRescue(1); // stale id ignored
            TakeAudioSnapshot rescue;
            Check(!buf.TryGetRescueAudio(out rescue), "stale KeepForRescue does not retain");
            buf.KeepForRescue(2);
            Check(buf.HasRescueAudio && buf.TryGetRescueAudio(out rescue) && rescue.TakeId == 2 && rescue.SampleCount == 30, "KeepForRescue retains failed take");

            // 9m59s -> still available; 10m00s -> expired & zeroed
            short[][] rescueSegs = buf.PeekSegmentsForTest();
            now = now.AddMinutes(9).AddSeconds(59);
            Check(buf.TryGetRescueAudio(out rescue), "rescue audio still available at 9m59s");
            now = now.AddSeconds(1);
            Check(!buf.TryGetRescueAudio(out rescue) && !buf.HasRescueAudio, "rescue audio expires at 10m00s");
            for (int i = 0; i < rescueSegs[0].Length; i++)
            {
                if (rescueSegs[0][i] != 0) throw new Exception("expired rescue audio was not zeroed");
            }

            // Starting next take immediately overwrites prior rescue audio
            buf.Begin(3);
            buf.Append(chunk, 0, 20);
            buf.KeepForRescue(3);
            short[][] take3Segs = buf.PeekSegmentsForTest();
            Check(buf.HasRescueAudio, "take 3 retained for rescue");
            buf.Begin(4);
            Check(!buf.HasRescueAudio && buf.TakeId == 4 && buf.SampleCount == 0, "next take immediately clears prior rescue audio");
            for (int i = 0; i < take3Segs[0].Length; i++)
            {
                if (take3Segs[0][i] != 0) throw new Exception("Begin did not overwrite prior rescue audio");
            }

            // MarkUnavailable clears audio and rejects appends / rescue
            buf.Append(chunk, 0, 15);
            buf.MarkUnavailable("WASAPI init failed");
            Check(!buf.IsAvailable && buf.SampleCount == 0, "MarkUnavailable clears partial audio");
            buf.Append(chunk, 0, 15);
            Check(buf.SampleCount == 0, "Append ignored while unavailable");
            buf.KeepForRescue(4);
            Check(!buf.TryGetRescueAudio(out rescue), "unavailable take cannot be rescued");
        }

        private static void TestWasapiCaptureAndSilentFlag()
        {
            FakeWasapiCapture fake = new FakeWasapiCapture("wasapi-ok", null);
            TakeAudioBuffer takeBuf = new TakeAudioBuffer();
            takeBuf.Begin(1);

            // Build 4800 stereo float32 frames (100 ms at 48 kHz) of 1 kHz sine (0.5 amp)
            int frames = 4800;
            byte[] sinePacket = new byte[frames * 8];
            for (int i = 0; i < frames; i++)
            {
                float s = (float)(0.5 * Math.Sin(2.0 * Math.PI * 1000.0 * (double)i / 48000.0));
                byte[] b = BitConverter.GetBytes(s);
                Buffer.BlockCopy(b, 0, sinePacket, i * 8, 4);
                Buffer.BlockCopy(b, 0, sinePacket, i * 8 + 4, 4);
            }
            fake.EnqueuePacket(sinePacket, frames, false);

            List<float> levels = new List<float>();
            int tick = 1000;
            MicLevelMeter meter = new MicLevelMeter(
                delegate { return fake; },
                null,
                takeBuf,
                delegate { return tick; });
            meter.Level += delegate(float v) { lock (levels) { levels.Add(v); } };

            try
            {
                meter.Start();
                WaitUntil(delegate { return takeBuf.SampleCount >= 1500 && levels.Count >= 1; }, "WASAPI captures sine into TakeAudioBuffer and emits level");

                // Now push a SILENT packet whose payload contains non-zero full-scale garbage bytes.
                int beforeSilent = takeBuf.SampleCount;
                byte[] garbage = new byte[480 * 8];
                for (int i = 0; i < garbage.Length; i++) garbage[i] = 0x3F;
                tick += 50;
                fake.EnqueuePacket(garbage, 480, true);
                WaitUntil(delegate { return takeBuf.SampleCount >= beforeSilent + 150 && levels.Count >= 2; }, "SILENT packet processed");

                meter.Stop();
                WaitUntil(delegate { return fake.CloseCalls == 1; }, "WASAPI device closed after Stop");

                // Verify MTA single owner thread
                Check(fake.ThreadIds.Count > 0, "WASAPI saw calls");
                int owner = fake.ThreadIds[0];
                Check(owner != Thread.CurrentThread.ManagedThreadId, "WASAPI runs on dedicated background thread");
                for (int i = 0; i < fake.ThreadIds.Count; i++)
                {
                    Check(fake.ThreadIds[i] == owner, "all WASAPI calls share single owner thread");
                    Check(fake.Apartments[i] == ApartmentState.MTA, "WASAPI thread is MTA");
                }

                // Verify sine level > 0.5 and silent packet level == 0
                Check(levels[0] > 0.5f, "sine level emitted via WASAPI, got " + levels[0]);
                Check(levels[1] == 0f, "AUDCLNT_BUFFERFLAGS_SILENT produces 0 meter level, got " + levels[1]);

                // Verify tail samples from the silent packet settle to 0 (not garbage)
                short[] captured = takeBuf.SnapshotInt16();
                double sineRms = MeasureRmsSteadyState(captured, 200);
                Check(sineRms > 0.25, "captured 16 kHz take audio has expected sine energy, got " + sineRms);
                int silentTailStart = captured.Length - 60;
                for (int i = silentTailStart; i < captured.Length; i++)
                {
                    if (Math.Abs((int)captured[i]) > 2)
                    {
                        throw new Exception("SILENT packet produced non-zero PCM sample " + captured[i] + " at " + i);
                    }
                }
            }
            finally
            {
                meter.Dispose();
                takeBuf.Discard();
            }
        }

        private static void TestWasapiDeviceInvalidated()
        {
            FakeWasapiCapture fake = new FakeWasapiCapture("wasapi-inv", null);
            TakeAudioBuffer takeBuf = new TakeAudioBuffer();
            takeBuf.Begin(7);

            // One valid packet followed by AUDCLNT_E_DEVICE_INVALIDATED
            byte[] packet = new byte[480 * 8];
            for (int i = 0; i < 480; i++)
            {
                byte[] b = BitConverter.GetBytes(0.25f);
                Buffer.BlockCopy(b, 0, packet, i * 8, 4);
                Buffer.BlockCopy(b, 0, packet, i * 8 + 4, 4);
            }
            fake.EnqueuePacket(packet, 480, false);
            fake.EnqueueInvalidated();

            List<string> errors = new List<string>();
            MicLevelMeter meter = new MicLevelMeter(
                delegate { return fake; },
                null,
                takeBuf,
                delegate { return Environment.TickCount; });
            meter.Error += delegate(string msg) { lock (errors) { errors.Add(msg); } };

            try
            {
                meter.Start();
                WaitUntil(delegate { return errors.Count == 1 && !meter.IsRunning && fake.CloseCalls == 1; }, "device invalidated stops gracefully and reports once");
                Thread.Sleep(60);
                Check(errors.Count == 1, "device invalidated reports exactly one error");
                Check(takeBuf.SampleCount > 0, "audio captured before device invalidation is preserved");
            }
            finally
            {
                meter.Dispose();
                takeBuf.Discard();
            }
        }

        private static void TestWasapiFallbackToWaveIn()
        {
            FakeWasapiCapture badWasapi = new FakeWasapiCapture("wasapi-fail", null);
            badWasapi.OpenResult = unchecked((int)0x88890004);
            badWasapi.OpenError = "simulated WASAPI init failure";

            FakeMic fallbackMic = new FakeMic("wavein-fallback", null);
            fallbackMic.EmitOnAdd = true;

            TakeAudioBuffer takeBuf = new TakeAudioBuffer();
            takeBuf.Begin(9);

            int levels = 0;
            int errors = 0;
            List<string> diags = new List<string>();
            MicLevelMeter meter = new MicLevelMeter(
                delegate { return badWasapi; },
                delegate { return fallbackMic; },
                takeBuf,
                delegate { return Environment.TickCount; });
            meter.Level += delegate { Interlocked.Increment(ref levels); };
            meter.Error += delegate { Interlocked.Increment(ref errors); };
            meter.Diagnostic += delegate(string d) { lock (diags) { diags.Add(d); } };

            try
            {
                meter.Start();
                WaitUntil(delegate { return fallbackMic.StartCalls == 1 && levels > 0; }, "WASAPI failure falls back to waveIn meter");
                Check(errors == 0, "successful waveIn fallback emits no user error");
                Check(takeBuf.IsAvailable && takeBuf.SampleCount > 0, "waveIn fallback records into the take buffer");
                Check(badWasapi.CloseCalls == 1, "failed WASAPI instance was cleaned up");
                Check(diags.Count > 0, "fallback logged a diagnostic");

                meter.Stop();
                WaitUntil(delegate { return fallbackMic.CloseCalls == 1; }, "fallback waveIn closed after Stop");
            }
            finally
            {
                meter.Dispose();
                takeBuf.Discard();
            }

            // Also verify WASAPI Start() failure falls back to a recording waveIn session.
            FakeWasapiCapture badStart = new FakeWasapiCapture("wasapi-start-fail", null);
            badStart.StartResult = unchecked((int)0x88890004);
            FakeMic fallbackMic2 = new FakeMic("wavein-fallback-2", null);
            fallbackMic2.EmitOnAdd = true;
            TakeAudioBuffer takeBuf2 = new TakeAudioBuffer();
            takeBuf2.Begin(10);
            int levels2 = 0;
            MicLevelMeter meter2 = new MicLevelMeter(
                delegate { return badStart; },
                delegate { return fallbackMic2; },
                takeBuf2,
                delegate { return Environment.TickCount; });
            meter2.Level += delegate { Interlocked.Increment(ref levels2); };
            try
            {
                meter2.Start();
                WaitUntil(delegate { return fallbackMic2.StartCalls == 1 && levels2 > 0; }, "WASAPI Start failure falls back to waveIn");
                Check(takeBuf2.IsAvailable && takeBuf2.SampleCount > 0, "waveIn records after WASAPI Start failure");
                meter2.Stop();
                WaitUntil(delegate { return fallbackMic2.CloseCalls == 1; }, "second fallback waveIn closed");
            }
            finally
            {
                meter2.Dispose();
                takeBuf2.Discard();
            }

            // The take is unavailable only when neither backend can start.
            FakeMic deadMic = new FakeMic("wavein-dead", null);
            deadMic.OpenResult = 2;
            TakeAudioBuffer takeBuf3 = new TakeAudioBuffer();
            takeBuf3.Begin(11);
            int errors3 = 0;
            MicLevelMeter meter3 = new MicLevelMeter(
                delegate { throw new InvalidOperationException("simulated"); },
                delegate { return deadMic; },
                takeBuf3,
                delegate { return Environment.TickCount; });
            meter3.Error += delegate { Interlocked.Increment(ref errors3); };
            try
            {
                meter3.Start();
                WaitUntil(delegate { return errors3 == 1 && !meter3.IsRunning; }, "both capture backends failing is reported once");
                Check(!takeBuf3.IsAvailable, "take buffer is unavailable when no capture backend can start");
            }
            finally
            {
                meter3.Dispose();
                takeBuf3.Discard();
            }
        }

        private static void TestWasapiNonBlockingAndRestartOrdering()
        {
            List<string> events = new List<string>();
            FakeWasapiCapture first = new FakeWasapiCapture("w1", events);
            first.CloseRelease.Reset();
            FakeWasapiCapture second = new FakeWasapiCapture("w2", events);
            Queue<IWasapiCapture> queue = new Queue<IWasapiCapture>();
            queue.Enqueue(first);
            queue.Enqueue(second);

            TakeAudioBuffer takeBuf = new TakeAudioBuffer();
            takeBuf.Begin(1);

            MicLevelMeter meter = new MicLevelMeter(
                delegate { return queue.Dequeue(); },
                null,
                takeBuf,
                delegate { return Environment.TickCount; });
            try
            {
                meter.Start();
                WaitUntil(delegate { return first.StartCalls == 1; }, "first WASAPI session starts");

                DateTime stopping = DateTime.UtcNow;
                meter.Stop();
                Check((DateTime.UtcNow - stopping).TotalMilliseconds < 1000, "Stop returns non-blocking while WASAPI Close is blocked");
                Check(first.CloseEntered.Wait(2000), "first WASAPI reached blocked Close");

                meter.Start();
                Thread.Sleep(80);
                Check(second.OpenCalls == 0, "second WASAPI waits for first Close");

                first.CloseRelease.Set();
                WaitUntil(delegate { return second.StartCalls == 1; }, "second WASAPI starts after first Close");

                int closeIdx = -1;
                int openIdx = -1;
                lock (events)
                {
                    for (int i = 0; i < events.Count; i++)
                    {
                        if (events[i] == "w1:Close") closeIdx = i;
                        if (events[i] == "w2:Open") openIdx = i;
                    }
                }
                Check(closeIdx >= 0 && openIdx > closeIdx, "first WASAPI closes before second opens");

                meter.Stop();
                WaitUntil(delegate { return second.CloseCalls == 1; }, "second WASAPI closes cleanly");
            }
            finally
            {
                first.CloseRelease.Set();
                meter.Dispose();
                takeBuf.Discard();
            }
        }

        private static double MeasureFloatRms(float[] samples, int start, int count)
        {
            double sum = 0.0;
            for (int i = start; i < start + count; i++)
            {
                double v = (double)samples[i];
                sum += v * v;
            }
            return Math.Sqrt(sum / (double)count);
        }

        private static void WriteFloat(byte[] raw, int offset, float value)
        {
            byte[] bytes = BitConverter.GetBytes(value);
            Buffer.BlockCopy(bytes, 0, raw, offset, 4);
        }

        private static void TestMicAudioProcessorHighPass()
        {
            int rate = 48000;
            int frames = rate * 2;
            int measureCount = rate / 2;
            int measureStart = frames - measureCount;

            // 30 Hz rumble (-0.5 dB at full-scale 0.9 amplitude) must be cut > 12 dB by 75 Hz HPF.
            float[] rumble = new float[frames];
            for (int i = 0; i < frames; i++)
            {
                rumble[i] = (float)(0.9 * Math.Sin(2.0 * Math.PI * 30.0 * (double)i / (double)rate));
            }
            MicAudioProcessor rumbleProc = new MicAudioProcessor(rate);
            rumbleProc.ProcessInPlace(rumble, frames);
            double rumbleInRms = 0.9 / Math.Sqrt(2.0);
            double rumbleOutRms = MeasureFloatRms(rumble, measureStart, measureCount);
            double attenuationDb = 20.0 * Math.Log10(rumbleInRms / Math.Max(rumbleOutRms, 1e-12));
            Check(attenuationDb > 12.0, "75 Hz HPF attenuates 30 Hz rumble > 12 dB, got " + attenuationDb + " dB");
            Check(Near(rumbleProc.Gain, 1f, 0.02f), "30 Hz rumble condition leaves AGC near unity, got " + rumbleProc.Gain);

            // Even a mid-level 30 Hz rumble (whose HPF residue is above the RMS gate) must not
            // engage the speech-gated AGC and reduce the measured high-pass attenuation.
            float[] quietRumble = new float[frames];
            for (int i = 0; i < frames; i++)
            {
                quietRumble[i] = (float)(0.3 * Math.Sin(2.0 * Math.PI * 30.0 * (double)i / (double)rate));
            }
            MicAudioProcessor quietRumbleProc = new MicAudioProcessor(rate);
            quietRumbleProc.ProcessInPlace(quietRumble, frames);
            double quietRumbleInRms = 0.3 / Math.Sqrt(2.0);
            double quietRumbleOutRms = MeasureFloatRms(quietRumble, measureStart, measureCount);
            double quietAttenuationDb = 20.0 * Math.Log10(quietRumbleInRms / Math.Max(quietRumbleOutRms, 1e-12));
            Check(quietAttenuationDb > 12.0, "75 Hz HPF attenuates 30 Hz rumble > 12 dB at mid amplitude, got " + quietAttenuationDb + " dB");
            Check(quietRumbleProc.Gain == 1.0f, "30 Hz rumble does not trigger speech-gated AGC boost, got " + quietRumbleProc.Gain);

            // 1 kHz speech passes with < 1 dB loss.
            float[] speech = new float[frames];
            for (int i = 0; i < frames; i++)
            {
                speech[i] = (float)(0.5 * Math.Sin(2.0 * Math.PI * 1000.0 * (double)i / (double)rate));
            }
            MicAudioProcessor speechProc = new MicAudioProcessor(rate);
            speechProc.ProcessInPlace(speech, frames);
            double speechInRms = 0.5 / Math.Sqrt(2.0);
            double speechOutRms = MeasureFloatRms(speech, measureStart, measureCount);
            double lossDb = 20.0 * Math.Log10(speechInRms / Math.Max(speechOutRms, 1e-12));
            Check(Math.Abs(lossDb) < 1.0, "75 Hz HPF passes 1 kHz speech with < 1 dB loss, got " + lossDb + " dB");

            // The cutoff is parameterized from the capture sample rate: 16 kHz also passes 1 kHz cleanly.
            int rate16 = 16000;
            int frames16 = rate16 * 2;
            float[] speech16 = new float[frames16];
            for (int i = 0; i < frames16; i++)
            {
                speech16[i] = (float)(0.5 * Math.Sin(2.0 * Math.PI * 1000.0 * (double)i / (double)rate16));
            }
            MicAudioProcessor proc16 = new MicAudioProcessor(rate16);
            proc16.ProcessInPlace(speech16, frames16);
            double speech16OutRms = MeasureFloatRms(speech16, frames16 - rate16 / 2, rate16 / 2);
            double loss16Db = 20.0 * Math.Log10(speechInRms / Math.Max(speech16OutRms, 1e-12));
            Check(Math.Abs(loss16Db) < 1.0, "16 kHz processor passes 1 kHz speech with < 1 dB loss, got " + loss16Db + " dB");

            // Reset clears the recursive filter tail so a new take starts from exact silence.
            speechProc.Reset();
            float[] zeros = new float[512];
            speechProc.ProcessInPlace(zeros, zeros.Length);
            for (int i = 0; i < zeros.Length; i++)
            {
                Check(zeros[i] == 0f, "Reset clears biquad filter state at " + i + ", got " + zeros[i]);
            }
        }

        private static void TestMicAudioProcessorAgc()
        {
            int rate = 48000;
            int frames = rate * 2;

            // Quiet floor (-52 dBFS) establishes the adaptive noise floor before speech.
            double floorRms = MicAudioProcessor.MinNoiseFloor;
            double floorAmp = floorRms * Math.Sqrt(2.0);
            int floorFrames = rate / 4; // 250 ms
            float[] quietFloor = new float[floorFrames];
            for (int i = 0; i < floorFrames; i++)
            {
                quietFloor[i] = (float)(floorAmp * Math.Sin(2.0 * Math.PI * 1000.0 * (double)i / (double)rate));
            }

            // Whisper-quiet -43 dBFS speech (0.007 RMS) above the quiet floor is lifted
            // smoothly toward the 0.014 (-37 dBFS) target, bounded by the 2.5x (+8 dB) cap.
            double rmsWhisper = 0.007;
            double ampWhisper = rmsWhisper * Math.Sqrt(2.0);
            float[] whisper = new float[frames];
            for (int i = 0; i < frames; i++)
            {
                whisper[i] = (float)(ampWhisper * Math.Sin(2.0 * Math.PI * 1000.0 * (double)i / (double)rate));
            }
            MicAudioProcessor agcProc = new MicAudioProcessor(rate);
            agcProc.ProcessInPlace(quietFloor, floorFrames);
            Check(agcProc.Gain == 1.0f, "quiet floor leaves AGC at unity, got " + agcProc.Gain);
            agcProc.ProcessInPlace(whisper, frames);
            double whisperOutRms = MeasureFloatRms(whisper, frames - rate, rate);
            Check(whisperOutRms > 0.011 && whisperOutRms < 0.0155, "AGC lifts whisper speech toward ~0.014 target, got rms " + whisperOutRms);
            Check(agcProc.Gain > 1.5f && agcProc.Gain <= MicAudioProcessor.MaxGain + 0.0001f, "AGC whisper gain bounded after quiet speech, got " + agcProc.Gain);
            Check(agcProc.Gain <= MicAudioProcessor.MaxGain, "AGC never exceeds max gain");
            Check(Near((float)rmsWhisper, agcProc.LastPreGainRms, 0.002f), "LastPreGainRms reflects pre-gain block RMS, got " + agcProc.LastPreGainRms);
            Check(agcProc.PeakPreGainRms >= (float)rmsWhisper - 0.001f, "PeakPreGainRms tracks peak pre-gain RMS, got " + agcProc.PeakPreGainRms);

            // Very quiet speech above the 0.004 RMS gate clamps at the 2.5x cap.
            double rmsTiny = 0.0053;
            double ampTiny = rmsTiny * Math.Sqrt(2.0);
            float[] tinyFloor = new float[rate / 5];
            double tinyFloorAmp = 0.0008 * Math.Sqrt(2.0);
            for (int i = 0; i < tinyFloor.Length; i++)
            {
                tinyFloor[i] = (float)(tinyFloorAmp * Math.Sin(2.0 * Math.PI * 1000.0 * (double)i / (double)rate));
            }
            float[] tiny = new float[frames];
            for (int i = 0; i < frames; i++)
            {
                tiny[i] = (float)(ampTiny * Math.Sin(2.0 * Math.PI * 1000.0 * (double)i / (double)rate));
            }
            MicAudioProcessor tinyProc = new MicAudioProcessor(rate);
            tinyProc.ProcessInPlace(tinyFloor, tinyFloor.Length);
            tinyProc.ProcessInPlace(tiny, frames);
            Check(tinyProc.Gain > 2.3f && tinyProc.Gain <= MicAudioProcessor.MaxGain + 0.0001f, "AGC clamps at 2.5x max gain, got " + tinyProc.Gain);
            Check(tinyProc.Gain <= MicAudioProcessor.MaxGain, "AGC never exceeds max gain");

            // A 120 ms digital-zero gap (driver padding) must never collapse NoiseFloorRms
            // below MinNoiseFloor and let the AGC pump normal speech mid-utterance.
            double gapFloorRms = 0.00489;
            double gapFloorAmp = gapFloorRms * Math.Sqrt(2.0);
            int gapFloorFrames = rate / 2;
            float[] gapFloor = new float[gapFloorFrames];
            for (int i = 0; i < gapFloorFrames; i++)
            {
                gapFloor[i] = (float)(gapFloorAmp * Math.Sin(2.0 * Math.PI * 1000.0 * (double)i / (double)rate));
            }
            MicAudioProcessor gapProc = new MicAudioProcessor(rate);
            gapProc.ProcessInPlace(gapFloor, gapFloorFrames);
            Check(gapProc.NoiseFloorRms > MicAudioProcessor.MinNoiseFloor, "pre-gap noise floor tracks room level above MinNoiseFloor, got " + gapProc.NoiseFloorRms);
            float[] digitalGap = new float[(rate * 120) / 1000];
            gapProc.ProcessInPlace(digitalGap, digitalGap.Length);
            Check(gapProc.NoiseFloorRms >= MicAudioProcessor.MinNoiseFloor - 0.000001f, "120 ms digital-zero gap does not collapse NoiseFloorRms below MinNoiseFloor, got " + gapProc.NoiseFloorRms);
            Check(Near(gapProc.NoiseFloorRms, MicAudioProcessor.MinNoiseFloor, 0.0002f), "digital-zero gap noise floor rests at MinNoiseFloor, got " + gapProc.NoiseFloorRms);

            // Digital silence at initialization and after reset also rests at MinNoiseFloor.
            MicAudioProcessor zeroProc = new MicAudioProcessor(rate);
            float[] zeros = new float[rate];
            zeroProc.ProcessInPlace(zeros, zeros.Length);
            Check(zeroProc.NoiseFloorRms >= MicAudioProcessor.MinNoiseFloor - 0.000001f, "digital silence initializes noise floor at MinNoiseFloor, got " + zeroProc.NoiseFloorRms);
            zeroProc.Reset();
            Check(zeroProc.NoiseFloorRms >= MicAudioProcessor.MinNoiseFloor - 0.000001f, "Reset keeps noise floor initialization at MinNoiseFloor, got " + zeroProc.NoiseFloorRms);
            zeroProc.ResetSignalState();
            Check(zeroProc.NoiseFloorRms >= MicAudioProcessor.MinNoiseFloor - 0.000001f, "ResetSignalState keeps noise floor at MinNoiseFloor, got " + zeroProc.NoiseFloorRms);

            // Normal-level speech (0.05 RMS, above the 0.032 target) stays completely
            // transparent: AGC gain remains 1.0, including across a mid-utterance zero gap.
            double rmsNormal = 0.05;
            double ampNormal = rmsNormal * Math.Sqrt(2.0);
            int normalFrames = rate;
            float[] normal = new float[normalFrames];
            for (int i = 0; i < normalFrames; i++)
            {
                normal[i] = (float)(ampNormal * Math.Sin(2.0 * Math.PI * 1000.0 * (double)i / (double)rate));
            }
            MicAudioProcessor normalProc = new MicAudioProcessor(rate);
            normalProc.ProcessInPlace(quietFloor, floorFrames);
            normalProc.ProcessInPlace(normal, normalFrames);
            Check(Near(normalProc.Gain, 1.0f, 0.001f), "normal-level speech keeps AGC transparent at unity, got " + normalProc.Gain);
            double normalOutRms = MeasureFloatRms(normal, normalFrames - rate / 2, rate / 2);
            Check(Math.Abs(normalOutRms - rmsNormal) / rmsNormal < 0.02, "normal-level speech passes unchanged, rms " + normalOutRms);
            float[] normalGap = new float[(rate * 120) / 1000];
            normalProc.ProcessInPlace(normalGap, normalGap.Length);
            float[] normalAfter = new float[normalFrames];
            for (int i = 0; i < normalFrames; i++)
            {
                normalAfter[i] = (float)(ampNormal * Math.Sin(2.0 * Math.PI * 1000.0 * (double)i / (double)rate));
            }
            normalProc.ProcessInPlace(normalAfter, normalFrames);
            Check(Near(normalProc.Gain, 1.0f, 0.001f), "normal-level speech after zero gap is not pumped, got " + normalProc.Gain);
            double normalAfterOutRms = MeasureFloatRms(normalAfter, normalFrames - rate / 2, rate / 2);
            Check(Math.Abs(normalAfterOutRms - rmsNormal) / rmsNormal < 0.02, "normal-level speech after zero gap preserves level, rms " + normalAfterOutRms);

            // Steady fan noise above the 0.006 RMS speech gate must not be pumped by the AGC.
            Random rng = new Random(97531);
            double fanRms = 0.018;
            double fanScale = fanRms * Math.Sqrt(3.0); // uniform [-1,1] scaled to fanRms
            float[] fan = new float[frames];
            for (int i = 0; i < frames; i++)
            {
                fan[i] = (float)((rng.NextDouble() * 2.0 - 1.0) * fanScale);
            }
            double fanInRms = MeasureFloatRms(fan, 0, frames);
            MicAudioProcessor fanProc = new MicAudioProcessor(rate);
            fanProc.ProcessInPlace(fan, frames);
            double fanOutRms = MeasureFloatRms(fan, frames - rate, rate);
            Check(fanProc.Gain <= 1.02f, "steady fan noise above 0.006 RMS keeps AGC near unity, got " + fanProc.Gain);
            Check(Math.Abs(fanOutRms - fanInRms) / fanInRms < 0.15, "steady fan noise is not amplified, got " + fanOutRms + " vs " + fanInRms);

            // Steady sine "fan" from the very first block is also never pumped.
            double sineFanRms = 0.02;
            double sineFanAmp = sineFanRms * Math.Sqrt(2.0);
            float[] sineFan = new float[frames];
            for (int i = 0; i < frames; i++)
            {
                sineFan[i] = (float)(sineFanAmp * Math.Sin(2.0 * Math.PI * 200.0 * (double)i / (double)rate));
            }
            double sineFanInRms = MeasureFloatRms(sineFan, 0, frames);
            MicAudioProcessor sineFanProc = new MicAudioProcessor(rate);
            sineFanProc.ProcessInPlace(sineFan, frames);
            double sineFanOutRms = MeasureFloatRms(sineFan, frames - rate, rate);
            Check(sineFanProc.Gain <= 1.01f, "steady sine fan noise keeps AGC at unity, got " + sineFanProc.Gain);
            Check(Math.Abs(sineFanOutRms - sineFanInRms) / sineFanInRms < 0.05, "steady sine fan noise keeps its level, got " + sineFanOutRms + " vs " + sineFanInRms);

            // Normal-loud speech (-6 dBFS) is not crushed or reduced below unity gain.
            double rmsLoud = Math.Pow(10.0, -6.0 / 20.0);
            double ampLoud = rmsLoud * Math.Sqrt(2.0);
            float[] loud = new float[rate];
            for (int i = 0; i < rate; i++)
            {
                loud[i] = (float)(ampLoud * Math.Sin(2.0 * Math.PI * 1000.0 * (double)i / (double)rate));
            }
            MicAudioProcessor loudProc = new MicAudioProcessor(rate);
            loudProc.ProcessInPlace(loud, rate);
            double loudOutRms = MeasureFloatRms(loud, rate / 2, rate / 2);
            Check(loudProc.Gain == 1.0f, "normal-loud speech keeps unity AGC gain, got " + loudProc.Gain);
            Check(Math.Abs(loudOutRms - rmsLoud) / rmsLoud < 0.02, "normal-loud speech passes without being crushed, rms " + loudOutRms);

            // -55 dBFS silence/noise is below the speech gate and must never be amplified.
            double rms55 = Math.Pow(10.0, -55.0 / 20.0);
            float[] noise = new float[rate];
            double noiseScale = rms55 * Math.Sqrt(3.0); // uniform [-1,1] scaled to rms55
            for (int i = 0; i < rate; i++)
            {
                noise[i] = (float)((rng.NextDouble() * 2.0 - 1.0) * noiseScale);
            }
            double noiseInRms = MeasureFloatRms(noise, 0, rate);
            MicAudioProcessor noiseProc = new MicAudioProcessor(rate);
            noiseProc.ProcessInPlace(noise, rate);
            double noiseOutRms = MeasureFloatRms(noise, rate / 2, rate / 2);
            Check(noiseProc.Gain == 1.0f, "sub-threshold noise leaves AGC at unity, got " + noiseProc.Gain);
            Check(noiseOutRms < 0.004, "sub-threshold noise is not lifted toward speech level, got rms " + noiseOutRms);
            Check(Math.Abs(noiseOutRms - noiseInRms) / noiseInRms < 0.2, "sub-threshold noise keeps its level, got " + noiseOutRms + " vs " + noiseInRms);

            // After a quiet speech phrase boosts the AGC, sub-threshold noise decays promptly
            // back to unity and is not amplified for the rest of the take.
            float boostedGain = agcProc.Gain;
            Check(boostedGain > 1.5f, "quiet speech boosts gain before noise follows, got " + boostedGain);
            float[] tailNoise = new float[rate];
            for (int i = 0; i < rate; i++)
            {
                tailNoise[i] = (float)((rng.NextDouble() * 2.0 - 1.0) * noiseScale);
            }
            double tailInRms = MeasureFloatRms(tailNoise, 0, rate);
            agcProc.ProcessInPlace(tailNoise, rate);
            double tailOutRms = MeasureFloatRms(tailNoise, rate / 2, rate / 2);
            Check(agcProc.Gain < 1.1f, "AGC gain decays back toward unity on sub-threshold noise, got " + agcProc.Gain);
            Check(tailOutRms / tailInRms < 1.15, "sub-threshold noise after speech is not meaningfully amplified, ratio " + (tailOutRms / tailInRms));

            // ProcessInPlace must not allocate on the heap once warm.
            float[] allocChunk = new float[480];
            for (int i = 0; i < allocChunk.Length; i++)
            {
                allocChunk[i] = (float)(ampWhisper * Math.Sin(2.0 * Math.PI * 1000.0 * (double)i / (double)rate));
            }
            MicAudioProcessor allocProc = new MicAudioProcessor(rate);
            for (int i = 0; i < 10; i++)
            {
                allocProc.ProcessInPlace(allocChunk, allocChunk.Length);
            }
            long beforeBytes = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 200; i++)
            {
                allocProc.ProcessInPlace(allocChunk, allocChunk.Length);
            }
            long afterBytes = GC.GetAllocatedBytesForCurrentThread();
            Check(afterBytes == beforeBytes, "MicAudioProcessor.ProcessInPlace allocates 0 heap bytes once warm, got " + (afterBytes - beforeBytes));
        }

        private static void TestMicAudioProcessorLimiterAndClipping()
        {
            int rate = 48000;
            int frames = rate;
            float[] fullScale = new float[frames];
            for (int i = 0; i < frames; i++)
            {
                fullScale[i] = (float)Math.Sin(2.0 * Math.PI * 1000.0 * (double)i / (double)rate);
            }
            MicAudioProcessor limiterProc = new MicAudioProcessor(rate);
            limiterProc.ProcessInPlace(fullScale, frames);
            float maxPeak = 0f;
            for (int i = 0; i < frames; i++)
            {
                float v = fullScale[i];
                Check(!float.IsNaN(v) && !float.IsInfinity(v), "limiter output stays finite at " + i);
                float a = v < 0f ? -v : v;
                if (a > maxPeak) maxPeak = a;
            }
            Check(maxPeak < 0.99f, "soft limiter keeps peaks < 0.99, got " + maxPeak);
            Check(maxPeak < 0.98f, "soft limiter asymptotes below 0.98, got " + maxPeak);
            Check(maxPeak > 0.9f, "soft limiter does not crush full-scale speech, peak " + maxPeak);

            // Boosted speech followed by a full-scale burst still stays bounded through the limiter.
            MicAudioProcessor burstProc = new MicAudioProcessor(rate);
            float[] burstFloor = new float[rate / 5];
            double burstFloorAmp = MicAudioProcessor.MinNoiseFloor * Math.Sqrt(2.0);
            for (int i = 0; i < burstFloor.Length; i++)
            {
                burstFloor[i] = (float)(burstFloorAmp * Math.Sin(2.0 * Math.PI * 1000.0 * (double)i / (double)rate));
            }
            burstProc.ProcessInPlace(burstFloor, burstFloor.Length);
            int quietFrames = rate; // 1 s of -45 dBFS whisper speech to raise gain near 2.5x
            float[] quiet = new float[quietFrames];
            double ampWhisper = 0.0053 * Math.Sqrt(2.0);
            for (int i = 0; i < quietFrames; i++)
            {
                quiet[i] = (float)(ampWhisper * Math.Sin(2.0 * Math.PI * 1000.0 * (double)i / (double)rate));
            }
            burstProc.ProcessInPlace(quiet, quietFrames);
            Check(burstProc.Gain > 2.3f, "AGC boosted before loud burst, got " + burstProc.Gain);
            float[] burst = new float[4800];
            for (int i = 0; i < burst.Length; i++)
            {
                burst[i] = (float)Math.Sin(2.0 * Math.PI * 1000.0 * (double)i / (double)rate);
            }
            burstProc.ProcessInPlace(burst, burst.Length);
            for (int i = 0; i < burst.Length; i++)
            {
                float v = burst[i];
                Check(!float.IsNaN(v) && !float.IsInfinity(v), "boosted burst stays finite at " + i);
                Check(Math.Abs(v) < 0.99f, "boosted burst limited below 0.99 at " + i + ", got " + v);
            }

            // Non-finite input samples are rejected without poisoning filter state.
            MicAudioProcessor nanProc = new MicAudioProcessor(rate);
            float[] bad = new float[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity, 0.5f, -0.25f };
            nanProc.ProcessInPlace(bad, bad.Length);
            for (int i = 0; i < bad.Length; i++)
            {
                Check(!float.IsNaN(bad[i]) && !float.IsInfinity(bad[i]), "non-finite input sanitized at " + i);
                Check(Math.Abs(bad[i]) < 0.99f, "sanitized input bounded at " + i);
            }
            float[] afterBad = new float[] { 0.2f, -0.2f, 0.1f, -0.1f };
            nanProc.ProcessInPlace(afterBad, afterBad.Length);
            for (int i = 0; i < afterBad.Length; i++)
            {
                Check(!float.IsNaN(afterBad[i]) && !float.IsInfinity(afterBad[i]), "processor recovers after non-finite input at " + i);
            }

            // Clipping detector counts raw samples >= 0.99 before AGC and warns once per take.
            MicAudioProcessor clipProc = new MicAudioProcessor(rate);
            int warnings = 0;
            clipProc.ClippingWarning += delegate { warnings++; };

            float[] calm = new float[960];
            for (int i = 0; i < calm.Length; i++)
            {
                calm[i] = 0.5f * (float)Math.Sin(2.0 * Math.PI * 1000.0 * (double)i / (double)rate);
            }
            clipProc.ProcessInPlace(calm, calm.Length);
            Check(!clipProc.ClippingDetected && clipProc.ClippingSampleCount == 0 && warnings == 0, "no false clipping for 0.5 amplitude speech");

            float[] below = new float[480];
            for (int i = 0; i < below.Length; i++) below[i] = 0.989f;
            clipProc.ProcessInPlace(below, below.Length);
            Check(!clipProc.ClippingDetected && clipProc.ClippingSampleCount == 0 && warnings == 0, "samples below 0.99 do not trigger clipping");

            float[] clipped = new float[960];
            for (int i = 0; i < clipped.Length; i++) clipped[i] = (i % 2 == 0) ? 0.99f : -0.99f;
            clipProc.ProcessInPlace(clipped, clipped.Length);
            Check(clipProc.ClippingDetected, "clipping detected on |sample| >= 0.99");
            Check(clipProc.ClippingSampleCount == 960, "clipping sample count exact, got " + clipProc.ClippingSampleCount);
            Check(warnings == 1, "ClippingWarning raised once, got " + warnings);

            float[] moreClip = new float[480];
            for (int i = 0; i < moreClip.Length; i++) moreClip[i] = 1.0f;
            clipProc.ProcessInPlace(moreClip, moreClip.Length);
            Check(clipProc.ClippingSampleCount == 1440, "clipping sample count accumulates, got " + clipProc.ClippingSampleCount);
            Check(warnings == 1, "ClippingWarning throttled at most once per take, got " + warnings);

            clipProc.Reset();
            Check(!clipProc.ClippingDetected && clipProc.ClippingSampleCount == 0 && clipProc.Gain == 1.0f, "Reset clears clipping and AGC state");
            float[] nextTakeClip = new float[240];
            for (int i = 0; i < nextTakeClip.Length; i++) nextTakeClip[i] = -1.0f;
            clipProc.ProcessInPlace(nextTakeClip, nextTakeClip.Length);
            Check(clipProc.ClippingDetected && clipProc.ClippingSampleCount == 240 && warnings == 2, "Reset re-arms ClippingWarning for the next take");

            clipProc.ResetSignalState();
            Check(clipProc.ClippingDetected && clipProc.ClippingSampleCount == 240, "ResetSignalState preserves clipping latch");

            // Enabled toggle bypasses processing without reallocating.
            MicAudioProcessor offProc = new MicAudioProcessor(rate);
            offProc.Enabled = false;
            float[] bypass = new float[] { 1.0f, -1.0f, 0.5f };
            offProc.ProcessInPlace(bypass, bypass.Length);
            Check(bypass[0] == 1.0f && bypass[1] == -1.0f && bypass[2] == 0.5f, "disabled processor leaves samples unchanged");
            Check(!offProc.ClippingDetected && offProc.ClippingSampleCount == 0, "disabled processor does not detect clipping");
            offProc.Enabled = true;
            float[] reenabled = new float[] { 1.0f, -1.0f };
            offProc.ProcessInPlace(reenabled, reenabled.Length);
            Check(offProc.ClippingDetected && offProc.ClippingSampleCount == 2, "re-enabled processor detects clipping again");
        }

        private static void TestPcmConverterSmartDownmix()
        {
            const int frames = 960;
            AudioFormat f4 = new AudioFormat(AudioSampleEncoding.IeeeFloat, 48000, 4, 32, 32, 16, true);
            AudioFormat f2 = new AudioFormat(AudioSampleEncoding.IeeeFloat, 48000, 2, 32, 32, 8, false);
            float[] left = new float[frames];
            for (int i = 0; i < frames; i++)
            {
                left[i] = (float)(0.5 * Math.Sin(2.0 * Math.PI * 1000.0 * (double)i / 48000.0));
            }

            // 1. 4ch mono-on-channel-0 with three dead channels: keep full amplitude (no -12 dB loss).
            byte[] monoCh0 = new byte[frames * 16];
            for (int f = 0; f < frames; f++) WriteFloat(monoCh0, f * 16, left[f]);
            float[] mono = new float[frames];
            double sumSq;
            int n = PcmConverter.DecodeAndDownmixSmart(f4, monoCh0, monoCh0.Length, mono, frames, out sumSq);
            Check(n == frames, "smart 4ch frame count");
            for (int f = 0; f < frames; f++)
            {
                Check(Near(mono[f], left[f], 0.00001f), "smart 4ch rescues mono-on-channel-0 at frame " + f + ", got " + mono[f] + " expected " + left[f]);
            }
            double expectedSq = 0.0;
            for (int f = 0; f < frames; f++)
            {
                double v = (double)mono[f];
                expectedSq += v * v;
            }
            Check(sumSq == expectedSq, "smart downmix combined sum of squares matches output");
            float[] legacy = new float[frames];
            PcmConverter.DecodeAndDownmixToMono(f4, monoCh0, monoCh0.Length, legacy, frames);
            Check(Near(legacy[12], 0.125f, 0.0001f), "existing 4ch downmix still averages to 0.25x, got " + legacy[12]);

            // 2. 4ch inverted pair on ch0/ch1: align polarity instead of cancelling.
            byte[] inverted4 = new byte[frames * 16];
            for (int f = 0; f < frames; f++)
            {
                WriteFloat(inverted4, f * 16, left[f]);
                WriteFloat(inverted4, f * 16 + 4, -left[f]);
            }
            float[] monoInv = new float[frames];
            PcmConverter.DecodeAndDownmixSmart(f4, inverted4, inverted4.Length, monoInv, frames);
            for (int f = 0; f < frames; f++)
            {
                Check(Near(monoInv[f], left[f], 0.00001f), "smart 4ch aligns inverted pair instead of cancelling at frame " + f + ", got " + monoInv[f]);
            }
            float[] legacyInv = new float[frames];
            PcmConverter.DecodeAndDownmixToMono(f4, inverted4, inverted4.Length, legacyInv, frames);
            Check(Near(legacyInv[12], 0.0f, 0.00001f), "existing 4ch downmix cancels inverted pair as before, got " + legacyInv[12]);

            // 3. 4ch mix: two in-phase channels, one inverted, one dead -> preserves full amplitude.
            byte[] mixed4 = new byte[frames * 16];
            for (int f = 0; f < frames; f++)
            {
                WriteFloat(mixed4, f * 16, left[f]);
                WriteFloat(mixed4, f * 16 + 4, -left[f]);
                WriteFloat(mixed4, f * 16 + 8, left[f]);
            }
            float[] monoMixed = new float[frames];
            PcmConverter.DecodeAndDownmixSmart(f4, mixed4, mixed4.Length, monoMixed, frames);
            for (int f = 0; f < frames; f++)
            {
                Check(Near(monoMixed[f], left[f], 0.00001f), "smart 4ch combines aligned active channels at frame " + f + ", got " + monoMixed[f]);
            }

            // 4. 4ch channel below 1% of loudest energy is dead and does not attenuate speech.
            byte[] tinyChannel = new byte[frames * 16];
            for (int f = 0; f < frames; f++)
            {
                WriteFloat(tinyChannel, f * 16, left[f]);
                WriteFloat(tinyChannel, f * 16 + 4, left[f] * 0.04f); // 0.16% energy
            }
            float[] monoTiny = new float[frames];
            PcmConverter.DecodeAndDownmixSmart(f4, tinyChannel, tinyChannel.Length, monoTiny, frames);
            for (int f = 0; f < frames; f++)
            {
                Check(Near(monoTiny[f], left[f], 0.00001f), "smart 4ch ignores <1% dead channel at frame " + f + ", got " + monoTiny[f]);
            }

            // 5. 2ch mono-left with dead right channel preserves full amplitude.
            byte[] monoLeft2 = new byte[frames * 8];
            for (int f = 0; f < frames; f++) WriteFloat(monoLeft2, f * 8, left[f]);
            float[] mono2 = new float[frames];
            PcmConverter.DecodeAndDownmixSmart(f2, monoLeft2, monoLeft2.Length, mono2, frames);
            for (int f = 0; f < frames; f++)
            {
                Check(Near(mono2[f], left[f], 0.00001f), "smart 2ch rescues mono-left without -6 dB loss at frame " + f);
            }
            float[] legacy2 = new float[frames];
            PcmConverter.DecodeAndDownmixToMono(f2, monoLeft2, monoLeft2.Length, legacy2, frames);
            Check(Near(legacy2[12], 0.25f, 0.0001f), "existing 2ch downmix still averages at 0.5x, got " + legacy2[12]);

            // 6. 2ch inverted stereo aligns instead of cancelling.
            byte[] inverted2 = new byte[frames * 8];
            for (int f = 0; f < frames; f++)
            {
                WriteFloat(inverted2, f * 8, left[f]);
                WriteFloat(inverted2, f * 8 + 4, -left[f]);
            }
            float[] monoInv2 = new float[frames];
            PcmConverter.DecodeAndDownmixSmart(f2, inverted2, inverted2.Length, monoInv2, frames);
            for (int f = 0; f < frames; f++)
            {
                Check(Near(monoInv2[f], left[f], 0.00001f), "smart 2ch aligns inverted stereo at frame " + f + ", got " + monoInv2[f]);
            }

            // 7. Normal identical channels keep exact amplitude with no boost or loss.
            byte[] identical4 = new byte[frames * 16];
            for (int f = 0; f < frames; f++)
            {
                for (int c = 0; c < 4; c++) WriteFloat(identical4, f * 16 + c * 4, left[f]);
            }
            float[] monoIdentical = new float[frames];
            PcmConverter.DecodeAndDownmixSmart(f4, identical4, identical4.Length, monoIdentical, frames);
            for (int f = 0; f < frames; f++)
            {
                Check(Near(monoIdentical[f], left[f], 0.00001f), "smart 4ch preserves identical-channel amplitude at frame " + f);
            }

            // 8. All-zero and non-finite inputs stay finite; invalid channels are ignored.
            byte[] zeros4 = new byte[frames * 16];
            float[] monoZero = new float[frames];
            PcmConverter.DecodeAndDownmixSmart(f4, zeros4, zeros4.Length, monoZero, frames, out sumSq);
            Check(sumSq == 0.0, "smart downmix of silence has zero sum of squares");
            for (int f = 0; f < frames; f++) Check(monoZero[f] == 0f, "smart downmix of silence is zero at " + f);

            byte[] badExtra = new byte[frames * 16];
            for (int f = 0; f < frames; f++)
            {
                WriteFloat(badExtra, f * 16, left[f]);
                WriteFloat(badExtra, f * 16 + 4, float.NaN);
                WriteFloat(badExtra, f * 16 + 8, float.PositiveInfinity);
                WriteFloat(badExtra, f * 16 + 12, float.NegativeInfinity);
            }
            float[] monoBad = new float[frames];
            PcmConverter.DecodeAndDownmixSmart(f4, badExtra, badExtra.Length, monoBad, frames);
            for (int f = 0; f < frames; f++)
            {
                Check(!float.IsNaN(monoBad[f]) && !float.IsInfinity(monoBad[f]), "smart downmix output finite at " + f);
                Check(Near(monoBad[f], left[f], 0.00001f), "smart downmix ignores non-finite channels at " + f);
            }

            // 9. Non-float32 formats fall back to the existing average downmix unchanged.
            AudioFormat pcm2 = new AudioFormat(AudioSampleEncoding.Pcm, 48000, 2, 16, 16, 4, false);
            byte[] pcmRaw = new byte[frames * 4];
            for (int f = 0; f < frames; f++)
            {
                short s0 = (short)(16384 * Math.Sin(2.0 * Math.PI * 1000.0 * (double)f / 48000.0));
                short s1 = 0;
                WriteUInt16(pcmRaw, f * 4, unchecked((ushort)s0));
                WriteUInt16(pcmRaw, f * 4 + 2, unchecked((ushort)s1));
            }
            float[] smartPcm = new float[frames];
            float[] legacyPcm = new float[frames];
            PcmConverter.DecodeAndDownmixSmart(pcm2, pcmRaw, pcmRaw.Length, smartPcm, frames);
            PcmConverter.DecodeAndDownmixToMono(pcm2, pcmRaw, pcmRaw.Length, legacyPcm, frames);
            for (int f = 0; f < frames; f++)
            {
                Check(smartPcm[f] == legacyPcm[f], "smart fallback matches standard downmix at " + f);
            }

            // 10. Smart downmix allocates 0 bytes once its thread-local scratch is warm.
            for (int i = 0; i < 5; i++)
            {
                PcmConverter.DecodeAndDownmixSmart(f4, monoCh0, monoCh0.Length, mono, frames, out sumSq);
            }
            long beforeBytes = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 20; i++)
            {
                PcmConverter.DecodeAndDownmixSmart(f4, monoCh0, monoCh0.Length, mono, frames, out sumSq);
            }
            long afterBytes = GC.GetAllocatedBytesForCurrentThread();
            Check(afterBytes == beforeBytes, "smart downmix allocates 0 heap bytes once warm, got " + (afterBytes - beforeBytes));
        }

        private static void TestWasapiSmartDownmixAndDspWiring()
        {
            AudioFormat format4 = new AudioFormat(AudioSampleEncoding.IeeeFloat, 48000, 4, 32, 32, 16, true);
            int frames = 4800;
            byte[] packet = new byte[frames * 16];
            for (int i = 0; i < frames; i++)
            {
                float s = (float)(0.25 * Math.Sin(2.0 * Math.PI * 1000.0 * (double)i / 48000.0));
                Buffer.BlockCopy(BitConverter.GetBytes(s), 0, packet, i * 16, 4);
            }

            // Default meter (EnableDsp=true): mono-on-channel-0 keeps ~0.177 RMS instead of ~0.044.
            FakeWasapiCapture fakeOn = new FakeWasapiCapture("wasapi-smart-on", null);
            fakeOn.Format = format4;
            fakeOn.EnqueuePacket(packet, frames, false);
            TakeAudioBuffer takeOn = new TakeAudioBuffer();
            takeOn.Begin(1);
            MicLevelMeter meterOn = new MicLevelMeter(
                delegate { return fakeOn; },
                null,
                takeOn,
                delegate { return 1000; });
            try
            {
                Check(meterOn.EnableDsp, "MicLevelMeter.EnableDsp defaults to true");
                meterOn.Start();
                WaitUntil(delegate { return takeOn.SampleCount >= 1500; }, "smart WASAPI capture produces samples");
                short[] captured = takeOn.SnapshotInt16();
                double smartRms = MeasureRmsSteadyState(captured, 200);
                Check(smartRms > 0.12, "MicLevelMeter smart downmix preserves mono-on-ch0 (~0.177 rms), got " + smartRms);
                meterOn.Stop();
                WaitUntil(delegate { return fakeOn.CloseCalls == 1; }, "smart WASAPI device closed");
            }
            finally
            {
                meterOn.Dispose();
                takeOn.Discard();
            }

            // EnableDsp=false keeps the legacy 4-channel average (~0.044 RMS).
            FakeWasapiCapture fakeOff = new FakeWasapiCapture("wasapi-smart-off", null);
            fakeOff.Format = format4;
            fakeOff.EnqueuePacket(packet, frames, false);
            TakeAudioBuffer takeOff = new TakeAudioBuffer();
            takeOff.Begin(2);
            MicLevelMeter meterOff = new MicLevelMeter(
                delegate { return fakeOff; },
                null,
                takeOff,
                delegate { return 2000; });
            try
            {
                meterOff.EnableDsp = false;
                Check(!meterOff.EnableDsp, "EnableDsp toggle reads back false");
                meterOff.Start();
                WaitUntil(delegate { return takeOff.SampleCount >= 1500; }, "non-DSP WASAPI capture produces samples");
                short[] captured = takeOff.SnapshotInt16();
                double legacyRms = MeasureRmsSteadyState(captured, 200);
                Check(legacyRms > 0.02 && legacyRms < 0.08, "EnableDsp=false keeps legacy 4ch average (~0.044 rms), got " + legacyRms);
                meterOff.Stop();
                WaitUntil(delegate { return fakeOff.CloseCalls == 1; }, "non-DSP WASAPI device closed");
            }
            finally
            {
                meterOff.Dispose();
                takeOff.Discard();
            }

            // ClippingDetected is forwarded once per take and re-arms on the next Start().
            FakeWasapiCapture clipA = new FakeWasapiCapture("wasapi-clip-a", null);
            FakeWasapiCapture clipB = new FakeWasapiCapture("wasapi-clip-b", null);
            int clipFrames = 4800;
            byte[] clipPacket = new byte[clipFrames * 8];
            for (int i = 0; i < clipFrames; i++)
            {
                float s = 1.0f;
                Buffer.BlockCopy(BitConverter.GetBytes(s), 0, clipPacket, i * 8, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(s), 0, clipPacket, i * 8 + 4, 4);
            }
            clipA.EnqueuePacket(clipPacket, clipFrames, false);
            clipA.EnqueuePacket(clipPacket, clipFrames, false);
            clipB.EnqueuePacket(clipPacket, clipFrames, false);
            Queue<IWasapiCapture> clipQueue = new Queue<IWasapiCapture>();
            clipQueue.Enqueue(clipA);
            clipQueue.Enqueue(clipB);
            TakeAudioBuffer takeClip = new TakeAudioBuffer();
            takeClip.Begin(3);
            int clipEvents = 0;
            MicLevelMeter clipMeter = new MicLevelMeter(
                delegate { return clipQueue.Dequeue(); },
                null,
                takeClip,
                delegate { return Environment.TickCount; });
            clipMeter.ClippingDetected += delegate { Interlocked.Increment(ref clipEvents); };
            try
            {
                clipMeter.Start();
                WaitUntil(delegate { return clipEvents >= 1 && takeClip.SampleCount >= 3000; }, "first clipping take processed");
                Thread.Sleep(60);
                Check(clipEvents == 1, "MicLevelMeter.ClippingDetected fires once per take, got " + clipEvents);
                clipMeter.Stop();
                WaitUntil(delegate { return clipA.CloseCalls == 1; }, "first clipping device closed");

                clipMeter.Start();
                WaitUntil(delegate { return clipB.StartCalls == 1 && clipEvents >= 2; }, "second clipping take processed");
                Thread.Sleep(60);
                Check(clipEvents == 2, "ClippingDetected re-arms on next Start(), got " + clipEvents);
                clipMeter.Stop();
                WaitUntil(delegate { return clipB.CloseCalls == 1; }, "second clipping device closed");
            }
            finally
            {
                clipMeter.Dispose();
                takeClip.Discard();
            }
        }

        private static double MeasureToneRatio(short[] pcm, int start, int count, int rate, double freq)
        {
            double sumI = 0.0;
            double sumQ = 0.0;
            double sumSq = 0.0;
            for (int i = 0; i < count; i++)
            {
                double x = (double)pcm[start + i] / 32768.0;
                double angle = 2.0 * Math.PI * freq * (double)i / (double)rate;
                sumI += x * Math.Cos(angle);
                sumQ += x * Math.Sin(angle);
                sumSq += x * x;
            }
            double rms = Math.Sqrt(sumSq / (double)count);
            if (rms <= 1e-12)
            {
                return 0.0;
            }
            double amplitude = 2.0 * Math.Sqrt(sumI * sumI + sumQ * sumQ) / (double)count;
            return (amplitude / Math.Sqrt(2.0)) / rms;
        }

        private static void TestGracefulStopDrainsAndFlushesTail()
        {
            AudioFormat format = new AudioFormat(AudioSampleEncoding.IeeeFloat, 48000, 1, 32, 32, 4, false);
            int frames = 4800; // 100 ms per packet
            int totalFrames = frames * 2;
            float[] input = new float[totalFrames];
            for (int i = 0; i < totalFrames; i++)
            {
                input[i] = (float)(0.5 * Math.Sin(2.0 * Math.PI * 1000.0 * (double)i / 48000.0));
            }
            byte[] packet1 = new byte[frames * 4];
            byte[] packet2 = new byte[frames * 4];
            for (int i = 0; i < frames; i++)
            {
                WriteFloat(packet1, i * 4, input[i]);
                WriteFloat(packet2, i * 4, input[frames + i]);
            }

            PcmResampler reference = new PcmResampler(48000, 16000);
            short[] expected = new short[8000];
            int expectedCount = reference.Process(input, 0, frames, expected, 0);
            expectedCount += reference.Process(input, frames, frames, expected, expectedCount);
            int tailCount = reference.Flush(expected, expectedCount);
            expectedCount += tailCount;
            Check(tailCount > 0, "offline resampler flush produces trailing samples, got " + tailCount);
            Check(expectedCount == 3200, "offline 200 ms 48k->16k reference has 3200 samples, got " + expectedCount);

            FakeWasapiCapture fake = new FakeWasapiCapture("graceful-stop", null);
            fake.Format = format;
            fake.CloseRelease.Reset();
            fake.EnqueuePacket(packet1, frames, false);
            TakeAudioBuffer takeBuf = new TakeAudioBuffer();
            takeBuf.Begin(1);
            int tick = 1000;
            MicLevelMeter meter = new MicLevelMeter(
                delegate { return fake; },
                null,
                takeBuf,
                delegate { return tick; });
            meter.EnableDsp = false;
            using (ManualResetEvent entered = new ManualResetEvent(false))
            using (ManualResetEvent release = new ManualResetEvent(false))
            {
                meter.Level += delegate { entered.Set(); release.WaitOne(3000); };
                Thread stopper = new Thread(delegate() { meter.Stop(); });
                stopper.IsBackground = true;
                try
                {
                    meter.Start();
                    Check(entered.WaitOne(2000), "first WASAPI packet reached publish callback");
                    // Queue the final packet while the worker is blocked in the level callback.
                    fake.EnqueuePacket(packet2, frames, false);
                    stopper.Start();
                    WaitUntil(delegate { return !meter.IsRunning; }, "Stop sets logical stop state");
                    Thread.Sleep(20);
                    Check(stopper.IsAlive, "Stop waits for in-flight callback and drain");
                    release.Set();
                    Check(stopper.Join(1000), "Stop returns promptly after drain while device Close is blocked");
                    Check(fake.StopCalls >= 1, "graceful stop pauses the WASAPI capture client before the final drain");
                    Check(fake.CloseEntered.Wait(2000), "device Close is reached after drain");
                    Check(fake.CloseCalls == 1, "device close was invoked");

                    short[] captured = takeBuf.SnapshotInt16();
                    Check(captured.Length == expectedCount, "graceful stop keeps final queued packet and resampler tail (" + captured.Length + " vs " + expectedCount + ")");
                    for (int i = 0; i < expectedCount; i++)
                    {
                        if (captured[i] != expected[i])
                        {
                            throw new Exception("graceful stop audio differs from offline reference at " + i + " (" + captured[i] + " vs " + expected[i] + ")");
                        }
                    }
                }
                finally
                {
                    release.Set();
                    fake.CloseRelease.Set();
                    if (stopper.IsAlive) stopper.Join(2000);
                    meter.Dispose();
                    takeBuf.Discard();
                }
            }
        }

        private static void TestSmartDownmixPrefersSpeechOverFan()
        {
            AudioFormat stereo = new AudioFormat(AudioSampleEncoding.IeeeFloat, 48000, 2, 32, 32, 8, false);
            int packetFrames = 480; // 10 ms
            byte[] packet = new byte[packetFrames * 8];
            float[] mono = new float[packetFrames];

            // Stateful session downmixer: ch0 is a loud steady 200 Hz fan, ch1 is a
            // lower-level intermittent 1 kHz speech burst. Speech must win.
            MultiChannelDownmixer mixer = new MultiChannelDownmixer();
            double burstOutSq = 0.0;
            double burstSpeechSq = 0.0;
            double burstDot = 0.0;
            double gapOutSq = 0.0;
            long burstSamples = 0;
            long gapSamples = 0;
            for (int pi = 0; pi < 120; pi++)
            {
                bool speechActive = (pi >= 10 && pi < 45) || (pi >= 60 && pi < 95);
                for (int f = 0; f < packetFrames; f++)
                {
                    long g = (long)pi * (long)packetFrames + (long)f;
                    float fan = (float)(0.25 * Math.Sin(2.0 * Math.PI * 200.0 * (double)g / 48000.0));
                    float speechSample = speechActive
                        ? (float)(0.08 * Math.Sin(2.0 * Math.PI * 1000.0 * (double)g / 48000.0))
                        : 0f;
                    WriteFloat(packet, f * 8, fan);
                    WriteFloat(packet, f * 8 + 4, speechSample);
                }
                double sumSq;
                int n = mixer.Process(stereo, packet, packet.Length, mono, packetFrames, out sumSq);
                Check(n == packetFrames, "stateful fan/speech packet frames");

                if (pi == 10)
                {
                    float wSpeech = mixer.GetSmoothedWeight(1);
                    Check(wSpeech > 0.02f && wSpeech < 0.8f, "channel weights smooth instead of instantly flipping, got " + wSpeech);
                }
                if (pi >= 65 && pi < 90)
                {
                    for (int f = 0; f < packetFrames; f++)
                    {
                        long g = (long)pi * (long)packetFrames + (long)f;
                        double speechSample = 0.08 * Math.Sin(2.0 * Math.PI * 1000.0 * (double)g / 48000.0);
                        double v = (double)mono[f];
                        burstOutSq += v * v;
                        burstSpeechSq += speechSample * speechSample;
                        burstDot += v * speechSample;
                        burstSamples++;
                    }
                }
                if (pi >= 100)
                {
                    for (int f = 0; f < packetFrames; f++)
                    {
                        double v = (double)mono[f];
                        gapOutSq += v * v;
                        gapSamples++;
                    }
                }
            }
            Check(mixer.GetSmoothedWeight(1) > 0.95f, "stateful downmixer settles on speech channel, got " + mixer.GetSmoothedWeight(1));
            Check(mixer.GetSmoothedWeight(0) < 0.05f, "stateful downmixer suppresses fan channel, got " + mixer.GetSmoothedWeight(0));
            double burstOutRms = Math.Sqrt(burstOutSq / (double)burstSamples);
            double burstSpeechRms = Math.Sqrt(burstSpeechSq / (double)burstSamples);
            double burstCorr = burstDot / Math.Sqrt(Math.Max(burstOutSq * burstSpeechSq, 1e-18));
            double gapOutRms = Math.Sqrt(gapOutSq / (double)gapSamples);
            Check(burstCorr > 0.95, "stateful downmixer output matches speech channel, corr " + burstCorr);
            Check(burstOutRms > burstSpeechRms * 0.85 && burstOutRms < burstSpeechRms * 1.15,
                "stateful downmixer preserves speech level instead of fan energy, got " + burstOutRms + " vs " + burstSpeechRms);
            Check(gapOutRms < 0.005, "stateful downmixer does not leak fan noise in speech gaps, got rms " + gapOutRms);

            // Weight smoothing and reference hysteresis when speech moves to another channel.
            MultiChannelDownmixer smooth = new MultiChannelDownmixer();
            byte[] ch0Burst = new byte[packetFrames * 8];
            byte[] ch1Burst = new byte[packetFrames * 8];
            for (int f = 0; f < packetFrames; f++)
            {
                float s = (float)(0.08 * Math.Sin(2.0 * Math.PI * 1000.0 * (double)f / 48000.0));
                WriteFloat(ch0Burst, f * 8, s);
                WriteFloat(ch0Burst, f * 8 + 4, 0f);
                WriteFloat(ch1Burst, f * 8, 0f);
                WriteFloat(ch1Burst, f * 8 + 4, s);
            }
            double dummySq;
            smooth.Process(stereo, ch0Burst, ch0Burst.Length, mono, packetFrames, out dummySq);
            Check(smooth.GetSmoothedWeight(0) > 0.99f, "initial burst selects channel 0, got " + smooth.GetSmoothedWeight(0));
            int originalRef = smooth.ReferenceChannel;
            smooth.Process(stereo, ch1Burst, ch1Burst.Length, mono, packetFrames, out dummySq);
            float afterOne = smooth.GetSmoothedWeight(1);
            Check(afterOne > 0.05f && afterOne < 0.5f, "EMA weight moves gradually toward new speech channel, got " + afterOne);
            Check(smooth.ReferenceChannel == originalRef, "reference channel hysteresis keeps prior reference initially");
            for (int i = 0; i < 20; i++)
            {
                smooth.Process(stereo, ch1Burst, ch1Burst.Length, mono, packetFrames, out dummySq);
            }
            Check(smooth.GetSmoothedWeight(1) > 0.9f, "weights eventually follow speech channel, got " + smooth.GetSmoothedWeight(1));
            Check(smooth.ReferenceChannel == 1, "reference switches after sustained weight dominance, got " + smooth.ReferenceChannel);

            // Stateless smart downmix on one 100 ms packet with steady fan on ch0 and
            // intermittent speech on ch1 must also prefer the speech channel.
            int frames = 4800;
            byte[] single = new byte[frames * 8];
            float[] expectedSpeech = new float[frames];
            for (int f = 0; f < frames; f++)
            {
                float fan = (float)(0.25 * Math.Sin(2.0 * Math.PI * 200.0 * (double)f / 48000.0));
                float speechSample = f < 1440
                    ? (float)(0.08 * Math.Sin(2.0 * Math.PI * 1000.0 * (double)f / 48000.0))
                    : 0f;
                expectedSpeech[f] = speechSample;
                WriteFloat(single, f * 8, fan);
                WriteFloat(single, f * 8 + 4, speechSample);
            }
            float[] monoStateless = new float[frames];
            double statelessSq;
            int statelessN = PcmConverter.DecodeAndDownmixSmart(stereo, single, single.Length, monoStateless, frames, out statelessSq);
            Check(statelessN == frames, "stateless fan/speech frame count");
            double sOutSq = 0.0;
            double sSpeechSq = 0.0;
            double sDot = 0.0;
            double sQuietSq = 0.0;
            for (int f = 0; f < frames; f++)
            {
                double v = (double)monoStateless[f];
                double sp = (double)expectedSpeech[f];
                sOutSq += v * v;
                sSpeechSq += sp * sp;
                sDot += v * sp;
                if (f >= 1440) sQuietSq += v * v;
            }
            double sCorr = sDot / Math.Sqrt(Math.Max(sOutSq * sSpeechSq, 1e-18));
            Check(sCorr > 0.95, "stateless smart downmix output matches speech channel over fan, corr " + sCorr);
            Check(sQuietSq / (double)(frames - 1440) < 1e-6, "stateless smart downmix rejects steady fan channel, quiet sq " + sQuietSq);
        }

        private static void TestSmartDownmixFixtureWithDspOnOff()
        {
            AudioFormat format4 = new AudioFormat(AudioSampleEncoding.IeeeFloat, 48000, 4, 32, 32, 16, true);
            int frames = 4800;
            byte[] packet = new byte[frames * 16];
            for (int f = 0; f < frames; f++)
            {
                double angle = 2.0 * Math.PI * 1000.0 * (double)f / 48000.0;
                float clean = (float)(0.3 * Math.Sin(angle));
                float clipped = Math.Sin(2.0 * Math.PI * 250.0 * (double)f / 48000.0) >= 0.0 ? 1.0f : -1.0f;
                WriteFloat(packet, f * 16, -clean);        // inverted phase
                WriteFloat(packet, f * 16 + 4, 0f);        // dead
                WriteFloat(packet, f * 16 + 8, clipped);   // clipped
                WriteFloat(packet, f * 16 + 12, clean);    // clean speech
            }

            float[] monoSmart = new float[frames];
            double sumSq;
            int n = PcmConverter.DecodeAndDownmixSmart(format4, packet, packet.Length, monoSmart, frames, out sumSq);
            Check(n == frames, "fixture stateless smart frame count");
            double outSq = 0.0;
            double dot = 0.0;
            double cleanSq = 0.0;
            for (int f = 0; f < frames; f++)
            {
                double expected = 0.3 * Math.Sin(2.0 * Math.PI * 1000.0 * (double)f / 48000.0);
                double v = (double)monoSmart[f];
                outSq += v * v;
                dot += v * expected;
                cleanSq += expected * expected;
            }
            double corr = Math.Abs(dot) / Math.Sqrt(Math.Max(outSq * cleanSq, 1e-18));
            double smartRms = Math.Sqrt(outSq / (double)frames);
            Check(corr > 0.98, "stateless smart downmix aligns inverted and rejects dead/clipped channels, corr " + corr);
            Check(smartRms > 0.18 && smartRms < 0.24, "stateless smart downmix preserves clean speech level, rms " + smartRms);

            MultiChannelDownmixer mixer = new MultiChannelDownmixer();
            float[] monoStateful = new float[frames];
            int ns = mixer.Process(format4, packet, packet.Length, monoStateful, frames, out sumSq);
            Check(ns == frames, "fixture stateful smart frame count");
            double sOutSq = 0.0;
            double sDot = 0.0;
            for (int f = 0; f < frames; f++)
            {
                double expected = 0.3 * Math.Sin(2.0 * Math.PI * 1000.0 * (double)f / 48000.0);
                double v = (double)monoStateful[f];
                sOutSq += v * v;
                sDot += v * expected;
            }
            double sCorr = Math.Abs(sDot) / Math.Sqrt(Math.Max(sOutSq * cleanSq, 1e-18));
            double statefulRms = Math.Sqrt(sOutSq / (double)frames);
            Check(sCorr > 0.98, "stateful downmixer aligns inverted and rejects dead/clipped channels, corr " + sCorr);
            Check(statefulRms > 0.18 && statefulRms < 0.24, "stateful downmixer preserves clean speech level, rms " + statefulRms);
            Check(mixer.LastRejectedClippedSamples > 0, "clipped channel samples reported for pre-gain clipping warning");
            Check(mixer.GetSmoothedWeight(1) <= 0.0001f && mixer.GetSmoothedWeight(2) <= 0.0001f, "stateful downmixer zeroes dead and clipped channels");
            Check(mixer.GetSmoothedWeight(0) + mixer.GetSmoothedWeight(3) > 0.99f, "stateful downmixer weights clean/inverted channels");

            // Allocations: zero heap bytes once stateful downmixer is warm.
            for (int i = 0; i < 5; i++)
            {
                mixer.Process(format4, packet, packet.Length, monoStateful, frames, out sumSq);
            }
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 20; i++)
            {
                mixer.Process(format4, packet, packet.Length, monoStateful, frames, out sumSq);
            }
            long allocAfter = GC.GetAllocatedBytesForCurrentThread();
            Check(allocAfter == allocBefore, "MultiChannelDownmixer allocates 0 heap bytes once warm, got " + (allocAfter - allocBefore));

            // DSP on: smart downmix + MicAudioProcessor yields clean 1 kHz speech and still warns once about the clipped channel.
            FakeWasapiCapture fakeOn = new FakeWasapiCapture("fixture-on", null);
            fakeOn.Format = format4;
            fakeOn.EnqueuePacket(packet, frames, false);
            TakeAudioBuffer takeOn = new TakeAudioBuffer();
            takeOn.Begin(1);
            int clipEvents = 0;
            MicLevelMeter meterOn = new MicLevelMeter(
                delegate { return fakeOn; },
                null,
                takeOn,
                delegate { return 1000; });
            meterOn.ClippingDetected += delegate { Interlocked.Increment(ref clipEvents); };
            try
            {
                meterOn.Start();
                WaitUntil(delegate { return takeOn.SampleCount >= 1500; }, "fixture DSP-on capture produces samples");
                meterOn.Stop();
                WaitUntil(delegate { return fakeOn.CloseCalls == 1; }, "fixture DSP-on device closed");
                short[] captured = takeOn.SnapshotInt16();
                double toneRatio = MeasureToneRatio(captured, 100, 960, 16000, 1000.0);
                double rms = MeasureRmsSteadyState(captured, 100);
                Check(toneRatio > 0.85, "DSP-on fixture keeps clean 1 kHz speech, tone ratio " + toneRatio);
                Check(rms > 0.15 && rms < 0.26, "DSP-on fixture preserves speech level, rms " + rms);
                Check(clipEvents == 1, "rejected clipped channel still raises ClippingDetected once per take, got " + clipEvents);
            }
            finally
            {
                meterOn.Dispose();
                takeOn.Discard();
            }

            // DSP off: legacy average cancels clean/inverted speech and leaves the clipped square / 4.
            FakeWasapiCapture fakeOff = new FakeWasapiCapture("fixture-off", null);
            fakeOff.Format = format4;
            fakeOff.EnqueuePacket(packet, frames, false);
            TakeAudioBuffer takeOff = new TakeAudioBuffer();
            takeOff.Begin(2);
            MicLevelMeter meterOff = new MicLevelMeter(
                delegate { return fakeOff; },
                null,
                takeOff,
                delegate { return 1000; });
            try
            {
                meterOff.EnableDsp = false;
                meterOff.Start();
                WaitUntil(delegate { return takeOff.SampleCount >= 1500; }, "fixture DSP-off capture produces samples");
                meterOff.Stop();
                WaitUntil(delegate { return fakeOff.CloseCalls == 1; }, "fixture DSP-off device closed");
                short[] captured = takeOff.SnapshotInt16();
                double ratio1k = MeasureToneRatio(captured, 100, 960, 16000, 1000.0);
                double ratio250 = MeasureToneRatio(captured, 100, 960, 16000, 250.0);
                double rms = MeasureRmsSteadyState(captured, 100);
                Check(ratio1k < 0.25, "DSP-off legacy average cancels clean/inverted speech, 1 kHz ratio " + ratio1k);
                Check(ratio250 > 0.6, "DSP-off legacy average keeps averaged clipped square, 250 Hz ratio " + ratio250);
                Check(rms > 0.18 && rms < 0.32, "DSP-off legacy average level reflects clipped channel / 4, rms " + rms);
            }
            finally
            {
                meterOff.Dispose();
                takeOff.Discard();
            }
        }

        private static string NewAudioTempDir(string tag)
        {
            string dir = Path.Combine(Path.GetTempPath(), "murmur-audio-" + tag + "-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void DeleteAudioTempDir(string dir)
        {
            try
            {
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) Directory.Delete(dir, true);
            }
            catch (Exception)
            {
            }
        }

        private static byte[] ReadAllBytesShared(string path)
        {
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (MemoryStream ms = new MemoryStream())
            {
                fs.CopyTo(ms);
                return ms.ToArray();
            }
        }

        private static void TestCrashSafeWavWriterSafety()
        {
            string dir = NewAudioTempDir("crashwav");
            try
            {
                short[] tone = new short[1000];
                for (int i = 0; i < tone.Length; i++) tone[i] = (short)(((i * 37) % 30000) - 15000);

                // Exclusive creation refuses overwrite via FileMode.CreateNew.
                string exclusivePath = Path.Combine(dir, "exclusive.wav");
                using (CrashSafeWavWriter w = new CrashSafeWavWriter(exclusivePath, 5000, 15000, true))
                {
                    w.Write(tone, 0, tone.Length);
                }
                long beforeLen = new FileInfo(exclusivePath).Length;
                bool threw = false;
                try
                {
                    using (CrashSafeWavWriter w2 = new CrashSafeWavWriter(exclusivePath, 5000, 15000, true))
                    {
                        w2.Write(tone, 0, 10);
                    }
                }
                catch (IOException) { threw = true; }
                Check(threw, "exclusive CrashSafeWavWriter refuses overwrite");
                Check(new FileInfo(exclusivePath).Length == beforeLen, "exclusive refusal leaves original WAV untouched");
                bool threwConvenience = false;
                try
                {
                    using (CrashSafeWavWriter w3 = new CrashSafeWavWriter(exclusivePath, true)) { }
                }
                catch (IOException) { threwConvenience = true; }
                Check(threwConvenience, "exclusive convenience overload refuses overwrite");

                // TrySeal and independent header refresh/durable flush intervals.
                string sealPath = Path.Combine(dir, "seal.wav");
                CrashSafeWavWriter sw = new CrashSafeWavWriter(sealPath, 20, 60000);
                sw.Write(tone, 0, 500);
                Thread.Sleep(35);
                sw.Write(tone, 500, 500);
                Check(sw.HeaderRewriteCount >= 1, "fast header refresh triggers independently of durable flush");
                long sealedSamples;
                string sealError;
                Check(sw.TrySeal(out sealedSamples, out sealError), "TrySeal succeeds, error=" + sealError);
                Check(sealedSamples == 1000 && sealError == null, "TrySeal reports exact sample count");
                byte[] sealedBytes = ReadAllBytesShared(sealPath);
                Check(sealedBytes.Length == 44 + 2000 && BitConverter.ToUInt32(sealedBytes, 40) == 2000u, "TrySeal rewrites final WAV header");
                sw.Dispose();
                long closedSamples;
                string closedError;
                Check(!sw.TrySeal(out closedSamples, out closedError) && closedSamples == 1000 && !string.IsNullOrEmpty(closedError), "TrySeal after Dispose reports explicit failure");

                // RepairHeaderValidated accepts owned canonical WAVs and repairs sizes/odd tail.
                string root = Path.Combine(dir, "root");
                Directory.CreateDirectory(root);
                string raw = Path.Combine(root, "good.wav");
                using (CrashSafeWavWriter w = new CrashSafeWavWriter(raw, 5000, 15000, true))
                {
                    w.Write(tone, 0, tone.Length);
                }
                using (FileStream fs = new FileStream(raw, FileMode.Open, FileAccess.ReadWrite))
                {
                    byte[] zero = CrashSafeWavWriter.BuildHeader(0);
                    fs.Position = 0;
                    fs.Write(zero, 0, 44);
                    fs.Position = fs.Length;
                    fs.WriteByte(0xAB);
                }
                long repaired;
                string error;
                Check(CrashSafeWavWriter.RepairHeaderValidated(raw, root, out repaired, out error), "RepairHeaderValidated accepts owned canonical WAV, error=" + error);
                Check(repaired == 1000, "RepairHeaderValidated counts exact repaired samples");
                Check(new FileInfo(raw).Length == 44 + 2000, "RepairHeaderValidated trims odd trailing byte");
                byte[] fixedBytes = File.ReadAllBytes(raw);
                Check(BitConverter.ToUInt32(fixedBytes, 40) == 2000u && BitConverter.ToUInt32(fixedBytes, 4) == 2036u, "RepairHeaderValidated fixes RIFF/data sizes");

                // Chunked bounded Int16 reads.
                short[] range = new short[300];
                for (int i = 0; i < range.Length; i++) range[i] = -12345;
                int got = CrashSafeWavWriter.ReadInt16Range(raw, 300, range, 25, 120);
                Check(got == 120, "ReadInt16Range reads bounded chunk, got " + got);
                for (int i = 0; i < 25; i++) Check(range[i] == -12345, "ReadInt16Range leaves prefix untouched");
                for (int i = 0; i < 120; i++) Check(range[25 + i] == tone[300 + i], "ReadInt16Range matches sample at " + i);
                Check(CrashSafeWavWriter.ReadInt16Range(raw, 950, range, 0, 100) == 50, "ReadInt16Range clamps to available samples");
                Check(CrashSafeWavWriter.ReadInt16Range(raw, 5000, range, 0, 10) == 0, "ReadInt16Range past end returns 0");
                Check(CrashSafeWavWriter.ReadInt16Range(raw, -10, range, 0, 10) == 10 && range[0] == tone[0], "ReadInt16Range clamps negative start");
                Check(CrashSafeWavWriter.ReadInt16Range(raw, 0, null, 0, 10) == 0, "ReadInt16Range null destination returns 0");
                Check(CrashSafeWavWriter.ReadInt16Range(Path.Combine(root, "missing.wav"), 0, range, 0, 10) == 0, "ReadInt16Range missing file returns 0");

                // Path traversal and outside-root refusal.
                string outside = Path.Combine(dir, "outside.wav");
                using (CrashSafeWavWriter w = new CrashSafeWavWriter(outside))
                {
                    w.Write(tone, 0, 200);
                }
                string traversal = Path.Combine(root, "..", "outside.wav");
                Check(!CrashSafeWavWriter.RepairHeaderValidated(traversal, root, out repaired, out error), "RepairHeaderValidated rejects .. traversal");
                Check(repaired == 0 && !string.IsNullOrEmpty(error), "RepairHeaderValidated rejection reports error");
                Check(!CrashSafeWavWriter.RepairHeaderValidated(outside, root, out repaired, out error), "RepairHeaderValidated rejects WAV outside root");

                // Unrelated non-WAV, wrong format, and short files are refused untouched.
                string junk = Path.Combine(root, "junk.wav");
                byte[] junkBytes = new byte[128];
                for (int i = 0; i < junkBytes.Length; i++) junkBytes[i] = (byte)(i * 13 + 7);
                File.WriteAllBytes(junk, junkBytes);
                Check(!CrashSafeWavWriter.RepairHeaderValidated(junk, root, out repaired, out error), "RepairHeaderValidated rejects non-WAV file");
                byte[] junkAfter = File.ReadAllBytes(junk);
                Check(junkAfter.Length == junkBytes.Length && junkAfter[0] == junkBytes[0] && junkAfter[127] == junkBytes[127], "RepairHeaderValidated leaves rejected file untouched");

                string wrongFormat = Path.Combine(root, "stereo.wav");
                byte[] badHeader = CrashSafeWavWriter.BuildHeader(200);
                badHeader[22] = 2;
                WriteUInt32(badHeader, 28, 64000u);
                badHeader[32] = 4;
                byte[] wrongBytes = new byte[44 + 200];
                Buffer.BlockCopy(badHeader, 0, wrongBytes, 0, 44);
                File.WriteAllBytes(wrongFormat, wrongBytes);
                Check(!CrashSafeWavWriter.RepairHeaderValidated(wrongFormat, root, out repaired, out error), "RepairHeaderValidated rejects wrong channel format");

                string shortFile = Path.Combine(root, "short.wav");
                File.WriteAllBytes(shortFile, new byte[20]);
                Check(!CrashSafeWavWriter.RepairHeaderValidated(shortFile, root, out repaired, out error), "RepairHeaderValidated rejects file shorter than header");
            }
            finally
            {
                DeleteAudioTempDir(dir);
            }
        }

        // A data folder copied to another drive: the user owns the backup folder but may only modify it.
        private static void TestBackupFolderWithInheritedRights()
        {
            string root = NewAudioTempDir("backup-rights");
            try
            {
                SecurityIdentifier user = WindowsIdentity.GetCurrent().User;
                DirectorySecurity owner = new DirectorySecurity();
                owner.SetOwner(user);
                if (!user.Equals(Directory.GetAccessControl(root).GetOwner(typeof(SecurityIdentifier)))) Directory.SetAccessControl(root, owner);
                DirectorySecurity modify = new DirectorySecurity();
                modify.SetAccessRuleProtection(true, false);
                modify.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.Modify,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                modify.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.Read, AccessControlType.Allow));
                Directory.SetAccessControl(root, modify);

                TakeBackupRecorder recorder = new TakeBackupRecorder();
                recorder.BeginTake(12, root);
                recorder.EnqueueSamples(12, new short[160], 0, 160);
                TakeBackupRecord sealedRec = recorder.EndTakeAndSeal(12, 5000);
                Check(sealedRec != null && sealedRec.State == TakeBackupState.Sealed && sealedRec.Complete, "a folder the user may only modify still gets the backup");

                DirectorySecurity after = Directory.GetAccessControl(root);
                List<string> allowed = new List<string>();
                foreach (FileSystemAccessRule rule in after.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                {
                    Check(!rule.IsInherited && rule.AccessControlType == AccessControlType.Allow && rule.FileSystemRights == FileSystemRights.FullControl, "only plain full-control rules");
                    allowed.Add(rule.IdentityReference.Value);
                }
                allowed.Sort(StringComparer.Ordinal);
                List<string> expected = new List<string> { user.Value, "S-1-5-18", "S-1-5-32-544" };
                expected.Sort(StringComparer.Ordinal);
                Check(after.AreAccessRulesProtected && user.Equals(after.GetOwner(typeof(SecurityIdentifier)))
                    && String.Join(",", allowed.ToArray()) == String.Join(",", expected.ToArray()), "and is then private to the user, SYSTEM and administrators");
            }
            finally { DeleteAudioTempDir(root); }
        }

        private static void TestTakeBackupRecorderLifecycle()
        {
            string root = NewAudioTempDir("backup-life");
            try
            {
                TakeBackupRecorder recorder = new TakeBackupRecorder();
                short[] slice = new short[80];
                for (int i = 0; i < slice.Length; i++) slice[i] = (short)(1000 + i * 7);
                short[] originalSlice = new short[40];
                Array.Copy(slice, 8, originalSlice, 0, 40);
                short[] block = new short[64];
                for (int i = 0; i < block.Length; i++) block[i] = (short)(-3000 + i * 11);

                TakeBackupRecord started = recorder.BeginTake(11, root);
                Check(started != null && started.Id.StartsWith("take-", StringComparison.Ordinal), "BeginTake returns unique take id");
                Check(Path.GetFileName(started.WavPath).StartsWith("take-", StringComparison.Ordinal)
                    && started.WavPath.EndsWith(".wav", StringComparison.Ordinal)
                    && started.MetaPath.EndsWith(".meta", StringComparison.Ordinal), "backup filenames use take-yyyyMMdd-HHmmss-fff-guid scheme");

                recorder.EnqueueSamples(11, slice, 8, 40);
                for (int i = 0; i < slice.Length; i++) slice[i] = -2222; // mutate caller buffer immediately
                recorder.EnqueueSamples(11, block, 0, block.Length);
                TakeBackupRecord sealedRec = recorder.EndTakeAndSeal(11, 5000);
                Check(sealedRec != null && sealedRec.State == TakeBackupState.Sealed && sealedRec.Complete, "EndTakeAndSeal seals complete backup");
                Check(sealedRec.SampleCount == 104, "backup sample count spans enqueued blocks, got " + sealedRec.SampleCount);
                Check(File.Exists(sealedRec.WavPath) && File.Exists(sealedRec.MetaPath), "sealed backup has wav and meta files");

                short[] written = CrashSafeWavWriter.ReadSamplesAsInt16(sealedRec.WavPath, 0, 200);
                Check(written.Length == 104, "sealed backup WAV contains enqueued samples");
                for (int i = 0; i < 40; i++) Check(written[i] == originalSlice[i], "capture-thread copy isolated from caller mutation at " + i);
                for (int i = 0; i < block.Length; i++) Check(written[40 + i] == block[i], "second block sample matches at " + i);

                string metaText = File.ReadAllText(sealedRec.MetaPath);
                Check(metaText.Contains("\"id\"") && metaText.Contains("\"state\"") && metaText.Contains("\"startedUtc\"")
                    && metaText.Contains("\"endedUtc\"") && metaText.Contains("\"sampleCount\"") && metaText.Contains("\"durationMs\"")
                    && metaText.Contains("\"complete\"") && metaText.Contains("\"error\""), "meta sidecar stores only required fields");
                Check(!metaText.ToLowerInvariant().Contains("transcript") && !metaText.Contains("\"text\""), "meta sidecar contains no transcript text");
                Check(Directory.GetAccessControl(root).AreAccessRulesProtected, "backup root gets a protected private ACL");

                Check(recorder.MarkOutcome(sealedRec.Id, TakeBackupState.Completed, false), "MarkOutcome updates sidecar state");
                string completedMeta = File.ReadAllText(sealedRec.MetaPath);
                Check(completedMeta.Contains("\"Completed\""), "meta state updated to Completed");
                List<TakeBackupRecord> listed = recorder.ListBackups(root);
                Check(listed.Count == 1 && listed[0].Id == sealedRec.Id && listed[0].State == TakeBackupState.Completed, "ListBackups returns completed backup");
                Check(listed[0].Complete && listed[0].SampleCount == 104 && listed[0].SizeBytes == new FileInfo(sealedRec.WavPath).Length, "ListBackups supplies metadata only");
                Check(listed[0].DurationMs == 104 * 1000L / CrashSafeWavWriter.SampleRate, "ListBackups duration matches samples");

                // Permanent delete bypasses Recycle Bin.
                Check(recorder.MarkOutcome(sealedRec.Id, TakeBackupState.Completed, true), "MarkOutcome permanent delete succeeds");
                Check(!File.Exists(sealedRec.WavPath) && !File.Exists(sealedRec.MetaPath), "permanent delete removes wav and meta");
                Check(recorder.ListBackups(root).Count == 0, "deleted backup is no longer listed");

                // CancelAndDelete permanently removes an active/finished take.
                TakeBackupRecord cancelRec = recorder.BeginTake(12, root);
                WaitUntil(delegate { return File.Exists(cancelRec.MetaPath) && File.Exists(cancelRec.WavPath); }, "cancel take backup files created");
                recorder.EnqueueSamples(12, block, 0, 20);
                Check(recorder.CancelAndDelete(12), "CancelAndDelete returns success");
                Check(!File.Exists(cancelRec.WavPath) && !File.Exists(cancelRec.MetaPath), "CancelAndDelete permanently removes wav and meta");
            }
            finally
            {
                DeleteAudioTempDir(root);
            }
        }

        private static void TestTakeBackupOverflowRecoveryAndPrune()
        {
            string overflowRoot = NewAudioTempDir("backup-overflow");
            try
            {
                TakeBackupRecorder recorder = new TakeBackupRecorder(2);
                ManualResetEvent entered = new ManualResetEvent(false);
                ManualResetEvent release = new ManualResetEvent(false);
                int writeCalls = 0;
                recorder.BeforeWriteHook = delegate
                {
                    if (Interlocked.Increment(ref writeCalls) == 1)
                    {
                        entered.Set();
                        release.WaitOne(3000);
                    }
                };
                int warningCount = 0;
                recorder.BackupWarning += delegate(string message)
                {
                    Interlocked.Increment(ref warningCount);
                };
                TakeBackupRecord rec = recorder.BeginTake(1, overflowRoot);
                short[] blockA = new short[32];
                short[] blockB = new short[32];
                short[] blockC = new short[24];
                for (int i = 0; i < 32; i++) { blockA[i] = (short)i; blockB[i] = (short)(100 + i); }
                for (int i = 0; i < blockC.Length; i++) blockC[i] = (short)(500 + i);
                try
                {
                    recorder.EnqueueSamples(1, blockA, 0, 32);
                    WaitUntil(delegate { return entered.WaitOne(0); }, "overflow writer paused on first block");
                    for (int i = 0; i < 4; i++) recorder.EnqueueSamples(1, blockB, 0, 32);
                    WaitUntil(delegate { return warningCount >= 1; }, "queue overflow raises BackupWarning");
                    Thread.Sleep(50);
                    Check(warningCount == 1, "BackupWarning fires at most once per take, got " + warningCount);
                    release.Set();
                    WaitUntil(delegate { return Thread.VolatileRead(ref writeCalls) >= 3; }, "writer drains queued blocks");
                    recorder.EnqueueSamples(1, blockC, 0, blockC.Length);
                    WaitUntil(delegate { return Thread.VolatileRead(ref writeCalls) >= 4; }, "writer resumes after overflow");
                    TakeBackupRecord done = recorder.EndTakeAndSeal(1, 5000);
                    Check(done != null && !done.Complete, "queue overflow marks backup incomplete");
                    Check(done.State == TakeBackupState.Sealed && done.SampleCount == 96 + blockC.Length, "overflow seals partial backup and resumes writing, samples=" + done.SampleCount);
                    Check(File.Exists(done.WavPath) && File.Exists(done.MetaPath), "overflow partial backup remains for rescue");
                    short[] written = CrashSafeWavWriter.ReadSamplesAsInt16(done.WavPath, 0, 200);
                    Check(written.Length == 96 + blockC.Length, "resumed backup contains post-overflow samples, got " + written.Length);
                    for (int i = 0; i < blockC.Length; i++)
                    {
                        Check(written[96 + i] == blockC[i], "post-overflow sample matches at " + i);
                    }
                    string metaText = File.ReadAllText(done.MetaPath);
                    Check(metaText.Contains("\"complete\": false"), "overflow meta records complete=false");
                    Thread.Sleep(50);
                    Check(warningCount == 1, "no duplicate warning after seal");
                }
                finally
                {
                    release.Set();
                    recorder.BeforeWriteHook = null;
                }
            }
            finally
            {
                DeleteAudioTempDir(overflowRoot);
            }

            string recoveryRoot = NewAudioTempDir("backup-recover");
            try
            {
                TakeBackupRecorder recorder = new TakeBackupRecorder();
                short[] pcm = new short[500];
                for (int i = 0; i < pcm.Length; i++) pcm[i] = (short)(i * 5 - 700);
                recorder.BeginTake(21, recoveryRoot);
                recorder.EnqueueSamples(21, pcm, 0, pcm.Length);
                TakeBackupRecord good = recorder.EndTakeAndSeal(21, 5000);
                Check(good != null && good.Complete && good.SampleCount == 500, "recovery fixture backup sealed");

                // Simulate a crash: Recording meta + stale header + odd trailing byte.
                string goodMeta = File.ReadAllText(good.MetaPath);
                string crashMeta = goodMeta.Replace("\"Sealed\"", "\"Recording\"");
                Check(crashMeta != goodMeta, "crash simulation changes meta state to Recording");
                File.WriteAllText(good.MetaPath, crashMeta);
                using (FileStream fs = new FileStream(good.WavPath, FileMode.Open, FileAccess.ReadWrite))
                {
                    byte[] zero = CrashSafeWavWriter.BuildHeader(0);
                    fs.Position = 0;
                    fs.Write(zero, 0, 44);
                    fs.Position = fs.Length;
                    fs.WriteByte(0xCD);
                }

                // Zero-sample crash stub should be deleted.
                recorder.BeginTake(22, recoveryRoot);
                TakeBackupRecord stubSealed = recorder.EndTakeAndSeal(22, 5000);
                Check(stubSealed != null && stubSealed.SampleCount == 0 && File.Exists(stubSealed.WavPath), "zero-sample stub fixture written");
                string stubMeta = File.ReadAllText(stubSealed.MetaPath).Replace("\"Sealed\"", "\"Recording\"");
                File.WriteAllText(stubSealed.MetaPath, stubMeta);

                // Leftover Sealed backup (crash between sealing and delivery) must also be recovered.
                TakeBackupRecord leftover = recorder.BeginTake(24, recoveryRoot);
                Check(leftover != null, "leftover sealed fixture starts");
                recorder.EnqueueSamples(24, pcm, 0, 120);
                TakeBackupRecord leftoverSealed = recorder.EndTakeAndSeal(24, 5000);
                Check(leftoverSealed != null && leftoverSealed.State == TakeBackupState.Sealed && File.Exists(leftoverSealed.WavPath), "leftover sealed fixture written");

                // Active Recording session must be ignored by recovery.
                TakeBackupRecord active = recorder.BeginTake(23, recoveryRoot);
                WaitUntil(delegate { return File.Exists(active.MetaPath) && File.Exists(active.WavPath); }, "active recording backup created");
                List<TakeBackupRecord> recovered = recorder.RecoverInterrupted(recoveryRoot);
                Check(recovered.Count == 2, "RecoverInterrupted returns crashed recording and leftover sealed backup, got " + recovered.Count);
                TakeBackupRecord recoveredGood = null;
                TakeBackupRecord recoveredLeftover = null;
                for (int i = 0; i < recovered.Count; i++)
                {
                    if (recovered[i].Id == good.Id) recoveredGood = recovered[i];
                    if (recovered[i].Id == leftoverSealed.Id) recoveredLeftover = recovered[i];
                }
                Check(recoveredGood != null && recoveredGood.State == TakeBackupState.Interrupted && recoveredGood.SampleCount == 500 && recoveredGood.Complete, "RecoverInterrupted repairs header and marks Interrupted");
                Check(recoveredLeftover != null && recoveredLeftover.State == TakeBackupState.Interrupted && recoveredLeftover.SampleCount == 120 && recoveredLeftover.Complete, "RecoverInterrupted recovers leftover Sealed backup as Interrupted");
                Check(File.ReadAllText(leftoverSealed.MetaPath).Contains("\"Interrupted\""), "leftover sealed meta marked Interrupted");
                Check(new FileInfo(good.WavPath).Length == 44 + 1000, "recovered WAV trims odd trailing byte");
                byte[] repairedHeader = new byte[44];
                using (FileStream fs = new FileStream(good.WavPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    fs.Read(repairedHeader, 0, 44);
                }
                Check(BitConverter.ToUInt32(repairedHeader, 40) == 1000u, "recovered WAV data size repaired");
                Check(File.ReadAllText(good.MetaPath).Contains("\"Interrupted\""), "recovered meta marked Interrupted");
                Check(!File.Exists(stubSealed.WavPath) && !File.Exists(stubSealed.MetaPath), "zero-sample crash stub deleted");
                Check(File.Exists(active.WavPath) && File.Exists(active.MetaPath), "active recording session skipped by recovery");
                List<TakeBackupRecord> listed = recorder.ListBackups(recoveryRoot);
                Check(listed.Count == 2, "ListBackups includes recovered backups, got " + listed.Count);
                bool listedGood = false;
                bool listedLeftover = false;
                for (int i = 0; i < listed.Count; i++)
                {
                    if (listed[i].Id == good.Id && listed[i].State == TakeBackupState.Interrupted) listedGood = true;
                    if (listed[i].Id == leftoverSealed.Id && listed[i].State == TakeBackupState.Interrupted) listedLeftover = true;
                }
                Check(listedGood && listedLeftover, "ListBackups reports recovered backups as Interrupted");
                recorder.CancelAndDelete(23);
            }
            finally
            {
                DeleteAudioTempDir(recoveryRoot);
            }

            string pruneRoot = NewAudioTempDir("backup-prune");
            try
            {
                TakeBackupRecorder recorder = new TakeBackupRecorder();
                short[] pcm = new short[100];
                for (int i = 0; i < pcm.Length; i++) pcm[i] = (short)(i * 3);
                recorder.BeginTake(31, pruneRoot);
                recorder.EnqueueSamples(31, pcm, 0, pcm.Length);
                TakeBackupRecord expired = recorder.EndTakeAndSeal(31, 5000);
                Check(expired != null && expired.Complete, "prune fixture sealed");
                Check(recorder.MarkOutcome(expired.Id, TakeBackupState.Completed, false), "prune fixture marked Completed");

                DateTime future = DateTime.UtcNow.AddDays(4);
                TakeBackupPruneResult notYet = recorder.PruneExpired(pruneRoot, 3, DateTime.UtcNow, null);
                Check(notYet.Deleted == 0 && notYet.Failed == 0 && File.Exists(expired.WavPath), "unexpired backup kept by pruning");

                TakeBackupPruneResult protectedByActiveId = recorder.PruneExpired(pruneRoot, 3, future, expired.Id);
                Check(protectedByActiveId.Deleted == 0 && File.Exists(expired.WavPath) && File.Exists(expired.MetaPath), "activeBackupId skipped by pruning");

                TakeBackupRecord live = recorder.BeginTake(32, pruneRoot);
                WaitUntil(delegate { return File.Exists(live.MetaPath) && File.Exists(live.WavPath); }, "live recording backup created");
                TakeBackupPruneResult pruned = recorder.PruneExpired(pruneRoot, 3, future, null);
                Check(pruned.Deleted == 1 && pruned.Failed == 0, "PruneExpired deletes expired backup, deleted=" + pruned.Deleted + " failed=" + pruned.Failed);
                Check(!File.Exists(expired.WavPath) && !File.Exists(expired.MetaPath), "expired backup permanently deleted");
                Check(File.Exists(live.WavPath) && File.Exists(live.MetaPath), "active recording backup skipped by pruning");
                recorder.CancelAndDelete(32);

                recorder.BeginTake(33, pruneRoot);
                recorder.EnqueueSamples(33, pcm, 0, 50);
                TakeBackupRecord kept = recorder.EndTakeAndSeal(33, 5000);
                TakeBackupPruneResult keepForever = recorder.PruneExpired(pruneRoot, 0, future, null);
                Check(keepForever.Deleted == 0 && File.Exists(kept.WavPath), "retentionDays 0 keeps all backups");
            }
            finally
            {
                DeleteAudioTempDir(pruneRoot);
            }
        }

        private static void TestTakeBackupCancelRaceAndCancelledCleanup()
        {
            string raceRoot = NewAudioTempDir("backup-cancel-race");
            try
            {
                TakeBackupRecorder recorder = new TakeBackupRecorder();
                ManualResetEvent entered = new ManualResetEvent(false);
                ManualResetEvent release = new ManualResetEvent(false);
                recorder.BeforeWriteHook = delegate
                {
                    entered.Set();
                    release.WaitOne(5000);
                };
                try
                {
                    TakeBackupRecord rec = recorder.BeginTake(41, raceRoot);
                    short[] pcm = new short[64];
                    for (int i = 0; i < pcm.Length; i++) pcm[i] = (short)(i + 1);
                    recorder.EnqueueSamples(41, pcm, 0, pcm.Length);
                    WaitUntil(delegate { return entered.WaitOne(0); }, "cancel race writer paused in write");
                    TakeBackupRecord stalledSeal = recorder.EndTakeAndSeal(41, 50);
                    Check(stalledSeal != null && stalledSeal.State == TakeBackupState.Failed && !stalledSeal.Complete, "stalled seal times out");
                    Check(File.Exists(rec.WavPath) && File.Exists(rec.MetaPath), "stalled recording still on disk");
                    bool cancelOk = false;
                    Thread canceller = new Thread(delegate() { cancelOk = recorder.CancelAndDelete(41); });
                    canceller.IsBackground = true;
                    canceller.Start();
                    Thread.Sleep(100);
                    release.Set();
                    Check(canceller.Join(4000), "cancel thread finishes after stalled seal");
                    Check(cancelOk, "CancelAndDelete succeeds after a stalled EndTakeAndSeal");
                    Check(!File.Exists(rec.WavPath) && !File.Exists(rec.MetaPath), "CancelAndDelete removes wav and meta after stalled seal");
                    Check(recorder.ListBackups(raceRoot).Count == 0, "cancelled stalled take is not listed");
                    Check(recorder.RecoverInterrupted(raceRoot).Count == 0, "cancelled stalled take is not recoverable");
                }
                finally
                {
                    release.Set();
                    recorder.BeforeWriteHook = null;
                }
            }
            finally
            {
                DeleteAudioTempDir(raceRoot);
            }

            string lockedRoot = NewAudioTempDir("backup-cancel-locked");
            try
            {
                TakeBackupRecorder recorder = new TakeBackupRecorder();
                ManualResetEvent entered = new ManualResetEvent(false);
                ManualResetEvent release = new ManualResetEvent(false);
                recorder.BeforeWriteHook = delegate
                {
                    entered.Set();
                    release.WaitOne(5000);
                };
                try
                {
                    TakeBackupRecord rec = recorder.BeginTake(42, lockedRoot);
                    short[] pcm = new short[48];
                    for (int i = 0; i < pcm.Length; i++) pcm[i] = (short)(200 + i);
                    recorder.EnqueueSamples(42, pcm, 0, pcm.Length);
                    WaitUntil(delegate { return entered.WaitOne(0); }, "locked cancel writer paused in write");
                    bool cancelOk = false;
                    using (FileStream hold = new FileStream(rec.WavPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        Thread canceller = new Thread(delegate() { cancelOk = recorder.CancelAndDelete(42); });
                        canceller.IsBackground = true;
                        canceller.Start();
                        Thread.Sleep(100);
                        release.Set();
                        Check(canceller.Join(4000), "locked cancel thread finishes");
                        Check(!cancelOk, "CancelAndDelete reports failure while wav is locked");
                        Check(File.Exists(rec.WavPath), "locked wav remains on disk");
                        Check(File.Exists(rec.MetaPath) && File.ReadAllText(rec.MetaPath).Contains("\"Cancelled\""), "failed delete leaves Cancelled meta");
                        Check(recorder.ListBackups(lockedRoot).Count == 0, "Cancelled backup is hidden from ListBackups");
                    }
                    List<TakeBackupRecord> recovered = recorder.RecoverInterrupted(lockedRoot);
                    Check(recovered.Count == 0, "Cancelled backup is not recovered as interrupted");
                    Check(!File.Exists(rec.WavPath) && !File.Exists(rec.MetaPath), "RecoverInterrupted deletes Cancelled pair regardless of age");
                }
                finally
                {
                    release.Set();
                    recorder.BeforeWriteHook = null;
                }
            }
            finally
            {
                DeleteAudioTempDir(lockedRoot);
            }

            string pruneRoot = NewAudioTempDir("backup-cancel-prune");
            try
            {
                TakeBackupRecorder recorder = new TakeBackupRecorder();
                short[] pcm = new short[80];
                for (int i = 0; i < pcm.Length; i++) pcm[i] = (short)(i * 3);
                recorder.BeginTake(43, pruneRoot);
                recorder.EnqueueSamples(43, pcm, 0, pcm.Length);
                TakeBackupRecord sealedRec = recorder.EndTakeAndSeal(43, 5000);
                Check(sealedRec != null && sealedRec.Complete, "cancelled prune fixture sealed");
                Check(recorder.MarkOutcome(sealedRec.Id, TakeBackupState.Cancelled, false), "prune fixture marked Cancelled");
                Check(File.Exists(sealedRec.WavPath) && File.Exists(sealedRec.MetaPath), "cancelled fixture files remain");
                Check(recorder.ListBackups(pruneRoot).Count == 0, "ListBackups hides Cancelled entries");
                TakeBackupPruneResult pruned = recorder.PruneExpired(pruneRoot, 30, DateTime.UtcNow, null);
                Check(pruned.Deleted == 1 && pruned.Failed == 0, "PruneExpired deletes Cancelled pair regardless of age, deleted=" + pruned.Deleted + " failed=" + pruned.Failed);
                Check(!File.Exists(sealedRec.WavPath) && !File.Exists(sealedRec.MetaPath), "PruneExpired removed Cancelled wav and meta");
            }
            finally
            {
                DeleteAudioTempDir(pruneRoot);
            }
        }

        private static void TestTakeAudioBufferCapEvents()
        {
            Check(TakeAudioBuffer.WarningDurationSeconds == 14 * 60, "warning duration is 14 minutes");

            TakeAudioBuffer small = new TakeAudioBuffer(100, 32, TimeSpan.FromMinutes(1), delegate { return DateTime.UtcNow; });
            int smallDiag = 0;
            int smallApproach = 0;
            int smallReached = 0;
            small.Diagnostic += delegate(string line) { smallDiag++; };
            small.ApproachingCap += delegate { smallApproach++; };
            small.ReachedCap += delegate { smallReached++; };
            small.Begin(1);
            short[] c40 = new short[40];
            short[] c20 = new short[20];
            small.Append(c40, 0, 40);
            small.Append(c40, 0, 40);
            Check(!small.IsAtCap && !small.IsTruncated, "buffer below cap is not truncated");
            small.Append(c20, 0, 20);
            Check(small.SampleCount == 100 && small.IsAtCap && small.IsTruncated, "exact cap hits truncated latch and IsAtCap");
            Check(smallDiag == 1 && smallReached == 1 && smallApproach == 0, "exact cap emits diagnostic and ReachedCap once");
            small.Append(c20, 0, 20);
            Check(smallDiag == 1 && smallReached == 1, "further append after cap does not duplicate events");
            small.Discard();

            int warningSamples = TakeAudioBuffer.WarningDurationSeconds * TakeAudioBuffer.SampleRate;
            TakeAudioBuffer big = new TakeAudioBuffer(warningSamples + 640, 32768, TimeSpan.FromMinutes(1), delegate { return DateTime.UtcNow; });
            int bigDiag = 0;
            int bigApproach = 0;
            int bigReached = 0;
            big.Diagnostic += delegate(string line) { bigDiag++; };
            big.ApproachingCap += delegate { bigApproach++; };
            big.ReachedCap += delegate { bigReached++; };
            big.Begin(2);
            short[] meg = new short[1000000];
            for (int i = 0; i < 13; i++) big.Append(meg, 0, meg.Length);
            Check(big.SampleCount == 13000000 && !big.IsApproachingCap && bigApproach == 0, "buffer below 14-minute warning is not approaching cap");
            short[] toWarning = new short[warningSamples - 13000000];
            big.Append(toWarning, 0, toWarning.Length);
            Check(big.SampleCount == warningSamples && big.IsApproachingCap && bigApproach == 1 && bigReached == 0 && !big.IsTruncated, "ApproachingCap fires once at 14-minute boundary");
            big.Append(toWarning, 0, 640);
            Check(big.SampleCount == warningSamples + 640 && big.IsAtCap && big.IsTruncated && bigApproach == 1 && bigReached == 1 && bigDiag == 1, "ReachedCap fires once at cap");
            big.Append(toWarning, 0, 10);
            Check(bigApproach == 1 && bigReached == 1 && bigDiag == 1, "cap events stay latched per take");
            big.Discard();
        }

        private static void TestMicLevelMeterCaptureStartedAndBackupSink()
        {
            AudioFormat mono48 = new AudioFormat(AudioSampleEncoding.IeeeFloat, 48000, 1, 32, 32, 4, false);
            int frames = 4800;
            byte[] packet = new byte[frames * 4];
            for (int i = 0; i < frames; i++)
            {
                float s = (float)(0.4 * Math.Sin(2.0 * Math.PI * 1000.0 * (double)i / 48000.0));
                WriteFloat(packet, i * 4, s);
            }

            FakeWasapiCapture fake = new FakeWasapiCapture("capstart1", null);
            fake.Format = mono48;
            fake.EnqueuePacket(packet, frames, false);
            FakeWasapiCapture fake2 = new FakeWasapiCapture("capstart2", null);
            fake2.Format = mono48;
            fake2.EnqueuePacket(packet, frames, false);
            Queue<IWasapiCapture> queue = new Queue<IWasapiCapture>();
            queue.Enqueue(fake);
            queue.Enqueue(fake2);
            TakeAudioBuffer takeBuf = new TakeAudioBuffer();
            takeBuf.Begin(1);
            int captureStarted = 0;
            List<string> diags = new List<string>();
            List<short> sinkSamples = new List<short>();
            MicLevelMeter meter = new MicLevelMeter(
                delegate { return queue.Dequeue(); },
                null,
                takeBuf,
                delegate { return 1000; });
            meter.EnableDsp = false;
            meter.CaptureStarted += delegate { Interlocked.Increment(ref captureStarted); };
            meter.Diagnostic += delegate(string d) { lock (diags) { diags.Add(d); } };
            meter.BackupSink = delegate(short[] pcm, int count)
            {
                lock (sinkSamples)
                {
                    for (int i = 0; i < count; i++) sinkSamples.Add(pcm[i]);
                }
            };
            try
            {
                meter.Start();
                WaitUntil(delegate { return captureStarted == 1 && takeBuf.SampleCount >= 1500; }, "WASAPI CaptureStarted fires and audio flows");
                meter.Stop();
                WaitUntil(delegate { return fake.CloseCalls == 1; }, "first WASAPI device closed");
                Check(captureStarted == 1, "CaptureStarted fires once per WASAPI session, got " + captureStarted);

                short[] captured = takeBuf.SnapshotInt16();
                short[] sink;
                lock (sinkSamples) { sink = sinkSamples.ToArray(); }
                Check(sink.Length == captured.Length, "BackupSink receives packets plus resampler flush tail (" + sink.Length + " vs " + captured.Length + ")");
                for (int i = 0; i < captured.Length; i++)
                {
                    if (sink[i] != captured[i]) throw new Exception("BackupSink sample differs from take buffer at " + i);
                }
                lock (diags)
                {
                    int readinessCount = 0;
                    bool hasOpen = false;
                    bool hasStart = false;
                    bool hasFirst = false;
                    for (int i = 0; i < diags.Count; i++)
                    {
                        string d = diags[i];
                        if (!d.StartsWith("WASAPI readiness:", StringComparison.Ordinal)) continue;
                        readinessCount++;
                        if (d.Contains("openMs=")) hasOpen = true;
                        if (d.Contains("startMs=")) hasStart = true;
                        if (d.Contains("firstPacketMs=")) hasFirst = true;
                    }
                    Check(readinessCount == 1 && hasOpen && hasStart && hasFirst, "readiness diagnostic logged once with openMs/startMs/firstPacketMs");
                }

                meter.Start();
                WaitUntil(delegate { return captureStarted == 2 && fake2.StartCalls == 1; }, "second WASAPI session starts");
                Check(captureStarted == 2, "CaptureStarted fires once for the next session as well");
                meter.Stop();
                WaitUntil(delegate { return fake2.CloseCalls == 1; }, "second WASAPI device closed");
                Check(captureStarted == 2, "CaptureStarted does not repeat for the same session");
            }
            finally
            {
                meter.Dispose();
                takeBuf.Discard();
            }

            // Cancelled session during WASAPI open must never raise CaptureStarted.
            FakeWasapiCapture blocked = new FakeWasapiCapture("capstart-cancel", null);
            blocked.OpenRelease.Reset();
            blocked.OpenEntered.Reset();
            TakeAudioBuffer cancelBuf = new TakeAudioBuffer();
            cancelBuf.Begin(3);
            int cancelledStarted = 0;
            MicLevelMeter cancelMeter = new MicLevelMeter(
                delegate { return blocked; },
                null,
                cancelBuf,
                delegate { return Environment.TickCount; });
            cancelMeter.CaptureStarted += delegate { Interlocked.Increment(ref cancelledStarted); };
            try
            {
                cancelMeter.Start();
                Check(blocked.OpenEntered.Wait(2000), "cancelled session reached WASAPI Open");
                cancelMeter.Stop();
                blocked.OpenRelease.Set();
                WaitUntil(delegate { return blocked.CloseCalls == 1; }, "cancelled WASAPI instance closed");
                Thread.Sleep(40);
                Check(cancelledStarted == 0, "CaptureStarted does not fire for cancelled session");
            }
            finally
            {
                blocked.OpenRelease.Set();
                cancelMeter.Dispose();
                cancelBuf.Discard();
            }
        }

        // A muted microphone is reported once, after 3 s of exact zeros; one heard once never is.
        private static void TestSilentStart()
        {
            byte[] zeros = new byte[1920], quiet = new byte[1920];
            quiet[1000] = 1;
            SilentStartDetector detector = new SilentStartDetector();
            int reports = 0, at = -1;
            for (int i = 1; i <= 1000; i++)
                if (detector.Feed(i % 2 == 0 ? null : zeros, 1920, true, 480, 48000)) { reports++; at = i; }
            Check(reports == 1 && at >= 300 && at <= 301, "3 s of zeros are reported once (" + reports + " at " + at + ")");
            detector = new SilentStartDetector();
            Check(!detector.Feed(quiet, 1920, false, 480, 48000), "the faintest sound counts as a working microphone");
            for (int i = 0; i < 1000; i++) Check(!detector.Feed(zeros, 1920, true, 480, 48000), "also when a noise gate closes after it");
            detector = new SilentStartDetector();
            byte[] negativeZero = new byte[1920];
            for (int i = 3; i < negativeZero.Length; i += 4) negativeZero[i] = 0x80;
            bool told = false;
            for (int i = 0; i < 301; i++) told |= detector.Feed(negativeZero, 1920, true, 480, 48000);
            Check(told, "minus zero is silence too");

            foreach (bool heard in new[] { false, true })
            {
                FakeWasapiCapture fake = NewMono48Capture("silent-start");
                TakeAudioBuffer buffer = new TakeAudioBuffer();
                buffer.Begin(1);
                int noSound = 0, errors = 0;
                MicLevelMeter meter = new MicLevelMeter(delegate { return fake; }, null, buffer, delegate { return Environment.TickCount; });
                meter.NoSound += delegate(bool muted) { if (!muted) Interlocked.Increment(ref noSound); };
                meter.Error += delegate { Interlocked.Increment(ref errors); };
                try
                {
                    if (heard) fake.EnqueuePacket(quiet, 480, false);
                    for (int i = 0; i < 400; i++) fake.EnqueuePacket(zeros, 480, i % 2 == 0);
                    meter.Start();
                    WaitUntil(delegate { return buffer.SampleCount >= 400 * 160 - 200; }, "the silent packets are read");
                    Check(noSound == (heard ? 0 : 1) && errors == 0 && meter.IsRunning, heard ? "a microphone that was heard is fine" : "the take is told once and goes on");
                }
                finally { meter.Dispose(); }
            }
        }

        private static byte[] MakeMono48Packet(int frames, out float[] input)
        {
            input = new float[frames];
            byte[] packet = new byte[frames * 4];
            for (int i = 0; i < frames; i++)
            {
                input[i] = (float)(0.4 * Math.Sin(2.0 * Math.PI * 1000.0 * (double)i / 48000.0));
                WriteFloat(packet, i * 4, input[i]);
            }
            return packet;
        }

        private static FakeWasapiCapture NewMono48Capture(string label)
        {
            FakeWasapiCapture fake = new FakeWasapiCapture(label, null);
            fake.Format = new AudioFormat(AudioSampleEncoding.IeeeFloat, 48000, 1, 32, 32, 4, false);
            return fake;
        }

        private static void CheckSame(short[] actual, short[] expected, int expectedCount, string name)
        {
            Check(actual.Length == expectedCount, name + " length " + actual.Length + " vs " + expectedCount);
            for (int i = 0; i < expectedCount; i++)
            {
                if (actual[i] != expected[i]) throw new Exception(name + " differs at " + i + " (" + actual[i] + " vs " + expected[i] + ")");
            }
        }

        private static MicLevelMeter NewFallbackMeter(FakeMic mic, TakeAudioBuffer takeBuf)
        {
            FakeWasapiCapture bad = new FakeWasapiCapture("fallback-bad", null);
            bad.OpenResult = unchecked((int)0x88890004);
            MicLevelMeter meter = new MicLevelMeter(
                delegate { return bad; },
                delegate { return mic; },
                takeBuf,
                delegate { return Environment.TickCount; });
            meter.EnableDsp = false;
            meter.FirstPacketTimeoutMs = 30000; // a loaded test machine must not trip it
            return meter;
        }

        private static void TestCaptureStartedWaitsForFirstPacket()
        {
            float[] input;
            byte[] packet = MakeMono48Packet(480, out input);
            FakeWasapiCapture fake = NewMono48Capture("started-first-packet");
            TakeAudioBuffer takeBuf = new TakeAudioBuffer();
            takeBuf.Begin(1);
            int started = 0;
            int samplesAtStart = -1;
            MicLevelMeter meter = new MicLevelMeter(delegate { return fake; }, null, takeBuf, delegate { return 1000; });
            meter.FirstPacketTimeoutMs = 30000;
            meter.CaptureStarted += delegate { samplesAtStart = takeBuf.SampleCount; Interlocked.Increment(ref started); };
            try
            {
                meter.Start();
                WaitUntil(delegate { return fake.StartCalls == 1; }, "WASAPI stream starts");
                Thread.Sleep(60);
                Check(started == 0, "CaptureStarted does not fire before any audio arrives");
                fake.EnqueuePacket(new byte[0], 0, false);
                Thread.Sleep(30);
                Check(started == 0, "an empty packet is not audio");
                // Driver-flagged silence still proves the stream is flowing.
                fake.EnqueuePacket(packet, 480, true);
                WaitUntil(delegate { return started == 1; }, "CaptureStarted fires on the first packet");
                Check(samplesAtStart > 0, "the first packet is in the take buffer when CaptureStarted fires");
                int before = takeBuf.SampleCount;
                fake.EnqueuePacket(packet, 480, false);
                WaitUntil(delegate { return takeBuf.SampleCount > before; }, "second packet arrives");
                Thread.Sleep(20);
                Check(started == 1, "CaptureStarted fires once");
                meter.Stop();
            }
            finally
            {
                meter.Dispose();
                takeBuf.Discard();
            }
        }

        private static void TestWasapiFirstPacketDeadline()
        {
            FakeWasapiCapture fake = NewMono48Capture("first-packet-deadline");
            TakeAudioBuffer takeBuf = new TakeAudioBuffer();
            takeBuf.Begin(1);
            int started = 0;
            List<string> errors = new List<string>();
            MicLevelMeter meter = new MicLevelMeter(delegate { return fake; }, null, takeBuf, delegate { return 1000; });
            Check(meter.FirstPacketTimeoutMs == 3000 && meter.PacketFlowTimeoutMs == 3000, "a new meter uses the production deadlines");
            meter.FirstPacketTimeoutMs = 50;
            meter.CaptureStarted += delegate { Interlocked.Increment(ref started); };
            meter.Error += delegate(string m) { lock (errors) { errors.Add(m); } };
            try
            {
                meter.Start();
                WaitUntil(delegate { return fake.CloseCalls == 1 && !meter.IsRunning; }, "a device that never delivers audio is closed");
                Check(errors.Count == 1 && errors[0] == "Microphone did not start (no audio received).", "first-packet deadline reports one error");
                Check(started == 0, "CaptureStarted never fires without audio");
                Check(takeBuf.IsAvailable && takeBuf.SampleCount == 0, "no audio is invented for a dead device");
            }
            finally
            {
                meter.Dispose();
                takeBuf.Discard();
            }
        }

        // Every mid-take fault keeps what was heard, including the resampler's filter delay,
        // and the audio is complete before the error is reported.
        private static void TestWasapiFaultKeepsAudioAndTail()
        {
            float[] input;
            byte[] packet = MakeMono48Packet(4800, out input);
            PcmResampler reference = new PcmResampler(48000, 16000);
            short[] expected = new short[4000];
            int expectedCount = reference.Process(input, 0, input.Length, expected, 0);
            int withoutTail = expectedCount;
            expectedCount += reference.Flush(expected, expectedCount);
            Check(expectedCount > withoutTail, "reference has a resampler tail");

            string[] expectedErrors = new string[]
            {
                "Microphone stopped delivering audio.",
                "Microphone disconnected or changed.",
                "Microphone capture stopped ("
            };
            for (int mode = 0; mode < expectedErrors.Length; mode++)
            {
                FakeWasapiCapture fake = NewMono48Capture("fault-" + mode);
                fake.EnqueuePacket(packet, 4800, false);
                TakeAudioBuffer takeBuf = new TakeAudioBuffer();
                takeBuf.Begin(1);
                int samplesAtError = -1;
                int sinkSamples = 0;
                int started = 0;
                List<string> errors = new List<string>();
                MicLevelMeter meter = new MicLevelMeter(delegate { return fake; }, null, takeBuf, delegate { return 1000; });
                meter.EnableDsp = false;
                if (mode == 0) meter.PacketFlowTimeoutMs = 50;
                meter.BackupSink = delegate(short[] pcm, int count) { Interlocked.Add(ref sinkSamples, count); };
                meter.CaptureStarted += delegate { Interlocked.Increment(ref started); };
                meter.Error += delegate(string m) { samplesAtError = takeBuf.SampleCount; lock (errors) { errors.Add(m); } };
                try
                {
                    meter.Start();
                    WaitUntil(delegate { return started == 1; }, "fault case " + mode + " captures first");
                    if (mode == 1) fake.EnqueueInvalidated();
                    if (mode == 2) fake.EnqueueStatus(WasapiPacketStatus.Error, unchecked((int)0x80004005));
                    WaitUntil(delegate { return fake.CloseCalls == 1 && !meter.IsRunning; }, "fault case " + mode + " ends the session");
                    Check(errors.Count == 1 && errors[0].StartsWith(expectedErrors[mode], StringComparison.Ordinal), "fault case " + mode + " reports one clear error");
                    Check(takeBuf.IsAvailable, "fault case " + mode + " keeps the take available");
                    CheckSame(takeBuf.SnapshotInt16(), expected, expectedCount, "fault case " + mode + " audio with tail");
                    Check(samplesAtError == expectedCount, "fault case " + mode + " flushes the tail before reporting");
                    Check(sinkSamples == expectedCount, "fault case " + mode + " backs up the tail too");
                }
                finally
                {
                    meter.Dispose();
                    takeBuf.Discard();
                }
            }
        }

        private static void TestWaveInFallbackRecords()
        {
            FakeMic mic = new FakeMic("wavein-records", null);
            TakeAudioBuffer takeBuf = new TakeAudioBuffer();
            takeBuf.Begin(1);
            int started = 0;
            int samplesAtStart = -1;
            List<short> sink = new List<short>();
            MicLevelMeter meter = NewFallbackMeter(mic, takeBuf);
            meter.CaptureStarted += delegate { samplesAtStart = takeBuf.SampleCount; Interlocked.Increment(ref started); };
            meter.BackupSink = delegate(short[] pcm, int count) { lock (sink) { for (int i = 0; i < count; i++) sink.Add(pcm[i]); } };
            try
            {
                meter.Start();
                WaitUntil(delegate { return mic.StartCalls == 1; }, "waveIn fallback starts");
                Thread.Sleep(40);
                Check(started == 0, "waveIn CaptureStarted waits for the first buffer");
                mic.CompleteQueued(1);
                WaitUntil(delegate { return started == 1 && mic.AddCalls == 5; }, "waveIn CaptureStarted fires after the first buffer");
                Check(samplesAtStart == 512, "the first waveIn buffer is stored when CaptureStarted fires");
                mic.CompleteQueued(2, 3);
                WaitUntil(delegate { return mic.AddCalls == 7; }, "waveIn buffers are requeued");
                // Three buffers complete at once and wrap around the header ring.
                mic.CompleteQueued(4, 5, 6);
                WaitUntil(delegate { return mic.AddCalls == 10; }, "wrapped waveIn buffers are requeued");
                meter.Stop();

                short[] captured = takeBuf.SnapshotInt16();
                Check(captured.Length == 6 * 512, "every waveIn sample is kept, got " + captured.Length);
                for (int i = 0; i < captured.Length; i++)
                {
                    if (captured[i] != (short)(i / 512 + 1)) throw new Exception("waveIn audio out of order at " + i + ": " + captured[i]);
                }
                short[] backed;
                lock (sink) { backed = sink.ToArray(); }
                CheckSame(backed, captured, captured.Length, "waveIn backup sink");
                Check(started == 1, "waveIn CaptureStarted fires once");
                WaitUntil(delegate { return mic.CloseCalls == 1; }, "waveIn closes after Stop");
            }
            finally
            {
                meter.Dispose();
                takeBuf.Discard();
            }
        }

        private static void TestWaveInGracefulStopKeepsTail()
        {
            FakeMic mic = new FakeMic("wavein-tail", null);
            mic.ResetPartial = new short[100];
            mic.ResetPartial[0] = 9;
            TakeAudioBuffer takeBuf = new TakeAudioBuffer();
            takeBuf.Begin(1);
            MicLevelMeter meter = NewFallbackMeter(mic, takeBuf);
            try
            {
                meter.Start();
                WaitUntil(delegate { return mic.StartCalls == 1; }, "waveIn tail capture starts");
                mic.CompleteQueued(1);
                WaitUntil(delegate { return mic.AddCalls == 5; }, "first tail buffer processed");
                mic.CompleteQueued(2, 3);
                meter.Stop();
                short[] captured = takeBuf.SnapshotInt16();
                Check(captured.Length == 3 * 512 + 100, "waveIn Stop keeps filled and partly filled buffers, got " + captured.Length);
                Check(captured[0] == 1 && captured[512] == 2 && captured[1024] == 3 && captured[1536] == 9 && captured[captured.Length - 1] == 9, "waveIn tail keeps its order");
            }
            finally
            {
                meter.Dispose();
                takeBuf.Discard();
            }
        }

        private static void TestWaveInDspMatchesProcessor()
        {
            FakeMic mic = new FakeMic("wavein-dsp", null);
            TakeAudioBuffer takeBuf = new TakeAudioBuffer();
            takeBuf.Begin(1);
            MicLevelMeter meter = NewFallbackMeter(mic, takeBuf);
            meter.EnableDsp = true;
            int clipped = 0;
            meter.ClippingDetected += delegate { Interlocked.Increment(ref clipped); };
            try
            {
                meter.Start();
                WaitUntil(delegate { return mic.StartCalls == 1; }, "waveIn DSP capture starts");
                mic.CompleteQueued(8000, short.MaxValue);
                WaitUntil(delegate { return takeBuf.SampleCount == 1024 && clipped == 1; }, "waveIn DSP processes audio and reports clipping");

                MicAudioProcessor dsp = new MicAudioProcessor(16000);
                dsp.Reset();
                short[] expected = new short[1024];
                float[] mono = new float[512];
                for (int b = 0; b < 2; b++)
                {
                    float value = (b == 0 ? 8000f : 32767f) / 32768.0f;
                    for (int i = 0; i < 512; i++) mono[i] = value;
                    dsp.ProcessInPlace(mono, 512);
                    for (int i = 0; i < 512; i++) expected[b * 512 + i] = PcmResampler.FloatToInt16(mono[i]);
                }
                CheckSame(takeBuf.SnapshotInt16(), expected, 1024, "waveIn DSP audio");
            }
            finally
            {
                meter.Dispose();
                takeBuf.Discard();
            }
        }

        private static void TestWaveInWatchdogs()
        {
            for (int mode = 0; mode < 2; mode++)
            {
                FakeMic mic = new FakeMic("wavein-watchdog-" + mode, null);
                TakeAudioBuffer takeBuf = new TakeAudioBuffer();
                takeBuf.Begin(1);
                MicLevelMeter meter = NewFallbackMeter(mic, takeBuf);
                int started = 0;
                List<string> errors = new List<string>();
                meter.CaptureStarted += delegate { Interlocked.Increment(ref started); };
                meter.Error += delegate(string m) { lock (errors) { errors.Add(m); } };
                if (mode == 0) meter.FirstPacketTimeoutMs = 50;
                else meter.PacketFlowTimeoutMs = 50;
                try
                {
                    meter.Start();
                    if (mode == 1)
                    {
                        WaitUntil(delegate { return mic.StartCalls == 1; }, "stalling waveIn starts");
                        mic.CompleteQueued(7);
                    }
                    WaitUntil(delegate { return mic.CloseCalls == 1 && !meter.IsRunning; }, "waveIn watchdog " + mode + " ends the session");
                    Check(errors.Count == 1, "waveIn watchdog " + mode + " reports once");
                    if (mode == 0)
                    {
                        Check(errors[0] == "Microphone did not start (no audio received)." && started == 0, "waveIn first-buffer deadline");
                        Check(takeBuf.SampleCount == 0, "dead waveIn device records nothing");
                    }
                    else
                    {
                        Check(errors[0] == "Microphone stopped delivering audio." && started == 1, "waveIn mid-take stall");
                        Check(takeBuf.IsAvailable && takeBuf.SampleCount == 512, "audio before a waveIn stall is kept");
                    }
                }
                finally
                {
                    meter.Dispose();
                    takeBuf.Discard();
                }
            }
        }

        private static void TestDownmixerColdStartStability()
        {
            AudioFormat stereo = new AudioFormat(AudioSampleEncoding.IeeeFloat, 48000, 2, 32, 32, 8, false);

            // Immediate loud speech onset on packet 0: initial floor must be capped low, not speech-level.
            int frames = 4800;
            byte[] onset = new byte[frames * 8];
            for (int i = 0; i < frames; i++)
            {
                float s = (float)(0.4 * Math.Sin(2.0 * Math.PI * 1000.0 * (double)i / 48000.0));
                WriteFloat(onset, i * 8, s);
                WriteFloat(onset, i * 8 + 4, 0f);
            }
            MultiChannelDownmixer onsetMixer = new MultiChannelDownmixer();
            float[] onsetOut = new float[frames];
            double onsetSq;
            Check(onsetMixer.Process(stereo, onset, onset.Length, onsetOut, frames, out onsetSq) == frames, "cold-start onset frame count");
            Check(onsetMixer.GetNoiseFloor(0) <= 0.0051f && onsetMixer.GetNoiseFloor(0) > 0.004f, "cold-start speech noise floor capped at 0.005, got " + onsetMixer.GetNoiseFloor(0));
            Check(onsetMixer.GetSmoothedWeight(0) > 0.99f, "cold-start speech channel gets full weight, got " + onsetMixer.GetSmoothedWeight(0));
            double onsetRms = Math.Sqrt(onsetSq / (double)frames);
            double expectedRms = 0.4 / Math.Sqrt(2.0);
            Check(Math.Abs(onsetRms - expectedRms) / expectedRms < 0.02, "cold-start speech level preserved, got " + onsetRms);

            // Weak initial correlation on a secondary channel: exclude it and rely on the reference.
            int packetFrames = 480;
            byte[] weak = new byte[packetFrames * 8];
            MultiChannelDownmixer weakMixer = new MultiChannelDownmixer();
            for (int pi = 0; pi < 5; pi++)
            {
                for (int f = 0; f < packetFrames; f++)
                {
                    double t = (double)f / 48000.0;
                    float refV = (float)(0.3 * Math.Sin(2.0 * Math.PI * 1000.0 * t));
                    float other = (float)(0.20 * Math.Sin(2.0 * Math.PI * 1700.0 * t) - 0.08 * Math.Sin(2.0 * Math.PI * 1000.0 * t));
                    WriteFloat(weak, f * 8, refV);
                    WriteFloat(weak, f * 8 + 4, other);
                }
                float[] weakOut = new float[packetFrames];
                double weakSq;
                Check(weakMixer.Process(stereo, weak, weak.Length, weakOut, packetFrames, out weakSq) == packetFrames, "weak-polarity frame count");
                double dot = 0.0, outSq = 0.0, refSq = 0.0;
                for (int f = 0; f < packetFrames; f++)
                {
                    double rv = 0.3 * Math.Sin(2.0 * Math.PI * 1000.0 * (double)f / 48000.0);
                    double ov = weakOut[f];
                    dot += ov * rv;
                    outSq += ov * ov;
                    refSq += rv * rv;
                }
                double corr = dot / Math.Sqrt(Math.Max(outSq * refSq, 1e-18));
                Check(corr > 0.99, "weak-polarity cold start output matches reference channel (packet " + pi + ", corr " + corr + ")");
                double rms = Math.Sqrt(outSq / (double)packetFrames);
                double refRms = 0.3 / Math.Sqrt(2.0);
                Check(Math.Abs(rms - refRms) / refRms < 0.05, "weak-polarity exclusion keeps reference level (packet " + pi + ", rms " + rms + ")");
            }
            Check(weakMixer.GetSmoothedWeight(1) > 0.05f, "weak secondary channel had non-zero weight, got " + weakMixer.GetSmoothedWeight(1));

            // High-confidence inverted channel is detected immediately.
            byte[] inverted = new byte[packetFrames * 8];
            for (int f = 0; f < packetFrames; f++)
            {
                float v = (float)(0.3 * Math.Sin(2.0 * Math.PI * 1000.0 * (double)f / 48000.0));
                WriteFloat(inverted, f * 8, v);
                WriteFloat(inverted, f * 8 + 4, -v);
            }
            MultiChannelDownmixer invMixer = new MultiChannelDownmixer();
            float[] invOut = new float[packetFrames];
            double invSq;
            Check(invMixer.Process(stereo, inverted, inverted.Length, invOut, packetFrames, out invSq) == packetFrames, "inverted polarity frame count");
            double invDot = 0.0, invOutSq = 0.0, invRefSq = 0.0;
            for (int f = 0; f < packetFrames; f++)
            {
                double rv = 0.3 * Math.Sin(2.0 * Math.PI * 1000.0 * (double)f / 48000.0);
                double ov = invOut[f];
                invDot += ov * rv;
                invOutSq += ov * ov;
                invRefSq += rv * rv;
            }
            double invCorr = invDot / Math.Sqrt(Math.Max(invOutSq * invRefSq, 1e-18));
            Check(invCorr > 0.98, "high-confidence inverted channel aligned immediately, corr " + invCorr);
            double invRms = Math.Sqrt(invOutSq / (double)packetFrames);
            Check(Math.Abs(invRms - 0.3 / Math.Sqrt(2.0)) < 0.02, "inverted channel mix preserves level, rms " + invRms);

            // Whisper-quiet 0.007 RMS speech still passes through the downmixer.
            double whisperRms = 0.007;
            double whisperAmp = whisperRms * Math.Sqrt(2.0);
            byte[] whisper = new byte[packetFrames * 8];
            for (int f = 0; f < packetFrames; f++)
            {
                float v = (float)(whisperAmp * Math.Sin(2.0 * Math.PI * 1000.0 * (double)f / 48000.0));
                WriteFloat(whisper, f * 8, v);
                WriteFloat(whisper, f * 8 + 4, 0f);
            }
            MultiChannelDownmixer whisperMixer = new MultiChannelDownmixer();
            float[] whisperOut = new float[packetFrames];
            double whisperSq;
            Check(whisperMixer.Process(stereo, whisper, whisper.Length, whisperOut, packetFrames, out whisperSq) == packetFrames, "whisper downmix frame count");
            double whisperOutRms = Math.Sqrt(whisperSq / (double)packetFrames);
            Check(Math.Abs(whisperOutRms - whisperRms) / whisperRms < 0.05, "whisper 0.007 RMS passes downmixer unchanged, got " + whisperOutRms);
            Check(whisperMixer.GetSmoothedWeight(0) > 0.99f, "whisper channel gains full weight, got " + whisperMixer.GetSmoothedWeight(0));
        }

        public static int Main()
        {
            try
            {
                TestSilentStart();
                byte[] silence = new byte[1024];
                float silenceRms = LevelMath.Rms16(silence, silence.Length);
                Check(silenceRms == 0f, "silence rms is 0, got " + silenceRms);
                Check(LevelMath.ToMeter(silenceRms) == 0f, "silence meter is 0");

                byte[] full = new byte[1024];
                for (int i = 0; i < full.Length; i += 2)
                {
                    full[i] = 0xFF;
                    full[i + 1] = 0x7F;
                }
                float fullRms = LevelMath.Rms16(full, full.Length);
                Check(fullRms > 0.99f && fullRms <= 1f, "full-scale square rms near 1, got " + fullRms);
                float fullMeter = LevelMath.ToMeter(fullRms);
                Check(fullMeter > 0.99f && fullMeter <= 1f, "full-scale square meter near 1, got " + fullMeter);

                byte[] negFull = new byte[1024];
                for (int i = 0; i < negFull.Length; i += 2)
                {
                    negFull[i] = 0x00;
                    negFull[i + 1] = 0x80;
                }
                float negRms = LevelMath.Rms16(negFull, negFull.Length);
                Check(negRms > 0.99f && negRms <= 1f, "negative full-scale rms near 1, got " + negRms);

                byte[] sineBytes = new byte[320];
                for (int n = 0; n < 160; n++)
                {
                    double angle = 2.0 * Math.PI * (double)n / 16.0;
                    short s = (short)(4634.0 * Math.Sin(angle));
                    sineBytes[2 * n] = (byte)(s & 0xFF);
                    sineBytes[(2 * n) + 1] = (byte)((s >> 8) & 0xFF);
                }
                float sineRms = LevelMath.Rms16(sineBytes, sineBytes.Length);
                Check(Near(sineRms, 0.1f, 0.015f), "-20 dBFS sine rms near 0.1, got " + sineRms);
                float sineMeter = LevelMath.ToMeter(sineRms);
                Check(Near(sineMeter, 0.6667f, 0.03f), "-20 dBFS sine meter near 0.667, got " + sineMeter);

                byte[] odd = new byte[5];
                odd[0] = 0x00;
                odd[1] = 0x00;
                odd[2] = 0xFF;
                odd[3] = 0x7F;
                odd[4] = 0xAA;
                float oddFive = LevelMath.Rms16(odd, 5);
                float oddFour = LevelMath.Rms16(odd, 4);
                Check(oddFive == oddFour, "odd byte count ignores trailing byte");
                Check(LevelMath.Rms16(odd, 1) == 0f, "single trailing byte yields 0");
                Check(LevelMath.Rms16(odd, 0) == 0f, "zero count yields 0");
                Check(LevelMath.Rms16(odd, -3) == 0f, "negative count yields 0");

                byte[] small = new byte[2];
                small[0] = 0xFF;
                small[1] = 0x7F;
                float clamped = LevelMath.Rms16(small, 100);
                float exact = LevelMath.Rms16(small, 2);
                Check(clamped == exact, "byteCount larger than array is clamped");

                Check(LevelMath.Rms16(null, 0) == 0f, "null input yields 0");
                Check(LevelMath.Rms16(null, 10) == 0f, "null input with count yields 0");
                Check(LevelMath.Rms16(new byte[0], 0) == 0f, "empty input yields 0");
                Check(LevelMath.Rms16(new byte[10], 0) == 0f, "zero count on empty yields 0");

                Check(LevelMath.ToMeter(0f) == 0f, "meter of 0 is 0");
                Check(LevelMath.ToMeter(-0.5f) == 0f, "meter of negative is 0");
                Check(LevelMath.ToMeter(float.NaN) == 0f, "meter of NaN is 0");
                Check(LevelMath.ToMeter(1f) == 1f, "meter of 1 is 1");
                Check(LevelMath.ToMeter(2f) == 1f, "meter above 1 is clamped to 1");
                Check(Near(LevelMath.ToMeter(0.001f), 0f, 0.002f), "meter at -60 dBFS is 0");
                float half = LevelMath.ToMeter(0.5f);
                Check(half > 0.8f && half < 1f, "meter of 0.5 in range, got " + half);

                Check(MeterTeardown.MaxUnprepareRetries == 10, "unprepare retries are bounded at 10");
                Check(MeterTeardown.RetryDelayMs == 10, "unprepare retries sleep 10 ms");
                Check(MeterTeardown.ClassifyUnprepare(0) == UnprepareOutcome.Free, "successful unprepare is freed");
                Check(MeterTeardown.ClassifyUnprepare(MeterTeardown.StillPlaying) == UnprepareOutcome.Retry, "WAVERR_STILLPLAYING retries unprepare");
                Check(MeterTeardown.ClassifyUnprepare(34) == UnprepareOutcome.Leak, "other unprepare errors leak");
                Check(MeterTeardown.MayFreeBuffer(0), "header and data free only after successful unprepare");
                Check(!MeterTeardown.MayFreeBuffer(MeterTeardown.StillPlaying), "still-playing header and data are leaked");
                Check(!MeterTeardown.MayFreeBuffer(34), "failed unprepare leaks header and data");
                Check(!MeterTeardown.MayFreeBuffer(-1), "unknown unprepare result leaks header and data");
                Check(MeterTeardown.ShouldRetryUnprepare(0, 0) == false, "successful unprepare is not retried");
                Check(MeterTeardown.ShouldRetryUnprepare(34, 0) == false, "other unprepare errors are not retried");
                Check(MeterTeardown.ShouldRetryUnprepare(MeterTeardown.StillPlaying, 0), "still-playing unprepare is retried");
                Check(MeterTeardown.ShouldRetryUnprepare(MeterTeardown.StillPlaying, MeterTeardown.MaxUnprepareRetries - 1), "last bounded retry runs");
                Check(MeterTeardown.ShouldRetryUnprepare(MeterTeardown.StillPlaying, MeterTeardown.MaxUnprepareRetries) == false, "retries stop after 10");

                MicLevelMeter meter = new MicLevelMeter();
                Check(!meter.IsRunning, "fresh meter is not running");
                meter.Stop();
                Check(!meter.IsRunning, "stopping a never-started meter is safe");
                meter.Stop();
                meter.Dispose();
                Check(!meter.IsRunning, "disposed meter is not running");
                meter.Dispose();
                meter.Stop();
                Check(!meter.IsRunning, "stop after dispose is safe");

                MicLevelMeter meter2 = new MicLevelMeter();
                meter2.Dispose();
                meter2.Dispose();
                Check(!meter2.IsRunning, "double dispose is safe");

                RestartBurstStaysBounded();
                FailedCloseCannotOpenAnotherDevice();
                LongUptimePublishesFirstLevel();
                RepeatedShutdownDrainsCallback(false);
                RepeatedShutdownDrainsCallback(true);
                BlockedOpenDoesNotBlockStartOrStop();
                CancelledOpenCanRestart();
                DisposeDuringOpen();
                RestartWaitsForOldTeardown();
                SingleOwnerAndNoLevelsAfterStop();
                NoCallbacksAfterDispose();
                OpenFaultReportsOnce();
                PrepareFaultCleansUp();
                StartFaultCleansUp();
                RearmFaultReportsOnceAndCleansUp();
                StartAfterWorkerExit();

                TestFormatParsingAndDecoding();
                TestResamplerCorrectness();
                TestAudioFastPathEquivalence();
                TestFourChannelFloat32AndCombinedRms();
                TestWasapiFourChannelCapture();
                TestTakeAudioBuffer();
                TestTakeAudioBufferRangedSnapshot();
                TestTakeAudioBufferInt16Range();
                TestForEachInt16SegmentTakeIdValidation();
                TestTakeAudioBufferActivityTracking();
                TestWasapiCaptureAndSilentFlag();
                TestWasapiDeviceInvalidated();
                TestWasapiFallbackToWaveIn();
                TestWasapiNonBlockingAndRestartOrdering();

                TestMicAudioProcessorHighPass();
                TestMicAudioProcessorAgc();
                TestMicAudioProcessorLimiterAndClipping();
                TestPcmConverterSmartDownmix();
                TestWasapiSmartDownmixAndDspWiring();
                TestGracefulStopDrainsAndFlushesTail();
                TestBoundedGracefulStopDrain();
                TestSmartDownmixPrefersSpeechOverFan();
                TestSmartDownmixFixtureWithDspOnOff();
                TestCrashSafeWavWriterSafety();
                TestTakeBackupRecorderLifecycle();
                TestBackupFolderWithInheritedRights();
                TestTakeBackupOverflowRecoveryAndPrune();
                TestTakeBackupCancelRaceAndCancelledCleanup();
                TestTakeAudioBufferCapEvents();
                TestMicLevelMeterCaptureStartedAndBackupSink();
                TestCaptureStartedWaitsForFirstPacket();
                TestWasapiFirstPacketDeadline();
                TestWasapiFaultKeepsAudioAndTail();
                TestWaveInFallbackRecords();
                TestWaveInGracefulStopKeepsTail();
                TestWaveInDspMatchesProcessor();
                TestWaveInWatchdogs();
                TestDownmixerColdStartStability();

                Console.WriteLine("PASS: LevelMath, AudioFormat/downmix, PcmResampler (48k/44.1k/odd-packet streaming & anti-aliasing), TakeAudioBuffer (chunking/cap/overwrite/rescue lifecycle), WASAPI capture/silent/invalidated/fallback and MicLevelMeter lifecycle (graceful stop drain + resampler tail flush), MicAudioProcessor DSP (75 Hz HPF/noise-floor-gated AGC/limiter/clipping), smart multi-channel downmix (SNR-weighted, smoothed, clipped/dead/inverted-safe), crash-safe WAV writer, and async backup recorder (exclusive create, validated repair, recovery, retention, overflow fail-open).");
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("FAIL: " + error.Message);
                return 1;
            }
        }

        private static void TestTakeAudioBufferRangedSnapshot()
        {
            TakeAudioBuffer buffer = new TakeAudioBuffer(1000, 16, TimeSpan.FromMinutes(1), delegate { return DateTime.UtcNow; });
            buffer.Begin(1);
            short[] data = new short[50];
            for (int i = 0; i < data.Length; i++) data[i] = (short)(i * 100);
            buffer.Append(data, 0, data.Length);

            // Crosses segment boundaries (segment size = 16): start=10, count=25 -> [10..34].
            float[] slice = buffer.SnapshotFloat32(10, 25);
            Check(slice.Length == 25, "ranged snapshot exact length");
            for (int i = 0; i < slice.Length; i++)
            {
                float expected = ((10 + i) * 100) / 32768.0f;
                Check(Math.Abs(slice[i] - expected) < 1e-6f, "ranged snapshot sample " + i);
            }
            // Past end clamps to remaining.
            float[] tail = buffer.SnapshotFloat32(45, 20);
            Check(tail.Length == 5, "ranged snapshot clamps past end");
            // Negative start clamps to 0.
            float[] neg = buffer.SnapshotFloat32(-5, 3);
            Check(neg.Length == 3 && Math.Abs(neg[2] - 200 / 32768.0f) < 1e-6f, "ranged snapshot clamps negative start");
            // Out-of-bounds or zero count -> empty.
            Check(buffer.SnapshotFloat32(50, 10).Length == 0, "ranged snapshot past end is empty");
            Check(buffer.SnapshotFloat32(0, 0).Length == 0, "ranged snapshot zero count is empty");
        }

        private static void TestTakeAudioBufferInt16Range()
        {
            TakeAudioBuffer buf = new TakeAudioBuffer(1000, 32, TimeSpan.FromMinutes(1), delegate { return DateTime.UtcNow; });
            Check(buf.CopyInt16Range(0, new short[10], 0, 10) == 0, "empty copy range returns 0");
            Check(buf.SnapshotInt16(0, 10).Length == 0, "empty snapshot range is empty");
            buf.Begin(1);
            short[] src = new short[137];
            for (int i = 0; i < src.Length; i++) src[i] = (short)(((i * 997) % 60000) - 30000);
            buf.Append(src, 0, src.Length);

            // CopyInt16Range crosses multiple segment boundaries (segment size 32).
            short[] dst = new short[60];
            for (int i = 0; i < dst.Length; i++) dst[i] = -12345;
            int copied = buf.CopyInt16Range(10, dst, 5, 40);
            Check(copied == 40, "CopyInt16Range returns exact count across segments, got " + copied);
            for (int i = 0; i < 5; i++) Check(dst[i] == -12345, "CopyInt16Range leaves prefix untouched");
            for (int i = 0; i < 40; i++) Check(dst[5 + i] == src[10 + i], "CopyInt16Range parity at " + i);

            // Clamping past end, negative start, zero/negative max, null/capacity.
            short[] tail = new short[20];
            Check(buf.CopyInt16Range(130, tail, 0, 20) == 7, "CopyInt16Range clamps past end");
            Check(tail[0] == src[130] && tail[6] == src[136], "CopyInt16Range tail values");
            short[] neg = new short[5];
            Check(buf.CopyInt16Range(-7, neg, 0, 5) == 5 && neg[0] == src[0] && neg[4] == src[4], "CopyInt16Range clamps negative start");
            Check(buf.CopyInt16Range(0, new short[5], 0, 0) == 0, "CopyInt16Range zero max returns 0");
            Check(buf.CopyInt16Range(0, new short[5], 0, -3) == 0, "CopyInt16Range negative max returns 0");
            Check(buf.CopyInt16Range(137, new short[5], 0, 5) == 0, "CopyInt16Range start at end returns 0");
            Check(buf.CopyInt16Range(0, null, 0, 5) == 0, "CopyInt16Range null destination returns 0");
            short[] tiny = new short[7];
            Check(buf.CopyInt16Range(0, tiny, 2, 50) == 5 && tiny[2] == src[0] && tiny[6] == src[4], "CopyInt16Range clamps destination capacity");
            Check(buf.CopyInt16Range(0, new short[5], 5, 5) == 0, "CopyInt16Range invalid destination offset returns 0");
            Check(buf.CopyInt16Range(0, new short[5], -1, 5) == 0, "CopyInt16Range negative destination offset returns 0");

            // SnapshotInt16 range matches full data and ranged float32 parity.
            short[] slice = buf.SnapshotInt16(10, 40);
            float[] floatSlice = buf.SnapshotFloat32(10, 40);
            Check(slice.Length == 40 && floatSlice.Length == 40, "SnapshotInt16 range length");
            const float inv32768 = 1.0f / 32768.0f;
            for (int i = 0; i < 40; i++)
            {
                Check(slice[i] == src[10 + i], "SnapshotInt16 range value at " + i);
                Check(slice[i] * inv32768 == floatSlice[i], "SnapshotInt16 matches SnapshotFloat32 parity at " + i);
            }
            short[] clampedTail = buf.SnapshotInt16(130, 20);
            Check(clampedTail.Length == 7 && clampedTail[6] == src[136], "SnapshotInt16 clamps past end");
            short[] negSlice = buf.SnapshotInt16(-5, 3);
            Check(negSlice.Length == 3 && negSlice[0] == src[0] && negSlice[2] == src[2], "SnapshotInt16 clamps negative start");
            Check(buf.SnapshotInt16(0, 0).Length == 0 && buf.SnapshotInt16(137, 5).Length == 0 && buf.SnapshotInt16(0, -1).Length == 0, "SnapshotInt16 empty ranges");

            // ForEachInt16Segment walks the range across multiple segment callbacks.
            List<int> callbackLengths = new List<int>();
            short[] walked = new short[40];
            int walkedOffset = 0;
            int visited = buf.ForEachInt16Segment(10, 40, delegate(short[] segment, int offset, int count)
            {
                callbackLengths.Add(count);
                Array.Copy(segment, offset, walked, walkedOffset, count);
                walkedOffset += count;
            });
            Check(visited == 40 && walkedOffset == 40, "ForEachInt16Segment visits full range");
            Check(callbackLengths.Count >= 2, "ForEachInt16Segment spans multiple segments");
            for (int i = 0; i < 40; i++) Check(walked[i] == src[10 + i], "ForEachInt16Segment parity at " + i);

            int noCalls = 0;
            Check(buf.ForEachInt16Segment(0, 0, delegate(short[] segment, int offset, int count) { noCalls++; }) == 0 && noCalls == 0, "ForEachInt16Segment zero max visits nothing");
            Check(buf.ForEachInt16Segment(200, 10, delegate(short[] segment, int offset, int count) { noCalls++; }) == 0 && noCalls == 0, "ForEachInt16Segment past end visits nothing");
            short[] walkedTail = new short[7];
            int tailOffset = 0;
            int tailVisited = buf.ForEachInt16Segment(130, 20, delegate(short[] segment, int offset, int count)
            {
                Array.Copy(segment, offset, walkedTail, tailOffset, count);
                tailOffset += count;
            });
            Check(tailVisited == 7 && tailOffset == 7 && walkedTail[6] == src[136], "ForEachInt16Segment clamps past end");
            short[] walkedNeg = new short[5];
            int negOffset = 0;
            int negVisited = buf.ForEachInt16Segment(-4, 5, delegate(short[] segment, int offset, int count)
            {
                Array.Copy(segment, offset, walkedNeg, negOffset, count);
                negOffset += count;
            });
            Check(negVisited == 5 && negOffset == 5 && walkedNeg[0] == src[0] && walkedNeg[4] == src[4], "ForEachInt16Segment clamps negative start");

            // Visitor runs outside gate so concurrent readers (or blocking pipe consumers) do not stall.
            ManualResetEvent visitorEntered = new ManualResetEvent(false);
            ManualResetEvent releaseVisitor = new ManualResetEvent(false);
            Exception workerError = null;
            Thread worker = new Thread(delegate()
            {
                try
                {
                    buf.ForEachInt16Segment(0, 40, delegate(short[] segment, int offset, int count)
                    {
                        visitorEntered.Set();
                        releaseVisitor.WaitOne(3000);
                    });
                }
                catch (Exception ex) { workerError = ex; }
            });
            worker.IsBackground = true;
            worker.Start();
            bool entered = visitorEntered.WaitOne(2000);
            int observedCount = -1;
            bool probeDone = false;
            Thread probe = new Thread(delegate() { observedCount = buf.SampleCount; });
            probe.IsBackground = true;
            if (entered)
            {
                probe.Start();
                probeDone = probe.Join(1000);
            }
            releaseVisitor.Set();
            worker.Join(3000);
            if (probe.ThreadState != System.Threading.ThreadState.Unstarted) probe.Join(3000);
            Check(entered, "ForEachInt16Segment enters visitor");
            Check(probeDone && observedCount == 137, "ForEachInt16Segment does not hold gate during visitor");
            Check(workerError == null, "ForEachInt16Segment worker completed without error");

            // A visitor calling Begin/Discard mid-walk still sees the original snapshot, and
            // previously snapshotted segment arrays are zeroed only after the walk returns.
            short[][] oldSegments = buf.PeekSegmentsForTest();
            short[] walkedDuringReset = new short[40];
            int resetWalkedOffset = 0;
            bool resetCalled = false;
            int resetVisited = buf.ForEachInt16Segment(10, 40, delegate(short[] segment, int offset, int count)
            {
                if (!resetCalled)
                {
                    resetCalled = true;
                    buf.Begin(2);
                }
                Array.Copy(segment, offset, walkedDuringReset, resetWalkedOffset, count);
                resetWalkedOffset += count;
            });
            Check(resetVisited == 40 && resetWalkedOffset == 40, "ForEachInt16Segment keeps snapshot across Begin");
            for (int i = 0; i < 40; i++) Check(walkedDuringReset[i] == src[10 + i], "ForEachInt16Segment snapshot intact after Begin at " + i);
            Check(buf.TakeId == 2 && buf.SampleCount == 0, "Begin inside visitor still resets buffer state");
            for (int s = 0; s < oldSegments.Length; s++)
            {
                for (int i = 0; i < oldSegments[s].Length; i++)
                {
                    if (oldSegments[s][i] != 0) throw new Exception("deferred segment zeroing did not complete after ForEachInt16Segment Begin");
                }
            }

            buf.Begin(3);
            buf.Append(src, 0, 50);
            short[][] discardSegments = buf.PeekSegmentsForTest();
            short[] walkedDiscard = new short[50];
            int discardOffset = 0;
            bool discardCalled = false;
            int discardVisited = buf.ForEachInt16Segment(0, 50, delegate(short[] segment, int offset, int count)
            {
                if (!discardCalled)
                {
                    discardCalled = true;
                    buf.Discard();
                }
                Array.Copy(segment, offset, walkedDiscard, discardOffset, count);
                discardOffset += count;
            });
            Check(discardVisited == 50 && discardOffset == 50, "ForEachInt16Segment keeps snapshot across Discard");
            for (int i = 0; i < 50; i++) Check(walkedDiscard[i] == src[i], "ForEachInt16Segment snapshot intact after Discard at " + i);
            Check(buf.SampleCount == 0 && buf.TakeId == 0, "Discard inside visitor still resets buffer");
            for (int s = 0; s < discardSegments.Length; s++)
            {
                for (int i = 0; i < discardSegments[s].Length; i++)
                {
                    if (discardSegments[s][i] != 0) throw new Exception("deferred segment zeroing did not complete after ForEachInt16Segment Discard");
                }
            }
        }

        private static void TestForEachInt16SegmentTakeIdValidation()
        {
            TakeAudioBuffer buf = new TakeAudioBuffer(1000, 32, TimeSpan.FromMinutes(1), delegate { return DateTime.UtcNow; });
            buf.Begin(1);
            short[] src = new short[137];
            for (int i = 0; i < src.Length; i++) src[i] = (short)(((i * 997) % 60000) - 30000);
            buf.Append(src, 0, src.Length);

            short[] walked = new short[40];
            int walkedOffset = 0;
            int visits = 0;
            int visited = buf.ForEachInt16Segment(1, 10, 40, delegate(short[] segment, int offset, int count)
            {
                visits++;
                Array.Copy(segment, offset, walked, walkedOffset, count);
                walkedOffset += count;
            });
            Check(visited == 40 && walkedOffset == 40 && visits >= 1, "validated ForEachInt16Segment matching take returns copied count, got " + visited);
            for (int i = 0; i < 40; i++)
            {
                Check(walked[i] == src[10 + i], "validated ForEachInt16Segment matching take sample at " + i);
            }

            int legacyVisits = 0;
            int legacyVisited = buf.ForEachInt16Segment(0, 5, 10, delegate(short[] segment, int offset, int count)
            {
                legacyVisits++;
            });
            Check(legacyVisited == 10 && legacyVisits >= 1, "validated ForEachInt16Segment nonpositive take id behaves unvalidated");

            buf.Begin(2);
            short[] fresh = new short[30];
            for (int i = 0; i < fresh.Length; i++) fresh[i] = (short)(1000 + i);
            buf.Append(fresh, 0, fresh.Length);

            int staleVisits = 0;
            int staleResult = buf.ForEachInt16Segment(1, 0, 30, delegate(short[] segment, int offset, int count)
            {
                staleVisits++;
            });
            Check(staleResult == -1, "validated ForEachInt16Segment stale take id returns -1, got " + staleResult);
            Check(staleVisits == 0, "validated ForEachInt16Segment stale take id never invokes visitor");

            int discardedVisits = 0;
            buf.Discard();
            int discardedResult = buf.ForEachInt16Segment(2, 0, 30, delegate(short[] segment, int offset, int count)
            {
                discardedVisits++;
            });
            Check(discardedResult == -1, "validated ForEachInt16Segment discarded take returns -1, got " + discardedResult);
            Check(discardedVisits == 0, "validated ForEachInt16Segment discarded take never invokes visitor");

            int emptyVisits = 0;
            buf.Begin(3);
            int emptyResult = buf.ForEachInt16Segment(3, 0, 10, delegate(short[] segment, int offset, int count)
            {
                emptyVisits++;
            });
            Check(emptyResult == 0, "validated ForEachInt16Segment matching empty take returns 0, got " + emptyResult);
            Check(emptyVisits == 0, "validated ForEachInt16Segment matching empty take never invokes visitor");
        }

        private static void TestBoundedGracefulStopDrain()
        {
            AudioFormat format = new AudioFormat(AudioSampleEncoding.IeeeFloat, 48000, 1, 32, 32, 4, false);
            int frames = 480;
            byte[] packet = new byte[frames * 4];
            for (int i = 0; i < frames; i++)
            {
                WriteFloat(packet, i * 4, (float)(0.5 * Math.Sin(2.0 * Math.PI * 1000.0 * (double)i / 48000.0)));
            }

            FakeWasapiCapture fake = new FakeWasapiCapture("bounded-stop", null);
            fake.Format = format;
            fake.BlockReads = true;
            fake.ReadRelease.Reset();
            fake.EnqueuePacket(packet, frames, false);

            TakeAudioBuffer takeBuf = new TakeAudioBuffer();
            takeBuf.Begin(1);
            MicLevelMeter meter = new MicLevelMeter(
                delegate { return fake; },
                null,
                takeBuf,
                delegate { return 1000; });
            meter.EnableDsp = false;
            try
            {
                meter.Start();
                Check(fake.ReadEntered.Wait(2000), "blocked capture reaches ReadNextPacket");

                DateTime stopping = DateTime.UtcNow;
                meter.Stop();
                double stopMs = (DateTime.UtcNow - stopping).TotalMilliseconds;
                Check(stopMs < 150.0, "Stop returns within bounded drain deadline while capture loop stalls (took " + stopMs + " ms)");
                Check(fake.CloseCalls == 0, "stalled capture does not block Stop on device close");

                // Start the next take before the stalled driver read returns; the late
                // packet from the sealed session must not enter the new take.
                takeBuf.Begin(2);
                fake.ReadRelease.Set();
                WaitUntil(delegate { return fake.CloseCalls == 1; }, "stalled capture releases after late read");
                Check(takeBuf.TakeId == 2 && takeBuf.SampleCount == 0, "late packet after bounded Stop is dropped before the next take, got " + takeBuf.SampleCount);
            }
            finally
            {
                fake.ReadRelease.Set();
                meter.Dispose();
                takeBuf.Discard();
            }
        }

        private static short[] MakeActivityTone(int count, double amplitude)
        {
            short[] samples = new short[count];
            for (int i = 0; i < count; i++)
            {
                double v = amplitude * Math.Sin(2.0 * Math.PI * 1000.0 * (double)i / (double)TakeAudioBuffer.SampleRate);
                samples[i] = (short)Math.Round(v * 32768.0);
            }
            return samples;
        }

        private static short[] MakeActivityClickFrame()
        {
            short[] samples = new short[320];
            for (int i = 0; i < 128; i++)
            {
                double v = 0.25 * Math.Sin(2.0 * Math.PI * 1000.0 * (double)i / (double)TakeAudioBuffer.SampleRate);
                samples[i] = (short)Math.Round(v * 32768.0);
            }
            return samples;
        }

        private static void TestTakeAudioBufferActivityTracking()
        {
            TakeAudioBuffer buf = new TakeAudioBuffer(100000, 320, TimeSpan.FromMinutes(1), delegate { return DateTime.UtcNow; });
            TakeActivitySnapshot initial = buf.GetActivitySnapshot();
            Check(initial.TotalSamples == 0 && initial.TotalFrames == 0 && initial.SpeechFrames == 0, "fresh activity snapshot counters");
            Check(initial.FirstSpeechFrame == -1 && initial.LastSpeechFrame == -1 && initial.TrailingSilenceMs == 0 && initial.LeadingSilenceMs == 0, "fresh activity snapshot frame bounds");
            Check(!initial.HasSpeechLevelSound && !initial.PreviewPauseDetected && !initial.SpeculativePauseDetected && initial.PauseEpoch == 0, "fresh activity snapshot flags");

            // Silence only: 1000 samples = 3 complete 20 ms frames.
            buf.Begin(1);
            short[] silence = new short[1000];
            buf.Append(silence, 0, silence.Length);
            TakeActivitySnapshot quiet = buf.GetActivitySnapshot();
            Check(quiet.TotalSamples == 1000 && quiet.TotalFrames == 3 && quiet.SpeechFrames == 0, "silence activity counts 3 complete frames");
            Check(quiet.FirstSpeechFrame == -1 && quiet.LastSpeechFrame == -1, "silence has no speech frames");
            Check(quiet.TrailingSilenceMs == 0 && quiet.LeadingSilenceMs == 60, "silence leading/trailing ms");
            Check(!quiet.HasSpeechLevelSound && !quiet.PreviewPauseDetected && !quiet.SpeculativePauseDetected && quiet.PauseEpoch == 0, "silence flags false");
            Check(!buf.HasSoundInRange(0, 1000), "silence has no sound in range");
            Check(!buf.HasSpeechAtMargins(), "silence has no speech at margins");

            // A pause counts when sound follows it: 2 s of speech, 3 s of silence with a click in it, speech again.
            buf.Begin(1);
            int pauseStart, pauseEnd, soundStart;
            buf.Append(MakeActivityTone(32000, 0.2), 0, 32000);
            buf.Append(new short[24000], 0, 24000);
            buf.Append(MakeActivityTone(320, 0.2), 0, 320);
            buf.Append(new short[23680], 0, 23680);
            Check(!buf.FindPause(80000, out pauseStart, out pauseEnd, out soundStart), "a pause without sound behind it is not over");
            buf.Append(MakeActivityTone(3200, 0.2), 0, 3200);
            Check(buf.FindPause(83200, out pauseStart, out pauseEnd, out soundStart)
                && pauseStart == 32000 && pauseEnd == 80000 && soundStart == 0, "finds the pause and passes over the click");
            // Background sound 14 dB below the voice: nothing is silence.
            buf.Begin(1);
            buf.Append(MakeActivityTone(32000, 0.2), 0, 32000);
            buf.Append(MakeActivityTone(48000, 0.04), 0, 48000);
            buf.Append(MakeActivityTone(3200, 0.2), 0, 3200);
            Check(!buf.FindPause(83200, out pauseStart, out pauseEnd, out soundStart), "a noisy background is no pause");

            // Single 8 ms keyboard click impulse: one loud frame, rejected by 2-frame onset debounce.
            buf.Begin(2);
            short[] click = MakeActivityClickFrame();
            buf.Append(click, 0, click.Length);
            TakeActivitySnapshot clicked = buf.GetActivitySnapshot();
            Check(clicked.TotalFrames == 1 && clicked.SpeechFrames == 1, "click frame reaches speech RMS threshold");
            Check(!clicked.HasSpeechLevelSound, "single 8 ms click rejected by onset debounce");
            Check(clicked.FirstSpeechFrame == -1 && clicked.LastSpeechFrame == -1, "click is not confirmed as speech");
            Check(clicked.TrailingSilenceMs == 0 && clicked.LeadingSilenceMs == 20, "click leading/trailing silence");
            Check(!clicked.PreviewPauseDetected && !clicked.SpeculativePauseDetected && clicked.PauseEpoch == 0, "click does not detect pause");

            // 500 ms real speech burst.
            buf.Begin(3);
            short[] speech = MakeActivityTone(8000, 0.2);
            buf.Append(speech, 0, speech.Length);
            TakeActivitySnapshot s1 = buf.GetActivitySnapshot();
            Check(s1.TotalSamples == 8000 && s1.TotalFrames == 25 && s1.SpeechFrames == 25, "500 ms speech counts 25 loud frames");
            Check(s1.FirstSpeechFrame == 0 && s1.LastSpeechFrame == 24, "speech frame bounds");
            Check(s1.TrailingSilenceMs == 0 && s1.LeadingSilenceMs == 0, "speech has no silence");
            Check(s1.HasSpeechLevelSound && !s1.PreviewPauseDetected && !s1.SpeculativePauseDetected && s1.PauseEpoch == 0, "speech flags before pause");
            Check(buf.HasSoundInRange(0, 8000), "voiced span has sound in range");
            Check(buf.HasSoundInRange(0, 8000, 0.1f), "voiced span above 0.1 RMS reports sound");
            Check(!buf.HasSoundInRange(0, 8000, 0.2f), "voiced span below 0.2 RMS threshold reports false");

            // 260 ms silence -> preview pause (>= 250 ms) but not speculative (>= 400 ms).
            short[] wait260 = new short[4160];
            buf.Append(wait260, 0, wait260.Length);
            TakeActivitySnapshot s2 = buf.GetActivitySnapshot();
            Check(s2.TotalFrames == 38 && s2.SpeechFrames == 25 && s2.LastSpeechFrame == 24, "260 ms silence after speech frame counts");
            Check(s2.TrailingSilenceMs == 260 && s2.PreviewPauseDetected && !s2.SpeculativePauseDetected, "260 ms silence triggers preview pause only");
            Check(s2.HasSpeechLevelSound && s2.PauseEpoch == 0, "preview pause keeps sound latch and epoch");
            Check(!buf.HasSoundInRange(8000, 4160), "silent span has no sound in range");
            Check(!buf.HasSoundInRange(8000, 4160, 0.004f), "silent span below noise floor");
            Check(buf.HasSoundInRange(7800, 400), "range overlapping speech and silence has sound");

            // 160 ms more silence (420 ms total) -> speculative pause.
            short[] wait160 = new short[2560];
            buf.Append(wait160, 0, wait160.Length);
            TakeActivitySnapshot s3 = buf.GetActivitySnapshot();
            Check(s3.TotalFrames == 46 && s3.TrailingSilenceMs == 420 && s3.PreviewPauseDetected && s3.SpeculativePauseDetected, "420 ms silence triggers speculative pause");
            Check(s3.PauseEpoch == 0, "pause epoch does not increment while silent");

            // Speech resumes -> PauseEpoch increments and pause flags clear after 2-frame onset confirm.
            short[] resumed = MakeActivityTone(1600, 0.2);
            buf.Append(resumed, 0, resumed.Length);
            TakeActivitySnapshot s4 = buf.GetActivitySnapshot();
            Check(s4.TotalFrames == 51 && s4.SpeechFrames == 30 && s4.LastSpeechFrame == 50, "resumed speech frame counts");
            Check(s4.PauseEpoch == 1 && !s4.PreviewPauseDetected && !s4.SpeculativePauseDetected && s4.TrailingSilenceMs == 0, "speech resume increments pause epoch and clears pause flags");
            Check(s4.FirstSpeechFrame == 0 && s4.LeadingSilenceMs == 0, "first speech frame stays initial onset");

            // A second pause/resume increments the epoch again.
            buf.Append(wait260, 0, wait260.Length);
            TakeActivitySnapshot s5 = buf.GetActivitySnapshot();
            Check(s5.TotalFrames == 64 && s5.TrailingSilenceMs == 260 && s5.PreviewPauseDetected && s5.PauseEpoch == 1, "second pause detected without epoch bump");
            short[] resumedPair = MakeActivityTone(640, 0.2);
            buf.Append(resumedPair, 0, resumedPair.Length);
            TakeActivitySnapshot s6 = buf.GetActivitySnapshot();
            Check(s6.TotalFrames == 66 && s6.PauseEpoch == 2 && !s6.PreviewPauseDetected && s6.TrailingSilenceMs == 0, "second speech resume bumps pause epoch to 2");

            // HasSpeechAtMargins: BOTH first and last margin must contain speech frames.
            TakeAudioBuffer margins = new TakeAudioBuffer(100000, 320, TimeSpan.FromMinutes(1), delegate { return DateTime.UtcNow; });
            margins.Begin(1);
            short[] fiveFrames = MakeActivityTone(1600, 0.2);
            short[] gapSilence = new short[9600];
            margins.Append(fiveFrames, 0, fiveFrames.Length);
            margins.Append(gapSilence, 0, gapSilence.Length);
            margins.Append(fiveFrames, 0, fiveFrames.Length);
            Check(margins.HasSpeechAtMargins(), "speech at both margins detected with defaults");
            Check(margins.HasSpeechAtMargins(450, 5), "speech at both margins exact min frames");
            Check(!margins.HasSpeechAtMargins(450, 6), "speech at margins rejects higher min frames");
            Check(!margins.HasSpeechAtMargins(60, 4), "speech at margins rejects too-short margin");
            Check(!margins.HasSpeechAtMargins(0, 4) && !margins.HasSpeechAtMargins(450, 0), "speech at margins rejects invalid args");

            TakeAudioBuffer middleOnly = new TakeAudioBuffer(100000, 320, TimeSpan.FromMinutes(1), delegate { return DateTime.UtcNow; });
            middleOnly.Begin(1);
            short[] longSilence = new short[9600];
            short[] middleSpeech = MakeActivityTone(3200, 0.2);
            middleOnly.Append(longSilence, 0, longSilence.Length);
            middleOnly.Append(middleSpeech, 0, middleSpeech.Length);
            middleOnly.Append(longSilence, 0, longSilence.Length);
            Check(!middleOnly.HasSpeechAtMargins(), "speech only in middle is not at margins");

            // Begin/Discard reset all activity state cleanly.
            buf.Begin(4);
            TakeActivitySnapshot afterBegin = buf.GetActivitySnapshot();
            Check(afterBegin.TotalSamples == 0 && afterBegin.TotalFrames == 0 && afterBegin.SpeechFrames == 0, "Begin resets activity counters");
            Check(afterBegin.FirstSpeechFrame == -1 && afterBegin.LastSpeechFrame == -1 && afterBegin.TrailingSilenceMs == 0 && afterBegin.LeadingSilenceMs == 0, "Begin resets activity frame bounds");
            Check(!afterBegin.HasSpeechLevelSound && !afterBegin.PreviewPauseDetected && !afterBegin.SpeculativePauseDetected && afterBegin.PauseEpoch == 0, "Begin resets activity flags");
            Check(!buf.HasSoundInRange(0, 8000) && !buf.HasSpeechAtMargins(), "Begin clears range queries");
            short[] fresh = MakeActivityTone(8000, 0.2);
            buf.Append(fresh, 0, fresh.Length);
            Check(buf.GetActivitySnapshot().HasSpeechLevelSound, "new take tracks fresh activity");
            buf.Discard();
            TakeActivitySnapshot afterDiscard = buf.GetActivitySnapshot();
            Check(afterDiscard.TotalSamples == 0 && afterDiscard.TotalFrames == 0 && afterDiscard.SpeechFrames == 0 && afterDiscard.FirstSpeechFrame == -1 && afterDiscard.LastSpeechFrame == -1, "Discard resets activity counters");
            Check(!afterDiscard.HasSpeechLevelSound && !afterDiscard.PreviewPauseDetected && !afterDiscard.SpeculativePauseDetected && afterDiscard.PauseEpoch == 0 && afterDiscard.LeadingSilenceMs == 0 && afterDiscard.TrailingSilenceMs == 0, "Discard resets activity flags");
        }
    }
}
