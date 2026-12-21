using GodotPCKExplorer;
using GodotPCKExplorer.GlobalShared;
using System.Globalization;

namespace PCKBruteforcer.Cmd
{
    internal class Program
    {
        internal static int? ExitCode;
        static readonly Logger logger;
        internal static object lock_obj = new();

        [STAThread]
        static int Main(string[] args)
        {
            PCKActions.Init(new ProgressReporterBrute());

            ConsoleCommands.RunCommand(args);
            logger.Dispose();

            if (ExitCode.HasValue)
            {
                return ExitCode.Value;
            }
            return 0;
        }

        static Program()
        {
            // InvariantCulture for console and UI
            Thread.CurrentThread.CurrentCulture = CultureInfo.InvariantCulture;
            Thread.CurrentThread.CurrentUICulture = CultureInfo.GetCultureInfo("zh-TW");

            if (!Directory.Exists(GlobalConstants.AppDataPath))
                Directory.CreateDirectory(GlobalConstants.AppDataPath);

            logger = new Logger("log_bfc.txt");
        }

        public static void Cleanup()
        {
            logger.Dispose();
        }

        public static void Log(string txt)
        {
            logger.Write(txt);
        }

        public static void Log(Exception ex)
        {
            logger.Write(ex);
        }

        public static void LogHelp()
        {
            Log("\n" + HelpText);
        }

        static readonly string HelpText = @"PCK 金鑰搜尋器可用來搜尋隱藏在 Godot 執行檔中的加密金鑰。
本程式不保證一定能找到金鑰，因為遊戲開發者可能使用自訂版 Godot，並以不同方式隱藏金鑰。
目前只驗證 Godot 4 的 PCK 加密格式。

路徑或其他含空格的引數必須用雙引號括住，例如：""some path""

{} 表示選用引數

有效指令範例：
-b	開始搜尋金鑰
	-b [遊戲執行檔路徑] [PCK 路徑] {起始位元組，-1 表示自動} {結束位元組，-1 表示自動} {執行緒數，-1 表示自動} {是否將加密資料載入記憶體}
	-b C:/Game.exe C:/Game.pck
	-b C:/Game.exe C:/Game.pck 50535488 57535488 4 false
";

        public static bool StartBruteforce(string exe, string pck, long startAdr = -1, long endAdr = -1, int threadsCount = -1, bool inMemory = true)
        {
            FileInfo exeInfo = new FileInfo(exe);
            if (startAdr == -1)
            {
                startAdr = 0;
            }

            if (endAdr == -1)
            {
                endAdr = exeInfo.Length;
            }

            if (threadsCount == -1)
            {
                threadsCount = Math.Max(Environment.ProcessorCount - 1, 1);
            }

            var cancellationToken = new CancellationTokenSource();
            var resultData = new Bruteforcer.ResultData();

            var bruteforcer = new Bruteforcer(
                    disablePCKLogs_cb: () => ProgressReporterBrute.DisableLogs = true,
                    enablePCKLogs_cb: () => ProgressReporterBrute.DisableLogs = false,
                    setOutputText_cb: (t) => { if (!ProgressReporterBrute.DisableLogs) Log(t); },
                    log_cb: (t) => Log(t),
                    logException_cb: (ex) => Log(ex),
                    reportProgress_cb: (d) => Log($"{d.ProgressPercent:F2}%，預估總計：{(d.RemainingTime + d.ElapsedTime):hh\\:mm\\:ss}，剩餘：{d.RemainingTime:hh\\:mm\\:ss}，已耗時：{d.ElapsedTime:hh\\:mm\\:ss}"),
                    foundAlert_cb: (res) => { ProgressReporterBrute.DisableLogs = true; ExitCode = 0; resultData = res; },
                    finished_cb: null
                    )
            {
                ReportUpdateInterval = 1,
            };

            bruteforcer.Start(exe, pck, startAdr, endAdr, threadsCount, inMemory, cancellationToken);

            ProgressReporterBrute.DisableLogs = false;
            Log("執行完成。");

            if (resultData.found)
            {
                Log($"找到加密金鑰：{resultData.key}");
            }
            else
            {
                Log("找不到加密金鑰。");
            }

            return true;
        }
    }
}
