using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Windows.Forms;
using Murmur.App.Core;
using Murmur.App.Ui;

namespace Murmur.App.Settings
{
    // Edits text-rules.json. Rows that break a TextPipeline limit are highlighted and nothing is
    // saved until they are fixed, so a half-typed row can never silently drop a saved one.
    internal sealed class TextPane : SettingsPane
    {
        private CheckBox _verbatim, _fillers, _voiceCommands, _corrections, _fuzzy, _technical;
        private Button _resetCommands;
        private ComboBox _punctuationMode;
        private CheckBox _caretAware, _contextVocab, _autoLearn;

        internal static readonly PunctuationMode[] PunctuationOrder = { PunctuationMode.FewerBreaks, PunctuationMode.Balanced, PunctuationMode.Minimal };
        internal static readonly string[] PunctuationLabels = {
            "Fewer full stops (flowing sentences)", "Balanced (standard full stops)", "Minimal (mostly commas & questions)" };

        internal static int PunctuationIndex(PunctuationMode mode)
        {
            int index = Array.IndexOf(PunctuationOrder, mode);
            return index < 0 ? Array.IndexOf(PunctuationOrder, PunctuationMode.Balanced) : index;
        }
        private TextRules _loaded = new TextRules();   // keeps settings this pane doesn't show
        private DataGridView _replacements, _vocabulary, _snippets, _commands;
        private TabControl _tabs;
        private TabPage _snippetsPage;
        private TextBox _testIn, _testOut;
        private Label _error;
        private DateTime _stamp;
        private bool _readable = true, _invalid;
        private TextPipeline _pipeline;

        public TextPane(SettingsForm host) : base(host) { }

        public override void Build()
        {
            Section("Clean-up");
            _verbatim = Check("Verbatim: keep exactly what was heard (skips every rule below)", delegate { Save(); });
            _fillers = Check("Remove fillers and stutters (um, uh, repeated words)", delegate { Save(); });
            _fuzzy = Check("Match vocabulary terms that sound alike", delegate { Save(); });
            _technical = Check("Format technical text (\"localhost 3000\" becomes \"localhost:3000\", spoken email addresses)", delegate { Save(); });
            _punctuationMode = Combo("Punctuation", PunctuationLabels, delegate(int index)
            {
                PunctuationMode mode = PunctuationOrder[index];
                Host.UpdateSettings(delegate(AppSettings s) { s.PunctuationMode = mode; });
                _pipeline = null;
                RunTest();
            });
            _punctuationMode.Width = Host.Px(340);
            Row("Punctuation", _punctuationMode);
            Note("Fewer full stops joins continuations into flowing sentences; Minimal mostly uses commas (questions and exclamations stay). Try it in the Test tab below.");

            Section("Smart dictation");
            _caretAware = Check("Smart spacing & capitalization at the cursor", delegate(bool on) { Host.UpdateSettings(delegate(AppSettings s) { s.CaretAwareInsertion = on; }); });
            _contextVocab = Check("Use active window & surrounding text for technical terms (stays on this PC)", delegate(bool on) { Host.UpdateSettings(delegate(AppSettings s) { s.ContextVocabulary = on; }); });
            _autoLearn = Check("Suggest saving words I manually correct after dictating", delegate(bool on) { Host.UpdateSettings(delegate(AppSettings s) { s.AutoLearnCorrections = on; }); });
            Note("How it works: Murmur checks a little while after each dictation for a word you fixed. When the same fix happens more than once, " +
                 "the tray offers it and it waits here for review — nothing is saved unless you tick it and choose Save selected.");
            Add(MakeButton("Review suggested words…", delegate
            {
                if (!SettingsIpc.Post(SettingsIpc.OpenCorrectionReview, IntPtr.Zero))
                    Theme.ShowAlert(FindForm(), "Murmur's tray app isn't running, so suggested words can't be opened right now. Start Murmur and try again.");
            }));
            Add(MakeButton("Teach a word…", delegate { TeachWord(); }));

            Section("Word rules");
            TabControl tabs = _tabs = new TabControl { Height = Host.Px(334), Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top, AccessibleName = "Word rules" };
            tabs.Margin = new Padding(0, Host.Px(2), Host.Px(4), Host.Px(4));
            _replacements = Grid("Replacements", new string[] { "Heard", "Write instead" });
            _vocabulary = Grid("Vocabulary", new string[] { "Term", "Sounds like (separate with ;)" });
            _snippets = Grid("Snippets", new string[] { "Say", "Text" });
            _snippets.Columns[1].ReadOnly = true;
            _snippets.Columns.Add(new DataGridViewCheckBoxColumn { HeaderText = "Mid-dictation", FillWeight = 30, MinimumWidth = Host.Px(96),
                ToolTipText = "Also works when said as its own sentence inside a longer dictation" });
            _snippets.DefaultValuesNeeded += delegate(object sender, DataGridViewRowEventArgs e) { e.Row.Cells[3].Value = false; };
            _snippets.CellFormatting += delegate(object sender, DataGridViewCellFormattingEventArgs e)
            {
                string value = e.Value as string;
                if (e.ColumnIndex == 1 && value != null) { e.Value = value.Replace("\r\n", " ↵ ").Replace("\n", " ↵ "); e.FormattingApplied = true; }
            };
            _snippets.CellDoubleClick += delegate(object sender, DataGridViewCellEventArgs e) { if (e.RowIndex >= 0 && e.ColumnIndex == 1) EditSnippet(e.RowIndex); };
            _snippets.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.F2 && _snippets.CurrentCell != null && _snippets.CurrentCell.ColumnIndex == 1) { EditSnippet(_snippets.CurrentCell.RowIndex); e.Handled = true; }
            };

