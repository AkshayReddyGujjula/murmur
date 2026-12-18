using System;

namespace Murmur.App.Audio
{
    // Stateful streaming anti-aliasing resampler converting mono float32 PCM
    // from an arbitrary capture rate to 16 kHz mono signed 16-bit PCM.
    // Uses exact rational polyphase Kaiser-windowed sinc FIR filtering for all
    // standard rates (48 kHz, 44.1 kHz, 96 kHz, 32 kHz, 24 kHz, 22.05 kHz, etc.)
    // and a 256-phase linearly interpolated Kaiser-sinc fallback for unusual ratios.
    public sealed class PcmResampler
    {
        public const int DefaultOutputRate = 16000;

        private const double KaiserBeta = 6.5;       // ~67 dB stopband attenuation
        private const double CutoffRatio = 0.4375;   // 7.0 kHz cutoff for 16 kHz output (Nyquist 8 kHz)
        private const int BaseHalfLobes = 16;
        private const int MaxExactPhases = 512;
        private const int InterpPhases = 256;

        private sealed class CachedTable
        {
            public readonly int InputRate, OutputRate, HalfTaps, StepL, StepM;
            public readonly bool ExactPolyphase;
            public readonly float[][] PhaseTaps;
            public CachedTable(int inputRate, int outputRate, int halfTaps, int stepL, int stepM, bool exactPolyphase, float[][] phaseTaps)
            {
                InputRate = inputRate;
                OutputRate = outputRate;
                HalfTaps = halfTaps;
                StepL = stepL;
                StepM = stepM;
                ExactPolyphase = exactPolyphase;
                PhaseTaps = phaseTaps;
            }
        }

        private static readonly object TableCacheLock = new object();
        private static CachedTable cachedTable0;
        private static CachedTable cachedTable1;

        private readonly int inputRate;
        private readonly int outputRate;
        private readonly bool passthrough;
        private readonly bool exactPolyphase;
        private readonly int stepL;
        private readonly int stepM;
        private readonly int stepQuot;
        private readonly int stepRem;
        private readonly double stepDouble;
        private readonly int halfTaps;
        private readonly int tapsPerPhase;
        private readonly float[][] phaseTaps;

        private float[] history;
        private int historyCount;
        private int nextInputIndex;
        private int currentPhase;
        private double currentPos;

        public PcmResampler(int inputRate) : this(inputRate, DefaultOutputRate)
        {
        }

        public PcmResampler(int inputRate, int outputRate)
        {
            if (inputRate <= 0) throw new ArgumentOutOfRangeException("inputRate");
            if (outputRate <= 0) throw new ArgumentOutOfRangeException("outputRate");

            this.inputRate = inputRate;
            this.outputRate = outputRate;
            passthrough = inputRate == outputRate;

            if (passthrough)
            {
                return;
            }

            CachedTable table = GetOrBuildTable(inputRate, outputRate);
            halfTaps = table.HalfTaps;
            tapsPerPhase = 2 * halfTaps + 1;
            exactPolyphase = table.ExactPolyphase;
            phaseTaps = table.PhaseTaps;
            if (exactPolyphase)
            {
                stepL = table.StepL;
                stepM = table.StepM;
                stepQuot = stepM / stepL;
                stepRem = stepM % stepL;
            }
            else
            {
                stepDouble = (double)inputRate / (double)outputRate;
            }

            Reset();
        }

