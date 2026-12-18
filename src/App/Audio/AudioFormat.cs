using System;
using System.Runtime.InteropServices;

namespace Murmur.App.Audio
{
    public enum AudioSampleEncoding
    {
        Unknown = 0,
        Pcm = 1,
        IeeeFloat = 3
    }

    public sealed class AudioFormat
    {
        public const ushort FormatTagPcm = 0x0001;
        public const ushort FormatTagIeeeFloat = 0x0003;
        public const ushort FormatTagExtensible = 0xFFFE;

        public static readonly Guid SubtypePcm = new Guid("00000001-0000-0010-8000-00AA00389B71");
        public static readonly Guid SubtypeIeeeFloat = new Guid("00000003-0000-0010-8000-00AA00389B71");

        public readonly AudioSampleEncoding Encoding;
        public readonly int SampleRate;
        public readonly int Channels;
        public readonly int BitsPerSample;
        public readonly int ValidBitsPerSample;
        public readonly int BlockAlign;
        public readonly bool IsExtensible;

        public AudioFormat(
            AudioSampleEncoding encoding,
            int sampleRate,
            int channels,
            int bitsPerSample,
            int validBitsPerSample,
            int blockAlign,
            bool isExtensible)
        {
            Encoding = encoding;
            SampleRate = sampleRate;
            Channels = channels;
            BitsPerSample = bitsPerSample;
            ValidBitsPerSample = validBitsPerSample;
            BlockAlign = blockAlign;
            IsExtensible = isExtensible;
        }

        public static bool TryParse(IntPtr waveFormatPtr, out AudioFormat format, out string error)
        {
            format = null;
            if (waveFormatPtr == IntPtr.Zero)
            {
                error = "Audio format pointer was null.";
                return false;
            }
            ushort cbSize = (ushort)Marshal.ReadInt16(waveFormatPtr, 16);
            int totalBytes = 18 + (int)cbSize;
            if (totalBytes > 1042)
            {
                totalBytes = 1042;
            }
            byte[] blob = new byte[totalBytes];
            Marshal.Copy(waveFormatPtr, blob, 0, totalBytes);
            return TryParse(blob, out format, out error);
        }

        public static bool TryParse(byte[] blob, out AudioFormat format, out string error)
        {
            format = null;
            error = null;
            if (blob == null || blob.Length < 18)
            {
                error = "WAVEFORMATEX buffer is too short.";
                return false;
            }

            ushort tag = ReadUInt16(blob, 0);
            int channels = (int)ReadUInt16(blob, 2);
            uint rawRate = ReadUInt32(blob, 4);
            int blockAlign = (int)ReadUInt16(blob, 12);
            int bitsPerSample = (int)ReadUInt16(blob, 14);
            int cbSize = (int)ReadUInt16(blob, 16);

            AudioSampleEncoding encoding;
            int validBits = bitsPerSample;
            bool isExtensible = false;

            if (tag == FormatTagPcm)
            {
                encoding = AudioSampleEncoding.Pcm;
            }
            else if (tag == FormatTagIeeeFloat)
            {
                encoding = AudioSampleEncoding.IeeeFloat;
            }
            else if (tag == FormatTagExtensible)
            {
                if (cbSize < 22 || blob.Length < 40)
                {
                    error = "WAVEFORMATEXTENSIBLE buffer is too short.";
                    return false;
                }
                isExtensible = true;
                int rawValid = (int)ReadUInt16(blob, 18);
                validBits = rawValid == 0 ? bitsPerSample : rawValid;

                byte[] guidBytes = new byte[16];
                Buffer.BlockCopy(blob, 24, guidBytes, 0, 16);
                Guid subFormat = new Guid(guidBytes);
                if (subFormat == SubtypePcm)
                {
                    encoding = AudioSampleEncoding.Pcm;
                }
                else if (subFormat == SubtypeIeeeFloat)
                {
                    encoding = AudioSampleEncoding.IeeeFloat;
                }
                else
                {
                    error = "Unsupported WAVEFORMATEXTENSIBLE subformat (" + subFormat.ToString() + ").";
                    return false;
                }
            }
            else
            {
                error = "Unsupported audio format tag (0x" + tag.ToString("X4") + ").";
                return false;
            }

            if (channels < 1 || channels > 64)
            {
                error = "Unsupported channel count (" + channels + ").";
                return false;
            }
            if (rawRate < 8000u || rawRate > 384000u)
            {
                error = "Unsupported sample rate (" + rawRate + " Hz).";
                return false;
            }

            if (encoding == AudioSampleEncoding.IeeeFloat)
            {
                if (bitsPerSample != 32 && bitsPerSample != 64)
                {
                    error = "Unsupported IEEE float bit depth (" + bitsPerSample + ").";
                    return false;
                }
                if (validBits != bitsPerSample)
                {
                    error = "Unsupported IEEE float valid bit depth (" + validBits + ").";
                    return false;
                }
            }
            else
            {
                if (bitsPerSample != 8 && bitsPerSample != 16 && bitsPerSample != 24 && bitsPerSample != 32)
                {
                    error = "Unsupported PCM bit depth (" + bitsPerSample + ").";
                    return false;
                }
                if (validBits < 8 || validBits > bitsPerSample)
                {
                    error = "Invalid PCM valid bit depth (" + validBits + " of " + bitsPerSample + ").";
                    return false;
                }
            }

            int bytesPerSample = bitsPerSample / 8;
            int minBlockAlign = channels * bytesPerSample;
            if (blockAlign < minBlockAlign)
            {
                error = "Invalid block align (" + blockAlign + ", expected at least " + minBlockAlign + ").";
                return false;
            }

            format = new AudioFormat(encoding, (int)rawRate, channels, bitsPerSample, validBits, blockAlign, isExtensible);
            return true;
        }

