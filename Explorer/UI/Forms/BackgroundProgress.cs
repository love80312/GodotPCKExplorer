namespace GodotPCKExplorer.UI
{
    public partial class BackgroundProgress : Form
    {
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool UnknowPercents { get; set; } = false;

        DateTime prevUpdateTime = DateTime.UtcNow;
        const double deltaTime = 1.0 / 30; // 30 fps
        int prevPercent = 0;

        Thread? work = null;
        readonly Action<CancellationToken> work_action;
        readonly CancellationTokenSource cancellationTokenSource;

        public BackgroundProgress(Action<CancellationToken> action)
        {
            InitializeComponent();

            work_action = action;
            Icon = Properties.Resources.icon;
            l_status.Text = "";
            cancellationTokenSource = new();
        }

        private volatile bool workerFinished;

        private void BackgroundProgress_Shown(object? sender, EventArgs e)
        {
            work = new Thread(() =>
            {
                try
                {
                    work_action(cancellationTokenSource.Token);
                }
                catch (Exception ex)
                {
                    Program.Log(ex);
                    Program.ShowMessage(ex, MessageType.Error);
                }
                finally
                {
                    workerFinished = true;
                    try
                    {
                        if (IsHandleCreated && !IsDisposed)
                            BeginInvoke(new Action(() =>
                            {
                                if (!IsDisposed)
                                    Close();
                            }));
                    }
                    catch (ObjectDisposedException)
                    {
                        // The form has already been disposed.
                    }
                    catch (InvalidOperationException)
                    {
                        // The form handle may be destroyed while the worker is finishing.
                    }
                }
            })
            {
                IsBackground = true,
                Name = "GodotPCKExplorer.ProgressWorker"
            };
            work.Start();
        }

        public void ReportProgress(string operation, int number, string? customPrefix = null)
        {
            if (number != PCKUtils.UnknownProgressStatus && customPrefix == null)
            {
                if (Text != operation)
                {
                    Text = operation;
                }

                progressBar1.Style = ProgressBarStyle.Continuous;
                var prct = Math.Max(0, Math.Min(100, number));
                if ((DateTime.UtcNow - prevUpdateTime).TotalSeconds > deltaTime || (prct - prevPercent) >= 5)
                {
                    prevUpdateTime = DateTime.UtcNow;

                    prevPercent = prct;
                    l_status.Text = $"進度：{prct}%";
                }
                progressBar1.Value = prct;
            }
            else
            {
                progressBar1.Style = ProgressBarStyle.Marquee;

                if (customPrefix != null)
                {
                    if ((DateTime.UtcNow - prevUpdateTime).TotalSeconds > deltaTime)
                    {
                        prevUpdateTime = DateTime.UtcNow;
                        l_status.Text = customPrefix + number.ToString();
                    }
                }
            }
        }

        private void btn_cancel_Click(object? sender, EventArgs e)
        {
            RequestCancellation();
        }

        private void RequestCancellation()
        {
            if (!cancellationTokenSource.IsCancellationRequested)
                cancellationTokenSource.Cancel();

            btn_cancel.Enabled = false;
            btn_cancel.Text = "取消中…";
        }

        private void BackgroundProgress_FormClosing(object? sender, FormClosingEventArgs e)
        {
            if (work != null && work.IsAlive && !workerFinished)
            {
                // Never join the worker on the UI thread: progress callbacks and dialogs
                // may need that thread, otherwise closing this form can deadlock.
                e.Cancel = true;
                RequestCancellation();
                return;
            }

            if (!cancellationTokenSource.IsCancellationRequested)
                cancellationTokenSource.Cancel();

            cancellationTokenSource.Dispose();
            work = null;
        }

    }
}
