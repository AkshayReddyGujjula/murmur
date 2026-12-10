using System;
using System.Runtime.InteropServices;
using System.Threading;
using Murmur.App.Audio;

namespace Murmur.App.Setup
{
    // The Windows default capture device's name. Murmur always records from that device
    // (resolved per take), so the wizard only shows it and links to Windows sound settings.
    internal static class MicDevice
    {
        // Null when there is no default microphone or the name can't be read. Runs on its own
        // MTA thread (the enumerator is free-threaded) and never opens an audio stream.
        public static string DefaultCaptureName(out bool missing)
        {
            string name = null;
            bool none = false;
            Thread worker = new Thread(delegate()
            {
                WasapiNative.IMMDeviceEnumerator enumerator = null;
                WasapiNative.IMMDevice device = null;
                try
                {
                    enumerator = (WasapiNative.IMMDeviceEnumerator)new WasapiNative.MMDeviceEnumeratorComObject();
                    int hr = enumerator.GetDefaultAudioEndpoint(WasapiNative.EDataFlowCapture, WasapiNative.ERoleConsole, out device);
                    if (hr == WasapiNative.ErrorNotFound || (hr >= 0 && device == null)) none = true;
                    else if (hr >= 0) name = WasapiNative.TryGetDeviceFriendlyName(device);
                }
                catch (Exception) { }
                finally
                {
                    Release(device);
                    Release(enumerator);
                }
            });
            worker.IsBackground = true;
            worker.SetApartmentState(ApartmentState.MTA);
            worker.Start();
            worker.Join(5000);
            missing = none;
            return name;
        }

        public static bool IsBluetoothHandsFree(string name)
        {
            return AudioEndpointInfo.DetectBluetoothHandsFree(name);
        }

        private static void Release(object com)
        {
            try { if (com != null && Marshal.IsComObject(com)) Marshal.FinalReleaseComObject(com); }
            catch (Exception) { }
        }
    }
}
