using System;

namespace Murmur.App
{
    internal static class DiarizationModelPin
    {
        internal const string Id = "nemotron-3-diarization-q8_0";
        internal const string Kind = "diarization";
        internal const string FileName = "Nemotron-3-Diarization-Q8_0.gguf";
        internal const long SizeBytes = 108664384;
        internal const string Sha256 = "8bb6dbb3de10c94f2b413e83e0219f6a7c4a86e3a9be3074e2b46e17b9770028";
        internal const string Source = "https://huggingface.co/handy-computer/Nemotron-3-Diarization-gguf/resolve/main/" + FileName;

        internal static bool IsFileName(string name)
        {
            return String.Equals(FileName, name, StringComparison.OrdinalIgnoreCase);
        }
    }
}
