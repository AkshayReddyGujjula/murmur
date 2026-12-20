using System;
using System.Collections.Generic;

namespace Murmur.App.Audio
{
    public sealed class TakeAudioSnapshot
    {
        public readonly int TakeId;
        public readonly int SampleRate;
        public readonly int SampleCount;
        public readonly bool Truncated;

        private readonly List<short[]> segments;
        private readonly int segmentSamples;

        internal TakeAudioSnapshot(int takeId, int sampleRate, int sampleCount, bool truncated, List<short[]> copiedSegments, int segmentSamples)
        {
            TakeId = takeId;
            SampleRate = sampleRate;
            SampleCount = sampleCount;
            Truncated = truncated;
            segments = copiedSegments;
            this.segmentSamples = segmentSamples;
        }

        public TimeSpan Duration
        {
            get { return TimeSpan.FromSeconds((double)SampleCount / (double)SampleRate); }
        }

        public short[] ToInt16()
        {
            short[] result = new short[SampleCount];
            int copied = 0;
            for (int i = 0; i < segments.Count && copied < SampleCount; i++)
            {
                int chunk = Math.Min(segmentSamples, SampleCount - copied);
                Array.Copy(segments[i], 0, result, copied, chunk);
                copied += chunk;
            }
            return result;
        }

        public float[] ToFloat32()
        {
            const float inv32768 = 1.0f / 32768.0f;
            float[] result = new float[SampleCount];
            int copied = 0;
            for (int i = 0; i < segments.Count && copied < SampleCount; i++)
            {
                short[] seg = segments[i];
                int chunk = Math.Min(segmentSamples, SampleCount - copied);
                for (int j = 0; j < chunk; j++)
                {
                    result[copied + j] = seg[j] * inv32768;
                }
                copied += chunk;
            }
            return result;
        }

        public void Clear()
        {
            for (int i = 0; i < segments.Count; i++)
            {
                Array.Clear(segments[i], 0, segments[i].Length);
            }
            segments.Clear();
        }
    }

    // O(1) snapshot of the buffer's incremental 20 ms frame energy/activity state.
    public sealed class TakeActivitySnapshot
    {
        public int TotalSamples;
        public int TotalFrames;           // 20 ms frames (320 samples each)
        public int SpeechFrames;          // frames >= speech threshold (-36 dBFS RMS)
        public int LastSpeechFrame = -1;  // -1 if none yet
        public int FirstSpeechFrame = -1; // -1 if none yet
        public int TrailingSilenceMs;     // ms of consecutive quiet frames after speech (0 if no speech yet)
        public int LeadingSilenceMs;      // ms before FirstSpeechFrame (TotalFrames * 20 if no speech yet)
        public bool HasSpeechLevelSound;  // true once >= 10 speech frames (200 ms) observed, OR >= 1 frame with high peak
        public bool PreviewPauseDetected; // TrailingSilenceMs >= 250 && HasSpeechLevelSound
        public bool SpeculativePauseDetected; // TrailingSilenceMs >= 400 && HasSpeechLevelSound
        public int PauseEpoch;            // increments when speech resumes after a >= 250 ms pause
    }

    // In-memory, chunked 16 kHz mono signed 16-bit PCM store for the current take
    // (or the most recent failed take retained for local rescue).
    // Never writes audio to disk. Overwrites all segments with zeros on Discard.
    public sealed class TakeAudioBuffer
    {
        public const int SampleRate = 16000;
        public const int Channels = 1;
        public const int BitsPerSample = 16;
        // 32,768 shorts = 65,536 bytes (64 KB), safely below the 85 KB LOH threshold.
        public const int SegmentSamples = 32768;
        public const int MaxDurationSeconds = 15 * 60;
        public const int WarningDurationSeconds = 14 * 60;
        public const int MaxSamples = SampleRate * MaxDurationSeconds; // 14,400,000 samples = 28.8 MB
        public static readonly TimeSpan DefaultRescueRetention = TimeSpan.FromMinutes(10);
        private static readonly short[] EmptyInt16 = new short[0];
        private static readonly float[] EmptyFloat32 = new float[0];