        public override string ToString()
        {
            string kind = Encoding == AudioSampleEncoding.IeeeFloat ? "float" : "pcm";
            string bits = ValidBitsPerSample != BitsPerSample
                ? ValidBitsPerSample + "-in-" + BitsPerSample + "bit"
                : BitsPerSample + "bit";
            return SampleRate + " Hz, " + Channels + " ch, " + kind + " " + bits + (IsExtensible ? " (extensible)" : "");
        }

        private static ushort ReadUInt16(byte[] blob, int offset)
        {
            return (ushort)(blob[offset] | (blob[offset + 1] << 8));
        }

        private static uint ReadUInt32(byte[] blob, int offset)
        {
            return (uint)blob[offset]
                | ((uint)blob[offset + 1] << 8)
                | ((uint)blob[offset + 2] << 16)
                | ((uint)blob[offset + 3] << 24);
        }
    }

    public static class PcmConverter
    {
        private const int MaxScratchFloats = 16384; // 64 KB, stays below LOH

        [ThreadStatic]
        private static float[] threadFloatScratch;

        [ThreadStatic]
        private static double[] threadSmartStats;

        [ThreadStatic]
        private static float[] threadSmartScratch;

        // Decodes interleaved PCM/float frames and averages all channels into mono floats in [-1, 1].
        public static int DecodeAndDownmixToMono(AudioFormat format, byte[] raw, int byteCount, float[] monoOut, int maxFrames)
        {
            double sumSquares;
            return DecodeAndDownmixToMono(format, raw, byteCount, monoOut, maxFrames, out sumSquares);
        }

