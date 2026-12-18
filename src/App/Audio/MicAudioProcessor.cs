using System;

namespace Murmur.App.Audio
{
    // Pure, stateful, allocation-free per-frame DSP stage that runs on mono float32
    // audio at the capture rate (before resampling). It removes DC/rumble with a
    // 75 Hz 2nd-order Butterworth high-pass biquad, lifts only whisper-quiet speech
    // with a speech-gated AGC (normal speech stays at unity gain), and protects
    // against clipping with a soft-knee limiter.
    //
    // Once warmed, ProcessInPlace performs no heap allocations. Reset() clears all
    // state for a new take without reallocating anything.
    public sealed class MicAudioProcessor
    {
        public const float HighPassCutoffHz = 75.0f;
        public const float TargetSpeechRms = 0.014f;     // ~-37 dBFS; normal & soft speech stay untouched at unity gain
        public const float MinSpeechRms = 0.004f;        // ~-48 dBFS; below this is silence/noise
        public const float MinNoiseFloor = 0.0015f;      // ~-56 dBFS; floor clamp so digital-zero gaps never collapse tracking
        public const float MinGain = 1.0f;
        public const float MaxGain = 2.5f;               // +8 dB max whisper lift; preserves room-noise headroom
        public const float NoiseFloorSpeechRatio = 2.5f; // require clear SNR above tracked noise floor
        public const float NoiseFloorFallSeconds = 0.050f; // fast downward tracking
        public const float NoiseFloorRiseSeconds = 12.0f;  // very slow upward tracking
        public const float AttackSeconds = 0.150f;       // quiet speech lift / noise decay
        public const float ReleaseSeconds = 0.600f;      // loud speech gain settling
        public const float LimiterThreshold = 0.88f;     // soft knee starts here
        public const float LimiterCeiling = 0.975f;      // asymptote safely below 0.98
        public const float ClippingThreshold = 0.99f;    // raw pre-AGC full-scale threshold

        private readonly int sampleRate;
        private readonly int blockSamples;

        // Normalized biquad coefficients (2nd-order Butterworth high-pass).
        private readonly double b0;
        private readonly double b1;
        private readonly double b2;
        private readonly double a1;
        private readonly double a2;

        // Transposed Direct Form II filter state (double for numerical headroom).
        private double filterZ1;
        private double filterZ2;

        private double agcGain = 1.0;
        private double noiseFloor;
        private bool noiseFloorInitialized;
        private double lastPreGainRms;
        private double peakPreGainRms;

        private volatile bool enabled = true;
        private volatile bool clippingDetected;
        private int clippingSampleCount;
        private bool clippingWarningRaised;

        public event Action ClippingWarning;

        public MicAudioProcessor(int sampleRate)
        {
            if (sampleRate <= 0)
            {
                throw new ArgumentOutOfRangeException("sampleRate");
            }

            this.sampleRate = sampleRate;
            blockSamples = sampleRate / 100; // 10 ms control blocks
            if (blockSamples < 1)
            {
                blockSamples = 1;
            }

            double cB0;
            double cB1;
            double cB2;
            double cA1;
            double cA2;
            ComputeHighPassCoefficients(sampleRate, out cB0, out cB1, out cB2, out cA1, out cA2);
            b0 = cB0;
            b1 = cB1;
            b2 = cB2;
            a1 = cA1;
            a2 = cA2;

            Reset();
        }

        public int SampleRate
        {
            get { return sampleRate; }
        }

        public bool Enabled
        {
            get { return enabled; }
            set { enabled = value; }
        }

        public bool ClippingDetected
        {
            get { return clippingDetected; }
        }

        public int ClippingSampleCount
        {
            get { return clippingSampleCount; }
        }

        public float Gain
        {
            get { return (float)agcGain; }
        }

        public float NoiseFloorRms
        {
            get { return (float)noiseFloor; }
        }

        public float LastPreGainRms
        {
            get { return (float)lastPreGainRms; }
        }

        public float PeakPreGainRms
        {
            get { return (float)peakPreGainRms; }
        }

        // Resets filter, AGC and clipping state for a new take without allocating.
        public void Reset()
        {
            ResetSignalState();
            // A fresh take calibrates its noise floor from the first block rather
            // than assuming digital silence, but never below MinNoiseFloor.
            noiseFloor = (double)MinNoiseFloor;
            noiseFloorInitialized = false;
            peakPreGainRms = 0.0;
            clippingSampleCount = 0;
            clippingDetected = false;
            clippingWarningRaised = false;
        }

