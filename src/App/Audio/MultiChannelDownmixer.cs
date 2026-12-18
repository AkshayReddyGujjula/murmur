using System;

namespace Murmur.App.Audio
{
    // Stateful per-session smart multi-channel downmixer for float32 stereo/quad
    // WASAPI capture. It tracks a slow per-channel noise floor (fast downward,
    // very slow upward), scores channels by SNR excess above that floor instead
    // of raw energy, rejects dead/DC-stuck/clipped channels, smooths channel
    // weights (EMA + hysteresis) and keeps a sticky phase reference so a noisy
    // fan channel cannot drown a lower-level intermittent speech channel.
    //
    // Once the interleaved scratch buffer is warm, Process allocates no heap
    // memory and performs a single raw decode pass followed by correlation and
    // mix passes over the decoded scratch.
    public sealed class MultiChannelDownmixer
    {
        private const int MaxChannels = 4;
        private const double ClipThreshold = 0.99;
        private const double MinAcRms = 1e-5;
        private const double NoiseFloorFallSeconds = 0.050;
        private const double NoiseFloorRiseSeconds = 5.0;
        private const double SpeechExcessRatio = 1.25;
        private const double MinSpeechExcess = 1e-4;
        private const double WeightSmoothingSeconds = 0.080;
        private const double MaxWeightAlpha = 0.75;
        private const double ReferenceHysteresis = 1.5;
        private const double PolarityFlipThreshold = 0.30;
        private const double PolaritySmoothing = 0.35;
        private const double PolarityConfidenceThreshold = 0.45;
        private const double PolarityFallbackMs = 120.0;
        private const double ColdStartSpeechRms = 0.015;
        private const double ColdStartFloorCap = 0.005;
        private const double ColdNoiseFloorRiseSeconds = 0.04;
        private const int ColdRecoveryMaxBlocks = 30;

        private readonly double[] noiseFloor = new double[MaxChannels];
        private readonly bool[] floorInitialized = new bool[MaxChannels];
        private readonly bool[] floorColdStartCapped = new bool[MaxChannels];
        private readonly int[] coldRecoveryBlocks = new int[MaxChannels];
        private readonly long[] coldCapElapsedSamples = new long[MaxChannels];
        private readonly double[] polarityConfidence = new double[MaxChannels];
        private readonly double[] polarityEvidenceCorr = new double[MaxChannels];
        private readonly double[] polarityEvidenceEnergy = new double[MaxChannels];
        private readonly double[] polarityEvidenceRefEnergy = new double[MaxChannels];
        private readonly double[] weight = new double[MaxChannels];
        private readonly double[] polarity = new double[MaxChannels];
        private readonly double[] polarityCorr = new double[MaxChannels];
        private readonly bool[] polarityKnown = new bool[MaxChannels];
        private readonly double[] sumSq = new double[MaxChannels];
        private readonly double[] sum = new double[MaxChannels];
        private readonly double[] clipped = new double[MaxChannels];
        private readonly double[] blockSumSq = new double[MaxChannels];
        private readonly double[] rms = new double[MaxChannels];
        private readonly double[] acRms = new double[MaxChannels];
        private readonly double[] score = new double[MaxChannels];
        private readonly double[] target = new double[MaxChannels];
        private readonly double[] corr = new double[MaxChannels];
        private readonly bool[] hardRejected = new bool[MaxChannels];
        private readonly bool[] zeroEnergy = new bool[MaxChannels];

        private float[] scratch;
        private int stateChannels;
        private bool weightsInitialized;
        private int referenceChannel = -1;
        private int lastRejectedClippedSamples;
        private long elapsedSamples;

        public MultiChannelDownmixer()
        {
            ResetState();
        }

        public int ReferenceChannel
        {
            get { return referenceChannel; }
        }

        // Raw clipped samples from channels dropped by clipped-channel rejection
        // in the most recent Process call (so callers can still warn about clipping).
        public int LastRejectedClippedSamples
        {
            get { return lastRejectedClippedSamples; }
        }