        // Same as DecodeAndDownmixToMono but also accumulates the sum of squares of the decoded
        // mono samples during the same pass so level metering avoids a second scan.
        public static int DecodeAndDownmixToMono(AudioFormat format, byte[] raw, int byteCount, float[] monoOut, int maxFrames, out double sumSquares)
        {
            sumSquares = 0.0;
            if (format == null || raw == null || monoOut == null || byteCount <= 0 || maxFrames <= 0)
            {
                return 0;
            }
            if (byteCount > raw.Length)
            {
                byteCount = raw.Length;
            }
            int blockAlign = format.BlockAlign;
            int frames = byteCount / blockAlign;
            if (frames > maxFrames)
            {
                frames = maxFrames;
            }
            if (frames > monoOut.Length)
            {
                frames = monoOut.Length;
            }
            if (frames <= 0)
            {
                return 0;
            }

            int channels = format.Channels;
            double invChannels = 1.0 / (double)channels;
            double sumSq = 0.0;

            if (format.Encoding == AudioSampleEncoding.IeeeFloat)
            {
                if (format.BitsPerSample == 32)
                {
                    if (channels == 1 && blockAlign == 4)
                    {
                        Buffer.BlockCopy(raw, 0, monoOut, 0, frames * 4);
                        for (int f = 0; f < frames; f++)
                        {
                            float sample = monoOut[f];
                            if (!(sample - sample == 0f))
                            {
                                sample = 0f;
                                monoOut[f] = 0f;
                            }
                            double v = (double)sample;
                            sumSq += v * v;
                        }
                        sumSquares = sumSq;
                        return frames;
                    }
                    if (channels == 2 && blockAlign == 8)
                    {
                        int totalFloats = frames * 2;
                        if (totalFloats <= MaxScratchFloats)
                        {
                            float[] scratch = EnsureFloatScratch(totalFloats);
                            Buffer.BlockCopy(raw, 0, scratch, 0, frames * 8);
                            for (int f = 0, s = 0; f < frames; f++, s += 2)
                            {
                                float a = scratch[s];
                                float b = scratch[s + 1];
                                double sum = 0.0;
                                if (a - a == 0f) sum += (double)a;
                                if (b - b == 0f) sum += (double)b;
                                float mono = (float)(sum * 0.5);
                                monoOut[f] = mono;
                                double v = (double)mono;
                                sumSq += v * v;
                            }
                            sumSquares = sumSq;
                            return frames;
                        }
                    }
                    if (channels == 4 && blockAlign == 16)
                    {
                        int totalFloats = frames * 4;
                        if (totalFloats <= MaxScratchFloats)
                        {
                            float[] scratch = EnsureFloatScratch(totalFloats);
                            Buffer.BlockCopy(raw, 0, scratch, 0, frames * 16);
                            for (int f = 0, s = 0; f < frames; f++, s += 4)
                            {
                                float a = scratch[s];
                                float b = scratch[s + 1];
                                float c = scratch[s + 2];
                                float d = scratch[s + 3];
                                double sum = 0.0;
                                if (a - a == 0f) sum += (double)a;
                                if (b - b == 0f) sum += (double)b;
                                if (c - c == 0f) sum += (double)c;
                                if (d - d == 0f) sum += (double)d;
                                float mono = (float)(sum * 0.25);
                                monoOut[f] = mono;
                                double v = (double)mono;
                                sumSq += v * v;
                            }
                            sumSquares = sumSq;
                            return frames;
                        }
                    }

                    for (int f = 0; f < frames; f++)
                    {
                        int baseOffset = f * blockAlign;
                        double sum = 0.0;
                        for (int c = 0; c < channels; c++)
                        {
                            float sample = BitConverter.ToSingle(raw, baseOffset + c * 4);
                            if (sample - sample == 0f)
                            {
                                sum += (double)sample;
                            }
                        }
                        float mono = (float)(sum * invChannels);
                        monoOut[f] = mono;
                        double v = (double)mono;
                        sumSq += v * v;
                    }
                    sumSquares = sumSq;
                    return frames;
                }

                for (int f = 0; f < frames; f++)
                {
                    int baseOffset = f * blockAlign;
                    double sum = 0.0;
                    for (int c = 0; c < channels; c++)
                    {
                        double sample = BitConverter.ToDouble(raw, baseOffset + c * 8);
                        if (sample - sample == 0.0)
                        {
                            sum += sample;
                        }
                    }
                    float mono = (float)(sum * invChannels);
                    monoOut[f] = mono;
                    double v = (double)mono;
                    sumSq += v * v;
                }
                sumSquares = sumSq;
                return frames;
            }

            if (format.BitsPerSample == 16)
            {
                double scale = invChannels * (1.0 / 32768.0);
                if (channels == 1 && blockAlign == 2)
                {
                    for (int f = 0, o = 0; f < frames; f++, o += 2)
                    {
                        short s = (short)(raw[o] | (raw[o + 1] << 8));
                        float mono = (float)((double)s * (1.0 / 32768.0));
                        monoOut[f] = mono;
                        double v = (double)mono;
                        sumSq += v * v;
                    }
                    sumSquares = sumSq;
                    return frames;
                }
                if (channels == 2 && blockAlign == 4)
                {
                    for (int f = 0, o = 0; f < frames; f++, o += 4)
                    {
                        short s0 = (short)(raw[o] | (raw[o + 1] << 8));
                        short s1 = (short)(raw[o + 2] | (raw[o + 3] << 8));
                        float mono = (float)((double)(s0 + s1) * scale);
                        monoOut[f] = mono;
                        double v = (double)mono;
                        sumSq += v * v;
                    }
                    sumSquares = sumSq;
                    return frames;
                }
                for (int f = 0; f < frames; f++)
                {
                    int baseOffset = f * blockAlign;
                    long sum = 0;
                    for (int c = 0; c < channels; c++)
                    {
                        int o = baseOffset + c * 2;
                        sum += (short)(raw[o] | (raw[o + 1] << 8));
                    }
                    float mono = (float)((double)sum * scale);
                    monoOut[f] = mono;
                    double v = (double)mono;
                    sumSq += v * v;
                }
                sumSquares = sumSq;
                return frames;
            }

            if (format.BitsPerSample == 24)
            {
                double scale = invChannels * (1.0 / 8388608.0);
                for (int f = 0; f < frames; f++)
                {
                    int baseOffset = f * blockAlign;
                    long sum = 0;
                    for (int c = 0; c < channels; c++)
                    {
                        int o = baseOffset + c * 3;
                        sum += (int)raw[o] | ((int)raw[o + 1] << 8) | ((int)(sbyte)raw[o + 2] << 16);
                    }
                    float mono = (float)((double)sum * scale);
                    monoOut[f] = mono;
                    double v = (double)mono;
                    sumSq += v * v;
                }
                sumSquares = sumSq;
                return frames;
            }

            if (format.BitsPerSample == 32)
            {
                double scale = invChannels * (1.0 / 2147483648.0);
                uint mask = format.ValidBitsPerSample < 32
                    ? (~0u << (32 - format.ValidBitsPerSample))
                    : 0xFFFFFFFFu;
                for (int f = 0; f < frames; f++)
                {
                    int baseOffset = f * blockAlign;
                    double sum = 0.0;
                    for (int c = 0; c < channels; c++)
                    {
                        int o = baseOffset + c * 4;
                        uint rawBits = (uint)raw[o]
                            | ((uint)raw[o + 1] << 8)
                            | ((uint)raw[o + 2] << 16)
                            | ((uint)raw[o + 3] << 24);
                        int s = unchecked((int)(rawBits & mask));
                        sum += (double)s;
                    }
                    float mono = (float)(sum * scale);
                    monoOut[f] = mono;
                    double v = (double)mono;
                    sumSq += v * v;
                }
                sumSquares = sumSq;
                return frames;
            }

            // 8-bit unsigned PCM
            int bytesPerSample = format.BitsPerSample / 8;
            double scale8 = invChannels * (1.0 / 128.0);
            for (int f = 0; f < frames; f++)
            {
                int baseOffset = f * blockAlign;
                int sum = 0;
                for (int c = 0; c < channels; c++)
                {
                    sum += (int)raw[baseOffset + c * bytesPerSample] - 128;
                }
                float mono = (float)((double)sum * scale8);
                monoOut[f] = mono;
                double v = (double)mono;
                sumSq += v * v;
            }
            sumSquares = sumSq;
            return frames;
        }