            tabs.TabPages.Add(Page("Replacements", _replacements, "Replace a heard phrase with your own text, for example \"murmur app\" → \"Murmur\".",
                RemoveButton(_replacements)));
            tabs.TabPages.Add(Page("Vocabulary", _vocabulary, "Names and terms to spell your way. Add what speech recognition tends to write as \"sounds like\".",
                MakeButton("Add word…", delegate { AddWord(); }), MakeButton("Teach a word…", delegate { TeachWord(); }),
                RemoveButton(_vocabulary), MakeButton("Import CSV…", delegate { ImportCsv(); }), MakeButton("Export CSV…", delegate { ExportCsv(); })));
            _snippetsPage = Page("Snippets", _snippets, "Say the phrase on its own to paste the saved text. Tick Mid-dictation to also use it as its own sentence inside a longer dictation. Double-click Text (or press F2) to edit it.",
                RemoveButton(_snippets), MakeButton("Edit text…", delegate { if (_snippets.CurrentCell != null) EditSnippet(_snippets.CurrentCell.RowIndex); }));
            tabs.TabPages.Add(_snippetsPage);
            tabs.TabPages.Add(TestPage());
            Add(tabs);
            _error = ErrorLabel();

            Add(MakeButton("Open rules file", delegate { OpenRulesFile(); }));

