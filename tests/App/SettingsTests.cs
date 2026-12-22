using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text;
using System.Windows.Forms;
using Murmur.App;
using Murmur.App.Core;
using Murmur.App.Files;
using Murmur.App.Hardware;
using Murmur.App.Local;
using Murmur.App.Models;
using Murmur.App.Settings;
using Murmur.App.Ui;

namespace Murmur.Tests.App
{
    internal static class SettingsTests
    {
        private static int checks;

        private static void Check(bool condition, string name)
        {
            if (!condition) throw new Exception(name);
            checks++;
        }

        [STAThread]
        public static int Main()
        {
            try
            {
                CheckArguments();
                CheckModelsDirectory();
                CheckModelDownloads();
                CheckMeetingSpeakerModelStates();
                CheckRecorder();
                CheckValidation();
                CheckVocabularyCsv();
                CheckMessageNames();
                CheckTeachPrefillMessage();
                CheckPowerMessages();
                CheckReloadDiff();
                CheckHistoryRemove();
                CheckLocalSettings();
                CheckClaudeOptIn();
                CheckHardwareMapping();
                CheckTeachWord();
                CheckWave2Settings();
                CheckCorrectionReviewExample();
                CheckSettingsFitTheScreen();
                CheckShortcutBoxShowsItsWholeText();
                CheckCorrectionReviewAliasCap();
                CheckFilesDefaults();
                CheckPaneHelpers();
                CheckTextPaneUnsavedRows();
                CheckTextPaneVoiceCommandSwitch();
                CheckTextPaneSavesOnlyChanges();
                CheckRecentProblems();
                Console.WriteLine("PASS: Settings window arguments, settings round-trip, recorder, CSV, messages, reload diff, transcriber and local engine settings (" + checks + " checks).");
                return 0;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("FAIL: " + error.Message);
                return 1;
            }
        }

        private static void CheckMeetingSpeakerModelStates()
        {
            string temp = Path.Combine(Path.GetTempPath(), "murmur-speaker-settings-" + Guid.NewGuid().ToString("N"));
            try
            {
                var settings = new AppSettings { ModelsDirectory = temp };
                Check(!settings.MeetingSpeakerLabels && MeetingDiarization.State(settings, temp) == MeetingSpeakerLabelState.DownloadRequired,
                    "speaker labels default off and require the extra model");
                var store = new ModelStore(temp);
                var entry = EmbeddedModelCatalog.CreateDiarization();
                string folder = store.ModelDirectory(entry.Id);
                RuntimeInstaller.CreatePrivateDirectory(folder, "speaker labeling model folder");
                var file = entry.Files.Single();
                string path = Path.Combine(folder, file.FileName);
                using (var mock = File.Create(path)) mock.SetLength(file.SizeBytes);
                Check(MeetingDiarization.State(settings, temp) == MeetingSpeakerLabelState.DownloadRequired,
                    "unfinished download cannot enable labels");
                ModelStore.WriteMarker(folder, new InstallRecord { id = entry.Id, kind = entry.Kind, displayName = entry.DisplayName,
                    family = entry.Family, runtime = entry.Runtime, catalogVersion = 2,
                    files = new[] { new InstalledFile { fileName = file.FileName, sizeBytes = file.SizeBytes, sha256 = file.Sha256 } } });
                Check(MeetingDiarization.State(settings, temp) == MeetingSpeakerLabelState.Installed, "verified marker unlocks the toggle without enabling it");
                Check(LocalModels.Scan(temp).Count == 0, "diarization GGUF is excluded from ASR model selection");
                settings.MeetingSpeakerLabels = true;
                string ini = Path.Combine(temp, "settings.ini");
                settings.Save(ini);
                AppSettings saved = AppSettings.Load(ini);
                Check(saved.MeetingSpeakerLabels && MeetingDiarization.State(saved, temp) == MeetingSpeakerLabelState.Enabled,
                    "explicit enablement persists");
                File.Delete(path);
                Check(MeetingDiarization.State(saved, temp) == MeetingSpeakerLabelState.DownloadRequired, "removing the model disables effective speaker labeling");
            }
            finally { if (Directory.Exists(temp)) Directory.Delete(temp, true); }
        }

        private static void CheckPaneHelpers()
        {
            using (Label caption = new Label())
            {
                SettingsPane.DimCaption(caption, false);
                Check(caption.ForeColor == Theme.DisabledText, "a disabled control dims its caption to DisabledText");
                SettingsPane.DimCaption(caption, true);
                Check(caption.ForeColor == SettingsForm.Ink, "an enabled control restores its caption to Ink");
            }
            using (Label hint = new Label())
            {
                SettingsPane.DimHint(hint, false);
                Check(hint.ForeColor == Theme.DisabledText, "a disabled control dims its hint to DisabledText");
                SettingsPane.DimHint(hint, true);
                Check(hint.ForeColor == SettingsForm.Muted, "an enabled control restores its hint to Muted");
            }
            SettingsPane.DimCaption(null, false);
            SettingsPane.DimHint(null, true);
            Check(FilesPane.OutputFolderText(true, @"D:\out") == "Saved next to each source file.",
                "next-to-source label is the short consequence form, not a repeat of the checkbox");
            Check(FilesPane.OutputFolderText(false, null) == "Choose an output folder with the button below.",
                "no output folder chosen reads as an instruction, not a placeholder");
            Check(FilesPane.OutputFolderText(false, "") == "Choose an output folder with the button below.",
                "an empty output folder reads as an instruction");
            Check(FilesPane.OutputFolderText(false, @"D:\out") == @"Transcripts are saved in: D:\out",
                "a chosen output folder is named in the label");
        }

        // The host is never constructed: its constructor points at the real rules file and opens a pane.
        private static SettingsForm NewPaneHost(string rulesPath)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            SettingsForm host = (SettingsForm)FormatterServices.GetUninitializedObject(typeof(SettingsForm));
            GC.SuppressFinalize(host);
            typeof(SettingsForm).GetField("_dpi", flags).SetValue(host, 96);
            typeof(SettingsForm).GetField("TextRulesPath", flags).SetValue(host, rulesPath);
            host.Loading = true; // nothing is saved and no running app is notified
            host.Current = new AppSettings { CaretAwareInsertion = false };
            return host;
        }

        // Going into the empty last row of a table sets its tick. That is no change yet.
        private static void CheckTextPaneSavesOnlyChanges()
        {
            string path = Path.Combine(Path.GetTempPath(), "murmur-rules-" + Guid.NewGuid().ToString("N") + ".json");
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            try
            {
                SettingsForm host = NewPaneHost(path);
                using (TextPane pane = new TextPane(host))
                {
                    pane.Build();
                    pane.Reload();
                    DataGridView grid = (DataGridView)typeof(TextPane).GetField("_vocabulary", flags).GetValue(pane);
                    // Unreadable rules: Save stops before it writes or tells the running app, but drops the old test pipeline.
                    typeof(TextPane).GetField("_readable", flags).SetValue(pane, false);
                    FieldInfo pipeline = typeof(TextPane).GetField("_pipeline", flags);
                    TextPipeline before = new TextPipeline(new TextRules());
                    pipeline.SetValue(pane, before);
                    host.Loading = false;
                    grid.Rows[grid.NewRowIndex].Cells[2].Value = true;
                    Check(pipeline.GetValue(pane) == before, "an untouched new row saves nothing");
                    host.Loading = true;
                    grid.Rows.Add("Kubernetes", "", true);
                    host.Loading = false;
                    grid.Rows[0].Cells[0].Value = "Kubectl";
                    Check(pipeline.GetValue(pane) != before, "a changed row is saved");
                    host.Loading = true;
                    Check(!File.Exists(path), "this test writes nothing");
                }
            }
            finally { File.Delete(path); }
        }