        // Stateless smart downmix for float32 stereo/quad capture. It rejects dead,
        // DC-stuck and clipped channels, scores remaining channels by their local
        // SNR excess above each channel's minimum block RMS (so a lower-level
        // intermittent speech channel beats a loud steady fan channel), falls back
        // to energy weighting when no channel shows modulation above its floor, and
        // polarity-aligns phase-inverted channels so mono-on-one-channel and
        // out-of-phase inputs keep full speech level instead of losing 6 dB or
        // cancelling.
        public static int DecodeAndDownmixSmart(AudioFormat format, byte[] raw, int byteCount, float[] monoOut, int maxFrames)
        {
            double sumSquares;
            return DecodeAndDownmixSmart(format, raw, byteCount, monoOut, maxFrames, out sumSquares);
        }

        public static int DecodeAndDownmixSmart(AudioFormat format, byte[] raw, int byteCount, float[] monoOut, int maxFrames, out double sumSquares)
        {
            sumSquares = 0.0;
            if (format == null || raw == null || monoOut == null || byteCount <= 0 || maxFrames <= 0)
            {
                return 0;
            }
            if (byteCount > raw.Length)
            {
                byteCount = raw.Length;
            }
            int blockAlign = format.BlockAlign;
            int frames = byteCount / blockAlign;
            if (frames > maxFrames)
            {
                frames = maxFrames;
            }
            if (frames > monoOut.Length)
            {
                frames = monoOut.Length;
            }
            if (frames <= 0)
            {
                return 0;
            }

            int channels = format.Channels;
            if (format.Encoding == AudioSampleEncoding.IeeeFloat && format.BitsPerSample == 32
                && ((channels == 2 && blockAlign == 8) || (channels == 4 && blockAlign == 16)))
            {
                return DecodeAndDownmixSmartFloat(format, raw, monoOut, frames, out sumSquares);
            }

            return DecodeAndDownmixToMono(format, raw, byteCount, monoOut, maxFrames, out sumSquares);
        }

