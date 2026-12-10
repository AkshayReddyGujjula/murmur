using System;

namespace Murmur.App.Local
{
    internal sealed class DiarizeRequest
    {
        internal ulong Id;
        internal string ModelPath;
        internal string WavPath;
        internal byte MaxSystemRamPercent;

        internal Frame Encode()
        {
            return new PayloadWriter().U64(Id).Str(ModelPath).Str(WavPath).U8(MaxSystemRamPercent).ToFrame(MessageType.Diarize);
        }

        internal static DiarizeRequest Decode(Frame frame)
        {
            var reader = new PayloadReader(frame);
            var request = new DiarizeRequest { Id = reader.U64(), ModelPath = reader.Str(), WavPath = reader.Str(),
                MaxSystemRamPercent = reader.U8() };
            reader.End();
            if (request.MaxSystemRamPercent > 100) throw new ProtocolException("Invalid system RAM limit.");
            return request;
        }
    }

    internal sealed class DiarizeTurn
    {
        internal long StartMs;
        internal long EndMs;
        internal int SpeakerId;
    }

    internal sealed class DiarizeResult
    {
        internal const int MaxTurns = 1000000;
        internal ulong Id;
        internal AsrError Error;
        internal string Message;
        internal long AudioMs;
        internal double RunMs;
        internal DiarizeTurn[] Turns = new DiarizeTurn[0];
        internal bool Ok { get { return Error == AsrError.Ok; } }

        internal static DiarizeResult Failure(ulong id, AsrError error, string message)
        {
            return new DiarizeResult { Id = id, Error = error, Message = message };
        }

        internal Frame Encode()
        {
            var writer = new PayloadWriter().U64(Id).I32((int)Error).Str(Message).I64(AudioMs).F64(RunMs).U32((uint)Turns.Length);
            foreach (DiarizeTurn turn in Turns)
                writer.I64(turn.StartMs).I64(turn.EndMs).I32(turn.SpeakerId);
            return writer.ToFrame(MessageType.DiarizeReply);
        }

        internal static DiarizeResult Decode(Frame frame)
        {
            var reader = new PayloadReader(frame);
            var result = new DiarizeResult { Id = reader.U64(), Error = (AsrError)reader.I32(), Message = reader.Str(),
                AudioMs = reader.I64(), RunMs = reader.F64() };
            uint count = reader.U32();
            if (!Enum.IsDefined(typeof(AsrError), result.Error) || count > MaxTurns || count > frame.Payload.Length / 20u || result.AudioMs < 0
                || result.RunMs < 0 || Double.IsNaN(result.RunMs) || Double.IsInfinity(result.RunMs)
                || (!result.Ok && count != 0))
                throw new ProtocolException("Invalid speaker labeling result.");
            result.Turns = new DiarizeTurn[count];
            for (int i = 0; i < result.Turns.Length; i++)
            {
                var turn = new DiarizeTurn { StartMs = reader.I64(), EndMs = reader.I64(), SpeakerId = reader.I32() };
                if (turn.StartMs < 0 || turn.EndMs <= turn.StartMs || turn.EndMs > result.AudioMs || turn.SpeakerId < 1 || turn.SpeakerId > 8)
                    throw new ProtocolException("Invalid speaker turn.");
                result.Turns[i] = turn;
            }
            reader.End();
            return result;
        }
    }
}