            Section("Voice commands");
            _voiceCommands = Check("Use voice commands and spoken corrections", delegate { ShowVoiceCommandsState(); Save(); });
            Note("Off: everything you say is typed as ordinary words, also \"new line\", \"scratch that\", \"send\" or \"sorry\". " +
                 "On: say a command as its own sentence (or between commas) and Murmur acts on it instead of typing it. " +
                 "For example, \"Thanks for the update. New paragraph. See you Monday.\" puts a blank line between the sentences, " +
                 "while \"I need a new line of code\" is typed as said. \"Scratch that\" removes your previous sentence. " +
                 "\"Press Enter\" works only as the last thing you say, after an automatic paste, and never in terminals. " +
                 "Clear a Say cell or untick On to remove a trigger (for example send).");
            _corrections = Check("Fix self-corrections (\"on Tuesday, no, Wednesday\" becomes \"on Wednesday\")", delegate { Save(); });
            _commands = Grid("Voice commands", new string[] { "Command", "Say (separate with ;)" });
            _commands.Dock = DockStyle.None;
            _commands.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;
            _commands.AllowUserToAddRows = false;
            _commands.AllowUserToDeleteRows = false;
            _commands.Columns[0].ReadOnly = true;
            _commands.Columns[0].FillWeight = 40;
            _commands.Height = Font.Height + Host.Px(14) + VoiceCommandRule.All.Length * _commands.RowTemplate.Height + Host.Px(4);
            _commands.Margin = new Padding(0, Host.Px(2), Host.Px(4), Host.Px(4));
            Add(_commands);
            FlowLayoutPanel commandButtons = Flow();
            commandButtons.Controls.Add(_resetCommands = MakeButton("Reset to defaults", delegate { ResetCommands(); }));
            commandButtons.Controls.Add(MakeButton("Your own phrases…", delegate { _tabs.SelectedTab = _snippetsPage; ScrollControlIntoView(_tabs); _snippets.Focus(); }));
            Add(commandButtons);
        }

        private DataGridView Grid(string name, string[] headers)
        {
            DataGridView grid = new DataGridView
            {
                Dock = DockStyle.Fill, AllowUserToAddRows = true, AllowUserToDeleteRows = true, AllowUserToResizeRows = false,
                RowHeadersVisible = false, BackgroundColor = Theme.Window, BorderStyle = BorderStyle.None,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, SelectionMode = DataGridViewSelectionMode.CellSelect,
                EditMode = DataGridViewEditMode.EditOnKeystrokeOrF2, AccessibleName = name, StandardTab = true,
                ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize, EnableHeadersVisualStyles = false
            };
            grid.RowTemplate.Height = Font.Height + Host.Px(10);
            foreach (string header in headers)
            {
                DataGridViewTextBoxColumn column = new DataGridViewTextBoxColumn { HeaderText = header, FillWeight = 100, SortMode = DataGridViewColumnSortMode.NotSortable };
                column.MaxInputLength = header == "Text" || header == "Write instead" ? TextRules.MaxSnippetLength : 4000;
                grid.Columns.Add(column);
            }
            DataGridViewCheckBoxColumn enabled = new DataGridViewCheckBoxColumn { HeaderText = "On", FillWeight = 18, MinimumWidth = Host.Px(44) };
            grid.Columns.Add(enabled);
            grid.DefaultValuesNeeded += delegate(object sender, DataGridViewRowEventArgs e) { e.Row.Cells[2].Value = true; };
            grid.CurrentCellDirtyStateChanged += delegate { if (grid.IsCurrentCellDirty && grid.CurrentCell is DataGridViewCheckBoxCell) grid.CommitEdit(DataGridViewDataErrorContexts.Commit); };
            // The empty last row gets its tick as soon as it is entered. It counts once something is typed into it.
            grid.CellValueChanged += delegate(object sender, DataGridViewCellEventArgs e) { if (e.RowIndex < 0 || !grid.Rows[e.RowIndex].IsNewRow) Save(); };
            grid.UserDeletedRow += delegate { Save(); };
            return grid;
        }

        private TabPage Page(string title, DataGridView grid, string note, params Button[] buttons)
        {
            TabPage page = new TabPage(title) { BackColor = Theme.Window, Padding = new Padding(Host.Px(6)) };
            FlowLayoutPanel bar = Flow();
            bar.WrapContents = true;
            bar.Dock = DockStyle.Bottom;
            bar.Padding = new Padding(0, Host.Px(6), 0, 0);
            foreach (Button button in buttons) { button.Margin = new Padding(0, 0, Host.Px(8), 0); bar.Controls.Add(button); }
            Label hint = NoteLabel(note);
            hint.Dock = DockStyle.Top;
            hint.MaximumSize = new Size(0, 0);
            hint.AutoSize = false;
            hint.Height = Font.Height * 2 + Host.Px(4);
            page.Controls.Add(grid);
            page.Controls.Add(hint);
            page.Controls.Add(bar);
            return page;
        }

        private Button RemoveButton(DataGridView grid)
        {
            Button button = MakeButton("Remove selected", delegate
            {
                List<int> rows = new List<int>();
                foreach (DataGridViewCell cell in grid.SelectedCells)
                    if (!grid.Rows[cell.RowIndex].IsNewRow && !rows.Contains(cell.RowIndex)) rows.Add(cell.RowIndex);
                if (rows.Count == 0) return;
                grid.EndEdit();
                rows.Sort();
                for (int i = rows.Count - 1; i >= 0; i--) grid.Rows.RemoveAt(rows[i]);
                Save();
            });
            button.Enabled = false;
            grid.SelectionChanged += delegate { button.Enabled = HasSelectedRow(grid); };
            return button;
        }

        private static bool HasSelectedRow(DataGridView grid)
        {
            foreach (DataGridViewCell cell in grid.SelectedCells)
                if (cell.RowIndex >= 0 && cell.RowIndex < grid.Rows.Count && !grid.Rows[cell.RowIndex].IsNewRow) return true;
            return false;
        }

        private TabPage TestPage()
        {
            TabPage page = new TabPage("Test") { BackColor = Theme.Window, Padding = new Padding(Host.Px(6)) };
            TableLayoutPanel layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4 };
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 50f));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 50f));
            _testIn = new TextBox { Multiline = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical, AccessibleName = "Test text, as if dictated" };
            _testOut = new TextBox { Multiline = true, Dock = DockStyle.Fill, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BackColor = Theme.Sidebar, ForeColor = SettingsForm.Muted, AccessibleName = "Result after word rules" };
            // Theme.StyleTree recolors every TextBox Card/Text when the pane is styled, so
            // re-apply the read-only result colours once the handle exists (after styling).
            _testOut.HandleCreated += delegate { _testOut.BackColor = Theme.Sidebar; _testOut.ForeColor = SettingsForm.Muted; };
            _testIn.TextChanged += delegate { RunTest(); };
            layout.Controls.Add(new Label { Text = "Type something as if you had said it:", AutoSize = true }, 0, 0);
            layout.Controls.Add(_testIn, 0, 1);
            layout.Controls.Add(new Label { Text = "Murmur would write:", AutoSize = true, Margin = new Padding(0, Host.Px(6), 0, 0) }, 0, 2);
            layout.Controls.Add(_testOut, 0, 3);
            page.Controls.Add(layout);
            return page;
        }

        public override void Reload()
        {
            TextRules rules;
            _readable = TextRules.TryLoad(Host.TextRulesPath, null, out rules);
            _loaded = rules;
            _stamp = SettingsForm.Stamp(Host.TextRulesPath);
            bool loading = Host.Loading;
            Host.Loading = true;
            try
            {
                _verbatim.Checked = rules.Verbatim;
                _fillers.Checked = rules.RemoveFillers;
                _voiceCommands.Checked = rules.UseVoiceCommands;
                _corrections.Checked = rules.FixSelfCorrections;
                _fuzzy.Checked = rules.FuzzyVocabulary;
                _technical.Checked = rules.FormatTechnicalText;
                ShowCurrentSettings();
                _replacements.Rows.Clear();
                foreach (ReplacementRule rule in rules.Replacements) _replacements.Rows.Add(rule.From, rule.To, rule.Enabled);
                _vocabulary.Rows.Clear();
                foreach (VocabularyRule rule in rules.Vocabulary) _vocabulary.Rows.Add(rule.Term, String.Join("; ", rule.SoundsLike ?? new string[0]), rule.Enabled);
                _snippets.Rows.Clear();
                foreach (SnippetRule rule in rules.Snippets) _snippets.Rows.Add(rule.Trigger, rule.Text, rule.Enabled, rule.Anywhere);
                FillCommands(rules.VoiceCommands);
                ShowVoiceCommandsState();
            }
            finally { Host.Loading = loading; }
            _invalid = false;
            ShowError(_readable ? null : "text-rules.json couldn't be read, so changes here won't be saved. Open the rules file to fix it, or delete it to start over.");
            _pipeline = null;
            RunTest();
        }

        // The controls that come from settings.ini. Callers hold Host.Loading, so nothing is saved back.
        private void ShowCurrentSettings()
        {
            AppSettings current = Host.Current;
            _caretAware.Checked = current != null && current.CaretAwareInsertion;
            _contextVocab.Checked = current != null && current.ContextVocabulary;
            _autoLearn.Checked = current != null && current.AutoLearnCorrections;
            Select(_punctuationMode, PunctuationIndex(current == null ? PunctuationMode.Balanced : current.PunctuationMode));
        }

        public override void OnExternalChange(bool settingsChanged)
        {
            if (_invalid)
            {
                // Reloading the grids would lose the unsaved row.
                if (settingsChanged) { ShowCurrentSettings(); RunTest(); }
                return;
            }
            if (settingsChanged || SettingsForm.Stamp(Host.TextRulesPath) != _stamp) Reload();
        }

        private void Save()
        {
            if (Host.Loading) return;
            string error;
            TextRules rules = Collect(out error);
            _pipeline = null;
            RunTest();
            _invalid = error != null;
            if (!_readable) return;
            if (error != null) { ShowError("Not saved yet: " + error); return; }
            try
            {
                rules.Save(Host.TextRulesPath);
                _stamp = SettingsForm.Stamp(Host.TextRulesPath);
                ShowError(null);
                Host.NotifyTray();
            }
            catch (Exception exception) { ShowError("Couldn't save word rules: " + exception.Message); }
        }

        private void ShowError(string message)
        {
            _error.Text = message ?? "";
            _error.Visible = message != null;
        }

        // Valid rows become rules; the first problem is reported and its row marked.
        private TextRules Collect(out string error)
        {
            error = null;
            TextRules rules = _loaded.Bounded(); // flags this pane doesn't show survive the save
            rules.Replacements.Clear();
            rules.Vocabulary.Clear();
            rules.Snippets.Clear();
            rules.FormatTechnicalText = _technical.Checked;
            rules.Verbatim = _verbatim.Checked;
            rules.RemoveFillers = _fillers.Checked;
            rules.UseVoiceCommands = _voiceCommands.Checked;
            rules.FixSelfCorrections = _corrections.Checked;
            rules.FuzzyVocabulary = _fuzzy.Checked;
            foreach (DataGridViewRow row in Rows(_replacements))
            {
                string from = Cell(row, 0), to = Cell(row, 1);
                string problem = Phrase(from, "the heard phrase") ?? (to.Length > TextRules.MaxSnippetLength ? "the replacement is longer than " + TextRules.MaxSnippetLength + " characters" : null);
                if (Mark(row, problem, ref error)) continue;
                rules.Replacements.Add(new ReplacementRule { From = from.Trim(), To = to, Enabled = On(row) });
            }
            foreach (DataGridViewRow row in Rows(_vocabulary))
            {
                string term = Cell(row, 0);
                List<string> aliases = new List<string>();
                foreach (string alias in Cell(row, 1).Split(';')) if (alias.Trim().Length > 0) aliases.Add(alias.Trim());
                string problem = Phrase(term, "the term");
                if (problem == null && aliases.Count > TextRules.MaxAliases) problem = "a term can have at most " + TextRules.MaxAliases + " sounds-like spellings";
                foreach (string alias in aliases) if (problem == null) problem = Phrase(alias, "each sounds-like spelling");
                if (Mark(row, problem, ref error)) continue;
                rules.Vocabulary.Add(new VocabularyRule { Term = term.Trim(), SoundsLike = aliases.ToArray(), Enabled = On(row) });
            }
            foreach (DataGridViewRow row in Rows(_snippets))
            {
                string trigger = Cell(row, 0), text = Cell(row, 1);
                string problem = Phrase(trigger, "the phrase to say")
                    ?? (String.IsNullOrWhiteSpace(text) ? "add the snippet text (double-click Text)" : text.Length > TextRules.MaxSnippetLength ? "a snippet is longer than " + TextRules.MaxSnippetLength + " characters" : null);
                if (Mark(row, problem, ref error)) continue;
                object anywhere = row.Cells[3].Value;
                rules.Snippets.Add(new SnippetRule { Trigger = trigger.Trim(), Text = text, Enabled = On(row), Anywhere = anywhere is bool && (bool)anywhere });
            }
            rules.VoiceCommands = new List<VoiceCommandRule>();
            foreach (DataGridViewRow row in Rows(_commands))
            {
                List<string> phrases = new List<string>();
                foreach (string phrase in Cell(row, 1).Split(';')) if (phrase.Trim().Length > 0) phrases.Add(phrase.Trim());
                string problem = phrases.Count > TextRules.MaxAliases ? "a command can have at most " + TextRules.MaxAliases + " phrases" : null;
                foreach (string phrase in phrases) if (problem == null) problem = Phrase(phrase, "each phrase");
                if (Mark(row, problem, ref error)) continue;
                rules.VoiceCommands.Add(new VoiceCommandRule { Command = (VoiceCommand)row.Tag, Phrases = phrases.ToArray(), Enabled = On(row) });
            }
            if (error == null && (rules.Replacements.Count > TextRules.MaxEntries || rules.Vocabulary.Count > TextRules.MaxEntries || rules.Snippets.Count > TextRules.MaxEntries))
                error = "each list can hold at most " + TextRules.MaxEntries + " entries.";
            return rules;
        }

        private static IEnumerable<DataGridViewRow> Rows(DataGridView grid)
        {
            foreach (DataGridViewRow row in grid.Rows)
            {
                if (row.IsNewRow) continue;
                row.ErrorText = "";
                if (Cell(row, 0).Trim().Length == 0 && Cell(row, 1).Trim().Length == 0) continue; // blank rows are ignored
                yield return row;
            }
        }

        private static string Phrase(string value, string what)
        {
            if (value.Trim().Length == 0) return what + " is empty";
            if (value.Length > TextRules.MaxPhraseLength) return what + " is longer than " + TextRules.MaxPhraseLength + " characters";
            return null;
        }

        private static bool Mark(DataGridViewRow row, string problem, ref string first)
        {
            if (problem == null) return false;
            row.ErrorText = Char.ToUpperInvariant(problem[0]) + problem.Substring(1) + ".";
            if (first == null) first = "row " + (row.Index + 1) + " in " + row.DataGridView.AccessibleName + ": " + problem + ".";
            return true;
        }

        private static string Cell(DataGridViewRow row, int index)
        {
            object value = row.Cells[index].Value;
            return value == null ? "" : value.ToString();
        }

        private static bool On(DataGridViewRow row)
        {
            object value = row.Cells[2].Value;
            return !(value is bool) || (bool)value;
        }

        private void RunTest()
        {
            if (_testIn == null) return;
            try
            {
                if (_pipeline == null)
                {
                    string ignored;
                    _pipeline = new TextPipeline(Collect(out ignored));
                }
                if (Host.Current != null) _pipeline.SetPunctuationMode(Host.Current.PunctuationMode);
                bool enter = false;
                string output = _testIn.Text.Length == 0 ? "" : _pipeline.Apply(_testIn.Text, out enter);
                _testOut.Text = enter ? output + "\r\n[then presses Enter]" : output;
            }
            catch (Exception error) { _testOut.Text = "Couldn't run the rules: " + error.Message; }
        }

        // Their saved values stay visible, but they only count while the switch is on.
        private void ShowVoiceCommandsState()
        {
            bool on = _voiceCommands.Checked;
            _corrections.Enabled = _commands.Enabled = _resetCommands.Enabled = on;
            // On the rows: the theme sets the table's own colours again after the pane is loaded.
            foreach (DataGridViewRow row in _commands.Rows)
                row.DefaultCellStyle.ForeColor = row.DefaultCellStyle.SelectionForeColor = on ? SettingsForm.Ink : SettingsForm.Muted;
        }

        private void FillCommands(List<VoiceCommandRule> commands)
        {
            _commands.Rows.Clear();
            foreach (VoiceCommandRule rule in commands)
            {
                int index = _commands.Rows.Add(VoiceCommandRule.Label(rule.Command), String.Join("; ", rule.Phrases ?? new string[0]), rule.Enabled);
                _commands.Rows[index].Tag = rule.Command;
            }
        }

        private void ResetCommands()
        {
            _commands.EndEdit();
            bool loading = Host.Loading;
            Host.Loading = true;
            try { FillCommands(VoiceCommandRule.CreateDefaults()); }
            finally { Host.Loading = loading; }
            Save();
        }

        // Called by the Add word and Teach a word dialogs, and through SettingsForm by History:
        // the grid stays the source of truth, then the usual Save writes the file.
        internal string AddVocabulary(string term, IEnumerable<string> heard)
        {
            if (!_readable) return "text-rules.json couldn't be read, so nothing was saved. Open the rules file in Text to fix it.";
            _vocabulary.EndEdit();
            string error;
            TextRules rules = Collect(out error);
            if (error != null) return "Fix the highlighted row in Text first: " + error;
            string problem = VocabularyTeaching.AddSoundsLike(rules, term, heard);
            if (problem != null) return problem;
            bool loading = Host.Loading;
            Host.Loading = true;
            try
            {
                _vocabulary.Rows.Clear();
                foreach (VocabularyRule rule in rules.Vocabulary) _vocabulary.Rows.Add(rule.Term, String.Join("; ", rule.SoundsLike ?? new string[0]), rule.Enabled);
            }
            finally { Host.Loading = loading; }
            Save();
            return _error.Visible ? _error.Text : null;
        }

        private void AddWord()
        {
            string term, heard;
            if (!AddWordDialog.Ask(FindForm(), Host, "", "", out term, out heard)) return;
            string error = AddVocabulary(term, new[] { heard });
            if (error != null) Host.ShowError(error);
        }

        private void TeachWord()
        {
            // Prefer the tray: it reuses the already-warm local worker (zero extra 2 GB
            // worker). The local fallback only runs when no tray is answering.
            if (SettingsIpc.Post(SettingsIpc.OpenTeachWord, IntPtr.Zero)) return;
            using (TeachWordDialog dialog = new TeachWordDialog(Host))
                dialog.ShowDialog(FindForm());
        }

        private void EditSnippet(int rowIndex)
        {
            if (rowIndex < 0 || rowIndex >= _snippets.Rows.Count) return;
            DataGridViewRow row = _snippets.Rows[rowIndex];
            using (Form dialog = new Form())
            {
                dialog.Text = "Snippet text";
                dialog.Font = Font;
                dialog.FormBorderStyle = FormBorderStyle.Sizable;
                dialog.MinimizeBox = false;
                dialog.MaximizeBox = false;
                dialog.ShowInTaskbar = false;
                dialog.StartPosition = FormStartPosition.CenterParent;
                dialog.ClientSize = new Size(Host.Px(520), Host.Px(320));
                TextBox text = new TextBox { Multiline = true, AcceptsReturn = true, AcceptsTab = false, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, MaxLength = TextRules.MaxSnippetLength, AccessibleName = "Snippet text" };
                text.Text = (Cell(row, 1)).Replace("\r\n", "\n").Replace("\n", "\r\n");
                FlowLayoutPanel buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, AutoSize = true, Padding = new Padding(Host.Px(8)) };
                Button ok = new Button { Text = "OK", DialogResult = DialogResult.OK, AutoSize = true };
                Button cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel, AutoSize = true };
                buttons.Controls.Add(cancel);
                buttons.Controls.Add(ok);
                Panel padded = new Panel { Dock = DockStyle.Fill, Padding = new Padding(Host.Px(8), Host.Px(8), Host.Px(8), 0) };
                padded.Controls.Add(text);
                dialog.Controls.Add(padded);
                dialog.Controls.Add(buttons);
                dialog.BackColor = Theme.Window;
                Form owner = FindForm();
                if (owner != null && owner.Icon != null) dialog.Icon = owner.Icon;
                Theme.StyleForm(dialog);
                dialog.AcceptButton = null; // Enter adds a line; use the OK button or Alt+O
                ok.Text = "&OK";
                dialog.CancelButton = cancel;
                if (dialog.ShowDialog(FindForm()) != DialogResult.OK) return;
                string value = text.Text.Replace("\r\n", "\n");
                if (row.IsNewRow)
                {
                    int added = _snippets.Rows.Add("", value, true);
                    _snippets.CurrentCell = _snippets.Rows[added].Cells[0];
                }
                else row.Cells[1].Value = value; // CellValueChanged saves
            }
        }

        private void ImportCsv()
        {
            using (OpenFileDialog open = new OpenFileDialog { Filter = "CSV files (*.csv)|*.csv|All files (*.*)|*.*", Title = "Import vocabulary" })
            {
                if (open.ShowDialog(FindForm()) != DialogResult.OK) return;
                try
                {
                    if (new FileInfo(open.FileName).Length > 16 * 1024 * 1024) throw new InvalidDataException("The file is larger than 16 MB.");
                    List<VocabularyRule> imported = VocabularyCsv.Import(File.ReadAllText(open.FileName, Encoding.UTF8));
                    int added = 0, merged = 0;
                    bool loading = Host.Loading;
                    Host.Loading = true;
                    try
                    {
                        foreach (VocabularyRule rule in imported)
                        {
                            DataGridViewRow existing = null;
                            foreach (DataGridViewRow row in _vocabulary.Rows)
                                if (!row.IsNewRow && String.Equals(Cell(row, 0).Trim(), rule.Term, StringComparison.OrdinalIgnoreCase)) { existing = row; break; }
                            if (existing == null) { _vocabulary.Rows.Add(rule.Term, String.Join("; ", rule.SoundsLike), true); added++; continue; }
                            List<string> aliases = new List<string>();
                            foreach (string alias in (Cell(existing, 1) + ";" + String.Join(";", rule.SoundsLike)).Split(';'))
                                if (alias.Trim().Length > 0 && !aliases.Exists(delegate(string a) { return String.Equals(a, alias.Trim(), StringComparison.OrdinalIgnoreCase); }))
                                    aliases.Add(alias.Trim());
                            existing.Cells[1].Value = String.Join("; ", aliases.ToArray());
                            merged++;
                        }
                    }
                    finally { Host.Loading = loading; }
                    Save();
                    if (_error.Visible) return; // not saved; the error is already on screen
                    Theme.ShowAlert(FindForm(), "Added " + added + " and updated " + merged + " vocabulary terms.");
                }
                catch (Exception error) { Host.ShowError("Couldn't import the file: " + error.Message); }
            }
        }

        private void ExportCsv()
        {
            using (SaveFileDialog save = new SaveFileDialog { Filter = "CSV files (*.csv)|*.csv", FileName = "murmur-vocabulary.csv", Title = "Export vocabulary" })
            {
                if (save.ShowDialog(FindForm()) != DialogResult.OK) return;
                string ignored;
                try { File.WriteAllText(save.FileName, VocabularyCsv.Export(Collect(out ignored).Vocabulary), new UTF8Encoding(true)); }
                catch (Exception error) { Host.ShowError("Couldn't export the file: " + error.Message); }
            }
        }

        private void OpenRulesFile()
        {
            try
            {
                if (!File.Exists(Host.TextRulesPath)) new TextRules().Save(Host.TextRulesPath);
                using (Process.Start(Path.Combine(Environment.SystemDirectory, "notepad.exe"), "\"" + Host.TextRulesPath + "\"")) { }
            }
            catch (Exception error) { Host.ShowError("Couldn't open the rules file: " + error.Message); }
        }
    }
}