        private const int ActivityFrameSamples = 320; // 20 ms at 16 kHz
        private const int ActivityFrameMs = 20;
        private const double SpeechOnsetRms = 0.0158;   // ~-36 dBFS
        private const double SpeechQuietRms = 0.010;    // ~-40 dBFS hangover/quiet threshold
        private const double HighPeakThreshold = 0.5;
        private const int OnsetConfirmFrames = 2;
        private const int SpeechSoundMinFrames = 10;    // 200 ms
        private const int PreviewPauseMs = 250;
        private const int SpeculativePauseMs = 400;

        private enum BufferState
        {
            Empty,
            Recording,
            Ended,
            Retained
        }

        private struct SegmentSlice
        {
            public short[] Buffer;
            public int Offset;
            public int Count;
        }

        public event Action<string> Diagnostic;
        public event Action ApproachingCap;
        public event Action ReachedCap;

        private readonly object gate = new object();
        private readonly List<short[]> segments = new List<short[]>();
        private readonly List<float> frameRms = new List<float>();
        private readonly int maxSamples;
        private readonly int segmentSamples;
        private readonly TimeSpan rescueRetention;
        private readonly Func<DateTime> utcNow;

        private BufferState state = BufferState.Empty;
        private int currentTakeId;
        private int totalSamples;
        private bool truncated;
        private bool approachingCapRaised;
        private bool reachedCapRaised;
        private bool unavailable;
        private string unavailableReason;
        private DateTime retainedAtUtc;

        private long frameSumSq;
        private int frameSamplesInProgress;
        private int framePeakAbs;
        private int speechFrameCount;
        private int firstSpeechFrame = -1;
        private int lastSpeechFrame = -1;
        private int pauseEpoch;
        private bool hasSpeechLevelSound;
        private int consecutiveLoudFrames;
        private double consecutiveLoudPeak;
        private bool speechVoiced;
        private int activeSegmentReaders;
        private List<List<short[]>> deferredZeroLists;

        public TakeAudioBuffer()
            : this(MaxSamples, SegmentSamples, DefaultRescueRetention, delegate { return DateTime.UtcNow; })
        {
        }

        internal TakeAudioBuffer(int maxSamples, int segmentSamples, TimeSpan rescueRetention, Func<DateTime> utcNow)
        {
            if (maxSamples <= 0) throw new ArgumentOutOfRangeException("maxSamples");
            if (segmentSamples <= 0) throw new ArgumentOutOfRangeException("segmentSamples");
            if (utcNow == null) throw new ArgumentNullException("utcNow");
            this.maxSamples = maxSamples;
            this.segmentSamples = segmentSamples;
            this.rescueRetention = rescueRetention;
            this.utcNow = utcNow;
        }

        public int TakeId
        {
            get { lock (gate) { return currentTakeId; } }
        }

        public int SampleCount
        {
            get { lock (gate) { return totalSamples; } }
        }

        public int ByteCount
        {
            get { lock (gate) { return totalSamples * 2; } }
        }

        public bool IsTruncated
        {
            get { lock (gate) { return truncated; } }
        }

        public bool IsApproachingCap
        {
            get { lock (gate) { return totalSamples >= WarningDurationSeconds * SampleRate; } }
        }

        public bool IsAtCap
        {
            get { lock (gate) { return totalSamples >= maxSamples; } }
        }

        public bool IsAvailable
        {
            get { lock (gate) { return !unavailable; } }
        }

        public string UnavailableReason
        {
            get { lock (gate) { return unavailableReason; } }
        }

        public bool HasRescueAudio
        {
            get
            {
                lock (gate)
                {
                    if (ExpireIfNeededLocked()) return false;
                    return state == BufferState.Retained && !unavailable && totalSamples > 0;
                }
            }
        }

        // Starts buffering a new take. Any previous take or retained rescue audio is
        // immediately overwritten and discarded.
        public void Begin(int takeId)
        {
            if (takeId <= 0) throw new ArgumentOutOfRangeException("takeId");
            lock (gate)
            {
                ClearLocked();
                currentTakeId = takeId;
                state = BufferState.Recording;
            }
        }

