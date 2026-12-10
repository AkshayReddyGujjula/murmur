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

        // Decodes interleaved PCM/float frames and averages all channels into mono floats in [-1, 1].
        public static int DecodeAndDownmixToMono(AudioFormat format, byte[] raw, int byteCount, float[] monoOut, int maxFrames)
        {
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
                            if (!(sample - sample == 0f)) monoOut[f] = 0f;
                        }
                        return frames;
                    }
                    if (channels == 2 && blockAlign == 8)
                    {
                        int totalFloats = frames * 2;
                        if (totalFloats <= MaxScratchFloats)
                        {
                            float[] scratch = threadFloatScratch;
                            if (scratch == null || scratch.Length < totalFloats)
                            {
                                int cap = totalFloats < 2048 ? 2048 : totalFloats;
                                if (cap > MaxScratchFloats) cap = MaxScratchFloats;
                                scratch = new float[cap];
                                threadFloatScratch = scratch;
                            }
                            Buffer.BlockCopy(raw, 0, scratch, 0, frames * 8);
                            for (int f = 0, s = 0; f < frames; f++, s += 2)
                            {
                                float a = scratch[s];
                                float b = scratch[s + 1];
                                double sum = 0.0;
                                if (a - a == 0f) sum += (double)a;
                                if (b - b == 0f) sum += (double)b;
                                monoOut[f] = (float)(sum * 0.5);
                            }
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
                        monoOut[f] = (float)(sum * invChannels);
                    }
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
                    monoOut[f] = (float)(sum * invChannels);
                }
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
                        monoOut[f] = (float)((double)s * (1.0 / 32768.0));
                    }
                    return frames;
                }
                if (channels == 2 && blockAlign == 4)
                {
                    for (int f = 0, o = 0; f < frames; f++, o += 4)
                    {
                        short s0 = (short)(raw[o] | (raw[o + 1] << 8));
                        short s1 = (short)(raw[o + 2] | (raw[o + 3] << 8));
                        monoOut[f] = (float)((double)(s0 + s1) * scale);
                    }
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
                    monoOut[f] = (float)((double)sum * scale);
                }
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
                    monoOut[f] = (float)((double)sum * scale);
                }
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
                    monoOut[f] = (float)(sum * scale);
                }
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
                monoOut[f] = (float)((double)sum * scale8);
            }
            return frames;
        }
    }
}
