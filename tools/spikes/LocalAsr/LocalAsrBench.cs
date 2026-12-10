// Throwaway Phase 0 spike: offline ASR benchmark over the sherpa-onnx C API.
// Usage: LocalAsrBench.exe --model-dir <dir> --model-type <type> --wavs <list.tsv>
//          [--runtime <dir with sherpa-onnx-c-api.dll>] [--threads N] [--provider cpu|cuda|directml]
//          [--mode whole|vad|fixed] [--vad <silero_vad.onnx>] [--window-sec 20] [--max-speech-sec 20]
//          [--warmup 0|1] [--out results.tsv] [--label text] [--max-decode-sec <=20] [--max-private-mb <=2500]
// Guards (hard, can only be lowered): at most 20 s of audio per decode call (whole mode refuses
// longer files), one stream per segment destroyed immediately, and a sampler thread that kills
// the process with FailFast when its private bytes exceed 2500 MB.
// list.tsv: <wav path>\t<reference text>; relative paths resolve against the TSV folder;
// blank lines and lines starting with '#' are skipped; an empty reference skips WER.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Murmur.Spikes.LocalAsr
{
    internal static class LocalAsrBench
    {
        private static int Main(string[] args)
        {
            try { return Run(Options.Parse(args)); }
            catch (Exception e) { Console.Error.WriteLine("error: " + e.Message); return 1; }
        }

        private static int Run(Options o)
        {
            CultureInfo inv = CultureInfo.InvariantCulture;
            Thread.CurrentThread.CurrentCulture = inv;
            List<Item> items = ReadList(o.Wavs);
            Mem.Sample baseline = Mem.Now();
            SherpaNative.Preload(o.Runtime);
            Console.WriteLine("sherpa-onnx {0} ({1})", SherpaNative.FromUtf8(SherpaNative.SherpaOnnxGetVersionStr()), SherpaNative.FromUtf8(SherpaNative.SherpaOnnxGetGitSha1()));
            Console.WriteLine("model-type={0} threads={1} provider={2} mode={3} label={4}", o.ModelType, o.Threads, o.Provider, o.Mode, o.Label);
            Console.WriteLine("baseline (CLR + DLLs not yet loaded): private {0} MB, working set {1} MB", Mb(baseline.Private), Mb(baseline.WorkingSet));

            Console.WriteLine("guards: max {0} s of audio per decode call, abort if private bytes > {1} MB", o.MaxDecodeSec, o.MaxPrivateMb);
            using (Utf8Strings s = new Utf8Strings())
            using (Mem.Sampler sampler = new Mem.Sampler(o.MaxPrivateMb * 1024L * 1024L))
            {
                OfflineRecognizerConfig config = BuildConfig(o, s);
                sampler.Reset();
                Stopwatch load = Stopwatch.StartNew();
                IntPtr recognizer = SherpaNative.SherpaOnnxCreateOfflineRecognizer(ref config);
                load.Stop();
                if (recognizer == IntPtr.Zero) throw new InvalidOperationException("SherpaOnnxCreateOfflineRecognizer returned NULL (bad model paths/type?)");
                Mem.Sample afterLoad = Mem.Now();
                Console.WriteLine("model load: {0:F2} s; private {1} MB, working set {2} MB (load peak private {3} MB)", load.Elapsed.TotalSeconds, Mb(afterLoad.Private), Mb(afterLoad.WorkingSet), Mb(sampler.PeakPrivate));

                IntPtr vad = IntPtr.Zero;
                if (o.Mode == "vad") vad = CreateVad(o, s);
                try
                {
                    if (o.Warmup && items.Count > 0)
                    {
                        // Warm up on at most the first 10 s of the first file (always within the cap).
                        float[] first = Wav.Read(items[0].Path);
                        Stopwatch w = Stopwatch.StartNew();
                        DecodeOnce(recognizer, first, 0, Math.Min(first.Length, 10 * 16000), o);
                        Console.WriteLine("warm-up decode of {0} (<= 10 s): {1:F2} s (excluded from results)", Path.GetFileName(items[0].Path), w.Elapsed.TotalSeconds);
                    }
                    Report(o, items, recognizer, vad, sampler, load.Elapsed.TotalSeconds, afterLoad);
                }
                finally
                {
                    if (vad != IntPtr.Zero) SherpaNative.SherpaOnnxDestroyVoiceActivityDetector(vad);
                    SherpaNative.SherpaOnnxDestroyOfflineRecognizer(recognizer);
                }
                Mem.Sample afterDestroy = Mem.Now();
                Mem.Sample peaks = Mem.ProcessPeaks();
                Console.WriteLine("after destroy (in-process): private {0} MB, working set {1} MB", Mb(afterDestroy.Private), Mb(afterDestroy.WorkingSet));
                Console.WriteLine("process peak: private {0} MB, working set {1} MB", Mb(peaks.Private), Mb(peaks.WorkingSet));
            }
            return 0;
        }

        private static void Report(Options o, List<Item> items, IntPtr recognizer, IntPtr vad, Mem.Sampler sampler, double loadSec, Mem.Sample afterLoad)
        {
            StringBuilder tsv = new StringBuilder("label\tfile\taudio_s\tdecode_s\trtf\tsegments\tref_words\terrors\twer\tpeak_private_mb\tpeak_ws_mb\thyp\n");
            int totalErrors = 0, totalRef = 0;
            double totalAudio = 0, totalDecode = 0;
            long peakPrivate = 0, peakWs = 0;
            foreach (Item item in items)
            {
                float[] samples = Wav.Read(item.Path);
                double audioSec = samples.Length / 16000.0;
                if (o.Mode == "whole" && audioSec > o.MaxDecodeSec)
                {
                    Console.WriteLine();
                    Console.WriteLine("{0}  audio {1:F1} s  REFUSED: longer than the {2} s per-decode cap; use --mode vad or fixed", Path.GetFileName(item.Path), audioSec, o.MaxDecodeSec);
                    tsv.AppendFormat(CultureInfo.InvariantCulture, "{0}\t{1}\t{2:F2}\t\t\t\t\t\t\t\t\tREFUSED (> {3} s cap)\n", o.Label, Path.GetFileName(item.Path), audioSec, o.MaxDecodeSec);
                    continue;
                }
                sampler.Reset();
                Stopwatch sw = Stopwatch.StartNew();
                int segments;
                string hyp = Transcribe(recognizer, vad, samples, o.Mode, o, out segments);
                sw.Stop();
                double decodeSec = sw.Elapsed.TotalSeconds;
                long filePeakPrivate = sampler.PeakPrivate, filePeakWs = sampler.PeakWorkingSet;
                peakPrivate = Math.Max(peakPrivate, filePeakPrivate);
                peakWs = Math.Max(peakWs, filePeakWs);
                totalAudio += audioSec; totalDecode += decodeSec;
                string werText = "-";
                int refWords = 0, errors = 0;
                if (item.Reference.Length > 0)
                {
                    string[] r = Wer.Normalize(item.Reference), h = Wer.Normalize(hyp);
                    refWords = r.Length; errors = Wer.Distance(r, h);
                    totalRef += refWords; totalErrors += errors;
                    werText = (100.0 * errors / Math.Max(1, refWords)).ToString("F1") + "%";
                }
                Console.WriteLine();
                Console.WriteLine("{0}  audio {1:F1} s  decode {2:F2} s  RTF {3:F3}  segs {4}  WER {5}  peak private {6} MB  peak WS {7} MB",
                    Path.GetFileName(item.Path), audioSec, decodeSec, decodeSec / audioSec, segments, werText, Mb(filePeakPrivate), Mb(filePeakWs));
                Console.WriteLine("  HYP: " + Clip(hyp));
                if (item.Reference.Length > 0) Console.WriteLine("  REF: " + Clip(item.Reference));
                tsv.AppendFormat(CultureInfo.InvariantCulture, "{0}\t{1}\t{2:F2}\t{3:F3}\t{4:F4}\t{5}\t{6}\t{7}\t{8}\t{9}\t{10}\t{11}\n",
                    o.Label, Path.GetFileName(item.Path), audioSec, decodeSec, decodeSec / audioSec, segments, refWords, errors,
                    item.Reference.Length > 0 ? (100.0 * errors / Math.Max(1, refWords)).ToString("F2", CultureInfo.InvariantCulture) : "",
                    Mb(filePeakPrivate), Mb(filePeakWs), hyp.Replace('\t', ' ').Replace('\n', ' '));
            }
            Console.WriteLine();
            Console.WriteLine("SUMMARY label={0} model-type={1} threads={2} provider={3} mode={4}", o.Label, o.ModelType, o.Threads, o.Provider, o.Mode);
            Console.WriteLine("  load {0:F2} s | private after load {1} MB | files {2} | audio {3:F1} s | decode {4:F2} s | aggregate RTF {5:F3} | WER {6} ({7}/{8}) | peak private during decode {9} MB | peak WS {10} MB",
                loadSec, Mb(afterLoad.Private), items.Count, totalAudio, totalDecode, totalDecode / Math.Max(1e-9, totalAudio),
                totalRef > 0 ? (100.0 * totalErrors / totalRef).ToString("F2") + "%" : "-", totalErrors, totalRef, Mb(peakPrivate), Mb(peakWs));
            if (o.Out != null)
            {
                bool exists = File.Exists(o.Out);
                string text = tsv.ToString();
                if (exists) text = text.Substring(text.IndexOf('\n') + 1); // append without a second header
                File.AppendAllText(o.Out, text, new UTF8Encoding(false));
            }
        }

        private static string Transcribe(IntPtr recognizer, IntPtr vad, float[] samples, string mode, Options o)
        {
            int segments;
            return Transcribe(recognizer, vad, samples, mode, o, out segments);
        }

        private static string Transcribe(IntPtr recognizer, IntPtr vad, float[] samples, string mode, Options o, out int segments)
        {
            List<string> parts = new List<string>();
            if (mode == "whole")
            {
                parts.Add(DecodeOnce(recognizer, samples, 0, samples.Length, o));
            }
            else if (mode == "fixed")
            {
                AddWindows(recognizer, samples, (int)(Math.Min(o.WindowSec, o.MaxDecodeSec) * 16000), parts, o);
            }
            else
            {
                // Feed the VAD in its native 512-sample windows, decode each finished segment
                // immediately (as a live worker would), then flush the tail.
                SherpaNative.SherpaOnnxVoiceActivityDetectorReset(vad);
                const int chunk = 512;
                float[] buf = new float[chunk];
                for (int start = 0; start < samples.Length; start += chunk)
                {
                    int n = Math.Min(chunk, samples.Length - start);
                    if (n != chunk) buf = new float[n];
                    Array.Copy(samples, start, buf, 0, n);
                    SherpaNative.SherpaOnnxVoiceActivityDetectorAcceptWaveform(vad, buf, n);
                    DrainVad(recognizer, vad, parts, o);
                }
                SherpaNative.SherpaOnnxVoiceActivityDetectorFlush(vad);
                DrainVad(recognizer, vad, parts, o);
            }
            segments = parts.Count;
            return string.Join(" ", parts.Where(p => p.Length > 0).ToArray());
        }

        // Splits audio into consecutive windows of at most `window` samples, one stream each.
        private static void AddWindows(IntPtr recognizer, float[] samples, int window, List<string> parts, Options o)
        {
            for (int start = 0; start < samples.Length; start += window)
                parts.Add(DecodeOnce(recognizer, samples, start, Math.Min(window, samples.Length - start), o));
        }

        private static void DrainVad(IntPtr recognizer, IntPtr vad, List<string> parts, Options o)
        {
            while (SherpaNative.SherpaOnnxVoiceActivityDetectorEmpty(vad) == 0)
            {
                IntPtr seg = SherpaNative.SherpaOnnxVoiceActivityDetectorFront(vad);
                try
                {
                    SpeechSegment s = (SpeechSegment)Marshal.PtrToStructure(seg, typeof(SpeechSegment));
                    float[] samples = new float[s.N];
                    Marshal.Copy(s.Samples, samples, 0, s.N);
                    // max_speech_duration should keep segments under the cap; split defensively if not.
                    AddWindows(recognizer, samples, (int)(o.MaxDecodeSec * 16000), parts, o);
                }
                finally
                {
                    SherpaNative.SherpaOnnxDestroySpeechSegment(seg);
                    SherpaNative.SherpaOnnxVoiceActivityDetectorPop(vad);
                }
            }
        }

        // One stream per call, destroyed before returning. Refuses more than MaxDecodeSec of audio:
        // whole-clip decoding grows memory with clip length (66 s -> 1.8 GB, 5 min -> >4.5 GB).
        private static string DecodeOnce(IntPtr recognizer, float[] samples, int offset, int count, Options o)
        {
            if (count > (int)(o.MaxDecodeSec * 16000) + 1)
                throw new InvalidOperationException("refusing to decode " + (count / 16000.0).ToString("F1") + " s in one call (cap " + o.MaxDecodeSec + " s)");
            float[] slice = samples;
            if (offset != 0 || count != samples.Length) { slice = new float[count]; Array.Copy(samples, offset, slice, 0, count); }
            IntPtr stream = SherpaNative.SherpaOnnxCreateOfflineStream(recognizer);
            if (stream == IntPtr.Zero) throw new InvalidOperationException("SherpaOnnxCreateOfflineStream returned NULL");
            try
            {
                SherpaNative.SherpaOnnxAcceptWaveformOffline(stream, 16000, slice, count);
                SherpaNative.SherpaOnnxDecodeOfflineStream(recognizer, stream);
                IntPtr result = SherpaNative.SherpaOnnxGetOfflineStreamResult(stream);
                if (result == IntPtr.Zero) return "";
                try { return (SherpaNative.FromUtf8(Marshal.ReadIntPtr(result)) ?? "").Trim(); }
                finally { SherpaNative.SherpaOnnxDestroyOfflineRecognizerResult(result); }
            }
            finally { SherpaNative.SherpaOnnxDestroyOfflineStream(stream); }
        }

        private static OfflineRecognizerConfig BuildConfig(Options o, Utf8Strings s)
        {
            OfflineRecognizerConfig c = new OfflineRecognizerConfig();
            c.FeatConfig.SampleRate = 16000;
            c.FeatConfig.FeatureDim = 80;
            c.DecodingMethod = s.Get("greedy_search");
            c.MaxActivePaths = 4;
            OfflineModelConfig m = c.ModelConfig;
            m.NumThreads = o.Threads;
            m.Debug = o.Debug ? 1 : 0;
            m.Provider = s.Get(o.Provider);
            string d = o.ModelDir;
            switch (o.ModelType)
            {
                case "nemo_transducer":
                case "transducer":
                    m.Transducer.Encoder = s.Get(Find(d, "encoder"));
                    m.Transducer.Decoder = s.Get(Find(d, "decoder"));
                    m.Transducer.Joiner = s.Get(Find(d, "joiner"));
                    m.ModelType = s.Get(o.ModelType);
                    break;
                case "whisper":
                    m.Whisper.Encoder = s.Get(Find(d, "encoder"));
                    m.Whisper.Decoder = s.Get(Find(d, "decoder"));
                    m.Whisper.Language = s.Get("en");
                    m.Whisper.Task = s.Get("transcribe");
                    m.Whisper.TailPaddings = -1;
                    break;
                case "moonshine":
                    m.Moonshine.Preprocessor = s.Get(Find(d, "preprocess", true));
                    m.Moonshine.Encoder = s.Get(Find(d, "encode"));
                    m.Moonshine.UncachedDecoder = s.Get(Find(d, "uncached_decode", true));
                    m.Moonshine.CachedDecoder = s.Get(Find(d, "cached_decode", true, "uncached"));
                    m.Moonshine.MergedDecoder = s.Get(Find(d, "merged_decode", true));
                    break;
                case "nemo_ctc":
                    m.NemoCtc.Model = s.Get(Find(d, "model"));
                    break;
                case "sense_voice":
                    m.SenseVoice.Model = s.Get(Find(d, "model"));
                    m.SenseVoice.Language = s.Get("en");
                    m.SenseVoice.UseItn = 1;
                    break;
                case "paraformer":
                    m.Paraformer.Model = s.Get(Find(d, "model"));
                    break;
                default:
                    throw new ArgumentException("unsupported --model-type " + o.ModelType + " (nemo_transducer, transducer, whisper, moonshine, nemo_ctc, sense_voice, paraformer)");
            }
            m.Tokens = s.Get(FindTokens(d));
            c.ModelConfig = m;
            return c;
        }

        private static IntPtr CreateVad(Options o, Utf8Strings s)
        {
            if (o.Vad == null) throw new ArgumentException("--mode vad needs --vad <silero_vad.onnx>");
            VadModelConfig v = new VadModelConfig();
            v.SileroVad.Model = s.Get(Path.GetFullPath(o.Vad));
            v.SileroVad.Threshold = 0.5f;
            v.SileroVad.MinSilenceDuration = 0.5f;
            v.SileroVad.MinSpeechDuration = 0.25f;
            v.SileroVad.WindowSize = 512;
            v.SileroVad.MaxSpeechDuration = (float)o.MaxSpeechSec;
            v.SampleRate = 16000;
            v.NumThreads = 1;
            v.Provider = s.Get("cpu");
            IntPtr vad = SherpaNative.SherpaOnnxCreateVoiceActivityDetector(ref v, 60f);
            if (vad == IntPtr.Zero) throw new InvalidOperationException("SherpaOnnxCreateVoiceActivityDetector returned NULL");
            return vad;
        }

        // Picks <dir>/*<stem>*.onnx, preferring an int8 file; `exclude` filters out look-alikes.
        private static string Find(string dir, string stem, bool optional = false, string exclude = null)
        {
            string[] all = Directory.GetFiles(dir, "*.onnx").Where(f =>
            {
                string n = Path.GetFileName(f).ToLowerInvariant();
                return n.Contains(stem) && (exclude == null || !n.Contains(exclude));
            }).OrderBy(f => Path.GetFileName(f).Length).ToArray();
            string pick = all.FirstOrDefault(f => f.ToLowerInvariant().Contains("int8")) ?? all.FirstOrDefault();
            if (pick == null && !optional) throw new FileNotFoundException("no *" + stem + "*.onnx in " + dir);
            return pick;
        }

        private static string FindTokens(string dir)
        {
            string[] t = Directory.GetFiles(dir, "*tokens.txt");
            if (t.Length == 0) throw new FileNotFoundException("no *tokens.txt in " + dir);
            return t[0];
        }

        private static List<Item> ReadList(string tsv)
        {
            string baseDir = Path.GetDirectoryName(Path.GetFullPath(tsv));
            List<Item> items = new List<Item>();
            foreach (string raw in File.ReadAllLines(tsv, Encoding.UTF8))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                int tab = line.IndexOf('\t');
                string path = tab < 0 ? line : line.Substring(0, tab);
                Item item = new Item();
                item.Path = Path.IsPathRooted(path) ? path : Path.Combine(baseDir, path);
                item.Reference = tab < 0 ? "" : line.Substring(tab + 1).Trim();
                items.Add(item);
            }
            if (items.Count == 0) throw new ArgumentException("no WAVs listed in " + tsv);
            return items;
        }

        private static string Clip(string s) { return s.Length <= 300 ? s : s.Substring(0, 300) + " …(" + s.Length + " chars)"; }
        private static long Mb(long bytes) { return bytes / (1024 * 1024); }

        private sealed class Item { public string Path; public string Reference; }
    }

    internal sealed class Options
    {
        public string ModelDir, ModelType = "nemo_transducer", Wavs, Provider = "cpu", Mode = "whole", Vad, Out, Label = "", Runtime;
        public int Threads = 4;
        public double WindowSec = 20, MaxSpeechSec = 20, MaxDecodeSec = 20;
        public long MaxPrivateMb = 2500;
        public bool Warmup = true, Debug;

        public static Options Parse(string[] args)
        {
            Options o = new Options();
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                Func<string> next = () => { if (i + 1 >= args.Length) throw new ArgumentException(a + " needs a value"); return args[++i]; };
                switch (a)
                {
                    case "--model-dir": o.ModelDir = next(); break;
                    case "--model-type": o.ModelType = next(); break;
                    case "--wavs": o.Wavs = next(); break;
                    case "--threads": o.Threads = int.Parse(next(), CultureInfo.InvariantCulture); break;
                    case "--provider": o.Provider = next(); break;
                    case "--mode": o.Mode = next(); break;
                    case "--vad": o.Vad = next(); break;
                    case "--window-sec": o.WindowSec = double.Parse(next(), CultureInfo.InvariantCulture); break;
                    case "--max-speech-sec": o.MaxSpeechSec = double.Parse(next(), CultureInfo.InvariantCulture); break;
                    case "--warmup": o.Warmup = next() != "0"; break;
                    case "--out": o.Out = next(); break;
                    case "--label": o.Label = next(); break;
                    case "--runtime": o.Runtime = next(); break;
                    case "--max-decode-sec": o.MaxDecodeSec = double.Parse(next(), CultureInfo.InvariantCulture); break;
                    case "--max-private-mb": o.MaxPrivateMb = long.Parse(next(), CultureInfo.InvariantCulture); break;
                    case "--debug": o.Debug = true; break;
                    default: throw new ArgumentException("unknown argument " + a + "\nusage: LocalAsrBench --model-dir <dir> --model-type nemo_transducer|transducer|whisper|moonshine|nemo_ctc|sense_voice|paraformer --wavs <list.tsv> [--runtime <dir>] [--threads N] [--provider cpu|cuda|directml] [--mode whole|vad|fixed] [--vad <silero_vad.onnx>] [--window-sec 20] [--max-speech-sec 20] [--warmup 0|1] [--out results.tsv] [--label text] [--max-decode-sec <=20] [--max-private-mb <=2500] [--debug]");
                }
            }
            // The caps may be lowered, never raised (machine RAM budget; see docs/LOCAL-ASR-SPIKE.md).
            if (o.MaxDecodeSec <= 0 || o.MaxDecodeSec > 20) throw new ArgumentException("--max-decode-sec must be in (0, 20]");
            if (o.MaxPrivateMb <= 0 || o.MaxPrivateMb > 2500) throw new ArgumentException("--max-private-mb must be in (0, 2500]");
            if (o.MaxSpeechSec > o.MaxDecodeSec) o.MaxSpeechSec = o.MaxDecodeSec;
            if (o.ModelDir == null || o.Wavs == null) throw new ArgumentException("--model-dir and --wavs are required");
            if (o.Mode != "whole" && o.Mode != "vad" && o.Mode != "fixed") throw new ArgumentException("--mode must be whole, vad or fixed");
            o.ModelDir = Path.GetFullPath(o.ModelDir);
            o.Runtime = Path.GetFullPath(o.Runtime ?? AppDomain.CurrentDomain.BaseDirectory);
            if (o.Label.Length == 0) o.Label = o.ModelType + "-t" + o.Threads + "-" + o.Mode;
            return o;
        }
    }

    internal static class Wav
    {
        // 16 kHz PCM16 WAV -> float [-1,1]; multi-channel input is averaged to mono.
        public static float[] Read(string path)
        {
            using (BinaryReader r = new BinaryReader(File.OpenRead(path)))
            {
                if (new string(r.ReadChars(4)) != "RIFF") throw new InvalidDataException(path + ": not RIFF");
                r.ReadInt32();
                if (new string(r.ReadChars(4)) != "WAVE") throw new InvalidDataException(path + ": not WAVE");
                int channels = 0, rate = 0, bits = 0, format = 0;
                while (r.BaseStream.Position + 8 <= r.BaseStream.Length)
                {
                    string id = new string(r.ReadChars(4));
                    int size = r.ReadInt32();
                    if (id == "fmt ")
                    {
                        format = r.ReadInt16(); channels = r.ReadInt16(); rate = r.ReadInt32();
                        r.ReadInt32(); r.ReadInt16(); bits = r.ReadInt16();
                        r.BaseStream.Seek(size - 16 + (size & 1), SeekOrigin.Current);
                    }
                    else if (id == "data")
                    {
                        if (format != 1 || bits != 16 || rate != 16000 || channels < 1)
                            throw new InvalidDataException(path + ": need 16 kHz PCM16 (got format " + format + ", " + rate + " Hz, " + bits + " bit, " + channels + " ch)");
                        int frames = size / (2 * channels);
                        byte[] data = r.ReadBytes(frames * 2 * channels);
                        frames = data.Length / (2 * channels);
                        float[] samples = new float[frames];
                        for (int f = 0; f < frames; f++)
                        {
                            int sum = 0;
                            for (int ch = 0; ch < channels; ch++) sum += BitConverter.ToInt16(data, (f * channels + ch) * 2);
                            samples[f] = sum / (32768f * channels);
                        }
                        return samples;
                    }
                    else r.BaseStream.Seek(size + (size & 1), SeekOrigin.Current);
                }
                throw new InvalidDataException(path + ": no data chunk");
            }
        }
    }

    internal static class Wer
    {
        // Lowercase, hyphens/punctuation to spaces, keep inner apostrophes ("don't").
        public static string[] Normalize(string text)
        {
            StringBuilder b = new StringBuilder(text.Length);
            foreach (char ch in text.ToLowerInvariant())
                b.Append(char.IsLetterOrDigit(ch) || ch == '\'' ? ch : ' ');
            return b.ToString().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(w => w.Trim('\'')).Where(w => w.Length > 0).ToArray();
        }

        public static int Distance(string[] r, string[] h)
        {
            int[] prev = new int[h.Length + 1], cur = new int[h.Length + 1];
            for (int j = 0; j <= h.Length; j++) prev[j] = j;
            for (int i = 1; i <= r.Length; i++)
            {
                cur[0] = i;
                for (int j = 1; j <= h.Length; j++)
                    cur[j] = Math.Min(Math.Min(prev[j] + 1, cur[j - 1] + 1), prev[j - 1] + (r[i - 1] == h[j - 1] ? 0 : 1));
                int[] t = prev; prev = cur; cur = t;
            }
            return prev[h.Length];
        }
    }

    internal static class Mem
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessMemoryCountersEx
        {
            public uint cb; public uint PageFaultCount;
            public UIntPtr PeakWorkingSetSize, WorkingSetSize, QuotaPeakPagedPoolUsage, QuotaPagedPoolUsage,
                QuotaPeakNonPagedPoolUsage, QuotaNonPagedPoolUsage, PagefileUsage, PeakPagefileUsage, PrivateUsage;
        }

        [DllImport("psapi.dll", SetLastError = true)]
        private static extern bool GetProcessMemoryInfo(IntPtr process, out ProcessMemoryCountersEx counters, uint size);
        [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();

        public struct Sample { public long Private; public long WorkingSet; }

        private static ProcessMemoryCountersEx Query()
        {
            ProcessMemoryCountersEx c;
            if (!GetProcessMemoryInfo(GetCurrentProcess(), out c, (uint)Marshal.SizeOf(typeof(ProcessMemoryCountersEx))))
                throw new InvalidOperationException("GetProcessMemoryInfo failed");
            return c;
        }

        public static Sample Now()
        {
            ProcessMemoryCountersEx c = Query();
            Sample s; s.Private = (long)c.PrivateUsage.ToUInt64(); s.WorkingSet = (long)c.WorkingSetSize.ToUInt64();
            return s;
        }

        // Whole-process peaks as tracked by Windows (PeakPagefileUsage = peak commit/private bytes).
        public static Sample ProcessPeaks()
        {
            ProcessMemoryCountersEx c = Query();
            Sample s; s.Private = (long)c.PeakPagefileUsage.ToUInt64(); s.WorkingSet = (long)c.PeakWorkingSetSize.ToUInt64();
            return s;
        }

        // Windows peaks cannot be reset, so per-file peaks come from 20 ms polling.
        public sealed class Sampler : IDisposable
        {
            private readonly Thread thread;
            private volatile bool stop;
            private long peakPrivate, peakWs;

            private readonly long abortPrivate;

            public Sampler(long abortPrivateBytes)
            {
                abortPrivate = abortPrivateBytes;
                thread = new Thread(Loop) { IsBackground = true, Name = "mem-sampler" };
                thread.Start();
            }

            public long PeakPrivate { get { Poll(); return Interlocked.Read(ref peakPrivate); } }
            public long PeakWorkingSet { get { Poll(); return Interlocked.Read(ref peakWs); } }

            public void Reset() { Interlocked.Exchange(ref peakPrivate, 0); Interlocked.Exchange(ref peakWs, 0); Poll(); }

            private void Loop() { while (!stop) { Poll(); Thread.Sleep(20); } }

            private void Poll()
            {
                Sample s = Now();
                if (s.Private > abortPrivate)
                {
                    Console.Error.WriteLine("ABORT: private bytes " + (s.Private >> 20) + " MB exceed the " + (abortPrivate >> 20) + " MB guard");
                    Console.Error.Flush();
                    Environment.FailFast("LocalAsrBench memory guard: private bytes exceeded " + (abortPrivate >> 20) + " MB");
                }
                Max(ref peakPrivate, s.Private);
                Max(ref peakWs, s.WorkingSet);
            }

            private static void Max(ref long field, long value)
            {
                long seen;
                while (value > (seen = Interlocked.Read(ref field)) && Interlocked.CompareExchange(ref field, value, seen) != seen) { }
            }

            public void Dispose() { stop = true; thread.Join(); }
        }
    }
}