        private static CachedTable GetOrBuildTable(int inputRate, int outputRate)
        {
            lock (TableCacheLock)
            {
                if (cachedTable0 != null && cachedTable0.InputRate == inputRate && cachedTable0.OutputRate == outputRate)
                    return cachedTable0;
                if (cachedTable1 != null && cachedTable1.InputRate == inputRate && cachedTable1.OutputRate == outputRate)
                    return cachedTable1;
            }

            double scale = Math.Min(1.0, (double)outputRate / (double)inputRate);
            double cutoff = CutoffRatio * scale;
            int halfTaps = (int)Math.Ceiling((double)BaseHalfLobes / scale);
            if (halfTaps < 16) halfTaps = 16;
            if (halfTaps > 256) halfTaps = 256;

            int g = Gcd(inputRate, outputRate);
            int l = outputRate / g;
            int m = inputRate / g;

            CachedTable built;
            if (l <= MaxExactPhases)
            {
                built = new CachedTable(inputRate, outputRate, halfTaps, l, m, true, BuildPhaseTable(l, halfTaps, cutoff));
            }
            else
            {
                built = new CachedTable(inputRate, outputRate, halfTaps, 0, 0, false, BuildInterpolatedPhaseTable(InterpPhases, halfTaps, cutoff));
            }

            lock (TableCacheLock)
            {
                cachedTable1 = cachedTable0;
                cachedTable0 = built;
            }
            return built;
        }

        public int InputRate { get { return inputRate; } }
        public int OutputRate { get { return outputRate; } }
        public int HalfTaps { get { return halfTaps; } }

        public void Reset()
        {
            if (passthrough)
            {
                return;
            }
            int initialCap = Math.Max(tapsPerPhase * 4, 512);
            if (history == null || history.Length < initialCap)
            {
                history = new float[initialCap];
            }
            else
            {
                Array.Clear(history, 0, history.Length);
            }
            // Zero-pad the leading halfTaps so output sample 0 aligns with input sample 0.
            historyCount = halfTaps;
            nextInputIndex = halfTaps;
            currentPhase = 0;
            currentPos = (double)halfTaps;
        }

        public int MaxOutputSamples(int inputSamples)
        {
            if (inputSamples <= 0) return 0;
            if (passthrough) return inputSamples;
            long estimate = ((long)(inputSamples + historyCount + tapsPerPhase) * (long)outputRate) / (long)inputRate + 8L;
            return estimate > int.MaxValue ? int.MaxValue : (int)estimate;
        }

        public int Process(float[] input, int inputOffset, int inputCount, short[] output, int outputOffset)
        {
            if (input == null) throw new ArgumentNullException("input");
            if (output == null) throw new ArgumentNullException("output");
            if (inputOffset < 0 || inputCount < 0 || inputOffset + inputCount > input.Length)
            {
                throw new ArgumentOutOfRangeException("inputCount");
            }
            if (outputOffset < 0) throw new ArgumentOutOfRangeException("outputOffset");
            if (inputCount == 0) return 0;

            if (passthrough)
            {
                if (outputOffset + inputCount > output.Length)
                {
                    throw new ArgumentException("Output buffer is too small.", "output");
                }
                for (int i = 0; i < inputCount; i++)
                {
                    output[outputOffset + i] = FloatToInt16(input[inputOffset + i]);
                }
                return inputCount;
            }

            AppendHistory(input, inputOffset, inputCount);
            return DrainAvailable(output, outputOffset);
        }

        // Flushes the trailing filter delay (~halfTaps input samples) by feeding zeros.
        public int Flush(short[] output, int outputOffset)
        {
            if (output == null) throw new ArgumentNullException("output");
            if (outputOffset < 0) throw new ArgumentOutOfRangeException("outputOffset");
            if (passthrough) return 0;

            EnsureHistoryCapacity(historyCount + halfTaps);
            Array.Clear(history, historyCount, halfTaps);
            historyCount += halfTaps;
            return DrainAvailable(output, outputOffset);
        }

        public static short FloatToInt16(float sample)
        {
            if (sample > -1.0f && sample < 1.0f)
            {
                float scaled = sample * 32768.0f;
                if (scaled >= 32767.0f) return short.MaxValue;
                return (short)(scaled >= 0.0f ? scaled + 0.5f : scaled - 0.5f);
            }
            if (float.IsNaN(sample) || float.IsInfinity(sample)) return 0;
            return sample >= 1.0f ? short.MaxValue : short.MinValue;
        }

        private void AppendHistory(float[] input, int inputOffset, int inputCount)
        {
            EnsureHistoryCapacity(historyCount + inputCount);
            Array.Copy(input, inputOffset, history, historyCount, inputCount);
            historyCount += inputCount;
        }

