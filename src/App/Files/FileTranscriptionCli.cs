using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using Murmur.App.Core;
using Murmur.App.Local;

namespace Murmur.App.Files
{
    public sealed class FileTranscriptionCliOptions
    {
        public string InputPath;
        public string OutputDirectory;   // null = next to the input file
        public FileOutputFormats Formats = FileOutputFormats.Default;
        public bool Help;
    }

    // Murmur.exe --transcribe <file> [--out <folder>] [--format txt|md|srt|vtt|all]
    //
    // Exit codes: 0 success (or --help), 1 usage error, 2 input file not found,
    // 3 decode failed (unsupported format / damaged / DRM), 4 local engine not ready
    // (no model, no runtime, or not enough free RAM), 5 transcription failed,
    // 6 cancelled, 7 output could not be written.
    public static class FileTranscriptionCli
    {
        public const int ExitOk = 0;
        public const int ExitUsage = 1;
        public const int ExitInputNotFound = 2;
        public const int ExitDecodeFailed = 3;
        public const int ExitEngineNotReady = 4;
        public const int ExitEngineFailed = 5;
        public const int ExitCancelled = 6;
        public const int ExitOutputFailed = 7;

        public const string UsageText =
            "Usage: Murmur.exe --transcribe <file> [--out <folder>] [--format txt|md|srt|vtt|all]\r\n" +
            "\r\n" +
            "Transcribes an audio or video file offline with the configured local speech model\r\n" +
            "(never Claude) and writes the transcript next to the file, or into --out.\r\n" +
            "  <file>          audio/video file Windows Media Foundation can decode (wav, mp3,\r\n" +
            "                  m4a/aac, flac, wma, mp4, mov, mkv/webm where codecs exist)\r\n" +
            "  --out <folder>  write transcripts into this folder instead of next to the file\r\n" +
            "  --format <fmts> txt, md, srt, vtt, all, or a comma list like txt,srt (default: txt,md)\r\n" +
            "\r\n" +
            "Exit codes: 0 ok/help, 1 usage, 2 file not found, 3 decode failed (unsupported,\r\n" +
            "damaged or DRM-protected file), 4 local engine not ready (see Settings > Models),\r\n" +
            "5 transcription failed, 6 cancelled, 7 output write failed.\r\n" +
            "\r\n" +
            "Murmur.exe is a Windows app, so a console prompt does not wait for it. To see progress,\r\n" +
            "use Ctrl+C and get the exit code, run it as:\r\n" +
            "  cmd:         start \"\" /wait /b Murmur.exe --transcribe <file>   (then %ERRORLEVEL%)\r\n" +
            "  PowerShell:  Murmur.exe --transcribe <file> | Out-Host            (then $LASTEXITCODE)";

        public static bool TryParse(string[] args, out FileTranscriptionCliOptions options)
        {
            options = new FileTranscriptionCliOptions();
            if (args == null || args.Length == 0 || args[0] != "--transcribe")
            {
                options.Help = false;
                return false;
            }
            string error = null;
            for (int i = 1; i < args.Length; i++)
            {
                string arg = args[i] ?? "";
                if (arg == "--help" || arg == "-h" || arg == "help")
                {
                    options.Help = true;
                    return true;
                }
                if (arg == "--out" || arg.StartsWith("--out=", StringComparison.Ordinal))
                {
                    string value = arg == "--out" ? NextValue(args, ref i) : arg.Substring("--out=".Length).Trim();
                    if (String.IsNullOrEmpty(value)) { error = "--out needs a folder path."; break; }
                    options.OutputDirectory = value;
                    continue;
                }
                if (arg == "--format" || arg.StartsWith("--format=", StringComparison.Ordinal))
                {
                    string value = arg == "--format" ? NextValue(args, ref i) : arg.Substring("--format=".Length).Trim();
                    FileOutputFormats formats;
                    if (String.IsNullOrEmpty(value) || !FileOutputFormatNames.TryParse(value, out formats))
                    {
                        error = "--format must be one of txt, md, srt, vtt, all (or a comma list like txt,srt).";
                        break;
                    }
                    options.Formats = formats;
                    continue;
                }
                if (arg.StartsWith("-", StringComparison.Ordinal))
                {
                    error = "Unknown option '" + arg + "'.";
                    break;
                }
                if (options.InputPath != null)
                {
                    error = "Unexpected extra argument '" + arg + "'.";
                    break;
                }
                options.InputPath = arg;
            }
            if (error != null)
            {
                options = null;
                LastError = error;
                return false;
            }
            if (options.InputPath == null && !options.Help)
            {
                LastError = "Missing input file.";
                options = null;
                return false;
            }
            LastError = null;
            return true;
        }

