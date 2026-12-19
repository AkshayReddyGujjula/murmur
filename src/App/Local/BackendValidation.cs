using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Murmur.App.Local
{
    public sealed class BenchRecord
    {
        public string Status { get; set; }       // "ok" or "bad"
        public double LatencyMs { get; set; }    // 5 s clip, worker-side run time
        public double LoadMs { get; set; }
        public double Wer { get; set; }
        public string Reason { get; set; }
        public string CheckedUtc { get; set; }
    }

    // bench.json under the models root: hardware key -> model id -> backend -> record.
    public sealed class BenchStore
    {
        public const string FileName = "bench.json";
        private readonly string path;
        private Dictionary<string, Dictionary<string, Dictionary<string, BenchRecord>>> data;

        public BenchStore(string modelsRoot)
        {
            path = Path.Combine(Path.GetFullPath(modelsRoot), FileName);
            data = Read(path);
        }

        public BenchRecord Get(string hardwareKey, string modelId, AsrBackend backend)
        {
            Dictionary<string, Dictionary<string, BenchRecord>> models;
            Dictionary<string, BenchRecord> backends;
            BenchRecord record;
            if (data.TryGetValue(hardwareKey, out models) && models.TryGetValue(modelId, out backends)
                && backends.TryGetValue(Name(backend), out record)) return record;
            return null;
        }

        public void Put(string hardwareKey, string modelId, AsrBackend backend, BenchRecord record)
        {
            Dictionary<string, Dictionary<string, BenchRecord>> models;
            if (!data.TryGetValue(hardwareKey, out models)) data[hardwareKey] = models = new Dictionary<string, Dictionary<string, BenchRecord>>();
            Dictionary<string, BenchRecord> backends;
            if (!models.TryGetValue(modelId, out backends)) models[modelId] = backends = new Dictionary<string, BenchRecord>();
            backends[Name(backend)] = record;
            string temporary = path + ".tmp";
            File.WriteAllText(temporary, Serialize(data), new UTF8Encoding(false));
            ReplaceWithRetry(temporary, path);
        }

        // Antivirus scans briefly lock files that were just written (ERROR_UNABLE_TO_REMOVE_REPLACED,
        // sharing violations, access denied), so the swap gets ten attempts over about 800 ms.
        private static void ReplaceWithRetry(string temp, string dest)
        {
            int[] delaysMs = { 20, 30, 50, 75, 100, 100, 125, 150, 150 };
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    // Checked every time: the destination can appear or vanish between attempts.
                    if (File.Exists(dest)) File.Replace(temp, dest, null);
                    else File.Move(temp, dest);
                    return;
                }
                catch (IOException) { if (attempt >= delaysMs.Length) throw; }
                catch (UnauthorizedAccessException) { if (attempt >= delaysMs.Length) throw; }
                System.Threading.Thread.Sleep(delaysMs[attempt]);
            }
        }

        public static string Name(AsrBackend backend) { return backend == AsrBackend.Vulkan ? "vulkan" : "cpu"; }

        public static readonly TimeSpan BadRecordTtl = TimeSpan.FromDays(7);

        // A "bad" record stops blacklisting Vulkan after BadRecordTtl, so a transient failure
        // (or a driver/runtime fix) gets retried. Missing or unparseable CheckedUtc values are
        // treated as non-expired (records written by older builds/tests stay in force).
        public static bool IsBadExpired(BenchRecord record, DateTime nowUtc)
        {
            if (record == null || record.Status != "bad") return false;
            DateTime checkedUtc;
            if (!TryParseCheckedUtc(record.CheckedUtc, out checkedUtc)) return false;
            return nowUtc - checkedUtc > BadRecordTtl;
        }

        public static bool IsBadUnexpired(BenchRecord record, DateTime nowUtc)
        {
            return record != null && record.Status == "bad" && !IsBadExpired(record, nowUtc);
        }

        internal static bool TryParseCheckedUtc(string value, out DateTime checkedUtc)
        {
            checkedUtc = DateTime.MinValue;
            if (String.IsNullOrWhiteSpace(value)) return false;
            return DateTime.TryParse(value, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out checkedUtc);
        }

        private static Dictionary<string, Dictionary<string, Dictionary<string, BenchRecord>>> Read(string file)
        {
            try
            {
                if (File.Exists(file) && new FileInfo(file).Length < 1024 * 1024)
                {
                    var parsed = Parse(File.ReadAllText(file));
                    if (parsed != null) return parsed;
                }
            }
            catch (ArgumentException) { }
            catch (FormatException) { }
            catch (InvalidOperationException) { }
            catch (IOException) { }
            return new Dictionary<string, Dictionary<string, Dictionary<string, BenchRecord>>>();
        }

        private static string Serialize(Dictionary<string, Dictionary<string, Dictionary<string, BenchRecord>>> root)
        {
            StringBuilder sb = new StringBuilder(256);
            sb.Append('{');
            bool firstHw = true;
            foreach (KeyValuePair<string, Dictionary<string, Dictionary<string, BenchRecord>>> hw in root)
            {
                if (!firstHw) sb.Append(',');
                firstHw = false;
                AppendJsonString(sb, hw.Key);
                sb.Append(":{");
                bool firstModel = true;
                if (hw.Value != null)
                {
                    foreach (KeyValuePair<string, Dictionary<string, BenchRecord>> model in hw.Value)
                    {
                        if (!firstModel) sb.Append(',');
                        firstModel = false;
                        AppendJsonString(sb, model.Key);
                        sb.Append(":{");
                        bool firstBackend = true;
                        if (model.Value != null)
                        {
                            foreach (KeyValuePair<string, BenchRecord> backend in model.Value)
                            {
                                if (!firstBackend) sb.Append(',');
                                firstBackend = false;
                                AppendJsonString(sb, backend.Key);
                                sb.Append(':');
                                BenchRecord r = backend.Value;
                                if (r == null) { sb.Append("null"); continue; }
                                sb.Append("{\"Status\":"); AppendJsonString(sb, r.Status);
                                sb.Append(",\"LatencyMs\":").Append(r.LatencyMs.ToString("R", CultureInfo.InvariantCulture));
                                sb.Append(",\"LoadMs\":").Append(r.LoadMs.ToString("R", CultureInfo.InvariantCulture));
                                sb.Append(",\"Wer\":").Append(r.Wer.ToString("R", CultureInfo.InvariantCulture));
                                sb.Append(",\"Reason\":"); AppendJsonString(sb, r.Reason);
                                sb.Append(",\"CheckedUtc\":"); AppendJsonString(sb, r.CheckedUtc);
                                sb.Append('}');
                            }
                        }
                        sb.Append('}');
                    }
                }
                sb.Append('}');
            }
            sb.Append('}');
            return sb.ToString();
        }

        private static void AppendJsonString(StringBuilder sb, string value)
        {
            if (value == null) { sb.Append("null"); return; }
            sb.Append('"');
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        private static Dictionary<string, Dictionary<string, Dictionary<string, BenchRecord>>> Parse(string json)
        {
            if (String.IsNullOrWhiteSpace(json)) return null;
            BenchJsonReader r = new BenchJsonReader(json);
            if (!r.Consume('{')) return null;
            var root = new Dictionary<string, Dictionary<string, Dictionary<string, BenchRecord>>>();
            bool firstHw = true;
            while (true)
            {
                if (r.Consume('}')) break;
                if (!firstHw && !r.Consume(',')) throw new FormatException();
                firstHw = false;
                string hwKey = r.ReadString();
                if (!r.Consume(':')) throw new FormatException();
                if (!r.PeekObject()) { r.SkipValue(0); continue; }   // null or not an object: absent
                r.Consume('{');
                var models = new Dictionary<string, Dictionary<string, BenchRecord>>();
                bool firstModel = true;
                while (true)
                {
                    if (r.Consume('}')) break;
                    if (!firstModel && !r.Consume(',')) throw new FormatException();
                    firstModel = false;
                    string modelKey = r.ReadString();
                    if (!r.Consume(':')) throw new FormatException();
                    if (!r.PeekObject()) { r.SkipValue(0); continue; }
                    r.Consume('{');
                    var backends = new Dictionary<string, BenchRecord>();
                    bool firstBe = true;
                    while (true)
                    {
                        if (r.Consume('}')) break;
                        if (!firstBe && !r.Consume(',')) throw new FormatException();
                        firstBe = false;
                        string beKey = r.ReadString();
                        if (!r.Consume(':')) throw new FormatException();
                        if (!r.PeekObject()) { r.SkipValue(0); continue; }
                        backends[beKey] = ReadBenchRecord(r);
                    }
                    models[modelKey] = backends;
                }
                root[hwKey] = models;
            }
            r.SkipWs();
            if (!r.AtEnd) throw new FormatException();
            return root;
        }

        private static BenchRecord ReadBenchRecord(BenchJsonReader r)
        {
            if (!r.Consume('{')) throw new FormatException();
            BenchRecord rec = new BenchRecord();
            bool first = true;
            while (true)
            {
                if (r.Consume('}')) break;
                if (!first && !r.Consume(',')) throw new FormatException();
                first = false;
                string key = r.ReadString();
                if (!r.Consume(':')) throw new FormatException();
                if (String.Equals(key, "Status", StringComparison.OrdinalIgnoreCase)) rec.Status = r.ReadStringOrNull();
                else if (String.Equals(key, "LatencyMs", StringComparison.OrdinalIgnoreCase)) rec.LatencyMs = r.ReadDouble();
                else if (String.Equals(key, "LoadMs", StringComparison.OrdinalIgnoreCase)) rec.LoadMs = r.ReadDouble();
                else if (String.Equals(key, "Wer", StringComparison.OrdinalIgnoreCase)) rec.Wer = r.ReadDouble();
                else if (String.Equals(key, "Reason", StringComparison.OrdinalIgnoreCase)) rec.Reason = r.ReadStringOrNull();
                else if (String.Equals(key, "CheckedUtc", StringComparison.OrdinalIgnoreCase)) rec.CheckedUtc = r.ReadStringOrNull();
                else r.SkipValue(0);
            }
            return rec;
        }

        private sealed class BenchJsonReader
        {
            private readonly string text;
            private readonly int len;
            private int pos;

            public BenchJsonReader(string text) { this.text = text; this.len = text.Length; }
            public bool AtEnd { get { return pos >= len; } }

            public void SkipWs()
            {
                while (pos < len)
                {
                    char c = text[pos];
                    if (c == ' ' || c == '\t' || c == '\r' || c == '\n') pos++;
                    else break;
                }
            }

            public bool Consume(char ch)
            {
                SkipWs();
                if (pos < len && text[pos] == ch) { pos++; return true; }
                return false;
            }

            public bool PeekObject()
            {
                SkipWs();
                return pos < len && text[pos] == '{';
            }

            public bool TryReadNull()
            {
                SkipWs();
                if (pos + 4 <= len && text[pos] == 'n' && text[pos + 1] == 'u' && text[pos + 2] == 'l' && text[pos + 3] == 'l')
                {
                    pos += 4;
                    return true;
                }
                return false;
            }

            public string ReadStringOrNull()
            {
                return TryReadNull() ? null : ReadString();
            }

            public string ReadString()
            {
                SkipWs();
                if (pos >= len || text[pos] != '"') throw new FormatException();
                pos++;
                int start = pos;
                while (pos < len)
                {
                    char c = text[pos];
                    if (c == '"') { string s = text.Substring(start, pos - start); pos++; return s; }
                    if (c == '\\') break;
                    if (c < 0x20) throw new FormatException();
                    pos++;
                }
                if (pos >= len) throw new FormatException();
                StringBuilder sb = new StringBuilder(64);
                if (pos > start) sb.Append(text, start, pos - start);
                while (pos < len)
                {
                    char c = text[pos++];
                    if (c == '"') return sb.ToString();
                    if (c == '\\')
                    {
                        if (pos >= len) throw new FormatException();
                        char esc = text[pos++];
                        switch (esc)
                        {
                            case '"': sb.Append('"'); break;
                            case '\\': sb.Append('\\'); break;
                            case '/': sb.Append('/'); break;
                            case 'b': sb.Append('\b'); break;
                            case 'f': sb.Append('\f'); break;
                            case 'n': sb.Append('\n'); break;
                            case 'r': sb.Append('\r'); break;
                            case 't': sb.Append('\t'); break;
                            case 'u':
                                if (pos + 4 > len) throw new FormatException();
                                int code = 0;
                                for (int i = 0; i < 4; i++)
                                {
                                    char hc = text[pos++];
                                    int d = hc >= '0' && hc <= '9' ? hc - '0' : hc >= 'a' && hc <= 'f' ? 10 + hc - 'a' : hc >= 'A' && hc <= 'F' ? 10 + hc - 'A' : -1;
                                    if (d < 0) throw new FormatException();
                                    code = (code << 4) | d;
                                }
                                sb.Append((char)code);
                                break;
                            default: throw new FormatException();
                        }
                    }
                    else if (c < 0x20) throw new FormatException();
                    else sb.Append(c);
                }
                throw new FormatException();
            }

            public double ReadDouble()
            {
                SkipWs();
                int start = pos;
                if (pos < len && text[pos] == '-') pos++;
                int digits = pos;
                while (pos < len && text[pos] >= '0' && text[pos] <= '9') pos++;
                if (pos == digits) throw new FormatException();
                if (pos < len && text[pos] == '.') { pos++; while (pos < len && text[pos] >= '0' && text[pos] <= '9') pos++; }
                if (pos < len && (text[pos] == 'e' || text[pos] == 'E'))
                {
                    pos++;
                    if (pos < len && (text[pos] == '+' || text[pos] == '-')) pos++;
                    while (pos < len && text[pos] >= '0' && text[pos] <= '9') pos++;
                }
                double val;
                if (!Double.TryParse(text.Substring(start, pos - start), NumberStyles.Float, CultureInfo.InvariantCulture, out val))
                    throw new FormatException();
                return val;
            }

            public void SkipValue(int depth)
            {
                if (depth > 24) throw new FormatException();
                SkipWs();
                if (pos >= len) throw new FormatException();
                char c = text[pos];
                if (c == '"') { ReadString(); return; }
                if (c == '{')
                {
                    pos++;
                    bool first = true;
                    while (!Consume('}'))
                    {
                        if (!first && !Consume(',')) throw new FormatException();
                        first = false;
                        ReadString();
                        if (!Consume(':')) throw new FormatException();
                        SkipValue(depth + 1);
                    }
                    return;
                }
                if (c == '[')
                {
                    pos++;
                    bool first = true;
                    while (!Consume(']'))
                    {
                        if (!first && !Consume(',')) throw new FormatException();
                        first = false;
                        SkipValue(depth + 1);
                    }
                    return;
                }
                if (TryReadNull()) return;
                if (pos + 4 <= len && text.Substring(pos, 4) == "true") { pos += 4; return; }
                if (pos + 5 <= len && text.Substring(pos, 5) == "false") { pos += 5; return; }
                ReadDouble();
            }
        }
    }

    public sealed class ValidationResult
    {
        public AsrBackend Recommended;    // Vulkan when it passed, otherwise Cpu
        public BenchRecord Vulkan;
        public BenchRecord Cpu;
    }

    // Runs a 5 s clip through the worker on Vulkan (no silent CPU fallback). Empty or garbled
    // output (normalised WER > 0.5 against the expected text, or against the CPU transcript when
    // no expected text is given) or a crash marks Vulkan bad for this hardware key and model.
    public static class BackendValidator
    {
        public const double ClipSeconds = 5.0;
        public const double MaxWer = 0.5;

        public static ValidationResult Validate(AsrClient client, string modelPath, string wavPath, string expectedText,
            string hardwareKey, string modelsRoot, int threads)
        {
            ValidationResult result = new ValidationResult();
            result.Recommended = AsrBackend.Cpu;
            float[] clip;
            try { clip = WavReader.Read16kMono(wavPath, ClipSeconds); }
            catch (Exception error)
            {
                if (!(error is IOException || error is InvalidDataException || error is UnauthorizedAccessException)) throw;
                result.Vulkan = Record("bad", 0, 0, 1, "Validation clip unreadable: " + error.Message);
                return result;
            }
            string modelId = Path.GetFileNameWithoutExtension(modelPath);
            string vulkanText;
            result.Vulkan = RunOne(client, modelPath, AsrBackend.Vulkan, threads, clip, out vulkanText);
            string reference = expectedText;
            if (String.IsNullOrWhiteSpace(reference))
            {
                string cpuText;
                result.Cpu = RunOne(client, modelPath, AsrBackend.Cpu, threads, clip, out cpuText);
                reference = result.Cpu.Status == "ok" ? cpuText : null;
            }
            if (result.Vulkan.Status == "ok")
            {
                if (String.IsNullOrWhiteSpace(vulkanText)) Mark(result.Vulkan, "Empty transcript.");
                else if (reference != null)
                {
                    result.Vulkan.Wer = WordErrorRate.Compute(reference, vulkanText);
                    if (result.Vulkan.Wer > MaxWer) Mark(result.Vulkan, "Garbled transcript.");
                }
            }
            if (result.Vulkan.Status == "ok") result.Recommended = AsrBackend.Vulkan;
            try
            {
                BenchStore store = new BenchStore(modelsRoot);
                store.Put(hardwareKey, modelId, AsrBackend.Vulkan, result.Vulkan);
                if (result.Cpu != null) store.Put(hardwareKey, modelId, AsrBackend.Cpu, result.Cpu);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            return result;
        }

        private static BenchRecord RunOne(AsrClient client, string modelPath, AsrBackend backend, int threads, float[] clip, out string text)
        {
            text = "";
            AsrLoadRequest load = new AsrLoadRequest();
            load.ModelPath = modelPath;
            load.Backend = backend;
            load.Threads = threads;
            load.Style = AsrStyle.Clean;
            load.Timestamps = AsrTimestamps.None;
            load.AllowCpuFallback = false;
            AsrLoadResult loaded = client.Load(load);
            if (!loaded.Ok) return Record("bad", 0, 0, 1, loaded.Error + ": " + loaded.Message);
            if (!String.Equals(loaded.BackendUsed, BenchStore.Name(backend), StringComparison.OrdinalIgnoreCase))
                return Record("bad", 0, loaded.LoadMs, 1, "Ran on " + loaded.BackendUsed + " instead.");
            // The first run includes one-time pipeline compilation; the second gives the warm latency.
            AsrTranscription run = null;
            for (int i = 0; i < 2; i++)
            {
                run = client.Transcribe(clip, null);
                if (!run.Ok || run.Restarted) return Record("bad", 0, loaded.LoadMs, 1, run.Error + ": " + run.Message);
            }
            text = run.Text;
            return Record("ok", run.RunMs, loaded.LoadMs, 0, "");
        }

        private static void Mark(BenchRecord record, string reason) { record.Status = "bad"; record.Reason = reason; }

        private static BenchRecord Record(string status, double latency, double load, double wer, string reason)
        {
            BenchRecord record = new BenchRecord();
            record.Status = status;
            record.LatencyMs = Math.Round(latency, 1);
            record.LoadMs = Math.Round(load, 1);
            record.Wer = wer;
            record.Reason = reason;
            record.CheckedUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
            return record;
        }
    }
}
