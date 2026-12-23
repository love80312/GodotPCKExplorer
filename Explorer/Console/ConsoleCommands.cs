#if CONSOLE_BUILD
using GodotPCKExplorer.Cmd;
using System.Diagnostics;
using System.Reflection;
#else
using GodotPCKExplorer.UI;
#endif

// ExitCode = 1: Exception
// ExitCode = 2: Error
// ExitCode = 3: Error Help
// ExitCode = 4: Error Failed Command

namespace GodotPCKExplorer.Cmd
{
    public static class ConsoleCommands
    {
        public static int? ExitCode { get; private set; } = null;
        static bool runWithArgs = false;
        private static readonly string[] encyptionTypes = ["both", "index", "files"];

        static Action<string>? _log = null;
        static Action<Exception>? _logEx = null;

        public static void InitLogs(Action<string> log, Action<Exception> logEx)
        {
            _log = log;
            _logEx = logEx;
        }

        public static bool RunCommand(params string[] args)
        {
            runWithArgs = false;
            ExitCode = null;

            // Skip exe path
            try
            {
                if (args.Length > 0)
                    if (args[0].StartsWith(AppDomain.CurrentDomain.BaseDirectory) || args[0].StartsWith(AppDomain.CurrentDomain.FriendlyName))
                        args = args.Skip(1).ToArray();
            }
            catch (Exception ex)
            {
                Log(ex);
            }

            var help = () => { Log("請指定要執行的動作。"); HelpCommand(); };

            if (args.Length > 0)
            {
                IterateCommands(
#if CONSOLE_BUILD
                 () => { if (args[0] == "-i") InfoPCKCommand(args, false); },
                 () => { if (args[0] == "-l") InfoPCKCommand(args, true); },
                 () => { if (args[0] == "-e") ExtractPCKCommand(args); },
                 () => { if (args[0] == "-es") ExtractSkipExistingPCKCommand(args); },
                 () => { if (args[0] == "-p") PackPCKCommand(args, false, false); },
                 () => { if (args[0] == "-pe") PackPCKCommand(args, false, true); },
                 () => { if (args[0] == "-pc") PackPCKCommand(args, true, false); },
                 () => { if (args[0] == "-pce") PackPCKCommand(args, true, true); },
                 () => { if (args[0] == "-m") MergePCKCommand(args); },
                 () => { if (args[0] == "-r") RipPCKCommand(args); },
                 () => { if (args[0] == "-s") SplitPCKCommand(args); },
                 () => { if (args[0] == "-c") ChangeVersionPCKCommand(args); },
#endif
                 () => { if (args[0] == "-h" || args[0] == "/?" || args[0] == "--help") HelpCommand(); },
#if CONSOLE_BUILD
                 () => { if (args[0] == "-o") OpenPCKCommand(args); },
#else
                 () => { if (args[0] == "-o" || args.Length == 1) OpenPCKCommand(args); },
#endif
                 () => { help(); }
                 );
            }
#if CONSOLE_BUILD
            else
            {
                help();
            }
#endif

            if (!ExitCode.HasValue)
                SetResult(runWithArgs);

            return runWithArgs;
        }