        public void Append(short[] samples, int offset, int count)
        {
            if (samples == null || count <= 0) return;
            if (offset < 0 || offset + count > samples.Length)
            {
                throw new ArgumentOutOfRangeException("count");
            }

            string diag = null;
            bool raiseApproaching = false;
            bool raiseReached = false;
            lock (gate)
            {
                if (state != BufferState.Recording || unavailable)
                {
                    return;
                }
                int remaining = maxSamples - totalSamples;
                if (remaining <= 0)
                {
                    if (!truncated)
                    {
                        truncated = true;
                        diag = "Take audio buffer reached its 15-minute cap; remaining audio will not be buffered.";
                    }
                    return;
                }

                int toWrite = count;
                if (toWrite > remaining)
                {
                    toWrite = remaining;
                }

                int src = offset;
                int left = toWrite;
                while (left > 0)
                {
                    int segIndex = totalSamples / segmentSamples;
                    int segOffset = totalSamples % segmentSamples;
                    if (segIndex >= segments.Count)
                    {
                        segments.Add(new short[segmentSamples]);
                    }
                    int space = segmentSamples - segOffset;
                    int copy = left < space ? left : space;
                    Array.Copy(samples, src, segments[segIndex], segOffset, copy);
                    src += copy;
                    left -= copy;
                    totalSamples += copy;
                }

                AccumulateActivityLocked(samples, offset, toWrite);

                if (!approachingCapRaised && totalSamples >= WarningDurationSeconds * SampleRate)
                {
                    approachingCapRaised = true;
                    raiseApproaching = true;
                }
                if (totalSamples >= maxSamples && !truncated)
                {
                    truncated = true;
                    diag = "Take audio buffer reached its 15-minute cap; remaining audio will not be buffered.";
                }
                if (!reachedCapRaised && totalSamples >= maxSamples)
                {
                    reachedCapRaised = true;
                    raiseReached = true;
                }
            }

            if (raiseApproaching)
            {
                RaiseApproachingCap();
            }
            if (raiseReached)
            {
                RaiseReachedCap();
            }
            if (diag != null)
            {
                RaiseDiagnostic(diag);
            }
        }

        // Stops accepting further samples for the active take while keeping the audio
        // until delivery succeeds (Discard) or fails (KeepForRescue).
        public void End()
        {
            lock (gate)
            {
                if (state == BufferState.Recording)
                {
                    state = BufferState.Ended;
                }
            }
        }

        // Marks the current take's audio unavailable (e.g. when WASAPI init failed and
        // the meter fell back to waveIn). Clears any partial audio.
        public void MarkUnavailable(string reason)
        {
            lock (gate)
            {
                if (state == BufferState.Recording || state == BufferState.Ended)
                {
                    ZeroSegmentsLocked();
                    totalSamples = 0;
                    truncated = false;
                    approachingCapRaised = false;
                    reachedCapRaised = false;
                    unavailable = true;
                    unavailableReason = reason;
                    ResetActivityLocked();
                }
            }
        }

        // Retains the failed take's audio in memory for up to rescueRetention (10 min)
        // or until the next take starts. Ignores stale take ids.
        public void KeepForRescue(int takeId)
        {
            lock (gate)
            {
                if (takeId <= 0 || takeId != currentTakeId)
                {
                    return;
                }
                if (unavailable || totalSamples <= 0)
                {
                    ClearLocked();
                    return;
                }
                state = BufferState.Retained;
                retainedAtUtc = utcNow();
            }
        }

        // Discards retained rescue audio if its retention window has elapsed.
        public bool ExpireRescue()
        {
            lock (gate)
            {
                return ExpireIfNeededLocked();
            }
        }

        // Overwrites all buffered samples with zeros and releases all segments.
        public void Discard()
        {
            lock (gate)
            {
                ClearLocked();
            }
        }

        public TakeAudioSnapshot Snapshot()
        {
            lock (gate)
            {
                ExpireIfNeededLocked();
                if (unavailable || totalSamples <= 0)
                {
                    return null;
                }
                return CreateSnapshotLocked();
            }
        }