        private static string NextValue(string[] args, ref int index)
        {
            if (index + 1 >= args.Length) return null;
            index++;
            return args[index];
        }

        // Set by TryParse on failure (the out parameter carries null on failure).
        public static string LastError { get; private set; }

        // Production entry: loads the user's settings and the local engine, pre-checks RAM, runs.
        public static int Run(string[] args)
        {
            CliConsole.Connect();
            return Run(args, Console.Out, Console.Error);
        }

        internal static int Run(string[] args, TextWriter stdout, TextWriter stderr)
        {
            FileTranscriptionCliOptions options;
            if (!TryParse(args, out options))
            {
                stderr.WriteLine("error: " + (LastError ?? "Invalid arguments."));
                stderr.WriteLine(UsageText);
                return ExitUsage;
            }
            if (options.Help)
            {
                stdout.WriteLine(UsageText);
                return ExitOk;
            }
            if (!File.Exists(options.InputPath))
            {
                stderr.WriteLine("error: File not found: " + options.InputPath);
                return ExitInputNotFound;
            }

            string dataDirectory = Path.Combine(AppDataLocation.Root, "app");
            AppSettings settings = AppSettings.Load(Path.Combine(dataDirectory, "settings.ini"));
            TextRules rules;
            TextRulesReadStatus read = TextRulesReader.Read(AppDataLocation.TextRulesPath, null, out rules);
            if (rules == null || read == TextRulesReadStatus.Busy) rules = new TextRules();
            TextPipeline pipeline = FileTranscriptionEngine.CreateFaithfulPipeline(rules, settings.PunctuationMode);
            string[] vocabulary = FileTranscriptionEngine.VocabularyTerms(rules);

            string executable = Assembly.GetExecutingAssembly().Location;
            LocalHardwareFacts facts = ProbeHardwareFacts(executable, dataDirectory);
            LocalEngineConfig config = FileTranscriptionEngine.BuildConfig(settings, rules, executable);
            string memoryMessage, modelId;
            if (!FileTranscriptionEngine.CheckMemory(config, facts, out memoryMessage, out modelId))
            {
                stderr.WriteLine("error: " + memoryMessage);
                return ExitEngineNotReady;
            }

            LocalTranscriber local = new LocalTranscriber(delegate { return facts; });
            local.Configure(config);
            IFileTranscriber transcriber = new LocalFileTranscriber(local);
            try
            {
                return RunCore(options, delegate { return transcriber; },
                    delegate(string text) { return pipeline.Apply(text); }, vocabulary, stdout, stderr);
            }
            finally
            {
                try { local.Dispose(); } catch (Exception) { }
            }
        }

        // Testable core: the transcriber and text post-processing are injected.
        internal static int Run(string[] args, Func<IFileTranscriber> createTranscriber,
            Func<string, string> postProcess, string[] vocabulary, TextWriter stdout, TextWriter stderr)
        {
            FileTranscriptionCliOptions options;
            if (!TryParse(args, out options))
            {
                stderr.WriteLine("error: " + (LastError ?? "Invalid arguments."));
                stderr.WriteLine(UsageText);
                return ExitUsage;
            }
            if (options.Help)
            {
                stdout.WriteLine(UsageText);
                return ExitOk;
            }
            return RunCore(options, createTranscriber, postProcess, vocabulary, stdout, stderr);
        }