        private void EnsureHistoryCapacity(int required)
        {
            if (history.Length >= required) return;
            int nextCap = history.Length * 2;
            while (nextCap < required) nextCap *= 2;
            float[] grown = new float[nextCap];
            Array.Copy(history, 0, grown, 0, historyCount);
            history = grown;
        }

        private int DrainAvailable(short[] output, int outputOffset)
        {
            int written = 0;
            float[] hist = history;
            int tapsLen = tapsPerPhase;
            int unrolledEnd = tapsLen - 3;

            if (exactPolyphase)
            {
                int limit = historyCount - halfTaps;
                int nextIdx = nextInputIndex;
                int hTaps = halfTaps;

                if (stepL == 1)
                {
                    if (nextIdx < limit)
                    {
                        int outCount = (limit - nextIdx + stepM - 1) / stepM;
                        if (outputOffset + outCount > output.Length)
                        {
                            throw new ArgumentException("Output buffer is too small.", "output");
                        }
                        float[] taps = phaseTaps[0];
                        int step = stepM;
                        int outIdx = outputOffset;
                        while (nextIdx < limit)
                        {
                            int start = nextIdx - hTaps;
                            float a0 = 0f, a1 = 0f, a2 = 0f, a3 = 0f;
                            int j = 0;
                            for (; j < unrolledEnd; j += 4)
                            {
                                int hs = start + j;
                                a0 += hist[hs] * taps[j];
                                a1 += hist[hs + 1] * taps[j + 1];
                                a2 += hist[hs + 2] * taps[j + 2];
                                a3 += hist[hs + 3] * taps[j + 3];
                            }
                            float acc = (a0 + a1) + (a2 + a3);
                            for (; j < tapsLen; j++)
                            {
                                acc += hist[start + j] * taps[j];
                            }
                            output[outIdx++] = FloatToInt16(acc);
                            nextIdx += step;
                        }
                        written = outIdx - outputOffset;
                    }
                }
                else
                {
                    int phase = currentPhase;
                    int sL = stepL;
                    int sQ = stepQuot;
                    int sR = stepRem;
                    int outLen = output.Length;
                    int outIdx = outputOffset;
                    while (nextIdx < limit)
                    {
                        if (outIdx >= outLen)
                        {
                            throw new ArgumentException("Output buffer is too small.", "output");
                        }
                        float[] taps = phaseTaps[phase];
                        int start = nextIdx - hTaps;
                        float a0 = 0f, a1 = 0f, a2 = 0f, a3 = 0f;
                        int j = 0;
                        for (; j < unrolledEnd; j += 4)
                        {
                            int hs = start + j;
                            a0 += hist[hs] * taps[j];
                            a1 += hist[hs + 1] * taps[j + 1];
                            a2 += hist[hs + 2] * taps[j + 2];
                            a3 += hist[hs + 3] * taps[j + 3];
                        }
                        float acc = (a0 + a1) + (a2 + a3);
                        for (; j < tapsLen; j++)
                        {
                            acc += hist[start + j] * taps[j];
                        }
                        output[outIdx++] = FloatToInt16(acc);

                        nextIdx += sQ;
                        phase += sR;
                        if (phase >= sL)
                        {
                            phase -= sL;
                            nextIdx++;
                        }
                    }
                    currentPhase = phase;
                    written = outIdx - outputOffset;
                }

                nextInputIndex = nextIdx;
                int drop = nextIdx - hTaps;
                if (drop > 0)
                {
                    int remaining = historyCount - drop;
                    if (remaining > 0)
                    {
                        Array.Copy(hist, drop, hist, 0, remaining);
                    }
                    else
                    {
                        remaining = 0;
                    }
                    historyCount = remaining;
                    nextInputIndex = nextIdx - drop;
                }
                return written;
            }

            int maxIndex = historyCount - halfTaps - 1;
            while (true)
            {
                int idx = (int)Math.Floor(currentPos);
                if (idx > maxIndex) break;
                if (outputOffset + written >= output.Length)
                {
                    throw new ArgumentException("Output buffer is too small.", "output");
                }
                double frac = currentPos - (double)idx;
                double scaledPhase = frac * (double)InterpPhases;
                int p0 = (int)Math.Floor(scaledPhase);
                if (p0 >= InterpPhases) p0 = InterpPhases - 1;
                double alpha = scaledPhase - (double)p0;
                float[] t0 = phaseTaps[p0];
                float[] t1 = phaseTaps[p0 + 1];
                int start = idx - halfTaps;
                float acc0 = 0f;
                float acc1 = 0f;
                for (int j = 0; j < tapsLen; j++)
                {
                    float x = hist[start + j];
                    acc0 += x * t0[j];
                    acc1 += x * t1[j];
                }
                double value = (double)acc0 + ((double)acc1 - (double)acc0) * alpha;
                output[outputOffset + written] = FloatToInt16((float)value);
                written++;
                currentPos += stepDouble;
            }

            int dropPos = (int)Math.Floor(currentPos) - halfTaps;
            if (dropPos > 0)
            {
                int remaining = historyCount - dropPos;
                if (remaining > 0)
                {
                    Array.Copy(hist, dropPos, hist, 0, remaining);
                }
                else
                {
                    remaining = 0;
                }
                historyCount = remaining;
                currentPos -= (double)dropPos;
            }
            return written;
        }