        public short[] SnapshotInt16()
        {
            lock (gate)
            {
                ExpireIfNeededLocked();
                if (unavailable || totalSamples <= 0)
                {
                    return EmptyInt16;
                }
                short[] result = new short[totalSamples];
                int copied = 0;
                for (int i = 0; i < segments.Count && copied < totalSamples; i++)
                {
                    int chunk = totalSamples - copied;
                    if (chunk > segmentSamples) chunk = segmentSamples;
                    Array.Copy(segments[i], 0, result, copied, chunk);
                    copied += chunk;
                }
                return result;
            }
        }

        public short[] SnapshotInt16(int startSample, int maxSamples)
        {
            if (maxSamples <= 0) return EmptyInt16;
            lock (gate)
            {
                ExpireIfNeededLocked();
                if (unavailable || totalSamples <= 0)
                {
                    return EmptyInt16;
                }
                int start = startSample < 0 ? 0 : startSample;
                if (start >= totalSamples)
                {
                    return EmptyInt16;
                }
                int available = totalSamples - start;
                int actual = maxSamples < available ? maxSamples : available;
                short[] result = new short[actual];
                int copied = 0;
                int pos = start;
                while (copied < actual)
                {
                    int segIndex = pos / segmentSamples;
                    int segOffset = pos % segmentSamples;
                    short[] seg = segments[segIndex];
                    int segAvail = segmentSamples - segOffset;
                    int left = actual - copied;
                    int chunk = left < segAvail ? left : segAvail;
                    Array.Copy(seg, segOffset, result, copied, chunk);
                    copied += chunk;
                    pos += chunk;
                }
                return result;
            }
        }

        // Copies up to maxSamples Int16 samples starting at startSample into destination with zero
        // heap allocations. Both startSample and maxSamples are safely clamped to the buffered range.
        public int CopyInt16Range(int startSample, short[] destination, int destOffset, int maxSamples)
        {
            if (destination == null || maxSamples <= 0) return 0;
            if (destOffset < 0 || destOffset >= destination.Length) return 0;
            int capacity = destination.Length - destOffset;
            if (maxSamples > capacity) maxSamples = capacity;
            lock (gate)
            {
                ExpireIfNeededLocked();
                if (unavailable || totalSamples <= 0)
                {
                    return 0;
                }
                int start = startSample < 0 ? 0 : startSample;
                if (start >= totalSamples)
                {
                    return 0;
                }
                int available = totalSamples - start;
                int actual = maxSamples < available ? maxSamples : available;
                int copied = 0;
                int pos = start;
                while (copied < actual)
                {
                    int segIndex = pos / segmentSamples;
                    int segOffset = pos % segmentSamples;
                    short[] seg = segments[segIndex];
                    int segAvail = segmentSamples - segOffset;
                    int left = actual - copied;
                    int chunk = left < segAvail ? left : segAvail;
                    Array.Copy(seg, segOffset, destination, destOffset + copied, chunk);
                    copied += chunk;
                    pos += chunk;
                }
                return copied;
            }
        }

        // Visits each segment slice covering [startSample, startSample + maxSamples) without holding
        // gate during the callback (so the consumer may block on a pipe write). Segment arrays are
        // exposed read-only: Append only writes past the captured count, and Begin/Discard defer
        // zeroing any segments still referenced by an active reader until it returns.
        public int ForEachInt16Segment(int startSample, int maxSamples, Action<short[], int, int> visitor)
        {
            return ForEachInt16Segment(0, startSample, maxSamples, visitor);
        }