        public float GetSmoothedWeight(int channel)
        {
            if (channel < 0 || channel >= MaxChannels)
            {
                return 0f;
            }
            return (float)weight[channel];
        }

        public float GetNoiseFloor(int channel)
        {
            if (channel < 0 || channel >= MaxChannels)
            {
                return 0f;
            }
            return (float)noiseFloor[channel];
        }

        public void Reset()
        {
            ResetState();
            stateChannels = 0;
        }

        private void ResetState()
        {
            for (int c = 0; c < MaxChannels; c++)
            {
                noiseFloor[c] = 0.0;
                floorInitialized[c] = false;
                floorColdStartCapped[c] = false;
                coldRecoveryBlocks[c] = 0;
                coldCapElapsedSamples[c] = 0;
                weight[c] = 0.0;
                polarity[c] = 1.0;
                polarityCorr[c] = 0.0;
                polarityKnown[c] = false;
                polarityConfidence[c] = 0.0;
                polarityEvidenceCorr[c] = 0.0;
                polarityEvidenceEnergy[c] = 0.0;
                polarityEvidenceRefEnergy[c] = 0.0;
                sumSq[c] = 0.0;
                sum[c] = 0.0;
                clipped[c] = 0.0;
                blockSumSq[c] = 0.0;
                rms[c] = 0.0;
                acRms[c] = 0.0;
                score[c] = 0.0;
                target[c] = 0.0;
                corr[c] = 0.0;
                hardRejected[c] = false;
                zeroEnergy[c] = false;
            }
            weightsInitialized = false;
            referenceChannel = -1;
            lastRejectedClippedSamples = 0;
            elapsedSamples = 0;
        }

        public int Process(AudioFormat format, byte[] raw, int byteCount, float[] monoOut, int maxFrames)
        {
            double sumSquares;
            return Process(format, raw, byteCount, monoOut, maxFrames, out sumSquares);
        }

        public int Process(AudioFormat format, byte[] raw, int byteCount, float[] monoOut, int maxFrames, out double sumSquares)
        {
            sumSquares = 0.0;
            lastRejectedClippedSamples = 0;
            if (format == null || raw == null || monoOut == null || byteCount <= 0 || maxFrames <= 0)
            {
                return 0;
            }

            int channels = format.Channels;
            if (!(format.Encoding == AudioSampleEncoding.IeeeFloat
                && format.BitsPerSample == 32
                && ((channels == 2 && format.BlockAlign == 8) || (channels == 4 && format.BlockAlign == 16))))
            {
                return PcmConverter.DecodeAndDownmixToMono(format, raw, byteCount, monoOut, maxFrames, out sumSquares);
            }

            if (byteCount > raw.Length)
            {
                byteCount = raw.Length;
            }
            int frames = byteCount / format.BlockAlign;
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

            if (channels != stateChannels)
            {
                ResetState();
                stateChannels = channels;
            }

            return ProcessFloat(format, raw, monoOut, frames, out sumSquares);
        }

