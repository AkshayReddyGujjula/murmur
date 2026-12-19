using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Windows.Forms;
using Murmur.App.Core;
using Murmur.App.Ui;

namespace Murmur.App.Settings
{
    // The tray owns history.dat: it keeps the list in memory and rewrites the whole file on
    // every take, so a direct write from this process would be undone by the next take. This
    // window therefore only reads the file, and asks the tray (SendMessageTimeout) to delete
    // or clear. Only when no tray is running does it edit the file itself.
    internal static class HistoryOps
    {
        public static string Clear(SettingsForm host)
        {
            bool? done = SettingsIpc.Send(SettingsIpc.HistoryClear, IntPtr.Zero);
            if (done == true) return null;
            if (done == false) return "Murmur couldn't clear the history.";
            if (SettingsIpc.FindTray() != IntPtr.Zero) return "Murmur didn't respond. Try again in a moment.";
            new TranscriptHistory(host.HistoryPath, 200).Clear();
            return null;
        }

        public static string Delete(SettingsForm host, long ticks)
        {
            bool? done = SettingsIpc.Send(SettingsIpc.HistoryDelete, new IntPtr(ticks));
            if (done == true) return null;
            if (done == false) return "That transcript is no longer in the history.";
            if (SettingsIpc.FindTray() != IntPtr.Zero) return "Murmur didn't respond. Try again in a moment.";
            return new TranscriptHistory(host.HistoryPath, 200).Remove(ticks) ? null : "That transcript is no longer in the history.";
        }
    }

    internal sealed class HistoryPane : SettingsPane
    {
        private TextBox _search, _preview;
        private SearchHintPainter _searchHint;
        private ListView _list;
        private Button _copy, _delete, _clear, _addWord, _teachWord;
        private Label _empty;
        private IList<HistoryEntry> _entries = new List<HistoryEntry>();
        private DateTime _stamp = DateTime.MaxValue;

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, string lParam);

        public HistoryPane(SettingsForm host) : base(host) { }