        // Validated overload: when expectedTakeId is positive and no longer matches the active
        // take (stale/cancelled worker after Begin), fails with -1 before snapshotting any
        // segment descriptor and without invoking the visitor.
        public int ForEachInt16Segment(int expectedTakeId, int startSample, int maxSamples, Action<short[], int, int> visitor)
        {
            if (visitor == null) throw new ArgumentNullException("visitor");
            if (maxSamples <= 0) return 0;

            SegmentSlice[] slices;
            lock (gate)
            {
                ExpireIfNeededLocked();
                if (expectedTakeId > 0 && currentTakeId != expectedTakeId)
                {
                    return -1;
                }
                if (unavailable || totalSamples <= 0)
                {
                    return 0;
                }
                int start = startSample < 0 ? 0 : startSample;
                if (start >= totalSamples)
                {
                    return 0;
                }
                int available = totalSamples - start;
                int total = maxSamples < available ? maxSamples : available;

                int sliceCount = 0;
                int pos = start;
                int left = total;
                while (left > 0)
                {
                    int segOffset = pos % segmentSamples;
                    int segAvail = segmentSamples - segOffset;
                    int chunk = left < segAvail ? left : segAvail;
                    sliceCount++;
                    pos += chunk;
                    left -= chunk;
                }

                slices = new SegmentSlice[sliceCount];
                pos = start;
                left = total;
                int index = 0;
                while (left > 0)
                {
                    int segIndex = pos / segmentSamples;
                    int segOffset = pos % segmentSamples;
                    short[] seg = segments[segIndex];
                    int segAvail = segmentSamples - segOffset;
                    int chunk = left < segAvail ? left : segAvail;
                    slices[index].Buffer = seg;
                    slices[index].Offset = segOffset;
                    slices[index].Count = chunk;
                    index++;
                    pos += chunk;
                    left -= chunk;
                }
                activeSegmentReaders++;
            }

            int copied = 0;
            try
            {
                for (int i = 0; i < slices.Length; i++)
                {
                    visitor(slices[i].Buffer, slices[i].Offset, slices[i].Count);
                    copied += slices[i].Count;
                }
            }
            finally
            {
                EndSegmentReader();
            }
            return copied;
        }

        // O(1) read of incremental 20 ms frame energy/activity state.
        public TakeActivitySnapshot GetActivitySnapshot()
        {
            lock (gate)
            {
                ExpireIfNeededLocked();
                TakeActivitySnapshot snapshot = new TakeActivitySnapshot();
                snapshot.TotalSamples = totalSamples;
                snapshot.TotalFrames = frameRms.Count;
                snapshot.SpeechFrames = speechFrameCount;
                snapshot.FirstSpeechFrame = firstSpeechFrame;
                snapshot.LastSpeechFrame = lastSpeechFrame;
                if (lastSpeechFrame >= 0)
                {
                    int trailingFrames = frameRms.Count - 1 - lastSpeechFrame;
                    if (trailingFrames < 0) trailingFrames = 0;
                    snapshot.TrailingSilenceMs = trailingFrames * ActivityFrameMs;
                }
                else
                {
                    snapshot.TrailingSilenceMs = 0;
                }
                if (firstSpeechFrame >= 0)
                {
                    snapshot.LeadingSilenceMs = firstSpeechFrame * ActivityFrameMs;
                }
                else
                {
                    snapshot.LeadingSilenceMs = frameRms.Count * ActivityFrameMs;
                }
                snapshot.HasSpeechLevelSound = hasSpeechLevelSound;
                snapshot.PreviewPauseDetected = snapshot.TrailingSilenceMs >= PreviewPauseMs && hasSpeechLevelSound;
                snapshot.SpeculativePauseDetected = snapshot.TrailingSilenceMs >= SpeculativePauseMs && hasSpeechLevelSound;
                snapshot.PauseEpoch = pauseEpoch;
                return snapshot;
            }
        }

        // The last silence of more than 600 ms before endSample that sound follows, and where the sound before it begins.
        // Silence is what is as quiet as the quietest tenth of the last 29 s, and 20 dB below the loud part of it. With a
        // noisy background nothing is, and the preview window stays as it is.
        public bool FindPause(int endSample, out int start, out int end, out int soundStart)
        {
            start = end = soundStart = 0;
            lock (gate)
            {
                ExpireIfNeededLocked();
                if (unavailable) return false;
                int last = Math.Min(endSample / ActivityFrameSamples, frameRms.Count), first = Math.Max(0, last - 29 * SampleRate / ActivityFrameSamples);
                if (last - first < 50) return false;
                float[] sorted = frameRms.GetRange(first, last - first).ToArray();
                Array.Sort(sorted);
                float quiet = Math.Max(0.00025f, Math.Min(sorted[sorted.Length / 10] * 2, sorted[sorted.Length * 9 / 10] * 0.1f));
                int soundFrom = 0, sounds = 0, lastSound = 0, quietFrom = -1;
                for (int i = first; i < last; i++)
                {
                    if (frameRms[i] <= quiet) { if (i - lastSound > 2) sounds = 0; continue; }
                    if (sounds++ == 0) soundFrom = i;
                    lastSound = i;
                    if (sounds < 3) continue;   // a click
                    if (quietFrom >= 0 && (soundFrom - quietFrom) * ActivityFrameMs > 600)
                    {
                        soundStart = end;
                        start = quietFrom * ActivityFrameSamples;
                        end = soundFrom * ActivityFrameSamples;
                    }
                    quietFrom = i + 1;
                }
                return end > 0;
            }
        }

