using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace Murmur.App.Audio
{
    public enum WasapiPacketStatus
    {
        Empty = 0,
        Data = 1,
        DeviceInvalidated = 2,
        Error = 3
    }

    // Internal seam so offline tests can drive WASAPI capture scenarios without opening a real microphone.
    internal interface IWasapiCapture
    {
        int Open(AutoResetEvent callbackEvent, out AudioFormat format, out string error);
        int Start();
        WasapiPacketStatus ReadNextPacket(ref byte[] buffer, out int byteCount, out int frameCount, out bool silent, out int hresult);
        void Stop();
        void Close();
    }

    // Optional on a capture backend: whether Windows itself has this microphone muted.
    internal interface IMicMuteState
    {
        bool IsMuted();
    }

    internal static class WasapiNative
    {
        public const int EDataFlowRender = 0;
        public const int EDataFlowCapture = 1;
        public const int ERoleConsole = 0;
        public const uint ClsCtxAll = 0x17;
        public const int AudclntShareModeShared = 0;
        public const uint AudclntStreamFlagsLoopback = 0x00020000;
        public const uint AudclntStreamFlagsEventCallback = 0x00040000;
        public const uint AudclntBufferFlagsDataDiscontinuity = 0x1;
        public const uint AudclntBufferFlagsSilent = 0x2;
        public const uint AudclntBufferFlagsTimestampError = 0x4;
        public const uint StgmRead = 0;

        // 20 ms in 100-nanosecond REFERENCE_TIME units.
        public const long TargetBufferDurationHns = 200000L;

        public const int AudclntSBufferEmpty = 0x08890001;
        public const int AudclntEDeviceInvalidated = unchecked((int)0x88890004);
        public const int AudclntEDeviceInUse = unchecked((int)0x8889000A);
        public const int AudclntEExclusiveModeNotAllowed = unchecked((int)0x8889000E);
        public const int ErrorNotFound = unchecked((int)0x80070490);

        public static readonly Guid IidAudioClient = new Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
        public static readonly Guid IidAudioEndpointVolume = new Guid("5CDF2C82-841E-4546-9722-0CF74078229A");
        public static readonly Guid IidAudioCaptureClient = new Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
        public static readonly Guid PkeyDeviceFriendlyNameFmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0");
        public const uint PkeyDeviceFriendlyNamePid = 14;

        [ComImport]
        [Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
        internal class MMDeviceEnumeratorComObject
        {
        }

        [ComImport]
        [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IMMDeviceEnumerator
        {
            [PreserveSig]
            int EnumAudioEndpoints(int dataFlow, uint dwStateMask, out IntPtr ppDevices);

            [PreserveSig]
            int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);

            [PreserveSig]
            int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice ppDevice);

            [PreserveSig]
            int RegisterEndpointNotificationCallback(IntPtr pClient);

            [PreserveSig]
            int UnregisterEndpointNotificationCallback(IntPtr pClient);
        }

        // Only GetMute is used; the methods before it keep its place in the table.
        [ComImport]
        [Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IAudioEndpointVolume
        {
            void _RegisterControlChangeNotify();
            void _UnregisterControlChangeNotify();
            void _GetChannelCount();
            void _SetMasterVolumeLevel();
            void _SetMasterVolumeLevelScalar();
            void _GetMasterVolumeLevel();
            void _GetMasterVolumeLevelScalar();
            void _SetChannelVolumeLevel();
            void _SetChannelVolumeLevelScalar();
            void _GetChannelVolumeLevel();
            void _GetChannelVolumeLevelScalar();
            void _SetMute();

            [PreserveSig]
            int GetMute(out int muted);
        }

        [ComImport]
        [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IMMDevice
        {
            [PreserveSig]
            int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);

            [PreserveSig]
            int OpenPropertyStore(uint stgmAccess, out IntPtr ppProperties);

            [PreserveSig]
            int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);

            [PreserveSig]
            int GetState(out uint pdwState);
        }

        [ComImport]
        [Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IAudioClient
        {
            [PreserveSig]
            int Initialize(int shareMode, uint streamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr audioSessionGuid);

            [PreserveSig]
            int GetBufferSize(out uint pNumBufferFrames);

            [PreserveSig]
            int GetStreamLatency(out long phnsLatency);

            [PreserveSig]
            int GetCurrentPadding(out uint pNumPaddingFrames);

            [PreserveSig]
            int IsFormatSupported(int shareMode, IntPtr pFormat, out IntPtr ppClosestMatch);

            [PreserveSig]
            int GetMixFormat(out IntPtr ppDeviceFormat);

            [PreserveSig]
            int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);

            [PreserveSig]
            int Start();

            [PreserveSig]
            int Stop();

            [PreserveSig]
            int Reset();

            [PreserveSig]
            int SetEventHandle(IntPtr eventHandle);

            [PreserveSig]
            int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
        }

        [ComImport]
        [Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IAudioCaptureClient
        {
            [PreserveSig]
            int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);

            [PreserveSig]
            int ReleaseBuffer(uint numFramesRead);

            [PreserveSig]
            int GetNextPacketSize(out uint pNumFramesInNextPacket);
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct PROPERTYKEY
        {
            public Guid fmtid;
            public uint pid;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct PROPVARIANT
        {
            public ushort vt;
            public ushort reserved1;
            public ushort reserved2;
            public ushort reserved3;
            public IntPtr ptrValue;
            public IntPtr extra;
        }

        [ComImport]
        [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        internal interface IPropertyStore
        {
            [PreserveSig]
            int GetCount(out uint cProps);

            [PreserveSig]
            int GetAt(uint iProp, out PROPERTYKEY pkey);

            [PreserveSig]
            int GetValue(ref PROPERTYKEY key, out PROPVARIANT pv);

            [PreserveSig]
            int SetValue(ref PROPERTYKEY key, ref PROPVARIANT propvar);

            [PreserveSig]
            int Commit();
        }

        [DllImport("ole32.dll")]
        internal static extern int PropVariantClear(ref PROPVARIANT pvar);

        internal static string TryGetDeviceFriendlyName(IMMDevice device)
        {
            if (device == null) return null;
            IntPtr storePtr = IntPtr.Zero;
            IPropertyStore store = null;
            PROPVARIANT pv = new PROPVARIANT();
            bool hasPv = false;
            try
            {
                int hr = device.OpenPropertyStore(StgmRead, out storePtr);
                if (hr < 0 || storePtr == IntPtr.Zero) return null;
                store = (IPropertyStore)Marshal.GetObjectForIUnknown(storePtr);
                PROPERTYKEY key = new PROPERTYKEY();
                key.fmtid = PkeyDeviceFriendlyNameFmtid;
                key.pid = PkeyDeviceFriendlyNamePid;
                hr = store.GetValue(ref key, out pv);
                if (hr < 0) return null;
                hasPv = true;
                // VT_LPWSTR = 31
                if (pv.vt == 31 && pv.ptrValue != IntPtr.Zero)
                {
                    return Marshal.PtrToStringUni(pv.ptrValue);
                }
                return null;
            }
            catch (Exception)
            {
                return null;
            }
            finally
            {
                if (hasPv)
                {
                    try { PropVariantClear(ref pv); }
                    catch (Exception) { }
                }
                if (store != null)
                {
                    try
                    {
                        if (Marshal.IsComObject(store)) Marshal.FinalReleaseComObject(store);
                    }
                    catch (Exception) { }
                }
                if (storePtr != IntPtr.Zero)
                {
                    try { Marshal.Release(storePtr); }
                    catch (Exception) { }
                }
            }
        }

        public static string FormatHr(int hr)
        {
            return "0x" + hr.ToString("X8");
        }
    }

    // Shared-mode, event-driven WASAPI capture on the default eCapture / eConsole endpoint.
    // All methods must be called from the single owning MTA capture thread.
    internal sealed class WasapiCapture : IWasapiCapture, IMicMuteState
    {
        private WasapiNative.IMMDeviceEnumerator enumerator;
        private WasapiNative.IMMDevice device;
        private WasapiNative.IAudioClient audioClient;
        private WasapiNative.IAudioCaptureClient captureClient;
        private AudioFormat openFormat;
        private bool started;

        public int Open(AutoResetEvent callbackEvent, out AudioFormat format, out string error)
        {
            format = null;
            error = null;
            IntPtr mixFormatPtr = IntPtr.Zero;

            try
            {
                enumerator = (WasapiNative.IMMDeviceEnumerator)new WasapiNative.MMDeviceEnumeratorComObject();

                int hr = enumerator.GetDefaultAudioEndpoint(WasapiNative.EDataFlowCapture, WasapiNative.ERoleConsole, out device);
                if (hr < 0 || device == null)
                {
                    error = hr == WasapiNative.ErrorNotFound
                        ? "No default capture microphone was found."
                        : "GetDefaultAudioEndpoint failed (" + WasapiNative.FormatHr(hr) + ").";
                    Close();
                    return hr < 0 ? hr : -1;
                }

                Guid iidClient = WasapiNative.IidAudioClient;
                object clientObj;
                hr = device.Activate(ref iidClient, WasapiNative.ClsCtxAll, IntPtr.Zero, out clientObj);
                if (hr < 0 || clientObj == null)
                {
                    error = "IMMDevice.Activate(IAudioClient) failed (" + WasapiNative.FormatHr(hr) + ").";
                    Close();
                    return hr < 0 ? hr : -1;
                }
                audioClient = (WasapiNative.IAudioClient)clientObj;

                hr = audioClient.GetMixFormat(out mixFormatPtr);
                if (hr < 0 || mixFormatPtr == IntPtr.Zero)
                {
                    error = "IAudioClient.GetMixFormat failed (" + WasapiNative.FormatHr(hr) + ").";
                    Close();
                    return hr < 0 ? hr : -1;
                }

                string parseError;
                if (!AudioFormat.TryParse(mixFormatPtr, out openFormat, out parseError))
                {
                    error = "Unsupported WASAPI mix format: " + parseError;
                    Close();
                    return -1;
                }

                long defaultPeriod = 0;
                long minPeriod = 0;
                long bufferDuration = WasapiNative.TargetBufferDurationHns;
                if (audioClient.GetDevicePeriod(out defaultPeriod, out minPeriod) >= 0 && defaultPeriod > bufferDuration)
                {
                    bufferDuration = defaultPeriod;
                }

                hr = audioClient.Initialize(
                    WasapiNative.AudclntShareModeShared,
                    WasapiNative.AudclntStreamFlagsEventCallback,
                    bufferDuration,
                    0L,
                    mixFormatPtr,
                    IntPtr.Zero);
                if (hr < 0)
                {
                    error = "IAudioClient.Initialize failed (" + WasapiNative.FormatHr(hr) + ").";
                    Close();
                    return hr;
                }

                IntPtr eventHandle = callbackEvent.SafeWaitHandle.DangerousGetHandle();
                hr = audioClient.SetEventHandle(eventHandle);
                if (hr < 0)
                {
                    error = "IAudioClient.SetEventHandle failed (" + WasapiNative.FormatHr(hr) + ").";
                    Close();
                    return hr;
                }

                Guid iidCapture = WasapiNative.IidAudioCaptureClient;
                object captureObj;
                hr = audioClient.GetService(ref iidCapture, out captureObj);
                if (hr < 0 || captureObj == null)
                {
                    error = "IAudioClient.GetService(IAudioCaptureClient) failed (" + WasapiNative.FormatHr(hr) + ").";
                    Close();
                    return hr < 0 ? hr : -1;
                }
                captureClient = (WasapiNative.IAudioCaptureClient)captureObj;
                format = openFormat;
                return 0;
            }
            catch (Exception ex)
            {
                error = "WASAPI open failed (" + ex.GetType().Name + ").";
                Close();
                return ex is COMException ? ((COMException)ex).ErrorCode : -1;
            }
            finally
            {
                if (mixFormatPtr != IntPtr.Zero)
                {
                    Marshal.FreeCoTaskMem(mixFormatPtr);
                }
            }
        }

        public int Start()
        {
            if (audioClient == null) return -1;
            int hr = audioClient.Start();
            if (hr >= 0)
            {
                started = true;
            }
            return hr;
        }

        public bool IsMuted()
        {
            object volume = null;
            try
            {
                Guid iid = WasapiNative.IidAudioEndpointVolume;
                int muted;
                return device != null && device.Activate(ref iid, WasapiNative.ClsCtxAll, IntPtr.Zero, out volume) >= 0
                    && volume != null && ((WasapiNative.IAudioEndpointVolume)volume).GetMute(out muted) >= 0 && muted != 0;
            }
            catch (COMException) { return false; }
            catch (InvalidCastException) { return false; }
            finally { if (volume != null) Marshal.ReleaseComObject(volume); }
        }

        public WasapiPacketStatus ReadNextPacket(ref byte[] buffer, out int byteCount, out int frameCount, out bool silent, out int hresult)
        {
            byteCount = 0;
            frameCount = 0;
            silent = false;
            hresult = 0;

            if (captureClient == null || openFormat == null)
            {
                hresult = -1;
                return WasapiPacketStatus.Error;
            }

            uint nextPacketFrames;
            int hr = captureClient.GetNextPacketSize(out nextPacketFrames);
            if (hr == WasapiNative.AudclntEDeviceInvalidated)
            {
                hresult = hr;
                return WasapiPacketStatus.DeviceInvalidated;
            }
            if (hr < 0)
            {
                hresult = hr;
                return WasapiPacketStatus.Error;
            }
            if (nextPacketFrames == 0)
            {
                return WasapiPacketStatus.Empty;
            }

            IntPtr dataPtr;
            uint numFrames;
            uint flags;
            ulong devicePos;
            ulong qpcPos;
            hr = captureClient.GetBuffer(out dataPtr, out numFrames, out flags, out devicePos, out qpcPos);
            if (hr == WasapiNative.AudclntSBufferEmpty)
            {
                return WasapiPacketStatus.Empty;
            }
            if (hr == WasapiNative.AudclntEDeviceInvalidated)
            {
                hresult = hr;
                return WasapiPacketStatus.DeviceInvalidated;
            }
            if (hr < 0)
            {
                hresult = hr;
                return WasapiPacketStatus.Error;
            }

            try
            {
                if (numFrames == 0)
                {
                    return WasapiPacketStatus.Empty;
                }
                if (numFrames > (uint)(int.MaxValue / openFormat.BlockAlign))
                {
                    hresult = -1;
                    return WasapiPacketStatus.Error;
                }

                frameCount = (int)numFrames;
                silent = (flags & WasapiNative.AudclntBufferFlagsSilent) != 0;
                if (!silent)
                {
                    int needed = frameCount * openFormat.BlockAlign;
                    if (dataPtr == IntPtr.Zero)
                    {
                        silent = true;
                    }
                    else
                    {
                        if (buffer == null || buffer.Length < needed)
                        {
                            buffer = new byte[needed];
                        }
                        Marshal.Copy(dataPtr, buffer, 0, needed);
                        byteCount = needed;
                    }
                }
                return WasapiPacketStatus.Data;
            }
            finally
            {
                try { captureClient.ReleaseBuffer(numFrames); }
                catch (Exception) { }
            }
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
            ReleaseCom(ref device);
            ReleaseCom(ref enumerator);
            openFormat = null;
        }

        private static void ReleaseCom<T>(ref T instance) where T : class
        {
            T local = instance;
            instance = null;
            if (local == null) return;
            try
            {
                if (Marshal.IsComObject(local))
                {
                    Marshal.FinalReleaseComObject(local);
                }
            }
            catch (Exception)
            {
            }
        }
    }
}