        public override void Build()
        {
            _search = new TextBox { Width = Host.Px(320), AccessibleName = "Search transcripts" };
            _search.HandleCreated += delegate { SendMessage(_search.Handle, 0x1501 /* EM_SETCUEBANNER */, new IntPtr(1), "Search transcripts"); };
            _searchHint = new SearchHintPainter(_search);
            _search.HandleCreated += delegate { _searchHint.Attach(); };
            _search.TextChanged += delegate { Fill(); };
            Row("Search", _search);
            _list = new ListView { View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = false, Height = Host.Px(200), AccessibleName = "Recent transcripts", HeaderStyle = ColumnHeaderStyle.Nonclickable };
            _list.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;
            _list.Columns.Add("When", Host.Px(140));
            _list.Columns.Add("Transcript", Host.Px(420));
            _list.SelectedIndexChanged += delegate { ShowSelected(); };
            _list.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Delete) { DeleteSelected(); e.Handled = true; }
                else if (e.Control && e.KeyCode == Keys.C) { CopySelected(); e.Handled = true; }
            };
            Add(_list);
            _empty = NoteLabel("");
            Add(_empty);
            _preview = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.None, Height = Host.Px(90), BackColor = Theme.Card, AccessibleName = "Selected transcript" };
            _preview.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;
            Add(_preview);
            Note("Spot a misheard word? Select it in the transcript above, then choose Add to vocabulary or Teach a word (or right-click).");
            _copy = MakeButton("Copy", delegate { CopySelected(); });
            _delete = MakeButton("Delete", delegate { DeleteSelected(); });
            _clear = MakeButton("Clear all…", delegate
            {
                if (!Theme.ShowConfirm(FindForm(), "Delete all saved transcripts?", "OK", "Cancel")) return;
                Done(HistoryOps.Clear(Host));
            });
            _addWord = MakeButton("Add to vocabulary…", delegate { AddToVocabulary(); });
            _teachWord = MakeButton("Teach a word…", delegate { TeachFromHistory(); });
            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Renderer = Theme.MenuRenderer;
            menu.Font = Host.Font;
            menu.BackColor = Theme.Card;
            menu.ForeColor = Theme.Text;
            ToolStripMenuItem addToVocabulary = new ToolStripMenuItem("Add to vocabulary…");
            addToVocabulary.Click += delegate { AddToVocabulary(); };
            ToolStripMenuItem teachWord = new ToolStripMenuItem("Teach a word…");
            teachWord.Click += delegate { TeachFromHistory(); };
            ToolStripMenuItem copyTranscript = new ToolStripMenuItem("Copy transcript");
            copyTranscript.Click += delegate { CopySelected(); };
            menu.Items.Add(addToVocabulary);
            menu.Items.Add(teachWord);
            menu.Items.Add(copyTranscript);
            menu.Opening += delegate { addToVocabulary.Enabled = teachWord.Enabled = copyTranscript.Enabled = Selected() != null; };
            _list.ContextMenuStrip = menu;
            _preview.ContextMenuStrip = menu;
            FlowLayoutPanel actions = Flow();
            actions.Controls.Add(_addWord);
            actions.Controls.Add(_teachWord);
            actions.Controls.Add(_copy);
            actions.Controls.Add(_delete);
            actions.Controls.Add(_clear);
            Add(actions);
            Note("Transcripts are encrypted for your Windows account and never leave this PC.");
        }

        public override void Reload()
        {
            _stamp = SettingsForm.Stamp(Host.HistoryPath);
            _entries = Host.Current.KeepHistory ? new TranscriptHistory(Host.HistoryPath, 200).Items : new List<HistoryEntry>();
            Fill();
        }

        public override void OnExternalChange(bool settingsChanged)
        {
            if (settingsChanged || SettingsForm.Stamp(Host.HistoryPath) != _stamp) Reload();
        }

        private void Fill()
        {
            string query = _search.Text.Trim();
            _list.BeginUpdate();
            _list.Items.Clear();
            foreach (HistoryEntry entry in _entries)
            {
                if (query.Length > 0 && entry.Text.IndexOf(query, StringComparison.CurrentCultureIgnoreCase) < 0) continue;
                ListViewItem item = new ListViewItem(new string[] { entry.TimeUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture), FirstLine(entry.Text) });
                item.Tag = entry;
                _list.Items.Add(item);
            }
            _list.EndUpdate();
            _empty.Text = !Host.Current.KeepHistory ? "History is off. Turn it on in Settings > General."
                : _entries.Count == 0 ? "Nothing yet. Your transcripts appear here."
                : _list.Items.Count == 0 ? "No transcripts match." : _entries.Count + " saved transcripts.";
            _clear.Enabled = _entries.Count > 0;
            ShowSelected();
        }

        private HistoryEntry Selected()
        {
            return _list.SelectedItems.Count == 0 ? null : (HistoryEntry)_list.SelectedItems[0].Tag;
        }

        private void ShowSelected()
        {
            HistoryEntry entry = Selected();
            _preview.Text = entry == null ? "" : entry.Text.Replace("\r\n", "\n").Replace("\n", "\r\n");
            _preview.ScrollBars = entry == null ? ScrollBars.None : ScrollBars.Vertical;
            _copy.Enabled = entry != null;
            _delete.Enabled = entry != null;
            _addWord.Enabled = entry != null;
            _teachWord.Enabled = entry != null;
        }

        private void CopySelected()
        {
            HistoryEntry entry = Selected();
            if (entry == null) return;
            string error;
            if (ClipboardWriter.TrySetText(entry.Text, Host.Current.PrivateClipboard, out error)) Host.ShowSaved("Copied");
            else Host.ShowError("Couldn't copy: " + error);
        }

        // The text selected in the transcript (if any) becomes the sounds-like spelling.
        private void AddToVocabulary()
        {
            if (Selected() == null) return;
            string heard = _preview.SelectionLength > 0 ? _preview.SelectedText.Replace("\r\n", " ").Trim() : "";
            if (heard.Length > TextRules.MaxPhraseLength) heard = heard.Substring(0, TextRules.MaxPhraseLength);
            string term, sounds;
            if (!AddWordDialog.Ask(FindForm(), Host, "", heard, out term, out sounds)) return;
            string error = Host.AddVocabulary(term, new[] { sounds });
            if (error != null) Host.ShowError(error);
            else Host.ShowSaved("Added to vocabulary");
        }

        // Teach a word from this transcript: a short selection is carried into the dialog
        // as the starting word (edit it to the correct spelling, then record or type the
        // mishearings). The tray dialog reuses the warm worker; the fallback dialog in
        // this process is only used when no tray is answering.
        private void TeachFromHistory()
        {
            if (Selected() == null) return;
            string selected = _preview.SelectionLength > 0 ? _preview.SelectedText.Replace("\r\n", " ").Trim() : "";
            string initialTerm = selected.Length > 0 && selected.Length <= TextRules.MaxPhraseLength ? selected : "";
            if (initialTerm.Length > 0 && SettingsIpc.SendTeachPrefill(initialTerm)) return;
            if (SettingsIpc.Post(SettingsIpc.OpenTeachWord, IntPtr.Zero)) return;
            using (TeachWordDialog dialog = new TeachWordDialog(Host))
            {
                if (initialTerm.Length > 0) dialog.SetInitialTerm(initialTerm);
                dialog.ShowDialog(FindForm());
            }
        }

        private void DeleteSelected()
        {
            HistoryEntry entry = Selected();
            if (entry != null) Done(HistoryOps.Delete(Host, entry.TimeUtc.Ticks));
        }

        private void Done(string error)
        {
            if (error != null) Host.ShowError(error);
            else Host.ShowSaved("Deleted");
            Reload();
        }

        private static string FirstLine(string text)
        {
            string line = text.Trim();
            int end = line.IndexOfAny(new char[] { '\r', '\n' });
            if (end >= 0) line = line.Substring(0, end).TrimEnd() + " …";
            return line.Length > 160 ? line.Substring(0, 159) + "…" : line;
        }

        // The cue banner colour is fixed by the system (#838383, the faintest text in
        // the pane), so while the box is empty and unfocused repaint the cue in Muted
        // over a BackColor fill, on WM_PAINT and on WM_PRINTCLIENT (which TextBox does
        // not turn into a Paint event) so PrintWindow captures match the screen.
        private sealed class SearchHintPainter : NativeWindow
        {
            private const int WmPaint = 0x000F;
            private const int WmPrintClient = 0x0318;
            private readonly TextBox _search;

            internal SearchHintPainter(TextBox search) { _search = search; }

            internal void Attach()
            {
                try
                {
                    if (_search == null || _search.IsDisposed || !_search.IsHandleCreated) return;
                    if (Handle == _search.Handle) return;
                    if (Handle != IntPtr.Zero) ReleaseHandle();
                    AssignHandle(_search.Handle);
                }
                catch (InvalidOperationException) { }
            }

            protected override void WndProc(ref Message m)
            {
                base.WndProc(ref m);
                if (_search == null || _search.IsDisposed) return;
                try
                {
                    if (m.Msg == WmPaint)
                    {
                        using (Graphics graphics = Graphics.FromHwnd(_search.Handle)) PaintHint(graphics);
                    }
                    else if (m.Msg == WmPrintClient)
                    {
                        using (Graphics graphics = Graphics.FromHdc(m.WParam)) PaintHint(graphics);
                    }
                }
                catch (Exception) { }
            }

            private void PaintHint(Graphics graphics)
            {
                if (_search.Text.Length > 0 || _search.Focused) return;
                using (SolidBrush back = new SolidBrush(_search.BackColor))
                    graphics.FillRectangle(back, 1, 1, Math.Max(0, _search.Width - 2), Math.Max(0, _search.Height - 2));
                TextRenderer.DrawText(graphics, "Search transcripts", _search.Font,
                    new Rectangle(3, 0, Math.Max(0, _search.Width - 6), _search.Height), SettingsForm.Muted,
                    TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
            }
        }
    }
}