        // Scans the precomputed 20 ms frame RMS list for [startSample, startSample + sampleCount)
        // with zero PCM copying.
        public bool HasSoundInRange(int startSample, int sampleCount, float minRms = 0.004f)
        {
            if (sampleCount <= 0) return false;
            lock (gate)
            {
                ExpireIfNeededLocked();
                if (unavailable || totalSamples <= 0 || frameRms.Count == 0)
                {
                    return false;
                }
                int start = startSample < 0 ? 0 : startSample;
                if (start >= totalSamples) return false;
                long endLong = (long)start + (long)sampleCount;
                int end = endLong > totalSamples ? totalSamples : (int)endLong;
                if (end <= start) return false;
                int firstFrame = start / ActivityFrameSamples;
                int lastFrame = (end - 1) / ActivityFrameSamples;
                if (firstFrame >= frameRms.Count) return false;
                if (lastFrame >= frameRms.Count) lastFrame = frameRms.Count - 1;
                for (int i = firstFrame; i <= lastFrame; i++)
                {
                    if (frameRms[i] >= minRms) return true;
                }
                return false;
            }
        }

        // True when both the first and last marginMs of audio contain at least minSpeechFrames
        // speech-level 20 ms frames.
        public bool HasSpeechAtMargins(int marginMs = 450, int minSpeechFrames = 4)
        {
            if (marginMs <= 0 || minSpeechFrames <= 0) return false;
            int marginFrames = marginMs / ActivityFrameMs;
            if (marginFrames < 1) marginFrames = 1;
            lock (gate)
            {
                ExpireIfNeededLocked();
                if (unavailable || frameRms.Count == 0)
                {
                    return false;
                }
                int totalFrames = frameRms.Count;
                int firstEnd = marginFrames < totalFrames ? marginFrames : totalFrames;
                int firstCount = 0;
                for (int i = 0; i < firstEnd; i++)
                {
                    if (frameRms[i] >= SpeechOnsetRms)
                    {
                        firstCount++;
                        if (firstCount >= minSpeechFrames) break;
                    }
                }
                if (firstCount < minSpeechFrames) return false;
                int lastStart = totalFrames - marginFrames;
                if (lastStart < 0) lastStart = 0;
                int lastCount = 0;
                for (int i = lastStart; i < totalFrames; i++)
                {
                    if (frameRms[i] >= SpeechOnsetRms)
                    {
                        lastCount++;
                        if (lastCount >= minSpeechFrames) break;
                    }
                }
                return lastCount >= minSpeechFrames;
            }
        }

        public float[] SnapshotFloat32()
        {
            const float inv32768 = 1.0f / 32768.0f;
            lock (gate)
            {
                ExpireIfNeededLocked();
                if (unavailable || totalSamples <= 0)
                {
                    return EmptyFloat32;
                }
                float[] result = new float[totalSamples];
                int remaining = totalSamples;
                int dst = 0;
                int segmentCount = segments.Count;
                int segmentLimit = segmentSamples;
                for (int i = 0; i < segmentCount && remaining > 0; i++)
                {
                    short[] seg = segments[i];
                    int chunk = remaining < segmentLimit ? remaining : segmentLimit;
                    for (int j = 0; j < chunk; j++, dst++)
                    {
                        result[dst] = seg[j] * inv32768;
                    }
                    remaining -= chunk;
                }
                return result;
            }
        }

