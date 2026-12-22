using System;
using System.IO;
using Murmur.App.Core;
using Murmur.App.Local;

namespace Murmur.App.Settings
{
    // From settings to what the local engine takes, and its answers in words.
    internal static class EngineSetup
    {
        internal static string BackupRoot(string dataDirectory)
        {
            return String.IsNullOrEmpty(dataDirectory) ? "backups" : Path.Combine(dataDirectory, "backups");
        }

        internal static LocalModelPreset ToLocalModelPreset(LocalModelMode mode)
        {
            if (mode == LocalModelMode.Fastest) return LocalModelPreset.Fastest;
            if (mode == LocalModelMode.BestQuality) return LocalModelPreset.BestQuality;
            if (mode == LocalModelMode.Specific) return LocalModelPreset.Specific;
            return LocalModelPreset.Auto;
        }

        internal static AsrBackend? ForcedBackend(AppSettings s)
        {
            if (s == null) return null;
            if (s.LocalBackend == LocalBackendMode.Vulkan) return AsrBackend.Vulkan;
            if (s.LocalBackend == LocalBackendMode.Cpu) return AsrBackend.Cpu;
            return null;
        }

        internal static string DescribeResolved(LocalPlan plan)
        {
            if (plan == null || plan.Model == null) return "No speech model is installed yet. Download one here.";
            return "In use now: " + LocalModels.Describe(plan.Model);
        }

        // Where "Download the best for this PC" installs the runtime when no folder is configured.
        internal static string DefaultInstallFolder(AppSettings s)
        {
            return LocalRuntime.InstallFolder(s.ModelsDirectory, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));
        }

        internal static string DescribeTest(LocalOutcome outcome)
        {
            if (!outcome.Ok) return "Failed" + (String.IsNullOrEmpty(outcome.ModelId) ? "" : " (" + outcome.ModelId + ")") + ": " + (String.IsNullOrEmpty(outcome.Message) ? outcome.Error + "." : outcome.Message);
            return "OK: " + outcome.ModelId + " on " + (outcome.Backend == "vulkan" ? "GPU (Vulkan)" : "CPU")
                + ", loaded in " + Math.Round(outcome.LoadMs) + " ms, 1 s of audio in " + Math.Round(outcome.RunMs) + " ms.";
        }
    }
}
