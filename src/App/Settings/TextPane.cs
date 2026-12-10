using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Windows.Forms;
using Murmur.App.Core;

namespace Murmur.App.Settings
{
    // Edits text-rules.json. Rows that break a TextPipeline limit are highlighted and nothing is
    // saved until they are fixed, so a half-typed row can never silently drop a saved one.
    internal sealed class TextPane : SettingsPane
    {
        private CheckBox _verbatim, _fillers, _corrections, _fuzzy, _technical;
        private TextRules _loaded = new TextRules();   // keeps settings this pane doesn't show
        private DataGridView _replacements, _vocabulary, _snippets;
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
            _corrections = Check("Fix self-corrections (\"on Tuesday, no, Wednesday\" becomes \"on Wednesday\")", delegate { Save(); });
            _fuzzy = Check("Match vocabulary terms that sound alike", delegate { Save(); });
            _technical = Check("Format technical text (\"localhost 3000\" becomes \"localhost:3000\", spoken email addresses)", delegate { Save(); });

            Section("Word rules");
            TabControl tabs = new TabControl { Height = Host.Px(300), Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top, AccessibleName = "Word rules" };
            tabs.Margin = new Padding(0, Host.Px(2), Host.Px(4), Host.Px(4));
            _replacements = Grid("Replacements", new string[] { "Heard", "Write instead" });
            _vocabulary = Grid("Vocabulary", new string[] { "Term", "Sounds like (separate with ;)" });
            _snippets = Grid("Snippets", new string[] { "Say", "Text" });
            _snippets.Columns[1].ReadOnly = true;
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
                RemoveButton(_vocabulary), MakeButton("Import CSV…", delegate { ImportCsv(); }), MakeButton("Export CSV…", delegate { ExportCsv(); })));
            tabs.TabPages.Add(Page("Snippets", _snippets, "Say the whole phrase on its own to paste the saved text. Double-click Text (or press F2) to edit it.",
                RemoveButton(_snippets), MakeButton("Edit text…", delegate { if (_snippets.CurrentCell != null) EditSnippet(_snippets.CurrentCell.RowIndex); })));
            tabs.TabPages.Add(TestPage());
            Add(tabs);
            _error = ErrorLabel();
            Add(MakeButton("Open rules file", delegate { OpenRulesFile(); }));
        }

        private DataGridView Grid(string name, string[] headers)
        {
            DataGridView grid = new DataGridView
            {
                Dock = DockStyle.Fill, AllowUserToAddRows = true, AllowUserToDeleteRows = true, AllowUserToResizeRows = false,
                RowHeadersVisible = false, BackgroundColor = Color.White, BorderStyle = BorderStyle.None,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill, SelectionMode = DataGridViewSelectionMode.CellSelect,
                EditMode = DataGridViewEditMode.EditOnKeystrokeOrF2, AccessibleName = name, StandardTab = true,
                ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.AutoSize, EnableHeadersVisualStyles = true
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
            grid.CellValueChanged += delegate { Save(); };
            grid.UserDeletedRow += delegate { Save(); };
            return grid;
        }

        private TabPage Page(string title, DataGridView grid, string note, params Button[] buttons)
        {
            TabPage page = new TabPage(title) { BackColor = Color.White, Padding = new Padding(Host.Px(6)) };
            FlowLayoutPanel bar = Flow();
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
            return MakeButton("Remove selected", delegate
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
        }

        private TabPage TestPage()
        {
            TabPage page = new TabPage("Test") { BackColor = Color.White, Padding = new Padding(Host.Px(6)) };
            TableLayoutPanel layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4 };
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 50f));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 50f));
            _testIn = new TextBox { Multiline = true, Dock = DockStyle.Fill, ScrollBars = ScrollBars.Vertical, AccessibleName = "Test text, as if dictated" };
            _testOut = new TextBox { Multiline = true, Dock = DockStyle.Fill, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BackColor = Color.FromArgb(248, 248, 248), AccessibleName = "Result after word rules" };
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
                _corrections.Checked = rules.FixSelfCorrections;
                _fuzzy.Checked = rules.FuzzyVocabulary;
                _technical.Checked = rules.FormatTechnicalText;
                _replacements.Rows.Clear();
                foreach (ReplacementRule rule in rules.Replacements) _replacements.Rows.Add(rule.From, rule.To, rule.Enabled);
                _vocabulary.Rows.Clear();
                foreach (VocabularyRule rule in rules.Vocabulary) _vocabulary.Rows.Add(rule.Term, String.Join("; ", rule.SoundsLike ?? new string[0]), rule.Enabled);
                _snippets.Rows.Clear();
                foreach (SnippetRule rule in rules.Snippets) _snippets.Rows.Add(rule.Trigger, rule.Text, rule.Enabled);
            }
            finally { Host.Loading = loading; }
            _invalid = false;
            ShowError(_readable ? null : "text-rules.json couldn't be read, so changes here won't be saved. Open the rules file to fix it, or delete it to start over.");
            _pipeline = null;
            RunTest();
        }

        public override void OnExternalChange(bool settingsChanged)
        {
            if (!_invalid && SettingsForm.Stamp(Host.TextRulesPath) != _stamp) Reload();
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
                    ?? (text.Length == 0 ? "add the snippet text (double-click Text)" : text.Length > TextRules.MaxSnippetLength ? "a snippet is longer than " + TextRules.MaxSnippetLength + " characters" : null);
                if (Mark(row, problem, ref error)) continue;
                rules.Snippets.Add(new SnippetRule { Trigger = trigger.Trim(), Text = text, Enabled = On(row) });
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
                _testOut.Text = _testIn.Text.Length == 0 ? "" : _pipeline.Apply(_testIn.Text);
            }
            catch (Exception error) { _testOut.Text = "Couldn't run the rules: " + error.Message; }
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
                    MessageBox.Show(FindForm(), "Added " + added + " and updated " + merged + " vocabulary terms.", SettingsProgram.WindowTitle, MessageBoxButtons.OK, MessageBoxIcon.Information);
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
