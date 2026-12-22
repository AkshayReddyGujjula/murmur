using System;
using System.IO;
using System.Threading;

namespace Murmur.App.Local
{
    internal interface IAsrDiarizer
    {
        DiarizeResult Diarize(DiarizeRequest request, Func<bool> abort);
    }

    internal sealed partial class AsrWorker
    {
        internal static int SpeakerLabelCeiling(byte requested)
        {
            return requested == 0 ? MemoryGate.SpeakerLabelMaxSystemPercent : Math.Min((int)requested, MemoryGate.SpeakerLabelMaxSystemPercent);
        }

        private DiarizeResult Diarize(DiarizeRequest request)
        {
            IAsrDiarizer diarizer = engine as IAsrDiarizer;
            if (diarizer == null) return DiarizeResult.Failure(request.Id, AsrError.RunFailed, "Speaker labeling is unavailable.");
            engine.Unload();
            loaded = null;
            limitBytes = 0;
            memoryTripped = false;
            int ceiling = SpeakerLabelCeiling(request.MaxSystemRamPercent);
            MemoryGateResult gate = LocalMemory.CheckSystem(MemoryGate.EstimateLoadBytes(DiarizationModelPin.SizeBytes, AsrBackend.Cpu), ceiling);
            if (!gate.Allowed) return DiarizeResult.Failure(request.Id, AsrError.InsufficientMemory, gate.Message);

            limitBytes = (long)MemoryGate.DefaultPrivateLimitMB(DiarizationModelPin.SizeBytes) * 1024 * 1024;
            busy = true;
            lock (cancelled) { currentId = request.Id; hasCurrent = true; }
            try
            {
                DiarizeResult result = diarizer.Diarize(request, delegate { return memoryTripped || IsCancelled(request.Id); });
                if (memoryTripped)
                    return DiarizeResult.Failure(request.Id, AsrError.MemoryLimit, "The speaker labeling worker exceeded its memory limit.");
                if (IsCancelled(request.Id)) return DiarizeResult.Failure(request.Id, AsrError.Cancelled, "Cancelled.");
                return result;
            }
            catch (AsrException error)
            {
                if (memoryTripped)
                    return DiarizeResult.Failure(request.Id, AsrError.MemoryLimit, "The speaker labeling worker exceeded its memory limit.");
                if (IsCancelled(request.Id)) return DiarizeResult.Failure(request.Id, AsrError.Cancelled, "Cancelled.");
                return DiarizeResult.Failure(request.Id, error.Code, error.Message);
            }
            finally
            {
                EndRun();
                limitBytes = 0;
                memoryTripped = false;
                lock (cancelled) { hasCurrent = false; cancelled.Remove(request.Id); }
            }
        }
    }

    public sealed partial class AsrClient
    {
        internal DiarizeResult Diarize(string modelPath, string wavPath, byte maxSystemRamPercent)
        {
            CancelPreview();
            lock (requestLock)
            {
                if (disposed) return DiarizeResult.Failure(0, AsrError.NotInitialized, "The local engine was closed.");
                long bytes;
                try { bytes = new FileInfo(wavPath).Length; }
                catch (Exception failure)
                {
                    if (!(failure is IOException || failure is ArgumentException || failure is UnauthorizedAccessException
                        || failure is NotSupportedException)) throw;
                    return DiarizeResult.Failure(0, AsrError.BadAudio, "Could not open system.wav.");
                }
                string message;
                AsrError error = EnsureStarted(out message);
                if (error != AsrError.Ok) return DiarizeResult.Failure(0, error, message);
                var request = new DiarizeRequest { Id = (ulong)Interlocked.Increment(ref nextId), ModelPath = modelPath,
                    WavPath = wavPath, MaxSystemRamPercent = maxSystemRamPercent };
                Frame reply;
                int timeout = (int)Math.Min(Int32.MaxValue, options.LoadTimeoutMs + bytes / 32000.0 * 3000);
                Interlocked.Exchange(ref activeId, (long)request.Id);
                try { error = Request(request.Encode(), MessageType.DiarizeReply, timeout, out reply, out message); }
                finally
                {
                    Interlocked.Exchange(ref activeId, 0);
                    modelLoaded = false;
                    Touch();
                }
                if (error != AsrError.Ok) return DiarizeResult.Failure(request.Id, error, message);
                try
                {
                    DiarizeResult result = DiarizeResult.Decode(reply);
                    if (result.Id != request.Id) throw new ProtocolException("Reply id does not match the request.");
                    return result;
                }
                catch (ProtocolException failure) { return DiarizeResult.Failure(request.Id, AsrError.Protocol, failure.Message); }
            }
        }
    }
}