        // Copies a sub-range [startSample, startSample + count) into float32 without cloning the whole take.
        public float[] SnapshotFloat32(int startSample, int count)
        {
            const float inv32768 = 1.0f / 32768.0f;
            if (count <= 0) return EmptyFloat32;
            lock (gate)
            {
                ExpireIfNeededLocked();
                if (unavailable || totalSamples <= 0)
                {
                    return EmptyFloat32;
                }
                int start = startSample < 0 ? 0 : startSample;
                if (start >= totalSamples)
                {
                    return EmptyFloat32;
                }
                int available = totalSamples - start;
                int actual = count < available ? count : available;
                float[] result = new float[actual];
                int copied = 0;
                int pos = start;
                while (copied < actual)
                {
                    int segIndex = pos / segmentSamples;
                    int segOffset = pos % segmentSamples;
                    short[] seg = segments[segIndex];
                    int segAvail = segmentSamples - segOffset;
                    int left = actual - copied;
                    int chunk = left < segAvail ? left : segAvail;
                    for (int j = 0; j < chunk; j++)
                    {
                        result[copied + j] = seg[segOffset + j] * inv32768;
                    }
                    copied += chunk;
                    pos += chunk;
                }
                return result;
            }
        }

        public bool TryGetRescueAudio(out TakeAudioSnapshot snapshot)
        {
            lock (gate)
            {
                if (ExpireIfNeededLocked() || state != BufferState.Retained || unavailable || totalSamples <= 0)
                {
                    snapshot = null;
                    return false;
                }
                snapshot = CreateSnapshotLocked();
                return true;
            }
        }

        // Test helper so offline tests can verify segment memory is overwritten on Discard.
        internal short[][] PeekSegmentsForTest()
        {
            lock (gate)
            {
                return segments.ToArray();
            }
        }

        private TakeAudioSnapshot CreateSnapshotLocked()
        {
            List<short[]> copied = new List<short[]>(segments.Count);
            int remaining = totalSamples;
            for (int i = 0; i < segments.Count && remaining > 0; i++)
            {
                int chunk = remaining < segmentSamples ? remaining : segmentSamples;
                short[] copy = new short[chunk];
                Array.Copy(segments[i], 0, copy, 0, chunk);
                copied.Add(copy);
                remaining -= chunk;
            }
            return new TakeAudioSnapshot(currentTakeId, SampleRate, totalSamples, truncated, copied, segmentSamples);
        }

        private bool ExpireIfNeededLocked()
        {
            if (state == BufferState.Retained && (utcNow() - retainedAtUtc) >= rescueRetention)
            {
                ClearLocked();
                return true;
            }
            return false;
        }

        private void ClearLocked()
        {
            ZeroSegmentsLocked();
            state = BufferState.Empty;
            currentTakeId = 0;
            totalSamples = 0;
            truncated = false;
            approachingCapRaised = false;
            reachedCapRaised = false;
            unavailable = false;
            unavailableReason = null;
            retainedAtUtc = DateTime.MinValue;
            ResetActivityLocked();
        }

        private void ZeroSegmentsLocked()
        {
            if (segments.Count == 0) return;
            if (activeSegmentReaders > 0)
            {
                List<short[]> pending = new List<short[]>(segments);
                if (deferredZeroLists == null) deferredZeroLists = new List<List<short[]>>();
                deferredZeroLists.Add(pending);
                segments.Clear();
                return;
            }
            for (int i = 0; i < segments.Count; i++)
            {
                Array.Clear(segments[i], 0, segments[i].Length);
            }
            segments.Clear();
        }

        private void EndSegmentReader()
        {
            List<List<short[]>> toZero = null;
            lock (gate)
            {
                if (activeSegmentReaders > 0) activeSegmentReaders--;
                if (activeSegmentReaders == 0 && deferredZeroLists != null && deferredZeroLists.Count > 0)
                {
                    toZero = deferredZeroLists;
                    deferredZeroLists = null;
                }
            }
            if (toZero == null) return;
            for (int l = 0; l < toZero.Count; l++)
            {
                List<short[]> list = toZero[l];
                for (int s = 0; s < list.Count; s++)
                {
                    short[] seg = list[s];
                    Array.Clear(seg, 0, seg.Length);
                }
            }
        }

