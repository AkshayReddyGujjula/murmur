using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;
using Murmur.App.Core;
using Murmur.App.Ui;

namespace Murmur.App.Settings
{
    // Tray-hosted review dialog for target-grouped Auto-Learn correction suggestions.
    // Keeps unaccepted candidates strictly in memory and marks aliases accepted only
    // after TextRules.Save succeeds. Candidate words are never logged or written to
    // disk here; they reach text-rules.json only when the user saves them.
    internal sealed class CorrectionReviewDialog : Form
    {
        private sealed class AliasEntry
        {
            internal string Target;
            internal CorrectionAliasCandidate Candidate;
        }

        private readonly CorrectionLearner learner;
        private readonly string textRulesPath;
        private readonly Action onRulesSaved;
        // The stock row is a little lower than its text at high display scaling.
        private sealed class CorrectionList : CheckedListBox
        {
            public override int ItemHeight
            {
                get { return Math.Max(base.ItemHeight, TextRenderer.MeasureText("(g)", Font).Height + 2); }
                set { }
            }
        }

        private readonly CheckedListBox list;
        private readonly Label example, status;
        private readonly Button saveSelected, dismissSelected, dismissAll;
        private readonly List<AliasEntry> entries = new List<AliasEntry>();

        public CorrectionReviewDialog(CorrectionLearner learner, string textRulesPath, Action onRulesSaved)
        {
            this.learner = learner;
            this.textRulesPath = textRulesPath;
            this.onRulesSaved = onRulesSaved;

            Text = "Suggested word corrections";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MinimizeBox = false;
            MaximizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterScreen;
            ForeColor = SettingsForm.Ink;
            BackColor = Theme.Window;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;

            TableLayoutPanel layout = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(Px(14)) };
            int width = Px(520);
            layout.Controls.Add(new Label
            {
                Text = "Murmur suggests these because you fixed the same misheard words after dictating. " +
                    "Tick the spellings to save as \"sounds like\" rules. Nothing is saved until you choose Save selected.",
                AutoSize = true,
                MaximumSize = new Size(width, 0),
                ForeColor = SettingsForm.Muted,
                Margin = new Padding(0, 0, 0, Px(8))
            });

            list = new CorrectionList { Width = width, IntegralHeight = false, HorizontalScrollbar = true, CheckOnClick = true, AccessibleName = "Suggested word corrections" };
            list.Height = list.ItemHeight * 8 + Px(6);
            list.SelectedIndexChanged += delegate { UpdateButtons(); };
            list.ItemCheck += delegate { Post(delegate { UpdateButtons(); }); };
            layout.Controls.Add(list);
            example = new Label
            {
                Text = "For example, \"mama\" → Murmur means Murmur would write Murmur whenever it hears mama.",
                AutoSize = true,
                MaximumSize = new Size(width, 0),
                ForeColor = SettingsForm.Muted,
                Margin = new Padding(0, Px(4), 0, Px(2))
            };
            layout.Controls.Add(example);

            status = new Label { AutoSize = true, MaximumSize = new Size(width, 0), ForeColor = SettingsForm.Muted, Margin = new Padding(0, Px(4), 0, Px(6)) };
            status.AccessibleRole = AccessibleRole.StatusBar;
            layout.Controls.Add(status);

            FlowLayoutPanel buttons = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Anchor = AnchorStyles.Right };
            saveSelected = MakeButton("&Save selected", delegate { SaveChecked(); });
            dismissSelected = MakeButton("&Dismiss selected", delegate { DismissCheckedOrSelected(); });
            dismissAll = MakeButton("Dismiss &all", delegate { DismissAll(); });
            Button close = MakeButton("Close", delegate { Close(); });
            buttons.Controls.Add(saveSelected);
            buttons.Controls.Add(dismissSelected);
            buttons.Controls.Add(dismissAll);
            buttons.Controls.Add(close);
            layout.Controls.Add(buttons);
            CancelButton = close;
            Controls.Add(layout);
            Theme.StyleForm(this);

