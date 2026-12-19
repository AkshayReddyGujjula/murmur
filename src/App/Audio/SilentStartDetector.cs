using System;

namespace Murmur.App.Audio
{
    // Notices a microphone that is muted or sends nothing: every sample since the take began is exactly
    // zero. A working microphone always has some noise, and one behind a noise gate counts as working
    // for the whole take as soon as it was heard once. Sees the raw packets, before any processing.
    internal sealed class SilentStartDetector
    {
        internal const double Seconds = 3.0;
        private double zeroSeconds;
        private bool settled; // heard something, or already reported

        // raw null: the driver itself marked the packet silent. True once, when it has been silent for too long.
        internal bool Feed(byte[] raw, int byteCount, bool floatSamples, int frames, int sampleRate)
        {
            if (settled || frames <= 0 || sampleRate <= 0) return false;
            if (raw != null && HasSound(raw, byteCount, floatSamples))
            {
                settled = true;
                return false;
            }
            zeroSeconds += frames / (double)sampleRate;
            settled = zeroSeconds >= Seconds;
            return settled;
        }

        private static bool HasSound(byte[] raw, int byteCount, bool floatSamples)
        {
            int count = Math.Min(byteCount, raw.Length);
            // The sign bit of a 32-bit float alone is still zero.
            for (int i = 0; i < count; i++)
                if ((floatSamples && i % 4 == 3 ? raw[i] & 0x7F : raw[i]) != 0) return true;
            return false;
        }
    }
}
