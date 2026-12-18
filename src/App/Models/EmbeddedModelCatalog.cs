namespace Murmur.App.Models
{
    internal static class EmbeddedModelCatalog
    {
        internal const string RuntimeId = "transcribe-cpp-0.6.0-win-x64-cpu-vulkan";
        internal const string RuntimeArchive = "transcribe-native-0.6.0-windows-x86_64-cpu-vulkan.tar.gz";
        internal const string RuntimePlatform = "transcribe-native-windows-x86_64-cpu-vulkan";
        private const string Apache = "https://www.apache.org/licenses/LICENSE-2.0";
        private const string Nvidia = "https://www.nvidia.com/en-us/agreements/enterprise-software/nvidia-open-model-license/";
        private const string Cohere = "Cohere Transcribe";
        private const string Parakeet = "Parakeet";

        internal static ModelEntry CreateDiarization()
        {
            return new ModelEntry
            {
                Id = DiarizationModelPin.Id, Kind = DiarizationModelPin.Kind, Runtime = "transcribe-cpp",
                Family = "Nemotron-3-Diarization", DisplayName = "Nemotron-3 Diarization",
                Languages = new string[0], License = "OpenMDW-1.1", LicenseUrl = "https://openmdw.ai/license/1-1/",
                SizeBytes = DiarizationModelPin.SizeBytes,
                Files = new[]
                {
                    new ModelFile { FileName = DiarizationModelPin.FileName, Url = DiarizationModelPin.Source,
                        SizeBytes = DiarizationModelPin.SizeBytes, Sha256 = DiarizationModelPin.Sha256 }
                }
            };
        }

        internal static ModelEntry CreateVad()
        {
            return new ModelEntry
            {
                Id = VadModelPin.Id, Kind = VadModelPin.Kind, Runtime = "transcribe-cpp",
                Family = "Silero VAD", DisplayName = "Silero VAD v6.2",
                Languages = new string[0], License = VadModelPin.License, LicenseUrl = VadModelPin.LicenseUrl,
                SizeBytes = VadModelPin.SizeBytes,
                Files = new[]
                {
                    new ModelFile { FileName = VadModelPin.FileName, Url = VadModelPin.Source,
                        SizeBytes = VadModelPin.SizeBytes, Sha256 = VadModelPin.Sha256 }
                }
            };
        }

        internal static ModelCatalog Create()
        {
            return ModelCatalog.Validate(new ModelCatalog
            {
                Version = 2,
                Entries = new[]
                {
                    new ModelEntry
                    {
                        Id = RuntimeId, Kind = "runtime", Runtime = "transcribe-cpp", Family = "transcribe.cpp",
                        DisplayName = "transcribe.cpp 0.6.0 (Windows x64, CPU + Vulkan)",
                        Languages = new string[0], License = "MIT",
                        LicenseUrl = "https://github.com/handy-computer/transcribe.cpp/blob/v0.6.0/LICENSE",
                        SizeBytes = 18044508,
                        Files = new[]
                        {
                            new ModelFile
                            {
                                FileName = RuntimeArchive, SizeBytes = 18044508,
                                Url = "https://github.com/handy-computer/transcribe.cpp/releases/download/v0.6.0/" + RuntimeArchive,
                                Sha256 = "d30604227513b5b6545544940806379b5d4e2349efd47265d4db6611cdab453f"
                            }
                        },
                        Notes = "Native speech runtime shared by all catalogue models."
                    },
                    Gguf("cohere-transcribe-2.0", "Q8_0", "Cohere Transcribe 2B", Cohere, "Apache-2.0", Apache,
                        2352361856, "5541edf296d1c2eac72aa299d653ad750dc1161c8986e1a3df560c3f1507d9ca",
                        "Highest clean dictation accuracy in the spike.", Profile("quality", 1, .1462, 3147, 366, 2546, 2744, 2298)),
                    Gguf("cohere-transcribe-2.0", "Q4_K_M", "Cohere Transcribe 2B", Cohere, "Apache-2.0", Apache,
                        1404711296, "27ce7f9d9a69bf00353e8d69a17a4a79f070fad993a3e836ab76514589da8890",
                        "Compact 2B accuracy under 2 GB RAM on GPU or CPU.", Profile("quality", 1, null, 1514, 317, 1515, 1860, 1405)),
                    Gguf("cohere-transcribe-2.0-nano", "Q8_0", "Cohere Transcribe Nano", Cohere, "Apache-2.0", Apache,
                        527797280, "2afb16bce03e75f2c25aefc3dbc0eaba8734a98a6ddb3bba50147d6b6fcbcd89",
                        "Fast dictation on CPU or GPU.", Profile("balanced", 2, .1615, 857, 144, 784, 1016, 599)),
                    Gguf("cohere-transcribe-2.0-nano", "Q4_K_M", "Cohere Transcribe Nano", Cohere, "Apache-2.0", Apache,
                        334728224, "96685bb54510d43e6cd7c729d02931a232466721cc4de3cec5d5d4f3438bcf81",
                        "Smaller download for PCs with limited RAM. Accuracy and latency were not measured in the spike.",
                        Profile("low-memory", null, null, null, null, 640, 0, 0)),
                    Gguf("nemotron-speech-streaming-en-0.6b", "Q8_0", "Nemotron Speech Streaming EN 0.6B", Parakeet, "NVIDIA Open Model License", Nvidia,
                        729650176, "90d8c89714cd31efc88be62a40c6b2bea57e0cc2063af1ffe2c28f1a228ca110",
                        "True cache-aware low-latency English streaming and vocabulary biasing.",
                        Profile("optional", null, null, null, 144, 1180, 1081, 720), true),
                    Gguf("parakeet-unified-en-0.6b", "Q8_0", "Parakeet Unified EN 0.6B", Parakeet, "NVIDIA Open Model License", Nvidia,
                        731357568, "4b50b6dd862bf6e346929aaf4f5eaacec003bfa3f56462d6c874b41ef2f38795",
                        "English streaming and vocabulary biasing.", Profile("optional", 4, .2538, 1110, 191, 1198, 1189, 748), true),
                    Gguf("parakeet-tdt-0.6b-v2", "Q8_0", "Parakeet TDT 0.6B v2", Parakeet, "CC-BY-4.0",
                        "https://creativecommons.org/licenses/by/4.0/", 729574912,
                        "f0d0e99cebb6d3b83f1f7069b82b5d3c2e39a54545b0da039cb4bafd9c4e5caa",
                        "English batch transcription with vocabulary biasing.", Profile("optional", 3, .1769, 1145, 181, 1246, 1149, 703)),
                    CreateDiarization(),
                    CreateVad()
                }
            });
        }

        private static ModelEntry Gguf(string slug, string quant, string name, string family, string license,
            string licenseUrl, long bytes, string hash, string notes, ModelRecommendationMetadata recommendation,
            bool streaming = false)
        {
            string id = slug + "-" + quant;
            string file = id + ".gguf";
            bool cohere = family == Cohere;
            return new ModelEntry
            {
                Id = id, Kind = "model", DisplayName = name + " (" + quant + ")", Family = family,
                Runtime = "transcribe-cpp", License = license, LicenseUrl = licenseUrl, SizeBytes = bytes,
                Languages = cohere ? new[] { "ar", "de", "el", "en", "es", "fr", "it", "ja", "ko", "nl", "pl", "pt", "vi", "zh" } : new[] { "en" },
                Capabilities = new ModelCapabilities
                {
                    StyleClean = cohere, Vocabulary = !cohere, Streaming = streaming, WordTimestamps = true
                },
                Files = new[]
                {
                    new ModelFile
                    {
                        FileName = file, SizeBytes = bytes, Sha256 = hash,
                        Url = "https://huggingface.co/handy-computer/" + slug + "-gguf/resolve/main/" + file
                    }
                },
                Notes = notes, Recommendation = recommendation
            };
        }

        private static ModelRecommendationMetadata Profile(string tier, int? rank, double? wer,
            int? cpuMs, int? vulkanMs, int cpuRam, int vulkanRam, int vram)
        {
            return new ModelRecommendationMetadata
            {
                Tier = tier, AccuracyRank = rank, CleanWordErrorRate = wer,
                WarmCpu10SecondsMs = cpuMs, WarmVulkan10SecondsMs = vulkanMs,
                CpuRamMiB = cpuRam, VulkanRamMiB = vulkanRam, VulkanVramMiB = vram
            };
        }
    }
}
