using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using Murmur.App.Core;
using Murmur.App.Local;
using Murmur.App.Meetings;
using Murmur.App.Models;

namespace Murmur.App
{
    internal enum MeetingSpeakerLabelState { DownloadRequired, Installed, Enabled }

    internal static class MeetingDiarization
    {
        internal static string ModelsRoot(AppSettings settings, string dataDirectory)
        {
            return String.IsNullOrEmpty(settings.ModelsDirectory) ? ModelPaths.DefaultRoot(dataDirectory) : settings.ModelsDirectory;
        }

        internal static MeetingSpeakerLabelState State(AppSettings settings, string dataDirectory)
        {
            if (InstalledPath(ModelsRoot(settings, dataDirectory)) == null) return MeetingSpeakerLabelState.DownloadRequired;
            return settings.MeetingSpeakerLabels ? MeetingSpeakerLabelState.Enabled : MeetingSpeakerLabelState.Installed;
        }

        private static string InstalledPath(string root)
        {
            string fullPath, reason;
            if (!RuntimeSecurity.TryNormalizeLocalPath(root, out fullPath, out reason)) return null;
            try { return new ModelStore(fullPath).InstalledDiarizationPath(); }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (ArgumentException) { return null; }
            catch (NotSupportedException) { return null; }
        }

        internal static void Download(string root, Action<ModelDownloadProgress> progress, CancellationToken cancellation)
        {
            string fullPath, reason;
            if (!RuntimeSecurity.TryNormalizeLocalPath(root, out fullPath, out reason))
                throw new IOException("Choose a local Models folder before downloading the speaker labeling model.");
            var downloader = new ModelDownloader(new ModelStore(fullPath));
            downloader.Progress += progress;
            downloader.Download(EmbeddedModelCatalog.CreateDiarization(), EmbeddedModelCatalog.Create().Version, cancellation);
        }

        // The labelling pass runs on the shared dictation worker (never a second loaded model); the tray
        // blocks new takes while such a meeting is Finishing, and LocalTranscriber.Cancel() spares it.
        internal static void Configure(MeetingOptions options, AppSettings settings, LocalTranscriber local, Action<string> log)
        {
            if (!settings.MeetingSpeakerLabels) return;
            string model = InstalledPath(ModelsRoot(settings, AppDataLocation.Root));
            if (model == null) return;
            bool echoDedup = options.EchoDedup;
            options.LabelSpeakers = delegate(string folder, MeetingManifest manifest)
            {
                DiarizationRewrite.Apply(folder, manifest, echoDedup, false, delegate(string systemWav)
                {
                    return Turns(local.Diarize(model, systemWav));
                }, log);
            };
        }

        internal static bool CanLabel(MeetingSummary meeting)
        {
            if (meeting == null || (!String.Equals(meeting.Manifest.Status, MeetingManifest.StatusFinished, StringComparison.OrdinalIgnoreCase)
                && !String.Equals(meeting.Manifest.Status, MeetingManifest.StatusInterrupted, StringComparison.OrdinalIgnoreCase))) return false;
            return File.Exists(Path.Combine(meeting.FolderPath, MeetingPaths.SystemWavName))
                && File.Exists(Path.Combine(meeting.FolderPath, MeetingPaths.TranscriptJsonlName));
        }

        internal static string LabelExisting(MeetingSummary meeting, AppSettings settings, string dataDirectory, string executable)
        {
            if (!CanLabel(meeting)) throw new IOException("This meeting needs its original system audio and transcript.");
            string root = ModelsRoot(settings, dataDirectory);
            string model = InstalledPath(root);
            if (model == null) throw new IOException("Download Nemotron-3 Diarization in Settings > Meetings.");
            string runtime = LocalRuntime.Resolve(settings.RuntimeDirectory, root);
            if (runtime == null) throw new IOException("Install a speech runtime in Settings > Advanced.");
            var options = new AsrClientOptions { WorkerPath = executable, RuntimeDirectory = runtime };
            return DiarizationRewrite.Apply(meeting.FolderPath, meeting.Manifest, settings.MeetingEchoDedup, true, delegate(string systemWav)
            {
                using (var client = new AsrClient(options))
                    return Turns(client.Diarize(model, systemWav, MemoryGate.SpeakerLabelMaxSystemPercent));
            }, delegate(string line) { new AppLog(Path.Combine(dataDirectory, "murmur.log")).Info(line); });
        }

        private static IEnumerable<SpeakerTurn> Turns(DiarizeResult result)
        {
            if (!result.Ok) throw new IOException(result.Message);
            foreach (DiarizeTurn turn in result.Turns)
                yield return new SpeakerTurn { Id = turn.SpeakerId, StartMs = turn.StartMs, EndMs = turn.EndMs };
        }
    }
}