        private void AccumulateActivityLocked(short[] samples, int offset, int count)
        {
            int pos = offset;
            int left = count;
            while (left > 0)
            {
                int take = ActivityFrameSamples - frameSamplesInProgress;
                if (take > left) take = left;
                long sum = frameSumSq;
                int peak = framePeakAbs;
                for (int i = 0; i < take; i++)
                {
                    int s = samples[pos + i];
                    sum += (long)s * s;
                    int abs = s < 0 ? -s : s;
                    if (abs > peak) peak = abs;
                }
                frameSumSq = sum;
                framePeakAbs = peak;
                frameSamplesInProgress += take;
                pos += take;
                left -= take;
                if (frameSamplesInProgress == ActivityFrameSamples)
                {
                    double rms = Math.Sqrt((double)frameSumSq / ((double)ActivityFrameSamples * 32768.0 * 32768.0));
                    double peakNorm = (double)framePeakAbs / 32768.0;
                    float storedRms = (float)rms;
                    frameRms.Add(storedRms);
                    ProcessActivityFrameLocked(storedRms, peakNorm);
                    frameSumSq = 0;
                    framePeakAbs = 0;
                    frameSamplesInProgress = 0;
                }
            }
        }

        private void ProcessActivityFrameLocked(float rms, double peakNorm)
        {
            int frameIndex = frameRms.Count - 1;
            bool loud = rms >= SpeechOnsetRms;
            bool quiet = rms < SpeechQuietRms;
            if (loud)
            {
                speechFrameCount++;
                if (speechFrameCount >= SpeechSoundMinFrames) hasSpeechLevelSound = true;
                consecutiveLoudFrames++;
                if (consecutiveLoudFrames == 1) consecutiveLoudPeak = peakNorm;
                else if (peakNorm > consecutiveLoudPeak) consecutiveLoudPeak = peakNorm;
            }
            else
            {
                consecutiveLoudFrames = 0;
                consecutiveLoudPeak = 0.0;
            }

            if (!speechVoiced)
            {
                if (loud && consecutiveLoudFrames >= OnsetConfirmFrames)
                {
                    int onsetStart = frameIndex - 1;
                    if (onsetStart < 0) onsetStart = 0;
                    if (firstSpeechFrame < 0) firstSpeechFrame = onsetStart;
                    if (lastSpeechFrame >= 0)
                    {
                        int gapFrames = onsetStart - lastSpeechFrame - 1;
                        if (gapFrames > 0 && gapFrames * ActivityFrameMs >= PreviewPauseMs) pauseEpoch++;
                    }
                    lastSpeechFrame = frameIndex;
                    speechVoiced = true;
                    if (consecutiveLoudPeak >= HighPeakThreshold) hasSpeechLevelSound = true;
                }
            }
            else
            {
                if (quiet)
                {
                    speechVoiced = false;
                }
                else
                {
                    lastSpeechFrame = frameIndex;
                    if (peakNorm >= HighPeakThreshold) hasSpeechLevelSound = true;
                }
            }
        }

        private void ResetActivityLocked()
        {
            frameRms.Clear();
            frameSumSq = 0;
            frameSamplesInProgress = 0;
            framePeakAbs = 0;
            speechFrameCount = 0;
            firstSpeechFrame = -1;
            lastSpeechFrame = -1;
            pauseEpoch = 0;
            hasSpeechLevelSound = false;
            consecutiveLoudFrames = 0;
            consecutiveLoudPeak = 0.0;
            speechVoiced = false;
        }

        private void RaiseDiagnostic(string message)
        {
            Action<string> handler = Diagnostic;
            if (handler == null) return;
            try { handler(message); }
            catch (Exception) { }
        }

        private void RaiseApproachingCap()
        {
            Action handler = ApproachingCap;
            if (handler == null) return;
            try { handler(); }
            catch (Exception) { }
        }

        private void RaiseReachedCap()
        {
            Action handler = ReachedCap;
            if (handler == null) return;
            try { handler(); }
            catch (Exception) { }
        }
    }
}
