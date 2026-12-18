using System;
using System.IO;

namespace Murmur.App
{
    internal static class VadModelPin
    {
        internal const string Id = "silero-vad-v6.2-F32";
        internal const string Kind = "vad";
        internal const string FileName = "silero-vad-v6.2-F32.gguf";
        internal const long SizeBytes = 1241056;
        internal const string Sha256 = "0d871a800c420fdd5d1b17a3aea4296d1c39608f0ff4a9295eb76457eb1c88e6";
        internal const string Source = "https://huggingface.co/handy-computer/silero-vad-v6.2-gguf/resolve/main/" + FileName;
        internal const string License = "MIT";
        internal const string LicenseUrl = "https://opensource.org/licenses/MIT";

        internal static bool IsFileName(string name)
        {
            return String.Equals(FileName, name, StringComparison.OrdinalIgnoreCase);
        }

        internal static string FilePath(string modelsRoot)
        {
            return Path.Combine(modelsRoot, Id, FileName);
        }
    }
}
