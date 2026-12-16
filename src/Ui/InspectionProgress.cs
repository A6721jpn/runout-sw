using System;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace RunoutSw
{
    // The progress window uses its own message loop and has no SOLIDWORKS COM objects.
    internal sealed class InspectionProgress : IProgress<string>
    {
        private const string Canceling = "検査を中止しています…";
        private const uint RootOwner = 3;
        private readonly object gate = new object();
        private readonly CancellationTokenSource cancellation = new CancellationTokenSource();
        private readonly Stopwatch elapsed = Stopwatch.StartNew();
        private string message;
        private bool committed;
        private volatile bool finished;
        private volatile bool dismissed;

        internal InspectionProgress(string message, IntPtr owner, Rectangle panelBounds)
        {
            this.message = message;
            Token = cancellation.Token;
            var thread = new Thread(() => RunWindow(owner, panelBounds))
            {
                IsBackground = true,
                Name = "Runout inspection progress"
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }

        internal CancellationToken Token { get; }

        public void Report(string value) => Volatile.Write(ref message, value);

        internal void Cancel()
        {
            lock (gate)
                if (!finished && !committed) cancellation.Cancel();
        }

        // Commit and cancellation must agree even when the close button is clicked
        // while the final document check is running on the SOLIDWORKS thread.
        internal void Commit(Action publish)
        {
            lock (gate)
            {
                Token.ThrowIfCancellationRequested();
                publish();
                committed = true;
            }
        }

        internal void Finish()
        {
            lock (gate)
            {
                finished = true;
                cancellation.Dispose();
            }
        }

        internal void Dismiss() => dismissed = true;

        private void RunWindow(IntPtr owner, Rectangle panelBounds)
        {
            try
            {
                using (var context = new ApplicationContext())
                using (var window = new ProgressWindow(this, panelBounds))
                using (var clock = new System.Windows.Forms.Timer { Interval = 75 })
                {
                    clock.Tick += (s, e) =>
                    {
                        if (finished || dismissed) { context.ExitThread(); return; }
                        var foreground = GetForegroundWindow();
                        bool visible = foreground == window.Handle || GetAncestor(foreground, RootOwner) == owner;
                        if (visible)
                        {
                            window.UpdateStatus();
                            if (!window.Visible) window.Show();
                        }
                        else if (window.Visible) window.Hide();
                    };
                    clock.Start();
                    Application.Run(context);
                }
            }
            catch (Exception error)
            {
                Trace.WriteLine(error);
                Cancel();
            }
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern IntPtr GetAncestor(IntPtr window, uint flags);

        private sealed class ProgressWindow : Form
        {
            private readonly InspectionProgress progress;
            private readonly Label status = new Label { Dock = DockStyle.Fill, AutoEllipsis = true };
            private readonly Label detail = new Label { Dock = DockStyle.Top, AutoSize = true };
            private readonly Button cancel = new Button { Text = "検査を中止", AutoSize = true, Anchor = AnchorStyles.Right };

            internal ProgressWindow(InspectionProgress progress, Rectangle panelBounds)
            {
                this.progress = progress;
                Text = "Runout | 検査中";
                AutoScaleMode = AutoScaleMode.Dpi;
                FormBorderStyle = FormBorderStyle.FixedDialog;
                MinimizeBox = MaximizeBox = ShowInTaskbar = ShowIcon = false;
                TopMost = true;
                StartPosition = FormStartPosition.Manual;
                ClientSize = new Size(440, 140);
                var area = Screen.FromRectangle(panelBounds).WorkingArea;
                Location = new Point(
                    Math.Max(area.Left, Math.Min(area.Right - Width, panelBounds.Left + (panelBounds.Width - Width) / 2)),
                    Math.Max(area.Top, Math.Min(area.Bottom - Height, panelBounds.Top + (panelBounds.Height - Height) / 2)));
                var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16), ColumnCount = 1, RowCount = 3 };
                layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
                layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
                layout.Controls.Add(status, 0, 0);
                layout.Controls.Add(detail, 0, 1);
                layout.Controls.Add(cancel, 0, 2);
                Controls.Add(layout);
                cancel.Click += (s, e) => RequestCancel();
                CancelButton = cancel;
            }

            protected override bool ShowWithoutActivation => true;

            protected override void OnFormClosing(FormClosingEventArgs e)
            {
                base.OnFormClosing(e);
                if (e.CloseReason != CloseReason.UserClosing) return;
                e.Cancel = true;
                RequestCancel();
            }

            private void RequestCancel()
            {
                progress.Cancel();
                UpdateStatus();
            }

            internal void UpdateStatus()
            {
                bool stopping = progress.Token.IsCancellationRequested;
                status.Text = stopping ? Canceling : Volatile.Read(ref progress.message);
                detail.Text = stopping ? "実行中の処理が終了すると中止します。" : $"経過時間　{progress.elapsed.Elapsed:mm\\:ss}";
                cancel.Enabled = !stopping;
            }
        }
    }
}
