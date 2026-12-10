using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Web.Script.Serialization;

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
            File.WriteAllText(temporary, new JavaScriptSerializer().Serialize(data));
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }

        public static string Name(AsrBackend backend) { return backend == AsrBackend.Vulkan ? "vulkan" : "cpu"; }

        private static Dictionary<string, Dictionary<string, Dictionary<string, BenchRecord>>> Read(string file)
        {
            try
            {
                if (File.Exists(file) && new FileInfo(file).Length < 1024 * 1024)
                {
                    var parsed = new JavaScriptSerializer().Deserialize<Dictionary<string, Dictionary<string, Dictionary<string, BenchRecord>>>>(File.ReadAllText(file));
                    if (parsed != null) return parsed;
                }
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (IOException) { }
            return new Dictionary<string, Dictionary<string, Dictionary<string, BenchRecord>>>();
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