        // Clears only the signal-path state (filter and AGC) while keeping the
        // per-take clipping latch intact. Useful when a driver reports a silent
        // packet: stale filter tails should not leak into the next speech onset,
        // but a take must still warn about clipping at most once.
        public void ResetSignalState()
        {
            filterZ1 = 0.0;
            filterZ2 = 0.0;
            agcGain = 1.0;
            // A driver-reported silent packet establishes the minimum noise floor
            // so speech after the silence can be lifted immediately without letting
            // the tracked floor collapse to zero.
            noiseFloor = (double)MinNoiseFloor;
            noiseFloorInitialized = true;
            lastPreGainRms = 0.0;
        }

        // Records raw pre-AGC clipping samples detected before channel downmix
        // (e.g. a clipped channel rejected by MultiChannelDownmixer). Raises the
        // clipping warning at most once per take, matching ProcessInPlace.
        public void NotifyPreGainClipping(int sampleCount)
        {
            if (sampleCount <= 0 || !enabled)
            {
                return;
            }
            clippingSampleCount += sampleCount;
            clippingDetected = true;
            if (!clippingWarningRaised)
            {
                clippingWarningRaised = true;
                Action handler = ClippingWarning;
                if (handler != null)
                {
                    try
                    {
                        handler();
                    }
                    catch (Exception)
                    {
                    }
                }
            }
        }

        // Processes mono float samples in place: high-pass -> AGC -> soft limiter.
        // Zero heap allocations.
        public void ProcessInPlace(float[] mono, int frames)
        {
            if (mono == null || frames <= 0 || !enabled)
            {
                return;
            }
            if (frames > mono.Length)
            {
                frames = mono.Length;
            }

            bool clippedThisCall = false;
            int index = 0;
            while (index < frames)
            {
                int count = frames - index;
                if (count > blockSamples)
                {
                    count = blockSamples;
                }
                int end = index + count;

                // Pass 1: DC-blocking 75 Hz high-pass + pre-AGC block energy.
                double sumSq = 0.0;
                int crossings = 0;
                double prevY = 0.0;
                bool hasPrev = false;
                double z1 = filterZ1;
                double z2 = filterZ2;
                double lb0 = b0;
                double lb1 = b1;
                double lb2 = b2;
                double la1 = a1;
                double la2 = a2;
                for (int i = index; i < end; i++)
                {
                    float raw = mono[i];
                    if (raw - raw != 0f)
                    {
                        // NaN/Inf cannot enter the recursive filter state.
                        raw = 0f;
                    }
                    else
                    {
                        float absRaw = raw < 0f ? -raw : raw;
                        if (absRaw >= ClippingThreshold)
                        {
                            clippingSampleCount++;
                            clippingDetected = true;
                            clippedThisCall = true;
                        }
                    }

                    double x = (double)raw;
                    double y = lb0 * x + z1;
                    z1 = lb1 * x - la1 * y + z2;
                    z2 = lb2 * x - la2 * y;
                    mono[i] = (float)y;
                    sumSq += y * y;
                    if (hasPrev)
                    {
                        if ((y < 0.0 && prevY >= 0.0) || (y >= 0.0 && prevY < 0.0))
                        {
                            crossings++;
                        }
                    }
                    hasPrev = true;
                    prevY = y;
                }
                filterZ1 = z1;
                filterZ2 = z2;

                // Speech-gated AGC gain update for this control block. Besides the
                // RMS gate, require at least ~100 Hz of zero-crossing activity so
                // residual sub-bass rumble cannot masquerade as speech, and require
                // a clear SNR excess above the adaptive noise floor so steady fan
                // noise is never pumped up by the AGC.
                double rms = Math.Sqrt(sumSq / (double)count);
                lastPreGainRms = rms;
                if (rms > peakPreGainRms)
                {
                    peakPreGainRms = rms;
                }
                double dt = (double)count / (double)sampleRate;
                UpdateNoiseFloor(rms, dt);

                double oldGain = agcGain;
                double newGain = oldGain;
                bool speechLike = rms >= (double)MinSpeechRms
                    && rms > noiseFloor * (double)NoiseFloorSpeechRatio
                    && crossings * blockSamples >= 2 * count;
                if (speechLike)
                {
                    double desired = (double)TargetSpeechRms / rms;
                    if (desired < (double)MinGain)
                    {
                        desired = (double)MinGain;
                    }
                    else if (desired > (double)MaxGain)
                    {
                        desired = (double)MaxGain;
                    }

                    if (desired > oldGain)
                    {
                        // Quiet speech: lift toward target with the 150 ms attack.
                        double coeff = 1.0 - Math.Exp(-dt / (double)AttackSeconds);
                        newGain = oldGain + (desired - oldGain) * coeff;
                    }
                    else if (desired < oldGain)
                    {
                        // Loud passage: settle gently with the 600 ms release.
                        double coeff = 1.0 - Math.Exp(-dt / (double)ReleaseSeconds);
                        newGain = oldGain + (desired - oldGain) * coeff;
                    }
                }
                else
                {
                    // Silence, steady fan noise or other non-speech: never lift;
                    // decay any previous boost promptly back to unity so room noise
                    // is not amplified.
                    double coeff = 1.0 - Math.Exp(-dt / (double)AttackSeconds);
                    newGain = oldGain + ((double)MinGain - oldGain) * coeff;
                }

                if (newGain < (double)MinGain)
                {
                    newGain = (double)MinGain;
                }
                else if (newGain > (double)MaxGain)
                {
                    newGain = (double)MaxGain;
                }
                agcGain = newGain;

                // Pass 2: ramp the AGC gain across the block to avoid zipper noise,
                // then soft-limit peaks above 0.88 toward the 0.975 asymptote.
                double step = (newGain - oldGain) / (double)count;
                double gain = oldGain;
                for (int i = index; i < end; i++)
                {
                    double amplified = (double)mono[i] * gain;
                    gain += step;
                    mono[i] = (float)SoftLimit(amplified);
                }

                index = end;
            }

            if (clippedThisCall && !clippingWarningRaised)
            {
                clippingWarningRaised = true;
                Action handler = ClippingWarning;
                if (handler != null)
                {
                    try
                    {
                        handler();
                    }
                    catch (Exception)
                    {
                    }
                }
            }
        }