        private int ProcessFloat(AudioFormat format, byte[] raw, float[] monoOut, int frames, out double sumSquares)
        {
            int channels = format.Channels;
            int blockAlign = format.BlockAlign;
            int total = frames * channels;
            EnsureScratch(total);
            float[] sc = scratch;
            lastRejectedClippedSamples = 0;
            elapsedSamples += (long)frames;

            for (int c = 0; c < MaxChannels; c++)
            {
                sumSq[c] = 0.0;
                sum[c] = 0.0;
                clipped[c] = 0.0;
                blockSumSq[c] = 0.0;
                corr[c] = 0.0;
                score[c] = 0.0;
                target[c] = 0.0;
                hardRejected[c] = false;
                zeroEnergy[c] = false;
            }

            double sampleRate = format.SampleRate > 0 ? (double)format.SampleRate : 48000.0;
            int blockFrames = format.SampleRate / 100;
            if (blockFrames < 1)
            {
                blockFrames = 1;
            }
            double blockDt = (double)blockFrames / sampleRate;
            double fallCoeff = 1.0 - Math.Exp(-blockDt / NoiseFloorFallSeconds);
            double riseCoeff = 1.0 - Math.Exp(-blockDt / NoiseFloorRiseSeconds);
            double coldRiseCoeff = 1.0 - Math.Exp(-blockDt / ColdNoiseFloorRiseSeconds);
            int blockPos = 0;

            // Pass 1: decode once into interleaved float scratch and compute
            // basic channel statistics while updating the per-channel noise floor.
            for (int f = 0, b = 0; f < frames; f++, b += blockAlign)
            {
                int sb = f * channels;
                for (int c = 0; c < channels; c++)
                {
                    float s = BitConverter.ToSingle(raw, b + c * 4);
                    if (s - s != 0f)
                    {
                        s = 0f;
                    }
                    sc[sb + c] = s;
                    double v = (double)s;
                    double sq = v * v;
                    sumSq[c] += sq;
                    sum[c] += v;
                    blockSumSq[c] += sq;
                    float abs = s < 0f ? -s : s;
                    if ((double)abs >= ClipThreshold)
                    {
                        clipped[c] += 1.0;
                    }
                }

                blockPos++;
                if (blockPos == blockFrames || f == frames - 1)
                {
                    double invCount = 1.0 / (double)blockPos;
                    for (int c = 0; c < channels; c++)
                    {
                        double blockRms = Math.Sqrt(blockSumSq[c] * invCount);
                        UpdateNoiseFloor(c, blockRms, fallCoeff, riseCoeff, coldRiseCoeff, elapsedSamples);
                        blockSumSq[c] = 0.0;
                    }
                    blockPos = 0;
                }
            }

            double invFrames = 1.0 / (double)frames;
            for (int c = 0; c < channels; c++)
            {
                double mean = sum[c] * invFrames;
                double meanSq = sumSq[c] * invFrames;
                double variance = meanSq - mean * mean;
                if (variance < 0.0)
                {
                    variance = 0.0;
                }
                double r = Math.Sqrt(meanSq);
                double ac = Math.Sqrt(variance);
                rms[c] = r;
                acRms[c] = ac;

                bool dcStuck = Math.Abs(mean) > 0.005 && ac < Math.Abs(mean) * 0.25;
                if (dcStuck)
                {
                    hardRejected[c] = true;
                    if (clipped[c] > 0.0)
                    {
                        lastRejectedClippedSamples += (int)clipped[c];
                    }
                    continue;
                }

                if (sumSq[c] <= 1e-12 || ac <= MinAcRms)
                {
                    zeroEnergy[c] = true;
                    continue;
                }

                if (clipped[c] >= 2.0 && clipped[c] * 50.0 > (double)frames)
                {
                    hardRejected[c] = true;
                    lastRejectedClippedSamples += (int)clipped[c];
                    continue;
                }

                double floor = noiseFloor[c];
                double excess = r - floor;
                if (excess > MinSpeechExcess && r > floor * SpeechExcessRatio)
                {
                    score[c] = excess;
                }
            }

            double sumScore = 0.0;
            for (int c = 0; c < channels; c++)
            {
                if (!hardRejected[c])
                {
                    sumScore += score[c];
                }
            }

            if (sumScore > 1e-6)
            {
                double invScore = 1.0 / sumScore;
                for (int c = 0; c < channels; c++)
                {
                    target[c] = hardRejected[c] ? 0.0 : score[c] * invScore;
                }

                if (!weightsInitialized)
                {
                    for (int c = 0; c < channels; c++)
                    {
                        weight[c] = target[c];
                    }
                    weightsInitialized = true;
                }
                else
                {
                    double packetDt = (double)frames / sampleRate;
                    double alpha = 1.0 - Math.Exp(-packetDt / WeightSmoothingSeconds);
                    if (alpha > MaxWeightAlpha) alpha = MaxWeightAlpha;
                    if (alpha < 0.02) alpha = 0.02;
                    for (int c = 0; c < channels; c++)
                    {
                        if (hardRejected[c])
                        {
                            weight[c] = 0.0;
                        }
                        else
                        {
                            weight[c] += (target[c] - weight[c]) * alpha;
                        }
                    }
                    NormalizeWeights(channels);
                }
            }
            else
            {
                for (int c = 0; c < channels; c++)
                {
                    if (hardRejected[c])
                    {
                        weight[c] = 0.0;
                    }
                }

                if (!weightsInitialized)
                {
                    InitializeEnergyWeights(channels);
                }
                else
                {
                    double sumWeight = 0.0;
                    for (int c = 0; c < channels; c++)
                    {
                        if (!hardRejected[c])
                        {
                            sumWeight += weight[c];
                        }
                    }
                    if (sumWeight > 1e-9)
                    {
                        NormalizeWeights(channels);
                    }
                    else
                    {
                        InitializeEnergyWeights(channels);
                    }
                }
            }

            // Select a sticky reference channel with hysteresis.
            int best = -1;
            double bestWeight = 0.0;
            for (int c = 0; c < channels; c++)
            {
                if (hardRejected[c])
                {
                    continue;
                }
                if (weight[c] > bestWeight + 1e-12)
                {
                    bestWeight = weight[c];
                    best = c;
                }
            }

            if (best >= 0)
            {
                bool keepRef = referenceChannel >= 0
                    && referenceChannel < channels
                    && !hardRejected[referenceChannel]
                    && weight[referenceChannel] > 0.0;
                if (keepRef && best != referenceChannel)
                {
                    if (!(weight[best] > weight[referenceChannel] * ReferenceHysteresis))
                    {
                        best = referenceChannel;
                    }
                }

                if (best != referenceChannel)
                {
                    if (referenceChannel >= 0 && referenceChannel < channels)
                    {
                        double flip = polarity[best] < 0.0 ? -1.0 : 1.0;
                        if (flip < 0.0)
                        {
                            for (int c = 0; c < channels; c++)
                            {
                                polarity[c] = -polarity[c];
                                polarityCorr[c] = -polarityCorr[c];
                                polarityConfidence[c] = -polarityConfidence[c];
                                polarityEvidenceCorr[c] = -polarityEvidenceCorr[c];
                            }
                        }
                    }
                    referenceChannel = best;
                    polarity[referenceChannel] = 1.0;
                    polarityCorr[referenceChannel] = 1.0;
                    polarityConfidence[referenceChannel] = 1.0;
                    polarityKnown[referenceChannel] = true;
                    polarityEvidenceCorr[referenceChannel] = 0.0;
                    polarityEvidenceEnergy[referenceChannel] = 0.0;
                    polarityEvidenceRefEnergy[referenceChannel] = 0.0;
                }
            }

            int refC = referenceChannel;
            if (refC >= 0 && refC < channels && !hardRejected[refC])
            {
                // Pass 2: correlate active channels against the sticky reference.
                double refEnergy = sumSq[refC];
                if (refEnergy > 0.0)
                {
                    for (int f = 0, sb = 0; f < frames; f++, sb += channels)
                    {
                        double refSample = (double)sc[sb + refC];
                        if (refSample == 0.0)
                        {
                            continue;
                        }
                        for (int c = 0; c < channels; c++)
                        {
                            if (c == refC || hardRejected[c] || zeroEnergy[c])
                            {
                                continue;
                            }
                            corr[c] += (double)sc[sb + c] * refSample;
                        }
                    }

                    for (int c = 0; c < channels; c++)
                    {
                        if (c == refC || hardRejected[c] || zeroEnergy[c])
                        {
                            continue;
                        }
                        double denom = Math.Sqrt(sumSq[c] * refEnergy);
                        if (!(denom > 0.0))
                        {
                            continue;
                        }
                        double norm = corr[c] / denom;
                        if (norm > 1.0) norm = 1.0;
                        else if (norm < -1.0) norm = -1.0;

                        if (!polarityKnown[c])
                        {
                            polarityEvidenceCorr[c] += corr[c];
                            polarityEvidenceEnergy[c] += sumSq[c];
                            polarityEvidenceRefEnergy[c] += refEnergy;
                            double evidenceDenom = Math.Sqrt(polarityEvidenceEnergy[c] * polarityEvidenceRefEnergy[c]);
                            double combined = evidenceDenom > 1e-6 ? polarityEvidenceCorr[c] / evidenceDenom : 0.0;
                            if (combined > 1.0) combined = 1.0;
                            else if (combined < -1.0) combined = -1.0;
                            double confidence = Math.Abs(combined) >= Math.Abs(norm) ? combined : norm;
                            if (confidence > 1.0) confidence = 1.0;
                            else if (confidence < -1.0) confidence = -1.0;
                            polarityConfidence[c] = confidence;

                            if (Math.Abs(norm) >= PolarityConfidenceThreshold && denom > 1e-6)
                            {
                                polarityCorr[c] = norm;
                                polarity[c] = norm < 0.0 ? -1.0 : 1.0;
                                polarityKnown[c] = true;
                                ClearPolarityEvidence(c);
                            }
                            else if (Math.Abs(combined) >= PolarityConfidenceThreshold && evidenceDenom > 1e-6)
                            {
                                polarityCorr[c] = combined;
                                polarity[c] = combined < 0.0 ? -1.0 : 1.0;
                                polarityKnown[c] = true;
                                ClearPolarityEvidence(c);
                            }
                            else if (elapsedSamples >= (long)(PolarityFallbackMs * sampleRate / 1000.0))
                            {
                                double value = evidenceDenom > 1e-6 ? combined : norm;
                                polarityCorr[c] = value;
                                polarity[c] = value < -PolarityFlipThreshold ? -1.0 : 1.0;
                                polarityKnown[c] = true;
                                ClearPolarityEvidence(c);
                            }
                            else
                            {
                                polarityCorr[c] = combined;
                            }
                        }
                        else
                        {
                            polarityCorr[c] += (norm - polarityCorr[c]) * PolaritySmoothing;
                            if (polarityCorr[c] < -PolarityFlipThreshold)
                            {
                                polarity[c] = -1.0;
                            }
                            else if (polarityCorr[c] > PolarityFlipThreshold)
                            {
                                polarity[c] = 1.0;
                            }
                        }
                    }
                }
            }

            // Pass 3: aligned weighted mix and combined output energy. While a secondary
            // channel's polarity is still uncertain during cold start, rely on the known
            // reference channel(s) alone instead of risking cancellation with a guessed sign.
            bool excludedAny = false;
            double includedWeight = 0.0;
            for (int c = 0; c < channels; c++)
            {
                if (weight[c] == 0.0 || hardRejected[c]) continue;
                if (!polarityKnown[c] && c != refC)
                {
                    excludedAny = true;
                    continue;
                }
                includedWeight += weight[c];
            }
            double mixScale = 1.0;
            if (excludedAny)
            {
                mixScale = includedWeight > 1e-9 ? 1.0 / includedWeight : 0.0;
            }

            double sumSqOut = 0.0;
            for (int f = 0, sb = 0; f < frames; f++, sb += channels)
            {
                double mixed = 0.0;
                for (int c = 0; c < channels; c++)
                {
                    double w = weight[c];
                    if (w == 0.0 || hardRejected[c])
                    {
                        continue;
                    }
                    if (!polarityKnown[c] && c != refC)
                    {
                        continue;
                    }
                    if (excludedAny) w *= mixScale;
                    double sample = (double)sc[sb + c];
                    if (sample == 0.0)
                    {
                        continue;
                    }
                    mixed += (polarity[c] < 0.0 ? -w : w) * sample;
                }
                float mono = (float)mixed;
                monoOut[f] = mono;
                sumSqOut += (double)mono * (double)mono;
            }
            sumSquares = sumSqOut;
            return frames;
        }