            RefreshList();
        }

        // Default ticking: multi-observation aliases start ticked, but a common word
        // never starts ticked — each one needs an explicit, aware tick first.
        internal static bool ShouldPrecheck(CorrectionAliasCandidate candidate)
        {
            return candidate != null && candidate.SelectedByDefault && !candidate.IsCommonWord;
        }

        private int Px(int value)
        {
            return (int)Math.Round(value * SettingsForm.SystemDpi() / 96.0);
        }

        private Button MakeButton(string text, EventHandler click)
        {
            Button button = new Button { Text = text, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, UseVisualStyleBackColor = true };
            button.MinimumSize = new Size(0, Px(30));
            button.Padding = new Padding(Px(8), Px(2), Px(8), Px(2));
            button.Click += click;
            return button;
        }

        private void RefreshList()
        {
            entries.Clear();
            list.Items.Clear();
            List<GroupedCorrectionSuggestion> groups = new List<GroupedCorrectionSuggestion>();
            if (learner != null)
            {
                try { groups = learner.GroupedSuggestions ?? groups; }
                catch (Exception) { groups = new List<GroupedCorrectionSuggestion>(); }
            }
            for (int g = 0; g < groups.Count; g++)
            {
                GroupedCorrectionSuggestion group = groups[g];
                if (group == null || group.Aliases == null) continue;
                for (int i = 0; i < group.Aliases.Count; i++)
                {
                    CorrectionAliasCandidate alias = group.Aliases[i];
                    if (alias == null || String.IsNullOrEmpty(alias.Heard)) continue;
                    string display = "“" + alias.Heard + "” → " + group.TargetTerm
                        + "   (fixed " + alias.ObservationCount + (alias.ObservationCount == 1 ? "×)" : "×)");
                    if (alias.IsCommonWord) display = display + "  (common word — confirm before saving)";
                    AliasEntry entry = new AliasEntry();
                    entry.Target = group.TargetTerm;
                    entry.Candidate = alias;
                    entries.Add(entry);
                    list.Items.Add(display);
                    list.SetItemChecked(entries.Count - 1, ShouldPrecheck(alias));
                }
            }
            // The list's own measure leaves out the check box.
            int widest = 0;
            foreach (object item in list.Items) widest = Math.Max(widest, TextRenderer.MeasureText((string)item, list.Font).Width);
            list.HorizontalExtent = widest + list.ItemHeight + Px(4);
            example.Visible = entries.Count > 0;
            if (entries.Count == 0)
                SetStatus("No suggested word corrections yet. When you manually fix a misheard word after dictating, Murmur will offer to learn it here.", false);
            UpdateButtons();
        }

        private List<AliasEntry> CheckedEntries()
        {
            List<AliasEntry> selected = new List<AliasEntry>();
            for (int i = 0; i < entries.Count && i < list.Items.Count; i++)
                if (list.GetItemChecked(i)) selected.Add(entries[i]);
            return selected;
        }

        private void UpdateButtons()
        {
            if (saveSelected == null) return;
            bool anyChecked = CheckedEntries().Count > 0;
            saveSelected.Enabled = anyChecked;
            dismissSelected.Enabled = entries.Count > 0 && (anyChecked || list.SelectedIndex >= 0);
            dismissAll.Enabled = entries.Count > 0;
        }

        private void SaveChecked()
        {
            List<AliasEntry> selected = CheckedEntries();
            if (selected.Count == 0) { SetStatus("Tick at least one spelling to save.", true); return; }
            if (learner == null) { SetStatus("Suggested corrections aren't available right now.", true); return; }

            List<string> common = new List<string>();
            List<string> targets = new List<string>();
            Dictionary<string, List<string>> byTarget = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < selected.Count; i++)
            {
                AliasEntry entry = selected[i];
                if (entry.Candidate != null && entry.Candidate.IsCommonWord && !common.Contains(entry.Candidate.Heard)) common.Add(entry.Candidate.Heard);
                List<string> aliases;
                if (!byTarget.TryGetValue(entry.Target, out aliases))
                {
                    aliases = new List<string>();
                    byTarget.Add(entry.Target, aliases);
                    targets.Add(entry.Target);
                }
                aliases.Add(entry.Candidate.Heard);
            }
            if (common.Count > 0)
            {
                string message = "These spellings are common words and will be replaced everywhere you dictate:\r\n\r\n"
                    + String.Join(", ", common.ToArray())
                    + "\r\n\r\nSave them anyway? They stay unticked unless you tick them on purpose.";
                if (!Theme.ShowConfirm(this, message, "Save anyway", "Cancel")) return;
            }
            if (String.IsNullOrEmpty(textRulesPath)) { SetStatus("Word rules file is unavailable, so nothing was saved.", true); return; }
            TextRules rules;
            if (!TextRules.TryLoad(textRulesPath, null, out rules))
            {
                SetStatus("text-rules.json couldn't be read, so nothing was saved. It stays unmarked — fix or delete it in Settings > Text, then try again.", true);
                return;
            }
            List<VocabularyMergeResult> merges = new List<VocabularyMergeResult>();
            for (int i = 0; i < targets.Count; i++)
            {
                VocabularyMergeResult result = VocabularyTeaching.MergeVocabularyAliases(rules, targets[i], byTarget[targets[i]]);
                if (result.Error != null) { SetStatus(result.Error + " Nothing was saved.", true); return; }
                merges.Add(result);
            }
            try { rules.Save(textRulesPath); }
            catch (Exception exception)
            {
                // Not marked accepted: the suggestions stay here so nothing is silently lost.
                SetStatus("Couldn't save word rules: " + exception.Message + " Nothing was marked saved.", true);
                return;
            }
            int added = 0, alreadyKnown = 0;
            bool atCap = false;
            for (int i = 0; i < targets.Count; i++)
            {
                VocabularyMergeResult result = merges[i];
                learner.MarkAccepted(targets[i], result.AddedAliases);
                learner.MarkAccepted(targets[i], result.SkippedAlreadyKnown);
                added += result.AddedAliases.Count;
                alreadyKnown += result.SkippedAlreadyKnown.Count;
                atCap |= result.AtCap;
            }
            RefreshList();
            try { if (onRulesSaved != null) onRulesSaved(); }
            catch (Exception) { }
            string notice = added == 0 ? "No new spellings saved."
                : added == 1 ? "Saved 1 spelling." : "Saved " + added + " spellings.";
            if (alreadyKnown > 0) notice += " " + alreadyKnown + " already known.";
            if (atCap) notice += " Reached the " + TextRules.MaxAliases + "-alias limit per word. Some selected spellings were left unsaved.";
            SetStatus(notice, false);
        }

        private void DismissCheckedOrSelected()
        {
            if (learner == null) return;
            List<AliasEntry> selected = CheckedEntries();
            if (selected.Count == 0 && list.SelectedIndex >= 0 && list.SelectedIndex < entries.Count)
                selected.Add(entries[list.SelectedIndex]);
            if (selected.Count == 0) return;
            for (int i = 0; i < selected.Count; i++) learner.DismissAlias(selected[i].Candidate.Heard, selected[i].Target);
            RefreshList();
            SetStatus(selected.Count == 1 ? "Dismissed." : "Dismissed " + selected.Count + " spellings.", false);
        }

        private void DismissAll()
        {
            if (learner == null || entries.Count == 0) return;
            List<string> targets = new List<string>();
            for (int i = 0; i < entries.Count; i++)
                if (!targets.Exists(delegate(string t) { return String.Equals(t, entries[i].Target, StringComparison.OrdinalIgnoreCase); }))
                    targets.Add(entries[i].Target);
            for (int i = 0; i < targets.Count; i++) learner.DismissTarget(targets[i]);
            RefreshList();
            SetStatus("Dismissed all suggestions.", false);
        }

        private void SetStatus(string text, bool error)
        {
            status.ForeColor = error ? SettingsForm.ErrorRed : SettingsForm.Muted;
            status.Text = text;
        }

        private void Post(MethodInvoker action)
        {
            try { if (IsHandleCreated && !IsDisposed) BeginInvoke(action); }
            catch (InvalidOperationException) { }
        }
    }
}