        private static int DecodeAndDownmixSmartFloat(AudioFormat format, byte[] raw, float[] monoOut, int frames, out double sumSquares)
        {
            int channels = format.Channels;
            int blockAlign = format.BlockAlign;
            int totalFloats = frames * channels;
            float[] scratch = EnsureSmartScratch(totalFloats);
            double[] stats = EnsureSmartStats();

            // Layout:
            // 0..3   energy, 4..7 mean sum, 8..11 clip count, 12..15 min block RMS,
            // 16..19 max block RMS, 20..23 block count, 24..27 block sum of squares,
            // 28..31 SNR score, 32..35 mixing weight, 36..39 correlation,
            // 40..43 polarity sign, 44..47 rejected flag.
            for (int i = 0; i < 56; i++)
            {
                stats[i] = 0.0;
            }

            int blockFrames = format.SampleRate / 100;
            if (blockFrames < 1)
            {
                blockFrames = 1;
            }
            if (blockFrames > frames)
            {
                blockFrames = frames;
            }
            int blockPos = 0;

            for (int f = 0, baseOffset = 0, sb = 0; f < frames; f++, baseOffset += blockAlign, sb += channels)
            {
                for (int c = 0; c < channels; c++)
                {
                    float sample = BitConverter.ToSingle(raw, baseOffset + c * 4);
                    if (sample - sample != 0f)
                    {
                        sample = 0f;
                    }
                    scratch[sb + c] = sample;
                    double v = (double)sample;
                    double sq = v * v;
                    stats[c] += sq;
                    stats[4 + c] += v;
                    stats[24 + c] += sq;
                    float abs = sample < 0f ? -sample : sample;
                    if ((double)abs >= 0.99)
                    {
                        stats[8 + c] += 1.0;
                    }
                }

                blockPos++;
                if (blockPos == blockFrames)
                {
                    for (int c = 0; c < channels; c++)
                    {
                        double blockRms = Math.Sqrt(stats[24 + c] / (double)blockPos);
                        if (stats[20 + c] <= 0.0)
                        {
                            stats[12 + c] = blockRms;
                            stats[16 + c] = blockRms;
                        }
                        else
                        {
                            if (blockRms < stats[12 + c]) stats[12 + c] = blockRms;
                            if (blockRms > stats[16 + c]) stats[16 + c] = blockRms;
                        }
                        stats[20 + c] += 1.0;
                        stats[24 + c] = 0.0;
                    }
                    blockPos = 0;
                }
            }

            double invFrames = 1.0 / (double)frames;
            bool anyExcess = false;
            for (int c = 0; c < channels; c++)
            {
                double mean = stats[4 + c] * invFrames;
                double meanSq = stats[c] * invFrames;
                double variance = meanSq - mean * mean;
                if (variance < 0.0)
                {
                    variance = 0.0;
                }
                double r = Math.Sqrt(meanSq);
                double ac = Math.Sqrt(variance);

                bool rejected = stats[c] <= 1e-12 || ac <= 1e-5;
                if (!rejected && Math.Abs(mean) > 0.005 && ac < Math.Abs(mean) * 0.25)
                {
                    rejected = true;
                }
                if (!rejected && stats[8 + c] >= 2.0 && stats[8 + c] * 50.0 > (double)frames)
                {
                    rejected = true;
                }
                stats[44 + c] = rejected ? 1.0 : 0.0;
                if (rejected)
                {
                    continue;
                }

                double localFloor = stats[12 + c];
                if (stats[20 + c] <= 1.0)
                {
                    // A single block gives no modulation information.
                    localFloor = r;
                }
                double excess = r - localFloor;
                if (excess > 1e-4 && r > localFloor * 1.25)
                {
                    stats[28 + c] = excess;
                    anyExcess = true;
                }
            }

            if (anyExcess)
            {
                double sumScore = 0.0;
                for (int c = 0; c < channels; c++)
                {
                    if (stats[28 + c] > 0.0)
                    {
                        sumScore += stats[28 + c];
                    }
                }
                double invScore = 1.0 / sumScore;
                for (int c = 0; c < channels; c++)
                {
                    stats[32 + c] = stats[44 + c] > 0.5 ? 0.0 : stats[28 + c] * invScore;
                }
            }
            else
            {
                // No channel shows SNR modulation above its local floor: fall back to
                // energy weighting while ignoring <1% dead channels.
                double maxEnergy = 0.0;
                for (int c = 0; c < channels; c++)
                {
                    if (stats[44 + c] <= 0.5 && stats[c] > maxEnergy)
                    {
                        maxEnergy = stats[c];
                    }
                }
                if (!(maxEnergy > 0.0))
                {
                    Array.Clear(monoOut, 0, frames);
                    sumSquares = 0.0;
                    return frames;
                }
                double activeThreshold = maxEnergy * 0.01;
                double sumEnergy = 0.0;
                for (int c = 0; c < channels; c++)
                {
                    if (stats[44 + c] <= 0.5 && stats[c] >= activeThreshold)
                    {
                        stats[32 + c] = stats[c];
                        sumEnergy += stats[c];
                    }
                }
                if (!(sumEnergy > 0.0))
                {
                    Array.Clear(monoOut, 0, frames);
                    sumSquares = 0.0;
                    return frames;
                }
                double invEnergy = 1.0 / sumEnergy;
                for (int c = 0; c < channels; c++)
                {
                    stats[32 + c] *= invEnergy;
                }
            }

            int refC = -1;
            double bestWeight = 0.0;
            for (int c = 0; c < channels; c++)
            {
                if (stats[32 + c] > bestWeight + 1e-12)
                {
                    bestWeight = stats[32 + c];
                    refC = c;
                }
            }
            if (refC < 0)
            {
                Array.Clear(monoOut, 0, frames);
                sumSquares = 0.0;
                return frames;
            }

            for (int c = 0; c < channels; c++)
            {
                if (c == refC)
                {
                    stats[40 + c] = 1.0;
                }
                else if (stats[32 + c] > 0.0)
                {
                    stats[36 + c] = 0.0;
                    stats[40 + c] = 1.0;
                }
            }

            for (int f = 0, sb = 0; f < frames; f++, sb += channels)
            {
                double refSample = (double)scratch[sb + refC];
                if (refSample == 0.0)
                {
                    continue;
                }
                for (int c = 0; c < channels; c++)
                {
                    if (c == refC || stats[32 + c] <= 0.0)
                    {
                        continue;
                    }
                    stats[36 + c] += (double)scratch[sb + c] * refSample;
                }
            }

            for (int c = 0; c < channels; c++)
            {
                if (c == refC || stats[32 + c] <= 0.0)
                {
                    continue;
                }
                stats[40 + c] = stats[36 + c] < 0.0 ? -1.0 : 1.0;
            }

            double sumSq = 0.0;
            for (int f = 0, sb = 0; f < frames; f++, sb += channels)
            {
                double sum = 0.0;
                for (int c = 0; c < channels; c++)
                {
                    double weight = stats[32 + c];
                    if (weight == 0.0)
                    {
                        continue;
                    }
                    double sample = (double)scratch[sb + c];
                    if (sample == 0.0)
                    {
                        continue;
                    }
                    sum += (stats[40 + c] < 0.0 ? -weight : weight) * sample;
                }
                float mono = (float)sum;
                monoOut[f] = mono;
                double v = (double)mono;
                sumSq += v * v;
            }
            sumSquares = sumSq;
            return frames;
        }

        private static double[] EnsureSmartStats()
        {
            double[] stats = threadSmartStats;
            if (stats == null || stats.Length < 64)
            {
                stats = new double[64];
                threadSmartStats = stats;
            }
            return stats;
        }

        private static float[] EnsureSmartScratch(int totalFloats)
        {
            float[] scratch = threadSmartScratch;
            if (scratch == null || scratch.Length < totalFloats)
            {
                int cap = totalFloats < 2048 ? 2048 : totalFloats;
                if (cap < 4096) cap = 4096;
                scratch = new float[cap];
                threadSmartScratch = scratch;
            }
            return scratch;
        }

        private static float[] EnsureFloatScratch(int totalFloats)
        {
            float[] scratch = threadFloatScratch;
            if (scratch == null || scratch.Length < totalFloats)
            {
                int cap = totalFloats < 2048 ? 2048 : totalFloats;
                if (cap > MaxScratchFloats) cap = MaxScratchFloats;
                scratch = new float[cap];
                threadFloatScratch = scratch;
            }
            return scratch;
        }
    }
}