        static void LogHelpText()
        {
            string helpText = @"Godot 可以將 .pck 檔案嵌入其他檔案。
因此，Godot PCK Explorer 不僅能開啟 .pck，也能開啟含有內嵌 PCK 的檔案。

路徑或其他含空格的引數必須用雙引號括住，例如：""some path""
版本中的 PACK_VERSION 對應如下：
	1：Godot 3（可能也包含更早版本）
	2：Godot 4.0–4.4
	3：Godot 4.5 以上（Format 3）
	4：Godot 4.7 以上（Format 4；Sparse Bundle 使用此格式）
加密功能支援 Godot 4 PCK 的加密索引與單檔解密。
Godot 4.7 Sparse Bundle 可從 .sparsepck、Android APK/AAB 開啟及擷取；目前不支援輸出 Sparse Bundle。

{} 表示選用引數

有效指令範例：
";
#if !CONSOLE_BUILD
            if (Environment.OSVersion.Platform == PlatformID.Win32NT)
            {
                helpText += @"-o	使用圖形介面開啟 PCK
	-o [PCK 檔案路徑] {[加密金鑰]}
	-o C:/Game.exe
	-o C:/Game.pck

";
            }
#endif

#if CONSOLE_BUILD
            helpText += @"-i	顯示封裝檔資訊
	-i [PCK 檔案路徑]
	-i C:/Game.exe
	-i C:/Game.pck

-l	顯示封裝檔資訊及檔案清單
	-l [PCK 檔案路徑] {[加密金鑰]}
	-l C:/Game.exe
	-l C:/Game.pck

-e	將封裝內容解壓至資料夾，並自動覆寫既有檔案
	可用 ""skip"" 或 ""encrypted"" 代替金鑰，分別代表略過加密檔案或不解密直接匯出
	-e [PCK 檔案路徑] [輸出資料夾路徑] {[加密金鑰]}
	-e C:/Game.exe ""C:/Path with Spaces""
	-e C:/Game.pck Output_dir 7FDBF68B69B838194A6F1055395225BBA3F1C5689D08D71DCD620A7068F61CBA
	-e C:/Game.pck Output_dir skip
	-e C:/Game.pck Output_dir encrypted

-es	與 -e 相同，但略過已存在的檔案

-p	將資料夾內容封裝成 .pck 檔案
	版本格式：PACK_VERSION.GODOT_MINOR._MAJOR._PATCH
	-p [資料夾] [輸出 PCK 檔案] [版本] {[路徑前綴]} {[加密金鑰]} {[加密範圍：both|index|files]}
	-p ""C:/Directory with files"" C:/Game_New.pck 1.3.2.0
	-p ""C:/Directory with files"" C:/Game_New.pck 2.4.0.1 ""some/prefix/dir/""
	-p ""C:/Directory with files"" C:/Game_New.pck 3.4.5.1 """" 7FDBF68B69B838194A6F1055395225BBA3F1C5689D08D71DCD620A7068F61CBA files

-pe	嵌入式封裝：功能與 -p 相同，但會將 .pck 嵌入目標檔案
	-pe [資料夾] [目標執行檔] [版本] {[路徑前綴]} {[加密金鑰]} {[加密範圍：both|index|files]}
	-pe ""C:/Directory with files"" C:/Game.exe 1.3.2.0 ""mod_folder/""

-pc	將來源 .pck 的內容複製到新 PCK，再套用資料夾中的修補檔案；其餘行為與 -p 類似
	加密及路徑前綴只會套用至資料夾中的檔案
	-pc [來源 PCK] [資料夾] [輸出 PCK] [版本] {[路徑前綴]} {[加密金鑰]} {[加密範圍：both|index|files]}
	-pc C:/Game.pck ""C:/Directory with modified files"" C:/Game_New.pck 2.4.3.0 ""some/prefix/dir/""

-pce	與 -pc 相同，但會將新 PCK 嵌入目標檔案
	-pce [來源 PCK] [資料夾] [目標執行檔] [版本] {[路徑前綴]} {[加密金鑰]} {[加密範圍：both|index|files]}
	-pce C:/Game.pck ""C:/Directory with files"" C:/Game.exe 2.4.3.0 ""mod_folder/""

-m	將 PCK 合併至目標檔案，例如將一個檔案中的 .pck 複製至另一個檔案
	-m [來源 PCK 或含內嵌 PCK 的檔案] [合併目標檔案]
	-m C:/Game.pck C:/Game.exe
	-m C:/GameEmbedded.exe C:/Game.exe

-r	從檔案擷取 .pck
	若未指定輸出檔案，會直接從原始檔案移除內嵌 PCK
	若有指定輸出檔案，則會擷取 PCK，且不修改原始檔案
	-r [檔案路徑] {[輸出 PCK 檔案]}
	-r C:/Game.exe C:/Game.pck
	-r C:/Game.exe

-s	將含內嵌 PCK 的檔案分割成兩個獨立檔案
	-s [檔案路徑] {[新檔案路徑（也會用於命名 PCK）]}
	-s C:/Game.exe ""C:/Out Folder/NewGameSplitted.exe""
	-s C:/Game.exe

-c	變更 .pck 的版本資訊
	-c [PCK 檔案路徑] [新版本]
	-c C:/Game.pck 1.3.4.1
	-c C:/Game.exe 2.4.0.2
";
#endif

            Log("\n" + helpText);
        }

        static void IterateCommands(params Action[] commands)
        {
            foreach (var cmd in commands)
            {
                cmd();
                if (runWithArgs)
                    return;
            }
        }

        static void HelpCommand()
        {
            runWithArgs = true;

            Log("說明：");
            LogHelpText();
            return;

        }

        static void LogErr(string err)
        {
#if CONSOLE_BUILD
            ExitCode = 2;
#endif
            Log(err);
        }

        static void LogErrHelp(string err)
        {
#if CONSOLE_BUILD
            ExitCode = 3;
#endif
            Log(err);
            LogErrHelpSeparator();
            LogHelpText();
        }

        static void LogErrHelpSeparator()
        {
            Log("");
            Log("-------------------------------------------------------------");
            Log("");
        }

        static void Log(string txt)
        {
            _log?.Invoke(txt);
        }

        static void Log(Exception ex)
        {
#if CONSOLE_BUILD
            ExitCode = 1;
#endif
            _logEx?.Invoke(ex);
        }

        static void SetResult(bool res)
        {
#if CONSOLE_BUILD
            ExitCode = res ? 0 : 4;
#endif
        }

        static bool ValidateEncryptionKey(string key)
        {
            if (!PCKUtils.HexStringValidate(key, 256 / 8))
            {
                LogErr("提供的加密金鑰格式不正確！");
                return false;
            }
            return true;
        }

#if CONSOLE_BUILD
        static void InfoPCKCommand(string[] args, bool list_files)
        {
            runWithArgs = true;

            string filePath;
            string? encKey = null;

            try
            {
                if (args.Length >= 2 && args.Length <= 3)
                {
                    filePath = Path.GetFullPath(args[1]);

                    if (args.Length == 3)
                    {
                        encKey = args[2];

                        if (!ValidateEncryptionKey(encKey))
                            return;
                    }
                }
                else
                {
                    LogErrHelp("未指定檔案路徑，或引數數量不正確！");
                    return;
                }
            }
            catch (Exception ex)
            {
                Log(ex);
                return;
            }

            var res = PCKActions.PrintInfo(filePath, list_files, encKey);
            SetResult(res);
        }

        static void ExtractPCKCommand(string[] args, bool overwriteExisting = true)
        {
            runWithArgs = true;

            string filePath;
            string dirPath;
            string? encKey = null;
            PCKExtractNoEncryptionKeyMode noKeyMode = PCKExtractNoEncryptionKeyMode.Cancel;

            try
            {
                if (args.Length >= 3 && args.Length <= 4)
                {
                    filePath = Path.GetFullPath(args[1]);
                    dirPath = Path.GetFullPath(args[2]);

                    if (args.Length > 3)
                    {
                        encKey = args[3];

                        if (encKey == "skip" || encKey == "encrypted")
                        {
                            if (encKey == "skip")
                            {
                                noKeyMode = PCKExtractNoEncryptionKeyMode.Skip;
                            }
                            else
                            {
                                noKeyMode = PCKExtractNoEncryptionKeyMode.AsIs;
                            }
                            encKey = null;
                        }
                        else
                        {
                            if (!ValidateEncryptionKey(encKey))
                                return;
                        }
                    }
                }
                else
                {
                    LogErrHelp($"引數數量不正確！預期為 3 或 4 個，實際收到 {args.Length} 個。");
                    return;
                }
            }
            catch (Exception ex)
            {
                Log(ex);
                return;
            }

            var res = PCKActions.Extract(filePath, dirPath, overwriteExisting, encKey: encKey, noKeyMode: noKeyMode);
            SetResult(res);
        }

        static void ExtractSkipExistingPCKCommand(string[] args)
        {
            ExtractPCKCommand(args, false);
        }

        static void PackPCKCommand(string[] args, bool patch, bool embed)
        {
            runWithArgs = true;

            string patchPck = "";
            string dirPath;
            string filePath;
            string strVer;
            string prefix = "";
            string? encKey = null;
            string encType = "both";

            try
            {
                int min_args = patch ? 5 : 4;
                int max_args = patch ? 8 : 7;

                if (args.Length >= min_args && args.Length <= max_args)
                {
                    int idx = 1;

                    if (patch)
                        patchPck = Path.GetFullPath(args[idx++]);

                    dirPath = Path.GetFullPath(args[idx++]);
                    filePath = Path.GetFullPath(args[idx++]);
                    strVer = args[idx++];

                    if (args.Length > idx)
                    {
                        prefix = args[idx++];

                        if (args.Length > idx)
                        {
                            encKey = args[idx++];

                            if (!ValidateEncryptionKey(encKey))
                                return;

                            if (args.Length > idx)
                            {
                                encType = args[idx++];

                                if (!encyptionTypes.Contains(encType))
                                {
                                    LogErr($"加密範圍「{encType}」無效，只能使用「both」、「index」或「files」。");
                                    return;
                                }
                            }
                        }
                    }
                }
                else
                {
                    LogErrHelp($"引數數量不正確！預期為 {min_args} 到 {max_args} 個，實際收到 {args.Length} 個。");
                    return;
                }
            }
            catch (Exception ex)
            {
                Log(ex);
                return;
            }

            var encIndex = false;
            var encFiles = false;

            if (encKey != null)
            {
                switch (encType)
                {
                    case "both":
                        encIndex = true;
                        encFiles = true;
                        break;
                    case "index":
                        encIndex = true;
                        break;
                    case "files":
                        encFiles = true;
                        break;
                }
            }

            var res = PCKActions.Pack(dirPath, filePath, strVer, pckToPatch: patchPck, packPathPrefix: prefix, alignment: 16, embed: embed, encKey: encKey, encIndex: encIndex, encFiles: encFiles);
            SetResult(res);
        }

        static void RipPCKCommand(string[] args)
        {
            runWithArgs = true;

            string exeFile;
            string? outFile = null;

            try
            {
                int idx = 1;
                if (args.Length > idx)
                {
                    exeFile = Path.GetFullPath(args[idx++]);
                    if (args.Length > idx)
                    {
                        outFile = Path.GetFullPath(args[idx++]);

                        if (args.Length > idx)
                        {
                            LogErrHelp($"引數數量不正確！預期為 2 或 3 個，實際收到 {args.Length} 個。");
                            return;
                        }
                    }
                }
                else
                {
                    LogErrHelp($"未指定檔案或資料夾路徑！");
                    return;
                }
            }
            catch (Exception ex)
            {
                Log(ex);
                return;
            }

            var res = PCKActions.Rip(exeFile, outFile);
            SetResult(res);
        }

        static void MergePCKCommand(string[] args)
        {
            runWithArgs = true;

            string pckFile;
            string exeFile;

            try
            {
                if (args.Length == 3)
                {
                    pckFile = Path.GetFullPath(args[1]);
                    exeFile = Path.GetFullPath(args[2]);
                }
                else
                {
                    LogErrHelp($"引數數量不正確！預期為 3 個，實際收到 {args.Length} 個。");
                    return;
                }
            }
            catch (Exception ex)
            {
                Log(ex);
                return;
            }

            var res = PCKActions.Merge(pckFile, exeFile);
            SetResult(res);
        }

        static void SplitPCKCommand(string[] args)
        {
            runWithArgs = true;

            string exeFile;
            string? pairName = null;
            try
            {
                if (args.Length >= 2)
                {
                    exeFile = Path.GetFullPath(args[1]);

                    if (args.Length == 3)
                        pairName = Path.GetFullPath(args[2]);

                    if (args.Length > 3)
                    {
                        LogErrHelp($"引數數量不正確！預期為 2 或 3 個，實際收到 {args.Length} 個。");
                        return;
                    }
                }
                else
                {
                    LogErrHelp($"未指定檔案路徑。");
                    return;
                }
            }
            catch (Exception ex)
            {
                Log(ex);
                return;
            }

            var res = PCKActions.Split(exeFile, pairName);
            SetResult(res);
        }

        static void ChangeVersionPCKCommand(string[] args)
        {
            runWithArgs = true;

            string pckFile;
            string strVer;

            try
            {
                if (args.Length == 3)
                {
                    pckFile = Path.GetFullPath(args[1].Replace("\"", ""));
                    strVer = args[2];
                }
                else
                {
                    LogErrHelp($"引數數量不正確！預期為 3 個，實際收到 {args.Length} 個。");
                    return;
                }
            }
            catch (Exception ex)
            {
                Log(ex);
                return;
            }

            var res = PCKActions.ChangeVersion(pckFile, strVer);
            SetResult(res);
        }
#endif

        static void OpenPCKCommand(string[] args)
        {
            string? path = null;
            string? encKey = null;

            try
            {
                if (args.Length >= 2)
                {
                    path = Path.GetFullPath(args[1]);

                    if (args.Length == 3)
                    {
                        encKey = args[2];

                        if (!ValidateEncryptionKey(encKey))
                            return;
                    }
                }
            }
            catch (Exception ex)
            {
                Log(ex);
                return;
            }

            if (path == null)
            {
                try
                {
                    if (args.Length == 1)
                    {
                        path = Path.GetFullPath(args[0]);
                    }
                }
                catch (Exception ex)
                {
                    Log(ex);
                    return;
                }
            }

            if (path != null)
            {
                if (File.Exists(path))
                {
#if CONSOLE_BUILD
                    runWithArgs = true;
                    if (Environment.OSVersion.Platform == PlatformID.Win32NT)
                    {
                        var exe_path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, AppDomain.CurrentDomain.FriendlyName.Split('.')[0]);
                        try
                        {
                            // !! Sync with UI !!
                            var proc = Process.Start(exe_path + ".UI.exe", $"-o \"{path}\" {encKey ?? ""}");
                            //proc.WaitForExit();
                            //ExitCode = proc.ExitCode;

                            SetResult(true);
                            return;
                        }
                        catch (Exception ex)
                        {
                            Log(ex);
                            return;
                        }
                    }
                    else
                    {
                        ExitCode = 1;
                        throw new NotImplementedException("圖形介面目前僅支援 Windows。");
                    }
#else
                    runWithArgs = false;
                    // force enable
                    Program.EnableMessageBoxes();
                    // !! Sync with console !!
                    Program.OpenMainForm(path, encKey);
                    runWithArgs = true;
                    return;
#endif
                }
                else
                {
                    LogErr($"指定的檔案不存在：'{path}'");
                }
            }
            else
            {
                LogErr($"未指定路徑。");
            }
        }
    }
}