        private static void CheckTextPaneVoiceCommandSwitch()
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            string path = Path.Combine(Path.GetTempPath(), "murmur-voice-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                foreach (bool on in new[] { false, true })
                {
                    TextRules saved = new TextRules { UseVoiceCommands = on, FixSelfCorrections = true };
                    saved.VoiceCommands[0].Phrases = new[] { "break here" };
                    saved.Save(path);
                    using (TextPane pane = new TextPane(NewPaneHost(path)))
                    {
                        pane.Build();
                        pane.Reload();
                        Theme.StyleTree(pane); // as the window does after loading a pane
                        CheckBox box = (CheckBox)typeof(TextPane).GetField("_voiceCommands", flags).GetValue(pane);
                        CheckBox corrections = (CheckBox)typeof(TextPane).GetField("_corrections", flags).GetValue(pane);
                        DataGridView commands = (DataGridView)typeof(TextPane).GetField("_commands", flags).GetValue(pane);
                        Check(box.Text == "Use voice commands and spoken corrections" && box.Checked == on, "the voice command switch shows the saved value");
                        Check(corrections.Enabled == on && commands.Enabled == on && corrections.Checked, "its settings are greyed out while it is off and keep their values");
                        foreach (DataGridViewRow row in commands.Rows)
                            Check(row.Cells[1].InheritedStyle.ForeColor == (on ? SettingsForm.Ink : SettingsForm.Muted), "every command row looks greyed out");
                        object[] collected = { null };
                        TextRules rules = (TextRules)typeof(TextPane).GetMethod("Collect", flags).Invoke(pane, collected);
                        Check(rules.UseVoiceCommands == on && rules.FixSelfCorrections && rules.VoiceCommands[0].Phrases[0] == "break here", "and all of it is saved as shown");
                        box.Checked = !on;
                        typeof(TextPane).GetMethod("ShowVoiceCommandsState", flags).Invoke(pane, null);
                        rules = (TextRules)typeof(TextPane).GetMethod("Collect", flags).Invoke(pane, collected);
                        Check(rules.UseVoiceCommands == !on && commands.Enabled == !on, "a click on the switch is saved");
                    }
                }
            }
            finally { File.Delete(path); }
        }

        private static void CheckTextPaneUnsavedRows()
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            SettingsForm host = NewPaneHost(Path.Combine(Path.GetTempPath(), "murmur-no-rules-" + Guid.NewGuid().ToString("N") + ".json"));
            using (TextPane pane = new TextPane(host))
            {
                pane.Build();
                pane.Reload();
                DataGridView snippets = (DataGridView)typeof(TextPane).GetField("_snippets", flags).GetValue(pane);
                snippets.Rows.Add("my address", " \n ", true, false);
                object[] collected = { null };
                TextRules rules = (TextRules)typeof(TextPane).GetMethod("Collect", flags).Invoke(pane, collected);
                Check(rules.Snippets.Count == 0 && collected[0] != null && ((string)collected[0]).Contains("add the snippet text"),
                    "snippet text of only spaces and newlines is reported, not shown as saved");

                typeof(TextPane).GetField("_invalid", flags).SetValue(pane, true);
                host.Current = new AppSettings { CaretAwareInsertion = true, PunctuationMode = PunctuationMode.Minimal };
                pane.OnExternalChange(true);
                Check(snippets.Rows.Count == 2 && (string)snippets.Rows[0].Cells[0].Value == "my address",
                    "an outside settings change keeps the unsaved row");
                Check(((CheckBox)typeof(TextPane).GetField("_caretAware", flags).GetValue(pane)).Checked
                    && ((ComboBox)typeof(TextPane).GetField("_punctuationMode", flags).GetValue(pane)).SelectedIndex == TextPane.PunctuationIndex(PunctuationMode.Minimal),
                    "an outside settings change still updates the controls from settings.ini");

                typeof(TextPane).GetField("_invalid", flags).SetValue(pane, false);
                pane.OnExternalChange(true);
                Check(snippets.Rows.Count == 1, "without an unsaved row the grids reload as before");
            }
        }

        private static void CheckFilesDefaults()
        {
            Check(FilesPane.DefaultFormats == (FileOutputFormats.Txt | FileOutputFormats.Markdown),
                "file pane defaults to txt and md outputs");
            Check(FilesPane.PrimaryOutput(new List<string> { "a.txt", "a.md", "a.srt" }) == "a.md",
                "open result prefers the markdown transcript");
            Check(FilesPane.PrimaryOutput(new List<string> { "a.txt", "a.srt" }) == "a.txt",
                "open result falls back to txt");
            Check(VoiceCommandRule.DefaultPhrases(VoiceCommand.PressEnter).Contains("send"),
                "send stays a default press-enter trigger");
        }

        private static void CheckTeachWord()
        {
            // Auto-stop: 3 s at most, or 0.7 s of quiet after speech.
            RecordingStopPolicy policy = new RecordingStopPolicy();
            Check(!policy.ShouldStop(0, 0.1f) && !policy.ShouldStop(1000, 0.1f) && !policy.HeardSpeech, "silence keeps listening");
            Check(!policy.ShouldStop(1100, 0.6f) && policy.HeardSpeech && !policy.ShouldStop(1500, 0.3f) && !policy.ShouldStop(2100, 0.1f), "speech, then a short pause");
            Check(policy.ShouldStop(2200, 0.1f), "0.7 s of quiet after speech stops");
            policy = new RecordingStopPolicy();
            Check(!policy.ShouldStop(2999, 0.1f) && policy.ShouldStop(3000, 0.1f), "3 s maximum without speech");
            policy = new RecordingStopPolicy();
            Check(policy.ShouldStop(3000, 0.9f), "3 s maximum while still speaking");

            // Transcription glue with a fake engine; audio is cleared after use.
            int calls = 0;
            string reply = "Cooper net ease.";
            bool ok = true;
            WordTeacher teacher = new WordTeacher(delegate(float[] pcm)
            {
                calls++;
                return new LocalOutcome { Ok = ok, Text = reply, Message = ok ? "" : "Local engine runtime not found" };
            });
            float[] audio = new float[16000];
            for (int i = 0; i < audio.Length; i++) audio[i] = (float)(0.2 * Math.Sin(i * 0.1));
            string error;
            Check(teacher.Run(audio, out error) == "cooper net ease" && error == null && calls == 1, "heard text is normalised");
            Check(audio.All(x => x == 0f), "audio is cleared after transcription");
            Check(teacher.Run(new float[16000], out error) == null && error.StartsWith("Nothing heard") && calls == 1, "silence never reaches the engine");
            Check(teacher.Run(null, out error) == null && error.Contains("microphone"), "no audio from the microphone");
            for (int i = 0; i < audio.Length; i++) audio[i] = (float)(0.2 * Math.Sin(i * 0.1));
            ok = false;
            Check(teacher.Run(audio, out error) == null && error.Contains("runtime not found"), "engine errors are shown");
            ok = true;
            reply = " ... ";
            for (int i = 0; i < audio.Length; i++) audio[i] = (float)(0.2 * Math.Sin(i * 0.1));
            Check(teacher.Run(audio, out error) == null && error.StartsWith("Nothing heard"), "empty transcript");
            Check(WordTeacher.Describe("Kubernetes", "kubernetes").Contains("already right") && WordTeacher.Describe("Kubernetes", "cooper net ease") == "cooper net ease",
                "attempts equal to the word are marked");
        }

        private static void CheckWave2Settings()
        {
            // Punctuation is read live when a take finishes; backup policy/retention must
            // reach the tray so it can start/stop recording backups and prune by days.
            Diff(delegate(AppSettings s) { s.PunctuationMode = PunctuationMode.Minimal; }, SettingsChange.None, "punctuation minimal is read live");
            Diff(delegate(AppSettings s) { s.PunctuationMode = PunctuationMode.Balanced; }, SettingsChange.None, "punctuation balanced is read live");
            Diff(delegate(AppSettings s) { s.TakeBackupPolicy = TakeBackupPolicy.FailuresOnly; }, SettingsChange.Backups, "backup failures-only policy");
            Diff(delegate(AppSettings s) { s.TakeBackupPolicy = TakeBackupPolicy.Off; }, SettingsChange.Backups, "backup off policy");
            Diff(delegate(AppSettings s) { s.TakeBackupRetentionDays = 7; }, SettingsChange.Backups, "backup retention days");
            Diff(delegate(AppSettings s) { s.TakeBackupRetentionDays = 30; }, SettingsChange.Backups, "backup retention thirty days");

            // Tray-hosted dialog message names are registered and distinct.
            Check(SettingsIpc.OpenTeachWord == "Murmur.OpenTeachWord" && SettingsIpc.OpenCorrectionReview == "Murmur.OpenCorrectionReview"
                && SettingsIpc.OpenBackupRecovery == "Murmur.OpenBackupRecovery", "wave 2 tray dialog message names");
            HashSet<uint> ids = new HashSet<uint>();
            foreach (string name in new string[] { SettingsIpc.SettingsChanged, SettingsIpc.SuspendShortcuts, SettingsIpc.ResumeShortcuts,
                SettingsIpc.HistoryDelete, SettingsIpc.HistoryClear, SettingsIpc.OpenTeachWord, SettingsIpc.OpenCorrectionReview, SettingsIpc.OpenBackupRecovery })
            {
                uint id = SettingsIpc.Id(name);
                Check(id >= 0xC000 && id == SettingsIpc.Id(name), "registered message id for " + name);
                ids.Add(id);
            }
            Check(ids.Count == 8, "wave 2 message ids are distinct");

            // Teach a Word v2 helpers: five attempts, a 5 s / 0.9 s test-sentence stop,
            // phrase extraction that never blindly saves the heard phrase, and common
            // words that start unticked.
            Check(TeachWordDialog.MaxAttempts == 5, "teach a word allows five attempts");
            Check(RecordingStopPolicy.TestMaxMs == 5000 && RecordingStopPolicy.TestQuietMs == 900, "test sentence stop limits");
            RecordingStopPolicy testPolicy = new RecordingStopPolicy(RecordingStopPolicy.TestMaxMs, RecordingStopPolicy.TestQuietMs);
            Check(!testPolicy.ShouldStop(1000, 0.6f) && testPolicy.HeardSpeech && !testPolicy.ShouldStop(1899, 0.1f), "test sentence keeps listening through a short pause");
            Check(testPolicy.ShouldStop(1900, 0.1f), "0.9 s of quiet stops a test sentence");
            testPolicy = new RecordingStopPolicy(RecordingStopPolicy.TestMaxMs, RecordingStopPolicy.TestQuietMs);
            Check(!testPolicy.ShouldStop(4999, 0.1f) && testPolicy.ShouldStop(5000, 0.1f), "5 s maximum for a test sentence");
            Check(VocabularyTeaching.ExtractMisheardVariantFromPhrase("open Murmur", "Murmur", "open mama") == "mama", "phrase extraction takes the misheard span");
            Check(VocabularyTeaching.ExtractMisheardVariantFromPhrase("open Murmur", "Murmur", "close mama") == null, "anchor mismatch extracts nothing");
            Check(VocabularyTeaching.ExtractMisheardVariantFromPhrase("open Murmur", "Murmur", "open Murmur") == null, "correct phrase extracts nothing");
            Check(TeachWordDialog.VariantForHeard(false, null, "Murmur", "murmur") == null, "alone hearing of the term adds no variant");
            Check(TeachWordDialog.VariantForHeard(false, null, "Murmur", "mama") == "mama", "alone mishearing is the variant");
            Check(TeachWordDialog.VariantForHeard(true, "open Murmur", "Murmur", "open mama") == "mama", "phrase variant is the extracted span, not the whole phrase");
            Check(TeachWordDialog.VariantForHeard(true, "open Murmur", "Murmur", "open Murmur") == null, "correct phrase hearing adds no variant");
            Check(TeachWordDialog.VariantForHeard(true, "open Murmur", "Murmur", "close mama") == "close mama", "ambiguous phrase hearing is shown whole for editing");
            Check(VocabularyTeaching.IsCommonWordWarningNeeded("mama") && !VocabularyTeaching.IsCommonWordWarningNeeded("momo")
                && !VocabularyTeaching.IsCommonWordWarningNeeded("open mama"), "common-word warning scope");
            Check(!TeachWordDialog.CheckedByDefault("mama") && TeachWordDialog.CheckedByDefault("momo")
                && TeachWordDialog.CheckedByDefault("open mama"), "common words start unticked, phrases start ticked");

            // Correction review default ticking mirrors the same rule.
            CorrectionAliasCandidate commonTwice = new CorrectionAliasCandidate { Heard = "mama", ObservationCount = 2, IsCommonWord = true, SelectedByDefault = true };
            CorrectionAliasCandidate plainTwice = new CorrectionAliasCandidate { Heard = "momo", ObservationCount = 2, IsCommonWord = false, SelectedByDefault = true };
            CorrectionAliasCandidate plainOnce = new CorrectionAliasCandidate { Heard = "murma", ObservationCount = 1, IsCommonWord = false, SelectedByDefault = false };
            Check(!CorrectionReviewDialog.ShouldPrecheck(commonTwice) && CorrectionReviewDialog.ShouldPrecheck(plainTwice)
                && !CorrectionReviewDialog.ShouldPrecheck(plainOnce) && !CorrectionReviewDialog.ShouldPrecheck(null), "correction precheck rules");

            // Settings pane pickers map list positions to the right enum values.
            Check(TextPane.PunctuationOrder.Length == 3 && TextPane.PunctuationOrder[0] == PunctuationMode.FewerBreaks
                && TextPane.PunctuationOrder[1] == PunctuationMode.Balanced && TextPane.PunctuationOrder[2] == PunctuationMode.Minimal
                && TextPane.PunctuationIndex(PunctuationMode.FewerBreaks) == 0 && TextPane.PunctuationIndex(PunctuationMode.Minimal) == 2
                && TextPane.PunctuationLabels.Length == 3, "punctuation picker order");
            Check(EnginePane.BackupPolicyOrder.Length == 3 && EnginePane.BackupPolicyOrder[0] == TakeBackupPolicy.ArchiveAll
                && EnginePane.BackupPolicyOrder[1] == TakeBackupPolicy.FailuresOnly && EnginePane.BackupPolicyOrder[2] == TakeBackupPolicy.Off
                && EnginePane.BackupPolicyIndex(TakeBackupPolicy.Off) == 2 && EnginePane.BackupPolicyLabels.Length == 3, "backup policy picker order");
            Check(BackupRecoveryDialog.FormatDuration(65000) == "1:05" && BackupRecoveryDialog.FormatDuration(0) == "0:00"
                && BackupRecoveryDialog.FormatSize(512) == "512 B" && BackupRecoveryDialog.FormatSize(2048).Contains("KB"), "backup list formatting");
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, int[] lParam);

        // The window never gets larger than the screen it is on, and everything in it can be scrolled to.
        private static void CheckSettingsFitTheScreen()
        {
            string folder = Path.Combine(Path.GetTempPath(), "murmur-small-screen-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            // Smaller than any real screen: Windows itself allows no window much larger than that one.
            Rectangle screen = new Rectangle(0, 0, 1000, 700);
            SettingsForm.WorkAreaOverride = delegate { return screen; };
            try
            {
                using (SettingsForm form = new SettingsForm(folder, "General"))
                {
                    const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                    Action<string> fits = delegate(string what)
                    {
                        Check(form.Width <= screen.Width && form.Height <= screen.Height, what + ": " + form.Size + " on " + screen.Size);
                        Check(form.MinimumSize.Width <= screen.Width && form.MinimumSize.Height <= screen.Height, what + ": the smallest size fits too");
                        ListBox nav = (ListBox)typeof(SettingsForm).GetField("_nav", flags).GetValue(form);
                        Check(nav.Top >= 0 && nav.Bottom <= nav.Parent.ClientSize.Height, what + ": the section list ends inside the window (" + nav.Bottom + " of " + nav.Parent.ClientSize.Height + ")");
                        foreach (Control control in Descendants(form))
                            if (control is SettingsPane)
                                Check(((SettingsPane)control).AutoScroll && control.Bottom <= control.Parent.ClientSize.Height, what + ": the page ends inside the window");
                    };
                    fits("at first");
                    Size normal = form.Size;
                    Action<int> scaling = delegate(int dpi)
                    {
                        int width = normal.Width * dpi / 96, height = normal.Height * dpi / 96;
                        SendMessage(form.Handle, 0x02E0, new IntPtr(dpi | dpi << 16), new[] { 0, 0, width, height }); // WM_DPICHANGED
                    };
                    scaling(192);
                    fits("at 200%");
                    Check(form.Height == screen.Height, "and takes the whole height");
                    screen = new Rectangle(0, 0, 950, 600);
                    typeof(Form).GetMethod("OnResizeEnd", flags).Invoke(form, new object[] { EventArgs.Empty });
                    fits("on a lower screen with the same scaling");
                    // Not Models: it starts this program again to read the hardware.
                    Action<bool> rows = delegate(bool narrow)
                    {
                        foreach (string page in new[] { "General", "Shortcuts", "Paste", "History" })
                        {
                            form.ShowPaneByName(page);
                            foreach (Control control in Descendants(form))
                            {
                                SettingsPane pane = control as SettingsPane;
                                if (pane == null || pane.AccessibleName != page + " settings") continue;
                                pane.PerformLayout();
                                Check(pane.AutoScrollMinSize.Width > pane.ClientSize.Width == narrow, page + ": scrolls sideways only in a narrow window (" + pane.AutoScrollMinSize.Width + " of " + pane.ClientSize.Width + ")");
                                foreach (Control row in Descendants(pane))
                                    if (row is FlowLayoutPanel && row.Parent.Parent == pane && row.Controls.Count > 0)
                                    {
                                        int end = row.Left + row.Controls[row.Controls.Count - 1].Right;
                                        Check(end <= pane.DisplayRectangle.Right, page + ": a long row can be scrolled to its end (" + end + " of " + pane.DisplayRectangle.Right + ")");
                                    }
                            }
                        }
                        form.ShowPaneByName("General");
                    };
                    rows(true);
                    screen = new Rectangle(0, 0, 1000, 700);
                    scaling(96);
                    Check(form.Size == normal, "back at 100% it has its normal size: " + form.Size);
                    rows(false);
                    form.Size = new Size(normal.Width + 50, normal.Height + 40);
                    typeof(Form).GetMethod("OnResizeEnd", flags).Invoke(form, new object[] { EventArgs.Empty });
                    Check(form.Size == new Size(normal.Width + 50, normal.Height + 40), "a size the user chose stays");
                }
            }
            finally
            {
                SettingsForm.WorkAreaOverride = null;
                Directory.Delete(folder, true);
            }
        }

        // The box draws the same as one with room to spare: nothing is shortened.
        private static void CheckShortcutBoxShowsItsWholeText()
        {
            foreach (float scale in new[] { 1f, 1.5f, 2f })
                foreach (string keys in new[] { "None", "RCtrl", "Ctrl+Space", "Ctrl+Alt+Shift+PageDown" })
                    foreach (bool recording in new[] { false, true })
                        using (Font font = new Font("Segoe UI", 10f * scale))
                        using (RecorderBox box = new RecorderBox { Font = font, Height = font.Height + 12, Binding = ShortcutBinding.Parse(keys) })
                        {
                            typeof(RecorderBox).GetField("_recording", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(box, recording);
                            int width = box.Width;
                            using (Bitmap own = new Bitmap(width, box.Height), roomy = new Bitmap(width + 400, box.Height))
                            {
                                box.DrawToBitmap(own, new Rectangle(0, 0, width, box.Height));
                                box.Width = width + 400;
                                box.DrawToBitmap(roomy, new Rectangle(0, 0, width + 400, box.Height));
                                bool same = true;
                                for (int x = 4; x < width + 396; x++)
                                    for (int y = 4; y < box.Height - 4; y++)
                                        if (roomy.GetPixel(x, y) != (x < width - 4 ? own.GetPixel(x, y) : roomy.GetPixel(width + 390, y))) same = false;
                                Check(same, "a shortcut box shows its whole text: " + keys + " at " + scale + (recording ? " while recording" : "") + " in " + width);
                            }
                            typeof(RecorderBox).GetField("_recording", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(box, false);
                        }
        }

        private static void CheckCorrectionReviewExample()
        {
            CorrectionLearner learner = new CorrectionLearner();
            for (int i = 0; i < 2; i++) learner.ObserveEdit("please open kubernates now", "please open Kubernetes now");
            using (CorrectionReviewDialog dialog = new CorrectionReviewDialog(learner, null, null))
            {
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                Label example = (Label)typeof(CorrectionReviewDialog).GetField("example", flags).GetValue(dialog);
                // Visible itself is false for everything in a window that is not shown.
                Func<bool> shown = delegate { return (bool)typeof(Control).GetMethod("GetState", flags).Invoke(example, new object[] { 2 }); };
                Check(shown() && example.Text.StartsWith("For example, ", StringComparison.Ordinal), "suggestions come with an example");
                typeof(CorrectionReviewDialog).GetMethod("DismissAll", flags).Invoke(dialog, null);
                Check(!shown(), "an empty list does not");
            }
        }

        private static void CheckCorrectionReviewAliasCap()
        {
            const string target = "Kubernetes", known = "kubernets", fits = "kubernates", overflow = "kubernette";
            string path = Path.Combine(Path.GetTempPath(), "murmur-review-cap-" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                TextRules rules = new TextRules();
                List<string> aliases = new List<string> { known };
                while (aliases.Count < TextRules.MaxAliases - 1) aliases.Add("old alias " + aliases.Count);
                rules.Vocabulary.Add(new VocabularyRule { Term = target, SoundsLike = aliases.ToArray(), Enabled = true });
                rules.Save(path);

                CorrectionLearner learner = new CorrectionLearner();
                foreach (string alias in new[] { known, fits, overflow })
                {
                    learner.ObserveEdit("please use " + alias + " today", "please use " + target + " today");
                    learner.ObserveEdit("please open " + alias + " now", "please open " + target + " now");
                }
                Check(learner.PendingSuggestions.Count == 3, "review has three aliases competing for one vacancy");
                using (CorrectionReviewDialog dialog = new CorrectionReviewDialog(learner, path, null))
                {
                    const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                    typeof(CorrectionReviewDialog).GetMethod("SaveChecked", flags).Invoke(dialog, null);
                    Label status = (Label)typeof(CorrectionReviewDialog).GetField("status", flags).GetValue(dialog);
                    Check(status.Text.Contains("Saved 1 spelling.") && status.Text.Contains(TextRules.MaxAliases + "-alias limit"),
                        "review reports the actual save and the alias limit");
                }
                string[] saved = TextRules.Load(path).Vocabulary[0].SoundsLike;
                Check(saved.Length == TextRules.MaxAliases && saved.Contains(known) && saved.Contains(fits) && !saved.Contains(overflow),
                    "only the alias that fits is added to the saved vocabulary");
                List<CorrectionSuggestion> pending = learner.PendingSuggestions;
                Check(pending.Count == 1 && pending[0].Heard == overflow,
                    "review accepts the new and already known aliases and keeps the overflow alias pending");
            }
            finally { File.Delete(path); }
        }

        private static void CheckModelDownloads()
        {
            ModelCatalog catalog = EmbeddedModelCatalog.Create();
            var ram = new RamProfile { TotalMiB = 16384, AvailableMiB = 10000 };
            var facts = new LocalHardwareFacts { Known = true, VulkanUsable = true, FreeVramMiB = 4096 };
            string reason;
            ModelEntry model = ModelsPane.Recommend(catalog, facts, ram, out reason);
            Check(model.Id == "cohere-transcribe-2.0-Q8_0" && reason.Contains("4 GB"), "4 GiB of free Vulkan VRAM selects Cohere 2B");
            Check(ModelsPane.DownloadLabel(model).Contains(model.DisplayName) && ModelsPane.DownloadLabel(model).Contains("Apache-2.0")
                && ModelsPane.DownloadLabel(model).Contains(ModelsPane.FormatSize(model.SizeBytes)), "download label shows name, size, and license");
            facts.FreeVramMiB = 4095;
            model = ModelsPane.Recommend(catalog, facts, ram, out reason);
            Check(model.Id == "cohere-transcribe-2.0-nano-Q8_0" && reason.Contains("Vulkan"), "less free VRAM selects Nano with Vulkan");
            facts.VulkanUsable = false;
            model = ModelsPane.Recommend(catalog, facts, ram, out reason);
            Check(model.Id == "cohere-transcribe-2.0-nano-Q8_0" && reason.Contains("CPU"), "CPU-only with sufficient RAM selects Nano Q8");
            ram.TotalMiB = 6144;
            ram.AvailableMiB = 3000;
            model = ModelsPane.Recommend(catalog, facts, ram, out reason);
            Check(model.Id == "cohere-transcribe-2.0-nano-Q4_K_M" && reason.Contains("memory"), "low physical RAM selects Nano Q4");
            ram.TotalMiB = 16384;
            ram.AvailableMiB = 2780;
            Check(ModelsPane.Recommend(catalog, facts, ram, out reason).Id == "cohere-transcribe-2.0-nano-Q4_K_M", "low available RAM falls back to Nano Q4");
            ram.AvailableMiB = 2000;
            Check(ModelsPane.Recommend(catalog, facts, ram, out reason) == null && reason.Length != 0, "no recommendation when system memory cannot fit a model");

            string root = Path.Combine(Path.GetTempPath(), "murmur-catalog-ids-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                foreach (ModelEntry entry in catalog.Entries.Where(entry => entry.Kind == "model"))
                {
                    string directory = Path.Combine(root, entry.Id);
                    Directory.CreateDirectory(directory);
                    File.WriteAllBytes(Path.Combine(directory, entry.Files[0].FileName), new byte[] { 1 });
                }
                IList<LocalModelInfo> models = LocalModels.Scan(root);
                foreach (ModelEntry entry in catalog.Entries.Where(entry => entry.Kind == "model"))
                    Check(LocalModelResolver.Resolve(models, entry.Id, null, facts, null).Model.Id == entry.Id,
                        "downloaded ID is selectable in the local engine: " + entry.Id);
            }
            finally { Directory.Delete(root, true); }
            Check(LocalRuntime.InstallFolder(null, @"C:\Users\Test\AppData\Local")
                == @"C:\Users\Test\AppData\Local\Murmur\runtime\transcribe-cpp-0.6.0", "implicit runtime uses LocalAppData");
            Check(LocalRuntime.InstallFolder(@"D:\models", @"C:\Users\Test\AppData\Local")
                == @"D:\models\runtime\transcribe-cpp-0.6.0", "explicit models root owns the default runtime location");
            Check(catalog.Entries.Single(entry => entry.Kind == "runtime").Files.Single().Sha256 == RuntimeSecurity.PinnedReleaseTarballSha256,
                "catalogue and runtime security pin the same archive");
        }

        private static void CheckArguments()
        {
            Check(StartupArguments.IsSettings(new string[] { "--settings" }), "--settings opens the settings window");
            Check(!StartupArguments.IsSettings(null), "null args are not settings");
            Check(!StartupArguments.IsSettings(new string[0]), "no args is the tray");
            Check(!StartupArguments.IsSettings(new string[] { "--Settings" }), "settings switch is case-sensitive");
            Check(!StartupArguments.IsSettings(new string[] { "--settings", "x" }), "settings rejects extra args");
            Check(!StartupArguments.IsSettings(new string[] { "--background" }), "background is not settings");
            Check(!StartupArguments.IsBackground(new string[] { "--settings" }), "settings is not a quiet tray launch");
            Check(!StartupArguments.IsPromptExport(new string[] { "--settings" }), "settings is not a prompt export");
            // Main branches to the settings process before the tray's argument check.
            Check(!StartupArguments.IsValidLaunch(new string[] { "--settings" }), "settings never reaches tray startup");
            Check(StartupArguments.SettingsSwitch == "--settings", "switch text");
            Check(StartupArguments.IsHardwareSummary(new string[] { "--hardware-summary" }), "hardware summary child switch");
            Check(!StartupArguments.IsHardwareSummary(new string[] { "--settings" }) && !StartupArguments.IsSettings(new string[] { "--hardware-summary" }), "the two switches are distinct");
            Check(!StartupArguments.IsValidLaunch(new string[] { "--hardware-summary" }), "hardware summary never reaches tray startup");
        }

        private static void CheckModelsDirectory()
        {
            string folder = Path.Combine(Path.GetTempPath(), "murmur-settings-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                string path = Path.Combine(folder, "settings.ini");
                AppSettings settings = new AppSettings();
                Check(settings.ModelsDirectory == null, "models folder defaults to the data folder");
                settings.ModelsDirectory = @"D:\murmur-dev\models";
                settings.AutoPaste = true;
                settings.Save(path);
                AppSettings loaded = AppSettings.Load(path);
                Check(loaded.ModelsDirectory == @"D:\murmur-dev\models", "models folder round-trips");
                Check(loaded.AutoPaste, "other settings still round-trip");
                loaded.ModelsDirectory = null;
                loaded.Save(path);
                Check(AppSettings.Load(path).ModelsDirectory == null, "empty models folder round-trips as default");
                Check(File.ReadAllText(path).Contains("ModelsDirectory=\r\n") || File.ReadAllText(path).Contains("ModelsDirectory=\n"), "empty key is written");
                File.WriteAllText(path, "ModelsDirectory=models\r\n");
                Check(AppSettings.Load(path).ModelsDirectory == null, "relative models folder is ignored");
                File.WriteAllText(path, "ModelsDirectory=\\\\server\\share\\models\r\n");
                Check(AppSettings.Load(path).ModelsDirectory == @"\\server\share\models", "UNC models folder accepted");
                File.WriteAllText(path, "AutoPaste=true\r\n");
                Check(AppSettings.Load(path).ModelsDirectory == null, "older files without the key use the default");
                Check(ModelPaths.DefaultRoot(@"C:\data") == @"C:\data\models", "default models root");
            }
            finally { Directory.Delete(folder, true); }
        }

        private static void CheckRecorder()
        {
            ShortcutRecorder recorder = new ShortcutRecorder();
            Check(recorder.KeyDown(0x11, true, 0x1D) == RecorderOutcome.Pending, "right ctrl down waits");
            Check(recorder.KeyUp(0x11, true, 0x1D) == RecorderOutcome.Recorded, "right ctrl release records");
            Check(recorder.Result.ToString() == "RCtrl" && recorder.Result.Label == "Right Ctrl", "Right Ctrl only");
            Check(recorder.Result.IsModifierOnly && recorder.Result.IsValidFor(true) && !recorder.Result.IsValidFor(false), "modifier-only dictation only");

            recorder.Reset();
            recorder.KeyDown(0x11, false, 0x1D);
            Check(recorder.KeyDown(0x20, false, 0x39) == RecorderOutcome.Recorded, "ctrl+space records on space");
            Check(recorder.Result.Equals(ShortcutBinding.Parse("Ctrl+Space")), "Ctrl+Space is side-agnostic");
            Check(recorder.KeyUp(0x11, false, 0x1D) == RecorderOutcome.Pending, "release after a chord records nothing more");

            recorder.Reset();
            recorder.KeyDown(0x11, false, 0x1D);
            Check(recorder.KeyDown(0x1B, false, 0x01) == RecorderOutcome.Cancelled && recorder.Result == null, "Esc cancels");
            Check(recorder.KeyDown(0x08, false, 0x0E) == RecorderOutcome.Cleared, "Backspace alone clears");
            recorder.KeyDown(0x11, false, 0x1D);
            Check(recorder.KeyDown(0x08, false, 0x0E) == RecorderOutcome.Recorded && recorder.Result.ToString() == "Ctrl+Backspace", "Ctrl+Backspace is a chord");

            recorder.Reset();
            recorder.KeyDown(0x10, false, 0x36);
            Check(recorder.KeyUp(0x10, false, 0x36) == RecorderOutcome.Recorded && recorder.Result.ToString() == "RShift", "right shift by scan code");
            recorder.KeyDown(0x12, true, 0x38);
            Check(recorder.KeyUp(0x12, true, 0x38) == RecorderOutcome.Recorded && recorder.Result.ToString() == "RAlt", "right alt by extended flag");
            recorder.KeyDown(0x11, false, 0x1D);
            recorder.KeyDown(0x11, true, 0x1D);
            recorder.KeyUp(0x11, false, 0x1D);
            Check(recorder.KeyUp(0x11, true, 0x1D) == RecorderOutcome.Recorded && recorder.Result.ToString() == "Ctrl", "both ctrl keys record either side");
            recorder.KeyDown(0x12, false, 0x38);
            recorder.KeyDown(0x10, false, 0x2A);
            Check(recorder.KeyDown(0x20, false, 0x39) == RecorderOutcome.Recorded && recorder.Result.Equals(ShortcutBinding.Parse("Alt+Shift+Space")), "Alt+Shift+Space");
            recorder.Reset();
            recorder.KeyDown(0x5B, true, 0x5B);
            Check(recorder.KeyDown(0x77, false, 0x42) == RecorderOutcome.Recorded && recorder.Result.ToString() == "Win+F8", "Win+F8");
            Check(ShortcutRecorder.Sided(0x11, true, 0) == 0xA3 && ShortcutRecorder.Sided(0x12, false, 0) == 0xA4 && ShortcutRecorder.Sided(0x10, false, 0x2A) == 0xA0, "sided keys");
        }

        private static void CheckValidation()
        {
            ShortcutBinding ctrlSpace = ShortcutBinding.Parse("Ctrl+Space");
            Check(ShortcutValidation.Check(ctrlSpace, ShortcutBinding.Parse("Ctrl+Alt+V"), ShortcutBinding.Parse("Ctrl+Alt+M")) == null, "defaults are valid");
            Check(ShortcutValidation.Check(ShortcutBinding.None, ShortcutBinding.None, ShortcutBinding.None) != null, "dictation can't be None");
            Check(ShortcutValidation.Check(ShortcutBinding.Parse("RCtrl"), ShortcutBinding.None, ShortcutBinding.None) == null, "modifier-only dictation, others off");
            Check(ShortcutValidation.Check(ctrlSpace, ShortcutBinding.Parse("RAlt"), ShortcutBinding.None) != null, "paste-last needs a key");
            Check(ShortcutValidation.Check(ctrlSpace, ctrlSpace, ShortcutBinding.None) != null, "paste-last conflicts with dictation");
            Check(ShortcutValidation.Check(ctrlSpace, ShortcutBinding.Parse("Ctrl+Alt+V"), ShortcutBinding.Parse("LCtrl+Alt+V")) != null, "meeting conflicts with paste-last");
        }

        private static void CheckVocabularyCsv()
        {
            List<VocabularyRule> rules = new List<VocabularyRule>();
            rules.Add(new VocabularyRule { Term = "PyTorch", SoundsLike = new string[] { "pie torch", "pi torch" } });
            rules.Add(new VocabularyRule { Term = "Smith, \"Jr.\"", SoundsLike = new string[] { "smith junior" } });
            rules.Add(new VocabularyRule { Term = "kubectl", SoundsLike = new string[0] });
            rules.Add(new VocabularyRule { Term = "Zoë", SoundsLike = new string[] { "zoe" } });
            string csv = VocabularyCsv.Export(rules);
            Check(csv.StartsWith(VocabularyCsv.Header + "\r\n"), "header row");
            Check(csv.Contains("PyTorch,pie torch|pi torch\r\n"), "pipe-separated sounds-like");
            List<VocabularyRule> back = VocabularyCsv.Import(csv);
            Check(back.Count == rules.Count, "round-trip count");
            for (int i = 0; i < rules.Count; i++)
            {
                Check(back[i].Term == rules[i].Term, "round-trip term " + i);
                Check(String.Join("|", back[i].SoundsLike) == String.Join("|", rules[i].SoundsLike), "round-trip aliases " + i);
                Check(back[i].Enabled, "imported terms are on");
            }
            List<VocabularyRule> loose = VocabularyCsv.Import("\uFEFFNvidia,en vidia | n video\n\n\"multi\r\nline\",x\nOnlyTerm");
            Check(loose.Count == 3 && loose[0].Term == "Nvidia" && loose[0].SoundsLike.Length == 2 && loose[0].SoundsLike[1] == "n video", "BOM, spaces and blank lines");
            Check(loose[1].Term == "multi\r\nline" && loose[2].Term == "OnlyTerm" && loose[2].SoundsLike.Length == 0, "quoted newline and missing column");
        }

        private static void CheckMessageNames()
        {
            Check(SettingsIpc.SettingsChanged == "Murmur.SettingsChanged", "settings changed message name");
            Check(SettingsIpc.SuspendShortcuts == "Murmur.SuspendShortcuts", "suspend message name");
            Check(SettingsIpc.ResumeShortcuts == "Murmur.ResumeShortcuts", "resume message name");
            Check(SettingsIpc.HistoryDelete == "Murmur.HistoryDelete" && SettingsIpc.HistoryClear == "Murmur.HistoryClear", "history message names");
            Check(SettingsIpc.TrayWindowTitle == "Murmur.TrayMessages.v1", "tray window title");
            HashSet<uint> ids = new HashSet<uint>();
            foreach (string name in new string[] { SettingsIpc.SettingsChanged, SettingsIpc.SuspendShortcuts, SettingsIpc.ResumeShortcuts, SettingsIpc.HistoryDelete, SettingsIpc.HistoryClear })
            {
                uint id = SettingsIpc.Id(name);
                Check(id >= 0xC000 && id == SettingsIpc.Id(name), "registered message id for " + name);
                ids.Add(id);
            }
            Check(ids.Count == 5, "message ids are distinct");
            Check(SettingsIpc.SuspendTimeoutMs > 0 && SettingsIpc.SuspendTimeoutMs <= 120000, "suspend has a bounded timeout");
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

        // Real WM_COPYDATA sends to a real tray message window.
        private static void CheckTeachPrefillMessage()
        {
            UIntPtr magic = new UIntPtr(0x4D525731u);
            using (TrayMessageWindow tray = new TrayMessageWindow())
            {
                Check(!SettingsIpc.SendTeachPrefillTo(tray.Handle, "Murmur"), "a tray without a handler reports nothing opened");

                int calls = 0;
                string got = null;
                tray.OpenTeachWordPrefill = delegate(string term) { calls++; got = term; };
                string unicode = "Zo\u00EB O\u2019Brien-\u6771\u4EAC, \U0001F600!";
                Check(SettingsIpc.SendTeachPrefillTo(tray.Handle, unicode) && calls == 1 && got == unicode, "Unicode term arrives intact");
                Check(SettingsIpc.SendTeachPrefillTo(tray.Handle, " \tAda\r\nLovelace\0x\n") && got == "Ada  Lovelace x", "control characters become spaces and the ends are trimmed");

                string longest = new string('a', TextRules.MaxPhraseLength);
                Check(SettingsIpc.SendTeachPrefillTo(tray.Handle, longest) && got == longest, "longest allowed term arrives whole");
                Check(SettingsIpc.SendTeachPrefillTo(tray.Handle, longest + "bcd") && got == longest, "a longer term is capped");
                Check(SettingsIpc.SendTeachPrefillTo(tray.Handle, longest.Substring(1) + "\U0001F600") && got == longest.Substring(1), "the cap never splits a surrogate pair");

                calls = 0;
                Check(!SettingsIpc.SendTeachPrefillTo(tray.Handle, null) && !SettingsIpc.SendTeachPrefillTo(tray.Handle, "")
                    && !SettingsIpc.SendTeachPrefillTo(tray.Handle, " \r\n\t "), "empty terms are not sent");
                Check(!SettingsIpc.SendTeachPrefillTo(IntPtr.Zero, "Murmur"), "no tray window");
                byte[] good = Encoding.Unicode.GetBytes("Murmur");
                Check(!SettingsIpc.SendCopyData(tray.Handle, new UIntPtr(0x12345678u), good), "wrong magic rejected");
                Check(!SettingsIpc.SendCopyData(tray.Handle, magic, new byte[0]), "empty payload rejected");
                Check(!SettingsIpc.SendCopyData(tray.Handle, magic, new byte[] { 65, 0, 66 }), "odd payload rejected");
                Check(!SettingsIpc.SendCopyData(tray.Handle, magic, Encoding.Unicode.GetBytes(longest + "b")), "oversized payload rejected");
                Check(!SettingsIpc.SendCopyData(tray.Handle, magic, Encoding.Unicode.GetBytes(" \r\n ")), "blank payload rejected");
                Check(SendMessage(tray.Handle, 0x004A, IntPtr.Zero, IntPtr.Zero) == IntPtr.Zero, "missing payload rejected");
                Check(calls == 0, "rejected payloads never reach the handler");
                Check(SettingsIpc.SendCopyData(tray.Handle, magic, good) && calls == 1 && got == "Murmur", "a valid payload still works afterwards");
            }
        }

        private static void CheckPowerMessages()
        {
            const uint powerBroadcast = 0x0218;
            using (TrayMessageWindow tray = new TrayMessageWindow())
            {
                // Message-only windows get no broadcasts: without this registration nothing would arrive.
                Check(tray.ReceivesPowerEvents, "the tray window is registered for suspend and resume");
                Check(SendMessage(tray.Handle, powerBroadcast, new IntPtr(0x04), IntPtr.Zero) == new IntPtr(1), "suspend without a handler is accepted");
                int suspended = 0, resumed = 0;
                tray.PowerSuspended = delegate { suspended++; };
                tray.PowerResumed = delegate { resumed++; };
                Check(SendMessage(tray.Handle, powerBroadcast, new IntPtr(0x04), IntPtr.Zero) == new IntPtr(1) && suspended == 1 && resumed == 0, "PBT_APMSUSPEND");
                Check(SendMessage(tray.Handle, powerBroadcast, new IntPtr(0x12), IntPtr.Zero) == new IntPtr(1) && suspended == 1 && resumed == 1, "PBT_APMRESUMEAUTOMATIC");
                Check(SendMessage(tray.Handle, powerBroadcast, new IntPtr(0x07), IntPtr.Zero) == new IntPtr(1) && suspended == 1 && resumed == 2, "PBT_APMRESUMESUSPEND");
                SendMessage(tray.Handle, powerBroadcast, new IntPtr(0x0A), IntPtr.Zero);
                Check(suspended == 1 && resumed == 2, "PBT_APMPOWERSTATUSCHANGE is ignored");
            }
        }

        private static void CheckReloadDiff()
        {
            Check(SettingsDiff.Compare(new AppSettings(), new AppSettings()) == SettingsChange.None, "identical settings need nothing");
            Diff(delegate(AppSettings s) { s.DictationShortcut = ShortcutBinding.Parse("RCtrl"); }, SettingsChange.Shortcuts, "dictation");
            Diff(delegate(AppSettings s) { s.ShortcutMode = ShortcutMode.Toggle; }, SettingsChange.Shortcuts, "mode");
            Diff(delegate(AppSettings s) { s.HoldThresholdMs = 500; }, SettingsChange.Shortcuts, "hold threshold");
            Diff(delegate(AppSettings s) { s.PasteLastShortcut = ShortcutBinding.None; }, SettingsChange.Shortcuts, "paste-last");
            Diff(delegate(AppSettings s) { s.MeetingShortcut = ShortcutBinding.Parse("Ctrl+Alt+N"); }, SettingsChange.Shortcuts, "meeting");
            Diff(delegate(AppSettings s) { s.MouseTrigger = MouseTrigger.XButton2; }, SettingsChange.Shortcuts, "mouse");
            Diff(delegate(AppSettings s) { s.EscapeCancels = false; }, SettingsChange.Shortcuts, "escape");
            Diff(delegate(AppSettings s) { s.Engine = EngineMode.OnDemand; }, SettingsChange.Engine, "engine mode");
            Diff(delegate(AppSettings s) { s.IdleUnloadMinutes = 5; }, SettingsChange.None, "idle minutes are read live");
            Diff(delegate(AppSettings s) { s.Placement = OverlayPlacement.TopCenter; }, SettingsChange.Overlay, "overlay");
            Diff(delegate(AppSettings s) { s.KeepHistory = false; }, SettingsChange.KeepHistory, "keep history");
            Diff(delegate(AppSettings s) { s.HistoryLimit = 10; }, SettingsChange.HistoryLimit, "history limit");
            Diff(delegate(AppSettings s) { s.AutoPaste = true; }, SettingsChange.Paste, "auto paste");
            Diff(delegate(AppSettings s) { s.PasteInto = PasteDestination.CurrentWindow; }, SettingsChange.Paste, "paste destination");
            Diff(delegate(AppSettings s) { s.ReturnToPreviousWindow = false; s.RestoreMinimizedTarget = true; }, SettingsChange.None, "switch-back options are read live");
            Diff(delegate(AppSettings s) { s.PrivateClipboard = false; }, SettingsChange.None, "private clipboard is read live");
            Diff(delegate(AppSettings s) { s.SendEnterAfterPaste = true; }, SettingsChange.None, "enter after paste is read live");
            Diff(delegate(AppSettings s) { s.ModelsDirectory = @"D:\models"; }, SettingsChange.Models, "models folder");
            Diff(delegate(AppSettings s) { s.Transcriber = TranscriberMode.Claude; s.ClaudeOptIn = true; }, SettingsChange.Local, "transcriber");
            Diff(delegate(AppSettings s) { s.LocalModelId = "cohere-transcribe-2.0-nano-Q8_0"; }, SettingsChange.Local, "local model");
            Diff(delegate(AppSettings s) { s.LocalBackend = LocalBackendMode.Cpu; }, SettingsChange.Local, "local backend");
            Diff(delegate(AppSettings s) { s.LocalStyle = LocalStyleMode.Verbatim; }, SettingsChange.Local, "local style");
            Diff(delegate(AppSettings s) { s.LocalIdleMinutes = 30; }, SettingsChange.Local, "local idle minutes");
            Diff(delegate(AppSettings s) { s.LocalModelMode = LocalModelMode.Fastest; }, SettingsChange.Local, "local model mode");
            Diff(delegate(AppSettings s) { s.AllowLivePreviewOnBattery = true; }, SettingsChange.None, "live preview on battery no longer changes anything");
            Diff(delegate(AppSettings s) { s.AdaptiveMicDsp = false; }, SettingsChange.None, "adaptive microphone cleanup is read live");
            Diff(delegate(AppSettings s) { s.CaretAwareInsertion = false; }, SettingsChange.None, "caret-aware insertion is read live");
            Diff(delegate(AppSettings s) { s.ContextVocabulary = false; }, SettingsChange.None, "context vocabulary is read live");
            Diff(delegate(AppSettings s) { s.AutoLearnCorrections = false; }, SettingsChange.None, "auto-learn corrections is read live");
            Diff(delegate(AppSettings s) { s.LiveSpeculativeTyping = false; }, SettingsChange.Local, "live speculative typing");
            Diff(delegate(AppSettings s) { s.RuntimeDirectory = @"D:\rt"; }, SettingsChange.Local, "runtime folder");
            Diff(delegate(AppSettings s) { s.Engine = EngineMode.AlwaysReady; s.Placement = OverlayPlacement.TopCenter; s.ShortcutMode = ShortcutMode.Hold; },
                SettingsChange.Engine | SettingsChange.Overlay | SettingsChange.Shortcuts, "combined changes");
        }

        private static void CheckLocalSettings()
        {
            string folder = Path.Combine(Path.GetTempPath(), "murmur-local-settings-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                AppSettings fresh = new AppSettings();
                Check(fresh.Transcriber == TranscriberMode.Local && !fresh.ClaudeOptIn && !fresh.LocalSwitchNotice && fresh.LocalModelId == null && fresh.LocalBackend == LocalBackendMode.Auto
                    && fresh.LocalIdleMinutes == 5 && fresh.LocalStyle == LocalStyleMode.Clean && fresh.RuntimeDirectory == null, "new-install local defaults");
                string path = Path.Combine(folder, "settings.ini");
                File.WriteAllText(path, "Engine=AlwaysReady\r\nAutoPaste=true\r\n");
                AppSettings existing = AppSettings.Load(path);
                Check(existing.Transcriber == TranscriberMode.Local && existing.LocalSwitchNotice && existing.LocalIdleMinutes == 5 && existing.LocalStyle == LocalStyleMode.Clean
                    && existing.LocalModelId == null && existing.RuntimeDirectory == null, "pre-0.3 files without Transcriber (old default Auto) move to Local with the notice");
                Check(AppSettings.Load(Path.Combine(folder, "missing.ini")).Transcriber == TranscriberMode.Local, "missing file -> Local");

                AppSettings s = new AppSettings();
                s.Transcriber = TranscriberMode.Local;
                s.LocalModelId = "cohere-transcribe-2.0-nano-Q8_0";
                s.LocalBackend = LocalBackendMode.Vulkan;
                s.LocalIdleMinutes = 30;
                s.LocalStyle = LocalStyleMode.Verbatim;
                s.LivePreview = LivePreviewMode.Both;
                s.RuntimeDirectory = @"D:\murmur-dev\runtime\transcribe-cpp-0.6.0";
                s.Save(path);
                AppSettings loaded = AppSettings.Load(path);
                Check(loaded.Transcriber == TranscriberMode.Local && loaded.LocalModelId == "cohere-transcribe-2.0-nano-Q8_0" && loaded.LocalBackend == LocalBackendMode.Vulkan
                    && loaded.LocalIdleMinutes == 30 && loaded.LocalStyle == LocalStyleMode.Verbatim && loaded.LivePreview == LivePreviewMode.Both && loaded.RuntimeDirectory == @"D:\murmur-dev\runtime\transcribe-cpp-0.6.0", "local settings round-trip");
                Check(new AppSettings().LivePreview == LivePreviewMode.CaptionPill, "LivePreview defaults to CaptionPill");
                Diff(delegate(AppSettings a) { a.LivePreview = LivePreviewMode.TypeLive; }, SettingsChange.Local, "live preview change");

                File.WriteAllText(path, "Transcriber=Cloud\r\nLocalBackend=Cuda\r\nLocalStyle=Loud\r\nLivePreview=Invalid\r\nLocalIdleMinutes=0\r\nLocalModelId=..\\evil\r\nRuntimeDirectory=relative\r\n");
                AppSettings bad = AppSettings.Load(path);
                Check(bad.Transcriber == TranscriberMode.Local && bad.LocalBackend == LocalBackendMode.Auto && bad.LocalStyle == LocalStyleMode.Clean && bad.LivePreview == LivePreviewMode.CaptionPill, "invalid enums keep defaults");
                Check(bad.LocalIdleMinutes == 1 && bad.LocalModelId == null && bad.RuntimeDirectory == null, "idle clamps to 1; path-like model ids and relative runtimes are ignored");
                File.WriteAllText(path, "LocalIdleMinutes=999\r\ntranscriber=claude\r\nclaudeoptin=true\r\n");
                AppSettings high = AppSettings.Load(path);
                Check(high.LocalIdleMinutes == 240 && high.Transcriber == TranscriberMode.Claude, "idle clamps to 240; keys and values are case-insensitive");
                Check(EnginePane.TranscriberNotes.Length == 3, "one explanation per transcriber choice");
                Check(EnginePane.ModelModeLabels.Length == 4 && EnginePane.ModelModeOrder.Length == 4
                    && EnginePane.ModelModeOrder[0] == LocalModelMode.Auto && EnginePane.ModelModeOrder[3] == LocalModelMode.Specific, "three presets plus Specific");
                Check(EnginePane.ToLocalModelPreset(LocalModelMode.Auto) == LocalModelPreset.Auto
                    && EnginePane.ToLocalModelPreset(LocalModelMode.Fastest) == LocalModelPreset.Fastest
                    && EnginePane.ToLocalModelPreset(LocalModelMode.BestQuality) == LocalModelPreset.BestQuality
                    && EnginePane.ToLocalModelPreset(LocalModelMode.Specific) == LocalModelPreset.Specific, "model mode maps to the matching preset");
                Check(!LocalHardwareFacts.Unknown().IntegratedGpu && LocalHardwareFacts.Unknown().VulkanUsable
                    && LocalHardwareFacts.Unknown().FreeVramMiB == -1, "unknown facts resolve Auto to compact Cohere 2B on Vulkan");
                Check(EnginePane.DescribeResolved(null).Contains("No speech model installed"), "no installed model reads as download one in Models");
            }
            finally { Directory.Delete(folder, true); }
        }

        // Claude is opt-in only (0.3): Local by default, Claude or Auto only with ClaudeOptIn, and
        // pre-0.3 files that were on Claude or Auto move to Local with a one-time notice.
        private static void CheckClaudeOptIn()
        {
            string folder = Path.Combine(Path.GetTempPath(), "murmur-claude-optin-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                string path = Path.Combine(folder, "settings.ini");
                File.WriteAllText(path, "Engine=AlwaysReady\r\nTranscriber=Auto\r\n");
                AppSettings auto = AppSettings.Load(path);
                Check(auto.Transcriber == TranscriberMode.Local && auto.LocalSwitchNotice && !auto.ClaudeOptIn, "pre-0.3 Auto -> Local with the notice");
                File.WriteAllText(path, "Transcriber=Claude\r\n");
                AppSettings claude = AppSettings.Load(path);
                Check(claude.Transcriber == TranscriberMode.Local && claude.LocalSwitchNotice && !claude.ClaudeOptIn, "pre-0.3 Claude only -> Local with the notice");
                File.WriteAllText(path, "Transcriber=Local\r\n");
                Check(!AppSettings.Load(path).LocalSwitchNotice, "pre-0.3 Local only needs no notice");
                File.WriteAllText(path, "Transcriber=Claude\r\nClaudeOptIn=False\r\n");
                AppSettings refused = AppSettings.Load(path);
                Check(refused.Transcriber == TranscriberMode.Local && !refused.LocalSwitchNotice, "0.3 file: Claude without the opt-in -> Local, silently");
                File.WriteAllText(path, "Transcriber=Auto\r\nClaudeOptIn=yes-please\r\n");
                Check(AppSettings.Load(path).Transcriber == TranscriberMode.Local, "an unreadable opt-in is no opt-in");
                File.WriteAllText(path, "Transcriber=Claude\r\nClaudeOptIn=True\r\n");
                Check(AppSettings.Load(path).Transcriber == TranscriberMode.Claude, "an explicit opt-in keeps Claude");

                // The migration is written back once, and the notice clears once shown.
                auto.Save(path);
                AppSettings saved = AppSettings.Load(path);
                Check(saved.Transcriber == TranscriberMode.Local && saved.LocalSwitchNotice && !saved.ClaudeOptIn, "the migrated file keeps the pending notice");
                saved.LocalSwitchNotice = false;
                saved.Save(path);
                Check(!AppSettings.Load(path).LocalSwitchNotice, "the notice is shown once");
                AppSettings optedIn = AppSettings.Load(path);
                optedIn.Transcriber = TranscriberMode.Auto;
                optedIn.ClaudeOptIn = true;
                optedIn.Save(path);
                AppSettings back = AppSettings.Load(path);
                Check(back.Transcriber == TranscriberMode.Auto && back.ClaudeOptIn && !back.LocalSwitchNotice, "opt-in round-trips");
                AppSettings sneaky = new AppSettings();
                sneaky.Transcriber = TranscriberMode.Claude;   // set without the user's yes
                sneaky.Save(path);
                Check(AppSettings.Load(path).Transcriber == TranscriberMode.Local, "Claude saved without the opt-in loads as Local");

                AppSettings before = new AppSettings();
                AppSettings after = new AppSettings();
                after.ClaudeOptIn = true;
                Check(SettingsDiff.Compare(before, after) == SettingsChange.Local, "an opt-in change reaches the tray");
                AppSettings noticed = new AppSettings();
                noticed.LocalSwitchNotice = true;
                Check(SettingsDiff.Compare(before, noticed) == SettingsChange.None, "the notice flag needs no tray action");

                Check(EnginePane.TranscriberOrder[0] == TranscriberMode.Local && EnginePane.TranscriberOrder.Length == 3
                    && EnginePane.TranscriberLabels.Length == 3 && EnginePane.TranscriberLabels[0].StartsWith("Local"), "Local is listed first");
                foreach (TranscriberMode mode in new TranscriberMode[] { TranscriberMode.Auto, TranscriberMode.Claude, TranscriberMode.Local })
                    Check(EnginePane.TranscriberOrder[EnginePane.TranscriberIndex(mode)] == mode, "list index maps back to " + mode);
                Check(EnginePane.TranscriberLabels[EnginePane.TranscriberIndex(TranscriberMode.Claude)].Contains("opt-in")
                    && EnginePane.TranscriberLabels[EnginePane.TranscriberIndex(TranscriberMode.Auto)].Contains("opt-in"), "Claude choices are labelled opt-in");
                Check(EnginePane.ClaudeOptInWarning.Contains("terms") && EnginePane.TranscriberNotes[(int)TranscriberMode.Claude].Contains("terms")
                    && EnginePane.TranscriberNotes[(int)TranscriberMode.Auto].Contains("terms"), "the terms risk is stated");
                Check(EnginePane.ConfirmClaude(null, true), "an existing opt-in is not asked again");
            }
            finally { Directory.Delete(folder, true); }
        }

        private static void CheckHardwareMapping()
        {
            Murmur.App.Hardware.HardwareProfile profile = new Murmur.App.Hardware.HardwareProfile();
            profile.Ram.AvailableMiB = 12000;
            profile.Backends.VulkanUsable = true;
            profile.Gpus.Add(new Murmur.App.Hardware.GpuProfile { Name = "Intel UHD", VendorId = 0x8086, DeviceId = 0x9bc5, Integrated = true, SharedSystemMiB = 8000, VulkanUsable = true });
            profile.Gpus.Add(new Murmur.App.Hardware.GpuProfile { Name = "NVIDIA GeForce GTX 1660 Ti", VendorId = 0x10de, DeviceId = 0x2182, DedicatedVideoMiB = 6144, FreeVideoMiB = 5000, VulkanUsable = true });
            Murmur.App.Local.LocalHardwareFacts facts = HardwareFactsMapping.From(profile);
            Check(facts.Known && facts.VulkanUsable && facts.FreeVramMiB == 5000 && facts.Key == "NVIDIA GeForce GTX 1660 Ti|10de:2182", "discrete Vulkan GPU wins, free VRAM from DXGI");
            profile.Gpus.RemoveAt(1);
            facts = HardwareFactsMapping.From(profile);
            Check(facts.VulkanUsable && facts.FreeVramMiB < Murmur.App.Local.LocalModelResolver.Min2BVramMiB, "integrated GPU stays below the 2B threshold");
            Murmur.App.Hardware.HardwareProfile cpuOnly = new Murmur.App.Hardware.HardwareProfile();
            cpuOnly.Cpu.Name = "Intel Core i5-10400F";
            facts = HardwareFactsMapping.From(cpuOnly);
            Check(!facts.VulkanUsable && facts.FreeVramMiB == -1 && facts.Key == "cpu|Intel Core i5-10400F", "no Vulkan GPU -> CPU facts");
            Check(Murmur.App.Local.LocalHardwareFacts.Parse(facts.Format()).Key == facts.Key, "facts survive the child's stdout");
        }

        private static void Diff(Action<AppSettings> change, SettingsChange expected, string name)
        {
            AppSettings after = new AppSettings();
            change(after);
            Check(SettingsDiff.Compare(new AppSettings(), after) == expected, "reload diff: " + name);
        }

        // The switch for alerts on the pill, and the list of recent problems. Copy is not pressed: it
        // would reach the clipboard of this PC.
        private static void CheckRecentProblems()
        {
            string folder = Path.Combine(Path.GetTempPath(), "murmur-problems-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                string ini = Path.Combine(folder, "settings.ini"), path = ProblemLog.PathIn(folder);
                Check(new AppSettings().PillAlerts && AppSettings.Load(ini).PillAlerts, "alerts on the pill are on by default");
                AppSettings settings = new AppSettings();
                settings.PillAlerts = false;
                settings.Save(ini);
                Check(!AppSettings.Load(ini).PillAlerts, "turning them off is kept");

                Check(ProblemLog.Read(path).Count == 0, "no file, no problems");
                DateTime start = new DateTime(2026, 12, 19, 9, 0, 0, DateTimeKind.Utc);
                for (int i = 0; i < 25; i++) Check(ProblemLog.Add(path, start.AddMinutes(i), "Problem " + i), "a problem is written");
                System.Collections.Generic.List<Problem> problems = ProblemLog.Read(path);
                Check(problems.Count == 20 && problems[0].Text == "Problem 24" && problems[19].Text == "Problem 5", "the last 20 are shown, the newest first");
                Check(problems[0].TimeUtc == start.AddMinutes(24) && problems[0].TimeUtc.Kind == DateTimeKind.Utc, "with their time");
                File.AppendAllText(path, "garbage\r\n\tno time\r\n2026-12-19T10:00:00\t\r\n");
                ProblemLog.Add(path, start, "Two\tlines\r\nhere");
                problems = ProblemLog.Read(path);
                Check(problems.Count == 20 && problems[0].Text == "Two lines  here" && problems[1].Text == "Problem 24", "damaged lines are skipped and a text stays on one line");
                for (int i = 0; i < 2000; i++) ProblemLog.Add(path, start.AddHours(i), "Problem number " + i);
                Check(new FileInfo(path).Length < 20000 && ProblemLog.Read(path)[19].Text == "Problem number 1980", "the file stays small");

                using (SettingsForm form = new SettingsForm(folder, "General"))
                {
                    CheckBox alerts = null;
                    ListView list = null;
                    Button clear = null, copy = null;
                    foreach (Control control in Descendants(form))
                    {
                        if (control is CheckBox && control.Text == "Show alerts on the recording pill") alerts = (CheckBox)control;
                        if (control is ListView && control.AccessibleName == "Recent problems") list = (ListView)control;
                        if (control is Button && control.Text == "Clear") clear = (Button)control;
                        if (control is Button && control.Text == "Copy" && list != null && copy == null) copy = (Button)control;
                    }
                    Check(alerts != null && list != null && clear != null && copy != null, "General has the switch, the list, Copy and Clear");
                    Check(!alerts.Checked, "the saved choice is shown");
                    alerts.Checked = true;
                    Check(AppSettings.Load(ini).PillAlerts, "ticking it saves");
                    Check(list.Items.Count == 20 && list.Items[0].SubItems[1].Text == "Problem number 1999" && list.Items[0].Text.Length > 5, "the list shows time and text");
                    Check(GeneralPane.ProblemsText(list).Split('\n').Length == 21 && GeneralPane.ProblemsText(list).Contains("\tProblem number 1980\r\n"), "Copy takes all of them");
                    typeof(Button).GetMethod("OnClick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).Invoke(clear, new object[] { EventArgs.Empty });
                    Check(list.Items.Count == 0 && !File.Exists(path) && !clear.Enabled && !copy.Enabled, "Clear empties the list and the file");
                }
            }
            finally { Directory.Delete(folder, true); }
        }

        private static System.Collections.Generic.IEnumerable<Control> Descendants(Control parent)
        {
            foreach (Control child in parent.Controls)
            {
                yield return child;
                foreach (Control inner in Descendants(child)) yield return inner;
            }
        }

        private static void CheckHistoryRemove()
        {
            string path = Path.Combine(Path.GetTempPath(), "murmur-history-" + Guid.NewGuid().ToString("N") + ".dat");
            try
            {
                TranscriptHistory history = new TranscriptHistory(path, 10);
                history.Add("first");
                System.Threading.Thread.Sleep(2);
                history.Add("second");
                long first = history.Items[1].TimeUtc.Ticks;
                Check(history.Remove(first), "remove by time");
                Check(!history.Remove(first), "second remove finds nothing");
                IList<HistoryEntry> reloaded = new TranscriptHistory(path, 10).Items;
                Check(reloaded.Count == 1 && reloaded[0].Text == "second", "removal is persisted");
            }
            finally { TranscriptHistory.DeleteFile(path); }
        }
    }
}