        private static int RunCore(FileTranscriptionCliOptions options, Func<IFileTranscriber> createTranscriber,
            Func<string, string> postProcess, string[] vocabulary, TextWriter stdout, TextWriter stderr)
        {
            IFileTranscriber transcriber = createTranscriber == null ? null : createTranscriber();
            FileTranscriptionJob job = new FileTranscriptionJob();
            ConsoleCancelEventHandler cancelHandler = delegate(object sender, ConsoleCancelEventArgs e)
            {
                e.Cancel = true;
                job.Cancel();
            };
            try { Console.CancelKeyPress += cancelHandler; }
            catch (Exception) { cancelHandler = null; }
            try
            {
                FileTranscriptionOptions jobOptions = new FileTranscriptionOptions();
                jobOptions.SourcePath = options.InputPath;
                jobOptions.OutputDirectory = options.OutputDirectory;
                jobOptions.Formats = options.Formats;
                jobOptions.PostProcessText = postProcess;
                jobOptions.Vocabulary = vocabulary;

                int lastPercent = -1;
                int lastChunk = -1;
                Action<FileTranscriptionProgress> progress = delegate(FileTranscriptionProgress value)
                {
                    int percent = (int)Math.Round(value.Fraction * 100.0);
                    lock (stdout)
                    {
                        if (value.Stage == "Decoding")
                        {
                            if (percent >= lastPercent + 5 || percent >= 25)
                            {
                                lastPercent = percent;
                                stdout.WriteLine("Decoding... " + percent + "%");
                                stdout.Flush();
                            }
                        }
                        else if (value.Stage == "Transcribing")
                        {
                            if (value.ChunksDone != lastChunk)
                            {
                                lastChunk = value.ChunksDone;
                                string eta = value.Eta.HasValue
                                    ? " ETA " + Math.Max(0, (int)Math.Ceiling(value.Eta.Value.TotalSeconds)) + "s"
                                    : "";
                                stdout.WriteLine("Transcribing chunk " + value.ChunksDone + "/" + value.ChunksTotal
                                    + " (" + percent + "%)" + eta);
                                stdout.Flush();
                            }
                        }
                        else if (value.Stage == "Writing")
                        {
                            stdout.WriteLine("Writing transcript...");
                            stdout.Flush();
                        }
                    }
                };

                FileTranscriptionResult result = job.Run(transcriber, jobOptions, progress);
                if (result.Ok)
                {
                    stdout.WriteLine("Done. Wrote:");
                    for (int i = 0; i < result.OutputPaths.Count; i++) stdout.WriteLine("  " + result.OutputPaths[i]);
                    stdout.WriteLine(String.Format(CultureInfo.InvariantCulture,
                        "Model: {0}  Audio: {1:F1}s  Transcribe: {2:F1}s (RTF {3:F3})  Elapsed: {4:F1}s",
                        String.IsNullOrEmpty(result.ModelId) ? "(local)" : result.ModelId,
                        result.AudioSeconds, result.RunSeconds, result.Rtf, result.ElapsedSeconds));
                    return ExitOk;
                }
                stderr.WriteLine("error: " + result.Error);
                switch (result.Status)
                {
                    case FileTranscriptionStatus.InputNotFound: return ExitInputNotFound;
                    case FileTranscriptionStatus.DecodeFailed: return ExitDecodeFailed;
                    case FileTranscriptionStatus.EngineNotReady: return ExitEngineNotReady;
                    case FileTranscriptionStatus.EngineFailed: return ExitEngineFailed;
                    case FileTranscriptionStatus.Cancelled: return ExitCancelled;
                    case FileTranscriptionStatus.OutputFailed: return ExitOutputFailed;
                    default: return ExitEngineFailed;
                }
            }
            finally
            {
                if (cancelHandler != null)
                {
                    try { Console.CancelKeyPress -= cancelHandler; } catch (Exception) { }
                }
            }
        }

        // Same child probe the tray uses, so WMI/GPU driver libraries never load in this process.
        private static LocalHardwareFacts ProbeHardwareFacts(string executable, string workingDirectory)
        {
            try
            {
                ProcessStartInfo info = new ProcessStartInfo(executable, "--hardware-facts");
                info.UseShellExecute = false;
                info.CreateNoWindow = true;
                info.RedirectStandardOutput = true;
                if (!String.IsNullOrEmpty(workingDirectory)) info.WorkingDirectory = workingDirectory;
                using (Process child = Process.Start(info))
                {
                    System.Threading.Tasks.Task<string> output = child.StandardOutput.ReadToEndAsync();
                    if (!child.WaitForExit(15000))
                    {
                        try { child.Kill(); } catch (Exception) { }
                        return LocalHardwareFacts.Unknown();
                    }
                    return output.Wait(2000) ? LocalHardwareFacts.Parse(output.Result) : LocalHardwareFacts.Unknown();
                }
            }
            catch (Exception) { return LocalHardwareFacts.Unknown(); }
        }
    }
}
