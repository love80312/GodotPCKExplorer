using GodotPCKExplorer;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Media;

namespace PCKBruteforcer.UI
{
    internal partial class BruteforcerMainForm : Form
    {
        [DllImport("user32.dll")]
        static extern int FlashWindow(IntPtr Hwnd, bool Revert);

        readonly List<Control> browse_buttons = [];
        CancellationTokenSource? cancellationToken = null;
        CancellationTokenSource? pckInfoCancellation;
        Bruteforcer? bruteforcer;
        Task? bgTask = null;

        readonly ProgressReporterBrute progress;
        readonly List<ProgressBarEx> progressBars = [];
        static readonly int ProgressRowHeight = 20;

        public BruteforcerMainForm()
        {
            InitializeComponent();
            Icon = Resources.icon;

            Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;

            progress = new ProgressReporterBrute();

            PCKActions.Init(progress);
            browse_buttons.AddRange(new Control[] { btn_exe, btn_pck, tb_exe, tb_pck, cb_inMemory, nud_threads, nud_from, nud_to });

            nud_threads.Maximum = Math.Max(Environment.ProcessorCount, 1);
            nud_threads.Value = Math.Max(Environment.ProcessorCount - 1, 1);
        }

        void SetControlsEnabled(bool enabled)
        {
            foreach (var b in browse_buttons)
            {
                b.Enabled = enabled;
            }
        }

        private void MainForm_FormClosing(object? sender, FormClosingEventArgs e)
        {
            pckInfoCancellation?.Cancel();
            StopTask();
        }

        private void btn_exe_Click(object? sender, EventArgs e)
        {
            if (File.Exists(tb_exe.Text))
                ofd_exe.FileName = tb_exe.Text;

            var res = ofd_exe.ShowDialog();

            if (res == DialogResult.OK)
            {
                tb_exe.Text = ofd_exe.FileName;

                LoadExecutablePckInfoAsync();
            }
        }

