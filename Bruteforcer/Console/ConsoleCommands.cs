// ExitCode = 1: Exception
// ExitCode = 2: Error
// ExitCode = 3: Error Help
// ExitCode = 4: Error Failed Command

namespace PCKBruteforcer.Cmd
{
    public static class ConsoleCommands
    {
        static bool runWithArgs = false;

        public static bool RunCommand(string[] args)
        {
            runWithArgs = false;

            // Skip exe path
            try
            {
                if (args.Length > 0 && Path.GetFullPath(args[0]) == Path.GetFullPath(AppContext.BaseDirectory))
                    args = args.Skip(1).ToArray();
            }
            catch (Exception ex)
            {
                LogEx(ex);
            }

            var help = () => { Program.Log("請指定要執行的動作。"); HelpCommand(); };

            if (args.Length > 0)
                IterateCommands(
                    () => { if (args[0] == "-h" || args[0] == "/?" || args[0] == "--help") HelpCommand(); },
                    () => { if (args[0] == "-b") BruteforceCommand(args); },
                    help);
            else
                help();

            return runWithArgs;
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
            Program.Log("說明：");
            Program.LogHelp();
        }

        static void LogErr(string err)
        {
            Program.ExitCode = 2;
            Program.Log(err);
        }

        static void LogErrHelp(string err)
        {
            Program.ExitCode = 3;
            Program.Log(err);
            Program.LogHelp();
        }

        static void LogEx(Exception ex)
        {
            Program.ExitCode = 1;
            Program.Log(ex);
        }

        static void SetResult(bool res)
        {
            Program.ExitCode = res ? 0 : 4;
        }

        static bool TryParseInMemory(string text, out bool value)
        {
            switch (text.Trim().ToLowerInvariant())
            {
                case "y":
                case "yes":
                case "true":
                    value = true;
                    return true;
                case "n":
                case "no":
                case "false":
                    value = false;
                    return true;
                default:
                    value = false;
                    return false;
            }
        }

        static void BruteforceCommand(string[] args)
        {
            runWithArgs = true;
            string exePath;
            string pckPath;
            long startAdr = -1;
            long endAdr = -1;
            int threads = -1;
            bool inMem = true;

            // -b + exe + pck + up to four optional values.
            if (args.Length < 3 || args.Length > 7)
            {
                LogErrHelp($"引數數量不正確！預期為 3 到 7 個（包含 -b），實際收到 {args.Length} 個。");
                return;
            }

            try
            {
                exePath = Path.GetFullPath(args[1]);
                pckPath = Path.GetFullPath(args[2]);

                if (args.Length > 3 && !long.TryParse(args[3], out startAdr))
                    throw new FormatException("起始位址必須是有效的整數。");
                if (args.Length > 4 && !long.TryParse(args[4], out endAdr))
                    throw new FormatException("結束位址必須是有效的整數。");
                if (args.Length > 5 && !int.TryParse(args[5], out threads))
                    throw new FormatException("執行緒數量必須是有效的整數。");
                if (args.Length > 6 && !TryParseInMemory(args[6], out inMem))
                    throw new FormatException("記憶體參數只接受 y、yes、true、n、no 或 false。");
            }
            catch (Exception ex)
            {
                LogEx(ex);
                return;
            }

            SetResult(Program.StartBruteforce(exePath, pckPath, startAdr, endAdr, threads, inMem));
        }
    }
}