        private void ClearPolarityEvidence(int channel)
        {
            polarityEvidenceCorr[channel] = 0.0;
            polarityEvidenceEnergy[channel] = 0.0;
            polarityEvidenceRefEnergy[channel] = 0.0;
        }

        private void UpdateNoiseFloor(int channel, double blockRms, double fallCoeff, double riseCoeff, double coldRiseCoeff, long elapsedSamplesNow)
        {
            if (!floorInitialized[channel])
            {
                floorInitialized[channel] = true;
                if (blockRms > ColdStartSpeechRms)
                {
                    // Speech started immediately on cold open: keep the initial floor low so
                    // onset SNR excess is visible instead of treating speech as the noise floor.
                    noiseFloor[channel] = Math.Min(blockRms, ColdStartFloorCap);
                    floorColdStartCapped[channel] = true;
                    coldRecoveryBlocks[channel] = 0;
                    coldCapElapsedSamples[channel] = elapsedSamplesNow;
                }
                else
                {
                    noiseFloor[channel] = blockRms;
                }
                return;
            }
            if (floorColdStartCapped[channel])
            {
                if (elapsedSamplesNow > coldCapElapsedSamples[channel])
                {
                    coldRecoveryBlocks[channel]++;
                    if (blockRms > noiseFloor[channel])
                    {
                        noiseFloor[channel] += (blockRms - noiseFloor[channel]) * coldRiseCoeff;
                    }
                    else if (blockRms < noiseFloor[channel])
                    {
                        noiseFloor[channel] += (blockRms - noiseFloor[channel]) * fallCoeff;
                    }
                    if (coldRecoveryBlocks[channel] >= ColdRecoveryMaxBlocks
                        || (blockRms > 0.0 && noiseFloor[channel] >= blockRms * 0.9))
                    {
                        floorColdStartCapped[channel] = false;
                    }
                }
                return;
            }
            if (blockRms < noiseFloor[channel])
            {
                noiseFloor[channel] += (blockRms - noiseFloor[channel]) * fallCoeff;
            }
            else if (blockRms > noiseFloor[channel])
            {
                noiseFloor[channel] += (blockRms - noiseFloor[channel]) * riseCoeff;
            }
        }