        private static bool HasPckHeaderMarker(string path)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length < sizeof(int))
                    return false;
                Span<byte> marker = stackalloc byte[sizeof(int)];
                stream.ReadExactly(marker);
                return BitConverter.ToInt32(marker) == PCKUtils.PCK_MAGIC;
            }
            catch
            {
                return false;
            }
        }

        private static bool HasPckFooterMarker(string path)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length < sizeof(int))
                    return false;
                stream.Seek(-sizeof(int), SeekOrigin.End);
                Span<byte> marker = stackalloc byte[sizeof(int)];
                stream.ReadExactly(marker);
                return BitConverter.ToInt32(marker) == PCKUtils.PCK_MAGIC;
            }
            catch
            {
                return false;
            }
        }

        private async void LoadExecutablePckInfoAsync()
        {
            string exePath = tb_exe.Text;
            if (!File.Exists(exePath))
                return;

            long exeLength = new FileInfo(exePath).Length;
            nud_from.Maximum = exeLength;
            nud_to.Maximum = exeLength;

            string sidecarPck = Path.ChangeExtension(exePath, ".pck");
            if (File.Exists(sidecarPck))
            {
                pckInfoCancellation?.Cancel();
                tb_pck.Text = sidecarPck;
                nud_to.Value = exeLength;
                tb_result.Clear();
                return;
            }

            pckInfoCancellation?.Cancel();
            var currentCancellation = new CancellationTokenSource();
            pckInfoCancellation = currentCancellation;
            tb_result.Text = "正在背景檢查執行檔中的 PCK…";

            try
            {
                var info = await Task.Run(() =>
                {
                    using var reader = new PCKReader();
                    bool opened = reader.OpenFile(
                        exePath,
                        show_NotPCKError: false,
                        readOnlyHeaderGodot4: true,
                        logFileNamesProgress: false,
                        cancellationToken: currentCancellation.Token);
                    currentCancellation.Token.ThrowIfCancellationRequested();
                    return (Opened: opened, Embedded: reader.PCK_Embedded, StartPosition: reader.PCK_StartPosition);
                }, currentCancellation.Token);

                if (IsDisposed || currentCancellation.IsCancellationRequested ||
                    !string.Equals(tb_exe.Text, exePath, StringComparison.OrdinalIgnoreCase))
                    return;

                if (info.Opened)
                {
                    tb_pck.Text = exePath;
                    nud_to.Value = info.Embedded
                        ? Math.Clamp((decimal)info.StartPosition, nud_to.Minimum, nud_to.Maximum)
                        : exeLength;
                }
                else
                {
                    if (string.Equals(tb_pck.Text, exePath, StringComparison.OrdinalIgnoreCase))
                        tb_pck.Clear();
                    nud_to.Value = exeLength;
                }

                tb_result.Clear();
            }
            catch (OperationCanceledException)
            {
                // A newer executable path was selected or the form is closing.
            }
            catch (Exception ex)
            {
                if (!IsDisposed && string.Equals(tb_exe.Text, exePath, StringComparison.OrdinalIgnoreCase))
                    tb_result.Text = "檢查執行檔中的 PCK 時發生錯誤：" + ex.Message;
            }
            finally
            {
                if (ReferenceEquals(pckInfoCancellation, currentCancellation))
                    pckInfoCancellation = null;
                currentCancellation.Dispose();
            }
        }

        private void btn_pck_Click(object? sender, EventArgs e)
        {
            if (File.Exists(tb_pck.Text))
                ofd_pck.FileName = tb_pck.Text;

            var res = ofd_pck.ShowDialog();

            if (res == DialogResult.OK)
            {
                tb_pck.Text = ofd_pck.FileName;
            }
        }

        private void btn_start_Click(object? sender, EventArgs e)
        {
            if (bgTask == null)
            {
                if (!File.Exists(tb_exe.Text))
                {
                    tb_result.Text = "請指定 .exe 檔案路徑。";
                    return;
                }

                if (!File.Exists(tb_pck.Text))
                {
                    // The full PCK check is already performed by Bruteforcer.Start on
                    // its worker thread. Use only the embedded footer marker here.
                    if (HasPckFooterMarker(tb_exe.Text))
                        tb_pck.Text = tb_exe.Text;
                    else
                    {
                        tb_result.Text = "請指定 .pck 檔案路徑。";
                        return;
                    }
                }

                var dist = (long)(nud_to.Value - nud_from.Value);
                if (dist < 0)
                {
                    tb_result.Text = "結束位址不可小於起始位址。";
                    return;
                }

                var threads = (int)nud_threads.Value;
                if (dist < threads)
                {
                    threads = Math.Max((int)dist, 1);
                }

                tb_result.Text = "";
                btn_start.Text = "取消";

                SetControlsEnabled(false);
                CreateProgressBars(threads);

                cancellationToken = new CancellationTokenSource();

                bruteforcer = new Bruteforcer(
                        disablePCKLogs_cb: DisablePCKLogs,
                        enablePCKLogs_cb: EnablePCKLogs,
                        setOutputText_cb: SetOutputText,
                        log_cb: (t) => Program.Log(t),
                        logException_cb: (ex) => Program.Log(ex),
                        reportProgress_cb: ReportProgress,
                        foundAlert_cb: FoundAlert,
                        finished_cb: Finished
                        );

                // Read WinForms controls on the UI thread; the worker must not access controls directly.
                string exePath = tb_exe.Text;
                string pckPath = tb_pck.Text;
                long startAddress = (long)nud_from.Value;
                long endAddress = (long)nud_to.Value;
                bool loadInMemory = cb_inMemory.Checked;
                var tokenSource = cancellationToken ?? throw new InvalidOperationException("尚未初始化取消權杖來源。");
                var worker = bruteforcer ?? throw new InvalidOperationException("尚未初始化金鑰搜尋工作物件。");
                bgTask = Task.Run(() => worker.Start(exePath, pckPath, startAddress, endAddress, threads, loadInMemory, tokenSource));
            }
            else
            {
                StopTask();
            }
        }

        void CreateProgressBars(int count)
        {
            foreach (Control c in tlp_progressTable.Controls)
            {
                c.Dispose();
            }
            tlp_progressTable.Controls.Clear();
            tlp_progressTable.ColumnStyles.Clear();
            tlp_progressTable.RowStyles.Clear();
            progressBars.Clear();

            if (count > Environment.ProcessorCount * 2)
            {
                return;
            }

            int bars_columns = Math.Min(count, 8);
            int bars_rows = (int)Math.Ceiling((double)count / bars_columns);
            tlp_progressTable.ColumnCount = bars_columns;
            tlp_progressTable.RowCount = bars_rows + 1;
            tlp_progressTable.Height = bars_rows * ProgressRowHeight;

            for (int i = 0; i < bars_columns; i++)
            {
                tlp_progressTable.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, (float)(1.0 / bars_columns)));
            }

            for (int i = 0; i < bars_rows; i++)
            {
                tlp_progressTable.RowStyles.Add(new RowStyle(SizeType.Absolute, ProgressRowHeight));
            }
            // dummy row
            tlp_progressTable.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

            for (int i = 0; i < count; i++)
            {
                var tmp = new ProgressBarEx()
                {
                    Dock = DockStyle.Fill,
                    Margin = new Padding(0),
                    Width = 1,
                    Maximum = Bruteforcer.ProgressMaximum,
                    Step = 1,
                    Style = ProgressBarStyle.Continuous,
                    ProgressColor = Bruteforcer.ProgressDefaultColor,
                };

                tlp_progressTable.Controls.Add(tmp);
                progressBars.Add(tmp);
            }

            tlp_output.PerformLayout();
        }

        void StopTask()
        {
            cancellationToken?.Cancel();
            bgTask?.Wait();

            bgTask?.Dispose();
            bgTask = null;
            cancellationToken?.Dispose();
            cancellationToken = null;
            bruteforcer = null;

            btn_start.Text = "開始搜尋金鑰";
        }

        void SafeCall(Action action)
        {
            if (InvokeRequired)
            {
                BeginInvoke(action);
            }
            else
            {
                action();
            }
        }

        void SetOutputText(string text)
        {
            SafeCall(() => tb_result.Text = text);
        }

        void DisablePCKLogs()
        {
            ProgressReporterBrute.DisableLogs = true;
        }

        void EnablePCKLogs()
        {
            ProgressReporterBrute.DisableLogs = false;
        }

        void ReportProgress(Bruteforcer.ReportData data)
        {
            SafeCall(() =>
            {
                l_estimatedTime.Text = $"預估時間：{(data.RemainingTime + data.ElapsedTime):hh\\:mm\\:ss}";
                l_remaningTime.Text = $"剩餘時間：{data.RemainingTime:hh\\:mm\\:ss}";
                l_elapsedTime.Text = $"已經過：{data.ElapsedTime:hh\\:mm\\:ss}";
                l_percents.Text = $"{data.ProgressPercent:F2}%";

                for (int idx = 0; idx < progressBars.Count; idx++)
                {
                    progressBars[idx].ProgressText = data.ThreadsData[idx].text;
                    progressBars[idx].Value = data.ThreadsData[idx].progress;
                    progressBars[idx].ProgressColor = data.ThreadsData[idx].color;
                }
            });
        }

        void FoundAlert(Bruteforcer.ResultData res)
        {
            SystemSounds.Beep.Play();
        }

        void Finished()
        {
            SafeCall(() =>
            {
                _ = FlashWindow(Handle, true);
                SetControlsEnabled(true);
                StopTask();
            });
        }

        private void BruteforcerMainForm_DragEnter(object sender, DragEventArgs e)
        {
            if (e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                string[]? files = (string[]?)e.Data.GetData(DataFormats.FileDrop);
                if (files is { Length: 1 } && File.Exists(files[0]))
                {
                    if (HasPckHeaderMarker(files[0]))
                    {
                        e.Effect = DragDropEffects.Move;
                        return;
                    }
                    if (HasPckFooterMarker(files[0]))
                    {
                        e.Effect = DragDropEffects.Link;
                        return;
                    }
                }
            }

            e.Effect = DragDropEffects.None;
        }

        private void BruteforcerMainForm_DragDrop(object sender, DragEventArgs e)
        {
            if (e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                string[]? files = (string[]?)e.Data.GetData(DataFormats.FileDrop);
                if (files != null && files.Length == 1)
                {
                    if (e.Effect == DragDropEffects.Move)
                    {
                        tb_pck.Text = files[0];
                        return;
                    }
                    else if (e.Effect == DragDropEffects.Link || e.Effect == DragDropEffects.Copy)
                    {
                        tb_exe.Text = files[0];
                        LoadExecutablePckInfoAsync();
                    }
                }
            }
        }
    }
}
