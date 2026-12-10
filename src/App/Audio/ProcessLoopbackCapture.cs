using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace Murmur.App.Audio
{
    public enum LoopbackSupportLevel
    {
        Unsupported,
        Experimental,
        Supported
    }

    // Windows build gate for process loopback. 20348 is the documented floor; 19041..20347 often
    // works but is undocumented, so it is tried as an experiment and never promised.
    public static class ProcessLoopbackSupport
    {
        public const int MinimumExperimentalBuild = 19041;
        public const int MinimumSupportedBuild = 20348;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct OSVERSIONINFOEXW
        {
            public int dwOSVersionInfoSize;
            public int dwMajorVersion;
            public int dwMinorVersion;
            public int dwBuildNumber;
            public int dwPlatformId;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string szCSDVersion;
            public ushort wServicePackMajor;
            public ushort wServicePackMinor;
            public ushort wSuiteMask;
            public byte wProductType;
            public byte wReserved;
        }

        [DllImport("ntdll.dll")]
        private static extern int RtlGetVersion(ref OSVERSIONINFOEXW versionInfo);

        public static LoopbackSupportLevel ForBuild(int build)
        {
            if (build >= MinimumSupportedBuild) return LoopbackSupportLevel.Supported;
            if (build >= MinimumExperimentalBuild) return LoopbackSupportLevel.Experimental;
            return LoopbackSupportLevel.Unsupported;
        }

        // True Windows build (Environment.OSVersion lies without an app manifest).
        public static int CurrentBuild()
        {
            try
            {
                OSVERSIONINFOEXW info = new OSVERSIONINFOEXW();
                info.dwOSVersionInfoSize = Marshal.SizeOf(typeof(OSVERSIONINFOEXW));
                if (RtlGetVersion(ref info) == 0) return info.dwBuildNumber;
            }
            catch (Exception) { }
            return Environment.OSVersion.Version.Build;
        }
    }

    // Interop for ActivateAudioInterfaceAsync("VAD\Process_Loopback"). Layouts are the x64 ones.
    public static class ProcessLoopbackNative
    {
        public const string VirtualDevicePath = "VAD\\Process_Loopback";
        public const int ActivationTypeProcessLoopback = 1;
        public const int ModeIncludeTargetProcessTree = 0;
        public const ushort VtBlob = 65;
        public const uint StreamFlagsAutoConvertPcm = 0x80000000;
        public const uint StreamFlagsSrcDefaultQuality = 0x08000000;
        public const long BufferDurationHns = 10000000L; // 1 s
        public const int SampleRate = 44100;
        public const int Channels = 2;
        public const int BitsPerSample = 16;
        public const int ActivationTimeoutMs = 5000;
        public const int EIllegalMethodCall = unchecked((int)0x8000000E);
        public const int ProcessGoneHr = unchecked((int)0x8007042B); // HRESULT_FROM_WIN32(ERROR_PROCESS_ABORTED)
        public const int TimeoutHr = unchecked((int)0x800705B4);      // HRESULT_FROM_WIN32(ERROR_TIMEOUT)

        [StructLayout(LayoutKind.Sequential)]
        public struct AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
        {
            public uint TargetProcessId;
            public int ProcessLoopbackMode;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct AUDIOCLIENT_ACTIVATION_PARAMS
        {
            public int ActivationType;
            public AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS ProcessLoopbackParams;
        }

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        public struct PROPVARIANT_BLOB
        {
            [FieldOffset(0)] public ushort vt;
            [FieldOffset(2)] public ushort wReserved1;
            [FieldOffset(4)] public ushort wReserved2;
            [FieldOffset(6)] public ushort wReserved3;
            [FieldOffset(8)] public uint cbSize;
            [FieldOffset(16)] public IntPtr pBlobData;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        public struct WAVEFORMATEX
        {
            public ushort wFormatTag;
            public ushort nChannels;
            public uint nSamplesPerSec;
            public uint nAvgBytesPerSec;
            public ushort nBlockAlign;
            public ushort wBitsPerSample;
            public ushort cbSize;
        }

        [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IActivateAudioInterfaceAsyncOperation
        {
            [PreserveSig]
            int GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
        }

        [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IActivateAudioInterfaceCompletionHandler
        {
            [PreserveSig]
            int ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation);
        }

        // Marker: tells COM the handler may be called from any apartment without marshaling.
        [ComImport, Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        public interface IAgileObject
        {
        }

        [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = true)]
        private static extern int ActivateAudioInterfaceAsync(
            [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
            ref Guid riid,
            IntPtr activationParams,
            IActivateAudioInterfaceCompletionHandler completionHandler,
            out IActivateAudioInterfaceAsyncOperation activationOperation);

        public static AUDIOCLIENT_ACTIVATION_PARAMS BuildActivationParams(uint targetPid)
        {
            AUDIOCLIENT_ACTIVATION_PARAMS p = new AUDIOCLIENT_ACTIVATION_PARAMS();
            p.ActivationType = ActivationTypeProcessLoopback;
            p.ProcessLoopbackParams.TargetProcessId = targetPid;
            p.ProcessLoopbackParams.ProcessLoopbackMode = ModeIncludeTargetProcessTree;
            return p;
        }

        public static PROPVARIANT_BLOB BuildBlob(IntPtr paramsPtr)
        {
            PROPVARIANT_BLOB blob = new PROPVARIANT_BLOB();
            blob.vt = VtBlob;
            blob.cbSize = (uint)Marshal.SizeOf(typeof(AUDIOCLIENT_ACTIVATION_PARAMS));
            blob.pBlobData = paramsPtr;
            return blob;
        }

        public static WAVEFORMATEX CaptureFormat()
        {
            WAVEFORMATEX f = new WAVEFORMATEX();
            f.wFormatTag = 1;
            f.nChannels = (ushort)Channels;
            f.nSamplesPerSec = (uint)SampleRate;
            f.wBitsPerSample = (ushort)BitsPerSample;
            f.nBlockAlign = (ushort)(Channels * BitsPerSample / 8);
            f.nAvgBytesPerSec = (uint)(SampleRate * Channels * BitsPerSample / 8);
            f.cbSize = 0;
            return f;
        }

        public static byte[] CaptureFormatBytes()
        {
            WAVEFORMATEX f = CaptureFormat();
            int size = Marshal.SizeOf(typeof(WAVEFORMATEX));
            byte[] bytes = new byte[size];
            IntPtr p = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(f, p, false);
                Marshal.Copy(p, bytes, 0, size);
            }
            finally { Marshal.FreeHGlobal(p); }
            return bytes;
        }

        // Owns the native activation memory and the handler. Both must outlive the callback, so an
        // activation that times out is parked forever rather than freed under Windows' feet.
        [ComVisible(true)]
        private sealed class ActivationHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
        {
            public readonly ManualResetEvent Done = new ManualResetEvent(false);
            public IntPtr ParamsPtr;
            public IntPtr BlobPtr;
            public int ActivateHr = -1;
            public object Client;

            public int ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation)
            {
                try
                {
                    int activateResult;
                    object activated;
                    int hr = operation.GetActivateResult(out activateResult, out activated);
                    ActivateHr = hr < 0 ? hr : activateResult;
                    if (ActivateHr >= 0) Client = activated;
                    else if (activated != null && Marshal.IsComObject(activated)) Marshal.ReleaseComObject(activated);
                }
                catch (Exception ex)
                {
                    ActivateHr = ex is COMException ? ((COMException)ex).ErrorCode : -1;
                }
                finally
                {
                    try { Done.Set(); }
                    catch (Exception) { }
                }
                return 0;
            }

            public void Free()
            {
                if (ParamsPtr != IntPtr.Zero) { Marshal.FreeHGlobal(ParamsPtr); ParamsPtr = IntPtr.Zero; }
                if (BlobPtr != IntPtr.Zero) { Marshal.FreeHGlobal(BlobPtr); BlobPtr = IntPtr.Zero; }
                try { Done.Close(); }
                catch (Exception) { }
            }
        }

        private static readonly List<object> Parked = new List<object>();

        // Must be called on an MTA thread; the returned client belongs to that apartment.
        internal static int Activate(uint targetPid, int timeoutMs, out WasapiNative.IAudioClient client, out string error)
        {
            client = null;
            error = null;
            ActivationHandler handler = new ActivationHandler();
            IActivateAudioInterfaceAsyncOperation operation = null;
            bool park = false;
            try
            {
                handler.ParamsPtr = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(AUDIOCLIENT_ACTIVATION_PARAMS)));
                Marshal.StructureToPtr(BuildActivationParams(targetPid), handler.ParamsPtr, false);
                handler.BlobPtr = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(PROPVARIANT_BLOB)));
                Marshal.StructureToPtr(BuildBlob(handler.ParamsPtr), handler.BlobPtr, false);

                Guid iid = WasapiNative.IidAudioClient;
                int hr = ActivateAudioInterfaceAsync(VirtualDevicePath, ref iid, handler.BlobPtr, handler, out operation);
                if (hr < 0)
                {
                    error = hr == EIllegalMethodCall
                        ? "App audio capture needs a multithreaded audio thread (" + WasapiNative.FormatHr(hr) + ")."
                        : "App audio capture could not start (" + WasapiNative.FormatHr(hr) + ").";
                    return hr;
                }
                if (!handler.Done.WaitOne(timeoutMs))
                {
                    park = true;
                    error = "App audio capture did not respond in time.";
                    return TimeoutHr;
                }
                if (handler.ActivateHr < 0 || handler.Client == null)
                {
                    error = "App audio capture was refused (" + WasapiNative.FormatHr(handler.ActivateHr) + ").";
                    return handler.ActivateHr < 0 ? handler.ActivateHr : -1;
                }
                client = handler.Client as WasapiNative.IAudioClient;
                if (client == null)
                {
                    error = "App audio capture returned an unexpected interface.";
                    if (Marshal.IsComObject(handler.Client)) Marshal.ReleaseComObject(handler.Client);
                    return -1;
                }
                return 0;
            }
            catch (Exception ex)
            {
                error = "App audio capture failed (" + ex.GetType().Name + ").";
                return ex is COMException ? ((COMException)ex).ErrorCode : -1;
            }
            finally
            {
                if (park)
                {
                    lock (Parked) { Parked.Add(handler); if (operation != null) Parked.Add(operation); }
                }
                else
                {
                    if (operation != null && Marshal.IsComObject(operation))
                    {
                        try { Marshal.ReleaseComObject(operation); }
                        catch (Exception) { }
                    }
                    handler.Free();
                }
            }
        }

        public static string DeviceIdFor(string exeName, int pid)
        {
            return "process:" + (exeName ?? "") + ":" + pid.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        public static bool TryParseDeviceId(string deviceId, out string exeName)
        {
            exeName = null;
            if (string.IsNullOrEmpty(deviceId) || !deviceId.StartsWith("process:", StringComparison.Ordinal)) return false;
            string rest = deviceId.Substring(8);
            int colon = rest.LastIndexOf(':');
            exeName = colon > 0 ? rest.Substring(0, colon) : rest;
            return exeName.Length > 0;
        }
    }

    // Shared-mode capture of one process tree via process loopback. Never falls back to the
    // whole-system endpoint: if the app is gone the open fails and MeetingAudioStream records a gap.
    // All methods run on the owning MeetingAudioStream MTA thread.
    public sealed class ProcessLoopbackBackend : IAudioStreamBackend
    {
        private const uint Synchronize = 0x00100000;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int pid);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);

        private readonly AppCaptureController controller;
        private WasapiNative.IAudioClient audioClient;
        private WasapiNative.IAudioCaptureClient captureClient;
        private AutoResetEvent ownEvent;
        private AudioFormat openFormat;
        private IntPtr processHandle;
        private bool started;

        public ProcessLoopbackBackend(AppCaptureController controller)
        {
            if (controller == null) throw new ArgumentNullException("controller");
            this.controller = controller;
        }

        public int Open(bool loopback, AutoResetEvent callbackEvent, out AudioEndpointInfo info, out string error)
        {
            info = null;
            error = null;
            IntPtr formatPtr = IntPtr.Zero;
            try
            {
                int pid;
                if (!controller.ResolveTarget(out pid, out error)) return -1;

                processHandle = OpenProcess(Synchronize, false, pid);
                int hr = ProcessLoopbackNative.Activate((uint)pid, ProcessLoopbackNative.ActivationTimeoutMs, out audioClient, out error);
                if (hr < 0 || audioClient == null)
                {
                    controller.ReportActivation(false, error);
                    Close();
                    return hr < 0 ? hr : -1;
                }

                string parseError;
                if (!AudioFormat.TryParse(ProcessLoopbackNative.CaptureFormatBytes(), out openFormat, out parseError))
                {
                    error = "App capture format rejected: " + parseError;
                    Close();
                    return -1;
                }

                // GetMixFormat/IsFormatSupported are E_NOTIMPL here; supply a fixed format and let
                // AUTOCONVERTPCM convert from the engine's mix.
                int formatSize = Marshal.SizeOf(typeof(ProcessLoopbackNative.WAVEFORMATEX));
                formatPtr = Marshal.AllocHGlobal(formatSize);
                Marshal.StructureToPtr(ProcessLoopbackNative.CaptureFormat(), formatPtr, false);
                uint flags = WasapiNative.AudclntStreamFlagsLoopback
                    | WasapiNative.AudclntStreamFlagsEventCallback
                    | ProcessLoopbackNative.StreamFlagsAutoConvertPcm
                    | ProcessLoopbackNative.StreamFlagsSrcDefaultQuality;
                hr = audioClient.Initialize(WasapiNative.AudclntShareModeShared, flags, ProcessLoopbackNative.BufferDurationHns, 0L, formatPtr, IntPtr.Zero);
                if (hr < 0)
                {
                    error = "App audio capture could not initialize (" + WasapiNative.FormatHr(hr) + ").";
                    controller.ReportActivation(false, error);
                    Close();
                    return hr;
                }

                // EVENTCALLBACK requires an event before Start; MeetingAudioStream polls loopback
                // tracks, so the backend owns this event and draining stays poll-driven.
                ownEvent = new AutoResetEvent(false);
                hr = audioClient.SetEventHandle(ownEvent.SafeWaitHandle.DangerousGetHandle());
                if (hr < 0)
                {
                    error = "App audio capture event setup failed (" + WasapiNative.FormatHr(hr) + ").";
                    Close();
                    return hr;
                }

                Guid iidCapture = WasapiNative.IidAudioCaptureClient;
                object captureObj;
                hr = audioClient.GetService(ref iidCapture, out captureObj);
                if (hr < 0 || captureObj == null)
                {
                    error = "App audio capture service failed (" + WasapiNative.FormatHr(hr) + ").";
                    Close();
                    return hr < 0 ? hr : -1;
                }
                captureClient = (WasapiNative.IAudioCaptureClient)captureObj;
                controller.ReportActivation(true, null);

                info = new AudioEndpointInfo();
                info.DeviceId = ProcessLoopbackNative.DeviceIdFor(controller.ExeName, pid);
                info.FriendlyName = controller.DisplayName;
                info.Format = openFormat;
                info.IsBluetoothHandsFree = false;
                return 0;
            }
            catch (Exception ex)
            {
                error = "App audio capture failed (" + ex.GetType().Name + ").";
                Close();
                return ex is COMException ? ((COMException)ex).ErrorCode : -1;
            }
            finally
            {
                if (formatPtr != IntPtr.Zero) Marshal.FreeHGlobal(formatPtr);
            }
        }

        public int Start()
        {
            if (audioClient == null) return -1;
            int hr = audioClient.Start();
            if (hr >= 0) started = true;
            return hr;
        }

        public WasapiPacketStatus ReadNextPacket(
            ref byte[] buffer,
            out int byteCount,
            out int frameCount,
            out bool silent,
            out bool discontinuity,
            out ulong qpcPosition100Ns,
            out bool timestampError,
            out int hresult)
        {
            byteCount = 0;
            frameCount = 0;
            silent = false;
            discontinuity = false;
            qpcPosition100Ns = 0;
            timestampError = false;
            hresult = 0;

            if (controller.SwitchedToSystem)
            {
                hresult = WasapiNative.AudclntEDeviceInvalidated;
                return WasapiPacketStatus.DeviceInvalidated;
            }
            // A closed target keeps delivering silence forever; treat exit as a failure so the
            // stream records a gap and re-resolves the app by exe name.
            if (processHandle != IntPtr.Zero && WaitForSingleObject(processHandle, 0) == 0)
            {
                controller.ReportTargetExited();
                hresult = ProcessLoopbackNative.ProcessGoneHr;
                return WasapiPacketStatus.Error;
            }
            if (captureClient == null || openFormat == null)
            {
                hresult = -1;
                return WasapiPacketStatus.Error;
            }

            uint nextPacketFrames;
            int hr = captureClient.GetNextPacketSize(out nextPacketFrames);
            if (hr == WasapiNative.AudclntEDeviceInvalidated) { hresult = hr; return WasapiPacketStatus.DeviceInvalidated; }
            if (hr < 0) { hresult = hr; return WasapiPacketStatus.Error; }
            if (nextPacketFrames == 0) return WasapiPacketStatus.Empty;

            IntPtr dataPtr;
            uint numFrames;
            uint flags;
            ulong devicePos;
            ulong qpcPos;
            hr = captureClient.GetBuffer(out dataPtr, out numFrames, out flags, out devicePos, out qpcPos);
            if (hr == WasapiNative.AudclntSBufferEmpty) return WasapiPacketStatus.Empty;
            if (hr == WasapiNative.AudclntEDeviceInvalidated) { hresult = hr; return WasapiPacketStatus.DeviceInvalidated; }
            if (hr < 0) { hresult = hr; return WasapiPacketStatus.Error; }

            try
            {
                if (numFrames == 0) return WasapiPacketStatus.Empty;
                if (numFrames > (uint)(int.MaxValue / openFormat.BlockAlign)) { hresult = -1; return WasapiPacketStatus.Error; }

                frameCount = (int)numFrames;
                silent = (flags & WasapiNative.AudclntBufferFlagsSilent) != 0;
                discontinuity = (flags & WasapiNative.AudclntBufferFlagsDataDiscontinuity) != 0;
                timestampError = (flags & WasapiNative.AudclntBufferFlagsTimestampError) != 0;
                qpcPosition100Ns = qpcPos;

                bool allZero = true;
                if (!silent)
                {
                    int needed = frameCount * openFormat.BlockAlign;
                    if (dataPtr == IntPtr.Zero)
                    {
                        silent = true;
                    }
                    else
                    {
                        if (buffer == null || buffer.Length < needed) buffer = new byte[needed];
                        Marshal.Copy(dataPtr, buffer, 0, needed);
                        byteCount = needed;
                        allZero = AllZero(buffer, needed);
                    }
                }
                controller.NotePacket(allZero);
                return WasapiPacketStatus.Data;
            }
            finally
            {
                try { captureClient.ReleaseBuffer(numFrames); }
                catch (Exception) { }
            }
        }

        internal static bool AllZero(byte[] data, int count)
        {
            for (int i = 0; i < count; i++) if (data[i] != 0) return false;
            return true;
        }

        public void Stop()
        {
            if (audioClient != null && started)
            {
                started = false;
                try { audioClient.Stop(); }
                catch (Exception) { }
            }
        }

        public void Close()
        {
            Stop();
            ReleaseCom(ref captureClient);
            ReleaseCom(ref audioClient);
            if (ownEvent != null) { try { ownEvent.Close(); } catch (Exception) { } ownEvent = null; }
            if (processHandle != IntPtr.Zero) { CloseHandle(processHandle); processHandle = IntPtr.Zero; }
            openFormat = null;
        }

        private static void ReleaseCom<T>(ref T instance) where T : class
        {
            T local = instance;
            instance = null;
            if (local == null) return;
            try { if (Marshal.IsComObject(local)) Marshal.FinalReleaseComObject(local); }
            catch (Exception) { }
        }
    }
}