        private void InitializeEnergyWeights(int channels)
        {
            double maxEnergy = 0.0;
            for (int c = 0; c < channels; c++)
            {
                if (!hardRejected[c] && sumSq[c] > maxEnergy)
                {
                    maxEnergy = sumSq[c];
                }
            }
            if (!(maxEnergy > 0.0))
            {
                for (int c = 0; c < channels; c++)
                {
                    weight[c] = 0.0;
                }
                weightsInitialized = false;
                return;
            }

            // Ignore channels contributing <1% of the strongest channel's energy.
            double activeThreshold = maxEnergy * 0.01;
            double sumEnergy = 0.0;
            for (int c = 0; c < channels; c++)
            {
                target[c] = (!hardRejected[c] && sumSq[c] >= activeThreshold) ? sumSq[c] : 0.0;
                sumEnergy += target[c];
            }
            if (!(sumEnergy > 0.0))
            {
                for (int c = 0; c < channels; c++)
                {
                    weight[c] = 0.0;
                }
                weightsInitialized = false;
                return;
            }
            double invEnergy = 1.0 / sumEnergy;
            for (int c = 0; c < channels; c++)
            {
                weight[c] = target[c] * invEnergy;
            }
            weightsInitialized = true;
        }

        private void NormalizeWeights(int channels)
        {
            double sumWeight = 0.0;
            for (int c = 0; c < channels; c++)
            {
                if (!hardRejected[c])
                {
                    sumWeight += weight[c];
                }
                else
                {
                    weight[c] = 0.0;
                }
            }
            if (!(sumWeight > 1e-12))
            {
                return;
            }
            double invWeight = 1.0 / sumWeight;
            for (int c = 0; c < channels; c++)
            {
                if (!hardRejected[c])
                {
                    weight[c] *= invWeight;
                }
            }
        }

        private void EnsureScratch(int required)
        {
            if (scratch != null && scratch.Length >= required)
            {
                return;
            }
            int cap = required < 2048 ? 2048 : required;
            if (cap < 4096) cap = 4096;
            float[] grown = new float[cap];
            scratch = grown;
        }
    }
}
