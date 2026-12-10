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
        public const int MaxSamples = SampleRate * MaxDurationSeconds; // 14,400,000 samples = 28.8 MB
        public static readonly TimeSpan DefaultRescueRetention = TimeSpan.FromMinutes(10);
        private static readonly short[] EmptyInt16 = new short[0];
        private static readonly float[] EmptyFloat32 = new float[0];

        private enum BufferState
        {
            Empty,
            Recording,
            Ended,
            Retained
        }

        public event Action<string> Diagnostic;

        private readonly object gate = new object();
        private readonly List<short[]> segments = new List<short[]>();
        private readonly int maxSamples;
        private readonly int segmentSamples;
        private readonly TimeSpan rescueRetention;
        private readonly Func<DateTime> utcNow;

        private BufferState state = BufferState.Empty;
        private int currentTakeId;
        private int totalSamples;
        private bool truncated;
        private bool unavailable;
        private string unavailableReason;
        private DateTime retainedAtUtc;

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
                bool hitCap = false;
                if (toWrite > remaining)
                {
                    toWrite = remaining;
                    hitCap = true;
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

                if (hitCap && !truncated)
                {
                    truncated = true;
                    diag = "Take audio buffer reached its 15-minute cap; remaining audio will not be buffered.";
                }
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
                    unavailable = true;
                    unavailableReason = reason;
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
                int copied = 0;
                for (int i = 0; i < segments.Count && copied < totalSamples; i++)
                {
                    short[] seg = segments[i];
                    int chunk = totalSamples - copied;
                    if (chunk > segmentSamples) chunk = segmentSamples;
                    for (int j = 0; j < chunk; j++)
                    {
                        result[copied + j] = seg[j] * inv32768;
                    }
                    copied += chunk;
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
            unavailable = false;
            unavailableReason = null;
            retainedAtUtc = DateTime.MinValue;
        }

        private void ZeroSegmentsLocked()
        {
            for (int i = 0; i < segments.Count; i++)
            {
                Array.Clear(segments[i], 0, segments[i].Length);
            }
            segments.Clear();
        }

        private void RaiseDiagnostic(string message)
        {
            Action<string> handler = Diagnostic;
            if (handler == null) return;
            try { handler(message); }
            catch (Exception) { }
        }
    }
}
