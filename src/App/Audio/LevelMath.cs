using System;

namespace Murmur.App.Audio
{
    public static class LevelMath
    {
        public static float Rms16(byte[] pcm, int byteCount)
        {
            if (pcm == null)
            {
                return 0f;
            }
            if (byteCount <= 0)
            {
                return 0f;
            }
            if (byteCount > pcm.Length)
            {
                byteCount = pcm.Length;
            }
            byteCount = byteCount & ~1;
            if (byteCount <= 0)
            {
                return 0f;
            }
            int samples = byteCount / 2;
            long sumSq = 0;
            for (int i = 0; i < byteCount; i += 2)
            {
                short s = (short)(pcm[i] | (pcm[i + 1] << 8));
                sumSq += (long)s * (long)s;
            }
            double rms = Math.Sqrt((double)sumSq / ((double)samples * (32768.0 * 32768.0)));
            if (rms > 1.0)
            {
                rms = 1.0;
            }
            if (rms < 0.0)
            {
                rms = 0.0;
            }
            return (float)rms;
        }

        public static float RmsFloat(float[] samples, int count)
        {
            if (samples == null || count <= 0)
            {
                return 0f;
            }
            if (count > samples.Length)
            {
                count = samples.Length;
            }
            double sum = 0.0;
            for (int i = 0; i < count; i++)
            {
                float s = samples[i];
                if (s - s == 0f)
                {
                    double v = (double)s;
                    sum += v * v;
                }
            }
            double rms = Math.Sqrt(sum / (double)count);
            if (rms > 1.0)
            {
                rms = 1.0;
            }
            if (rms < 0.0)
            {
                rms = 0.0;
            }
            return (float)rms;
        }

        public static float ToMeter(float rms)
        {
            if (float.IsNaN(rms))
            {
                return 0f;
            }
            if (rms <= 0f)
            {
                return 0f;
            }
            if (rms >= 1f)
            {
                return 1f;
            }
            if (rms <= 0.001f)
            {
                return 0f;
            }
            double db = 20.0 * Math.Log10((double)rms);
            if (db <= -60.0)
            {
                return 0f;
            }
            if (db >= 0.0)
            {
                return 1f;
            }
            return (float)((db + 60.0) / 60.0);
        }
    }
}