        private void UpdateNoiseFloor(double rms, double dt)
        {
            if (!noiseFloorInitialized)
            {
                noiseFloor = rms;
                noiseFloorInitialized = true;
            }
            else if (rms < noiseFloor)
            {
                double coeff = 1.0 - Math.Exp(-dt / (double)NoiseFloorFallSeconds);
                noiseFloor += (rms - noiseFloor) * coeff;
            }
            else if (rms > noiseFloor)
            {
                double coeff = 1.0 - Math.Exp(-dt / (double)NoiseFloorRiseSeconds);
                noiseFloor += (rms - noiseFloor) * coeff;
            }
            // Digital-zero gaps (driver padding, dropped packets) must never collapse
            // the tracked floor to near zero and trick the AGC into pumping normal speech.
            if (noiseFloor < (double)MinNoiseFloor)
            {
                noiseFloor = (double)MinNoiseFloor;
            }
        }

        private static double SoftLimit(double sample)
        {
            double magnitude = sample < 0.0 ? -sample : sample;
            if (magnitude <= (double)LimiterThreshold)
            {
                return sample;
            }

            double range = (double)LimiterCeiling - (double)LimiterThreshold;
            double excess = (magnitude - (double)LimiterThreshold) / range;
            double limited = (double)LimiterThreshold + range * Math.Tanh(excess);
            return sample < 0.0 ? -limited : limited;
        }

        private static void ComputeHighPassCoefficients(
            int sampleRate,
            out double b0,
            out double b1,
            out double b2,
            out double a1,
            out double a2)
        {
            // RBJ biquad high-pass with Q = 1/sqrt(2) for a 2nd-order Butterworth response.
            double w0 = 2.0 * Math.PI * (double)HighPassCutoffHz / (double)sampleRate;
            double cosW0 = Math.Cos(w0);
            double sinW0 = Math.Sin(w0);
            const double q = 0.70710678118654752440;
            double alpha = sinW0 / (2.0 * q);
            double a0 = 1.0 + alpha;

            b0 = ((1.0 + cosW0) * 0.5) / a0;
            b1 = -(1.0 + cosW0) / a0;
            b2 = ((1.0 + cosW0) * 0.5) / a0;
            a1 = (-2.0 * cosW0) / a0;
            a2 = (1.0 - alpha) / a0;
        }
    }
}
