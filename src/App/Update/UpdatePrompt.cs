using System;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using Murmur.App.Ui;

namespace Murmur.App.Update
{
    public enum UpdateChoice { Install, Later, Skip }

    public interface IUpdateUi
    {
        void Notify(string title, string text);              // tray balloon; never steals focus
        void Message(string text);                           // modal, only after a user action
        bool Confirm(string text, string yes, string no);
        UpdateChoice Offer(string newVersion, string currentVersion, string releaseNotesUrl);
    }

    // Small dialogs in the style of StartupFailure.Ask: system message font, fixed size, top-most.
    public sealed class UpdateDialogs : IUpdateUi
    {
        private readonly Action<string, string> _notify;

        public UpdateDialogs(Action<string, string> notify)
        {
            _notify = notify;
        }

        public void Notify(string title, string text)
        {
            if (_notify != null) _notify(title, text);
        }

        public void Message(string text)
        {
            Show(text, null, new[] { "OK" });
        }

        public bool Confirm(string text, string yes, string no)
        {
            return Show(text, null, new[] { yes, no }) == 0;
        }

        public UpdateChoice Offer(string newVersion, string currentVersion, string releaseNotesUrl)
        {
            int choice = Show("Murmur " + newVersion + " is available (you have " + currentVersion + "). Install now?\r\n\r\n" +
                "Murmur closes, updates itself and starts again in a few seconds. Your settings, history and sign-in are kept.",
                releaseNotesUrl, new[] { "Install", "Later", "Skip this version" });
            return choice == 0 ? UpdateChoice.Install : choice == 2 ? UpdateChoice.Skip : UpdateChoice.Later;
        }

        // Returns the index of the clicked button; closing the window counts as the second button
        // (or the only one).
        private static int Show(string text, string link, string[] buttons)
        {
            try
            {
                int[] result = new int[1];
                using (Form dialog = Build(text, link, buttons, result)) dialog.ShowDialog();
                return result[0];
            }
            catch (Exception)
            {
                return buttons.Length > 1 ? 1 : 0;
            }
        }

        // The second button ("Later", "Not now") is the safe choice: it has the focus and answers
        // both Enter and Esc, so a key pressed while typing elsewhere never installs. The first
        // button (Install) needs a click, or Tab to it and Space/Enter.
        internal static Form Build(string text, string link, string[] buttons, int[] result)
        {
            Form dialog = new Form();
            dialog.Text = "Murmur";
            dialog.FormBorderStyle = FormBorderStyle.FixedDialog;
            dialog.MaximizeBox = false; dialog.MinimizeBox = false;
            dialog.ShowInTaskbar = true;
            dialog.StartPosition = FormStartPosition.CenterScreen;
            dialog.TopMost = true;
            Font dialogFont = Theme.CreateFont(1f, 1f, FontStyle.Regular);
            dialog.Font = dialogFont;
            dialog.Disposed += delegate { dialogFont.Dispose(); };
            dialog.BackColor = Theme.Window;
            dialog.ForeColor = Theme.Text;
            dialog.AutoScaleMode = AutoScaleMode.Font;
            dialog.ClientSize = new Size(520, 190);
            Label message = new Label { Text = text, AutoSize = false };
            message.SetBounds(16, 16, 488, link == null ? 120 : 96);
            dialog.Controls.Add(message);
            if (link != null)
            {
                LinkLabel notes = new LinkLabel { Text = "Release notes", AutoSize = true, TabStop = false };
                notes.Location = new Point(16, 118);
                notes.LinkClicked += delegate
                {
                    try { using (Process.Start(new ProcessStartInfo(link) { UseShellExecute = true })) { } }
                    catch (Exception) { }
                };
                dialog.Controls.Add(notes);
            }
            int safe = buttons.Length > 1 ? 1 : 0;
            result[0] = safe;
            int right = 504;
            for (int i = buttons.Length - 1; i >= 0; i--)
            {
                int index = i;
                Button button = new Button { Text = buttons[i], UseMnemonic = false, TabIndex = i == safe ? 0 : 1 + i };
                int width = Math.Max(96, TextRenderer.MeasureText(buttons[i], dialog.Font).Width + 28);
                button.SetBounds(right - width, 148, width, 30);
                right -= width + 8;
                button.Click += delegate { result[0] = index; dialog.Close(); };
                dialog.Controls.Add(button);
                if (i == safe)
                {
                    dialog.AcceptButton = button;
                    dialog.CancelButton = button;
                    dialog.ActiveControl = button;
                    dialog.Shown += delegate { button.Focus(); };
                }
            }
            Theme.StyleForm(dialog);
            return dialog;
        }
    }
}