        private static float[][] BuildPhaseTable(int phases, int halfTaps, double cutoff)
        {
            float[][] table = new float[phases][];
            double invI0Beta = 1.0 / BesselI0(KaiserBeta);
            double radius = (double)halfTaps + 0.5;
            int len = 2 * halfTaps + 1;

            for (int p = 0; p < phases; p++)
            {
                double frac = (double)p / (double)phases;
                table[p] = BuildSinglePhase(len, halfTaps, frac, cutoff, radius, invI0Beta);
            }
            return table;
        }

        private static float[][] BuildInterpolatedPhaseTable(int phases, int halfTaps, double cutoff)
        {
            float[][] table = new float[phases + 1][];
            double invI0Beta = 1.0 / BesselI0(KaiserBeta);
            double radius = (double)halfTaps + 0.5;
            int len = 2 * halfTaps + 1;

            for (int p = 0; p <= phases; p++)
            {
                double frac = (double)p / (double)phases;
                table[p] = BuildSinglePhase(len, halfTaps, frac, cutoff, radius, invI0Beta);
            }
            return table;
        }

        private static float[] BuildSinglePhase(int len, int halfTaps, double frac, double cutoff, double radius, double invI0Beta)
        {
            double[] raw = new double[len];
            double sum = 0.0;
            for (int j = 0; j < len; j++)
            {
                double d = (double)(j - halfTaps) - frac;
                double u = d / radius;
                double w = 0.0;
                if (Math.Abs(u) < 1.0)
                {
                    w = BesselI0(KaiserBeta * Math.Sqrt(1.0 - u * u)) * invI0Beta;
                }
                double s = Sinc(2.0 * cutoff * d);
                double v = w * s;
                raw[j] = v;
                sum += v;
            }
            float[] taps = new float[len];
            double norm = sum != 0.0 ? 1.0 / sum : 1.0;
            for (int j = 0; j < len; j++)
            {
                taps[j] = (float)(raw[j] * norm);
            }
            return taps;
        }

        private static double Sinc(double x)
        {
            if (Math.Abs(x) < 1e-12) return 1.0;
            double pix = Math.PI * x;
            return Math.Sin(pix) / pix;
        }

        private static double BesselI0(double x)
        {
            double sum = 1.0;
            double term = 1.0;
            double halfX = x * 0.5;
            double halfX2 = halfX * halfX;
            for (int k = 1; k <= 30; k++)
            {
                term *= halfX2 / ((double)k * (double)k);
                sum += term;
                if (term < 1e-15 * sum) break;
            }
            return sum;
        }

        private static int Gcd(int a, int b)
        {
            while (b != 0)
            {
                int t = a % b;
                a = b;
                b = t;
            }
            return a;
        }
    }
}
