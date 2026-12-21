using GodotPCKExplorer.Cmd;
using GodotPCKExplorer.GlobalShared;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace GodotPCKExplorer.UI
{
    internal static class Program
    {
        static bool CMDMode = true;
        static ExplorerMainForm? mainForm = null;
        static BackgroundProgress? progressBar = null;

        static readonly Logger logger;
        static bool IsConsoleVisible = false;

        static int prev_progress_percent = 0;
        static DateTime prev_progress_time = DateTime.UtcNow;

        // https://stackoverflow.com/a/3571628/8980874
        [DllImport("kernel32.dll")]
        static extern IntPtr GetConsoleWindow();
        [DllImport("user32.dll")]
        static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("kernel32.dll")]
        public static extern bool AllocConsole();
        [DllImport("kernel32.dll")]
        public static extern bool FreeConsole();

        const int SW_HIDE = 0;
        const int SW_SHOW = 5;

        static bool IsStylesInited = false;
        static bool IsCleanupDone = false;

        /// <summary>
        /// The main entry point for the application.
        /// </summary>
        [STAThread]
        static void Main(string[] args)
        {
            Init();
            // Cleaning up on exit if closed by closing console window
            AppDomain.CurrentDomain.ProcessExit += (s, e) => Cleanup();
            ConsoleCommands.InitLogs(Log, Log);

            if (!ConsoleCommands.RunCommand(args))
            {
                CMDMode = false;

                mainForm = new ExplorerMainForm();
                Application.Run(mainForm);
            }

            Cleanup();
            return;
        }

        static Program()
        {
            if (!Directory.Exists(GlobalConstants.AppDataPath))
                Directory.CreateDirectory(GlobalConstants.AppDataPath);

            AllocConsole();
            ShowWindow(GetConsoleWindow(), SW_HIDE);

            logger = new Logger("log.txt");
        }

        public static void Init()
        {
            if (!Directory.Exists(GlobalConstants.AppDataPath))
                Directory.CreateDirectory(GlobalConstants.AppDataPath);

            GUIConfig.Load();

            if (GUIConfig.Instance.MainFormShowConsole)
                ShowConsole();
            else
                HideConsole();

            // InvariantCulture for console and UI
            Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
            Thread.CurrentThread.CurrentUICulture = CultureInfo.GetCultureInfo("zh-TW");

            Application.EnableVisualStyles();

            if (!IsStylesInited)
            {
                Application.SetCompatibleTextRenderingDefault(false);
                IsStylesInited = true;
            }

            PCKActions.Init(new ProgressReporterUI());

            CMDMode = true;
            Log("");
        }

        public static void Cleanup()
        {
            if (IsCleanupDone)
                return;

            IsCleanupDone = true;
            logger.Dispose();

            if (mainForm != null && !mainForm.IsDisposed)
                mainForm.Dispose();
            mainForm = null;

            FreeConsole();
        }

        #region Logs
        public static void LogProgress(string operation, string txt)
        {
            logger.Write($"[進度] {operation}：{txt}");
        }

        public static void LogProgress(string operation, int number, string? customPrefix = null)
        {
            if (((DateTime.UtcNow - prev_progress_time).TotalSeconds > 1) || (prev_progress_percent != number && Math.Abs(number - prev_progress_percent) >= 5))
            {
                if (customPrefix != null)
                    LogProgress(operation, $"{number}");
                else
                    LogProgress(operation, $"{Math.Max(Math.Min(number, 100), 0)}%");

                prev_progress_percent = number;
                prev_progress_time = DateTime.UtcNow;

                if (progressBar != null && progressBar.Created)
                {
                    var currentProgress = progressBar;
                    if (currentProgress != null && !currentProgress.IsDisposed && currentProgress.IsHandleCreated)
                    {
                        try
                        {
                            if (currentProgress.InvokeRequired)
                            {
                                currentProgress.BeginInvoke(new Action(() =>
                                {
                                    if (!currentProgress.IsDisposed)
                                        currentProgress.ReportProgress(operation, number, customPrefix);
                                }));
                            }
                            else
                            {
                                currentProgress.ReportProgress(operation, number, customPrefix);
                            }
                        }
                        catch (ObjectDisposedException)
                        {
                            // Ignore callbacks queued after the progress window was disposed.
                        }
                        catch (InvalidOperationException)
                        {
                            // The progress window may be closing while a worker reports progress.
                        }
                    }
                }
            }
        }

        public static void Log(string txt)
        {
            logger.Write(txt);
        }

        public static void Log(Exception ex)
        {
            logger.Write(ex);
        }

        public static DialogResult ShowMessage(string text, string title, MessageType messageType = MessageType.None, MessageBoxButtons boxButtons = MessageBoxButtons.OK, DialogResult defaultRes = DialogResult.OK)
        {
            Log($"[MSG {messageType}] \"{title}\": {text}");

            if (!CMDMode)
            {
                // Worker-thread errors must be shown on the UI thread. Invoke is safe here
                // because BackgroundProgress no longer blocks its UI thread with Thread.Join.
                Control? uiControl = progressBar != null && !progressBar.IsDisposed && progressBar.IsHandleCreated
                    ? progressBar
                    : mainForm != null && !mainForm.IsDisposed && mainForm.IsHandleCreated
                        ? mainForm
                        : null;

                if (uiControl != null && uiControl.InvokeRequired)
                {
                    try
                    {
                        return (DialogResult)uiControl.Invoke(new Func<DialogResult>(() =>
                            ShowMessage(text, title, messageType, boxButtons, defaultRes)));
                    }
                    catch (ObjectDisposedException)
                    {
                        Log($"[MSG {messageType}] \"{title}\": UI 已釋放，略過對話方塊。");
                        return defaultRes;
                    }
                    catch (InvalidOperationException)
                    {
                        Log($"[MSG {messageType}] \"{title}\": UI 已關閉，略過對話方塊。");
                        return defaultRes;
                    }
                }

                MessageBoxIcon icon = MessageBoxIcon.None;
                switch (messageType)
                {
                    case MessageType.Info:
                        icon = MessageBoxIcon.Information;
                        break;
                    case MessageType.Error:
                        icon = MessageBoxIcon.Error;
                        break;
                    case MessageType.Warning:
                        icon = MessageBoxIcon.Warning;
                        break;
                }

#if DEV_ENABLED
                System.Diagnostics.Debugger.Break();
#endif
                var res = MessageBox.Show(text, title, boxButtons, icon);
                Log($"[MSG {messageType}] \"{title}\": Result = '{res}'");
                return res;
            }

#if DEV_ENABLED
            System.Diagnostics.Debugger.Break();
#endif
            Log($"[MSG {messageType}] \"{title}\": Skipped message box with result = '{defaultRes}'");
            return defaultRes;
        }

        public static DialogResult ShowMessage(Exception ex, MessageType messageType = MessageType.None, MessageBoxButtons boxButtons = MessageBoxButtons.OK)
        {
            var res = ShowMessage(ex.Message, ex.GetType().Name, messageType, boxButtons);
            Log(ex);
            return res;
        }

        #endregion

        public static void EnableMessageBoxes()
        {
            CMDMode = false;
        }

        public static void DisableMessageBoxes()
        {
            CMDMode = true;
        }

        public static bool IsMessageBoxesEnabled()
        {
            return !CMDMode;
        }

        public static void ShowConsole()
        {
            ShowWindow(GetConsoleWindow(), SW_SHOW);

            logger.DuplicateToConsole = true;
            if (!IsConsoleVisible)
                Log("已顯示主控台，後續記錄也會同步顯示於主控台。");
            IsConsoleVisible = true;
        }

        public static void HideConsole()
        {
            ShowWindow(GetConsoleWindow(), SW_HIDE);

            if (IsConsoleVisible)
                Log("已隱藏主控台，後續記錄只會寫入記錄檔。");
            logger.DuplicateToConsole = false;
            IsConsoleVisible = false;
        }

        public static void DoTaskWithProgressBar(Action<CancellationToken> work, Form? parentForm = null, [CallerFilePath] string _file = "", [CallerMemberName] string _func = "", [CallerLineNumber] int _line = 0)
        {
            void action(CancellationToken ct)
            {
                if (Thread.CurrentThread.Name == null)
                    Thread.CurrentThread.Name = $"{Path.GetFileName(_file)}::{_func}::{_line}";

                // Do work
                try
                {
                    work(ct);
                }
                catch (Exception ex)
                {
                    ShowMessage(ex, MessageType.Error);
                }
            }

            progressBar = new BackgroundProgress(action);
            if (parentForm != null)
            {
                progressBar.ShowDialog(parentForm);
            }
            else
            {
                progressBar.ShowDialog();
            }

            progressBar?.Dispose();
            progressBar = null;
        }

        public static void OpenMainForm(string path, string? encKey = null)
        {
            if (mainForm == null)
            {
                mainForm = new ExplorerMainForm(path, encKey);
                Application.Run(mainForm);
            }
            else
            {
                mainForm.OpenFile(path, encKey);
            }
        }

        public static void CloseMainForm()
        {
            mainForm?.CloseFile();
        }
    }
}