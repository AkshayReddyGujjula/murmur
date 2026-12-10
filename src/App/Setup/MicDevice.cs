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
        private const uint PkeyDeviceEnumeratorNamePid = 24;   // same property set as the friendly name

        // Null when there is no default microphone or the name can't be read. Runs on its own
        // MTA thread (the enumerator is free-threaded) and never opens an audio stream.
        // handsFree: the endpoint comes from the Bluetooth hands-free profile (BTHHFENUM). Windows 11
        // names those "Headset (<device>)", so the name alone often doesn't say so.
        public static string DefaultCapture(out bool missing, out bool handsFree)
        {
            string name = null, enumerator = null;
            bool none = false;
            Thread worker = new Thread(delegate()
            {
                WasapiNative.IMMDeviceEnumerator devices = null;
                WasapiNative.IMMDevice device = null;
                try
                {
                    devices = (WasapiNative.IMMDeviceEnumerator)new WasapiNative.MMDeviceEnumeratorComObject();
                    int hr = devices.GetDefaultAudioEndpoint(WasapiNative.EDataFlowCapture, WasapiNative.ERoleConsole, out device);
                    if (hr == WasapiNative.ErrorNotFound || (hr >= 0 && device == null)) none = true;
                    else if (hr >= 0)
                    {
                        name = WasapiNative.TryGetDeviceFriendlyName(device);
                        enumerator = ReadString(device, WasapiNative.PkeyDeviceFriendlyNameFmtid, PkeyDeviceEnumeratorNamePid);
                    }
                }
                catch (Exception) { }
                finally
                {
                    Release(device);
                    Release(devices);
                }
            });
            worker.IsBackground = true;
            worker.SetApartmentState(ApartmentState.MTA);
            worker.Start();
            worker.Join(5000);
            missing = none;
            handsFree = IsHandsFree(name, enumerator);
            return name;
        }

        public static bool IsHandsFree(string name, string enumerator)
        {
            return String.Equals(enumerator, "BTHHFENUM", StringComparison.OrdinalIgnoreCase)
                || AudioEndpointInfo.DetectBluetoothHandsFree(name);
        }

        private static string ReadString(WasapiNative.IMMDevice device, Guid fmtid, uint pid)
        {
            IntPtr storePtr = IntPtr.Zero;
            WasapiNative.IPropertyStore store = null;
            WasapiNative.PROPVARIANT value = new WasapiNative.PROPVARIANT();
            bool hasValue = false;
            try
            {
                if (device.OpenPropertyStore(WasapiNative.StgmRead, out storePtr) < 0 || storePtr == IntPtr.Zero) return null;
                store = (WasapiNative.IPropertyStore)Marshal.GetObjectForIUnknown(storePtr);
                WasapiNative.PROPERTYKEY key = new WasapiNative.PROPERTYKEY();
                key.fmtid = fmtid;
                key.pid = pid;
                if (store.GetValue(ref key, out value) < 0) return null;
                hasValue = true;
                return value.vt == 31 && value.ptrValue != IntPtr.Zero ? Marshal.PtrToStringUni(value.ptrValue) : null; // VT_LPWSTR
            }
            catch (Exception) { return null; }
            finally
            {
                if (hasValue) { try { WasapiNative.PropVariantClear(ref value); } catch (Exception) { } }
                Release(store);
                if (storePtr != IntPtr.Zero) { try { Marshal.Release(storePtr); } catch (Exception) { } }
            }
        }

        private static void Release(object com)
        {
            try { if (com != null && Marshal.IsComObject(com)) Marshal.FinalReleaseComObject(com); }
            catch (Exception) { }
        }
    }
}
