using System.Diagnostics;
using System.Text;

namespace Tests
{
    internal class RunGodotWithOutput : IDisposable
    {
        const int MaxCapturedOutputChars = 16 * 1024;

        readonly Process process;
        readonly Timer timer;
        readonly string fileName;
        readonly string pwd;
        readonly string uid;
        readonly string uid_file;
        readonly bool captureOutput;
        readonly object outputLock = new();
        readonly StringBuilder standardOutput = new();
        readonly StringBuilder standardError = new();

        public RunGodotWithOutput(string name, string godot_args, string user_args, int closeDelay)
        {
            byte[] bytes = new byte[16];
            Random.Shared.NextBytes(bytes);
            fileName = name;
            uid = Convert.ToHexString(bytes).Replace("-", "");
            pwd = Path.GetDirectoryName(name) ?? "";
            uid_file = Path.Combine(pwd, uid);
            var args = $"{godot_args} -- --test_result_file {uid} {user_args}";

            TUtils.FixPermissions(name);
            bool useMesaSoftwareOpenGL = DeployMesaSoftwareOpenGL(pwd, godot_args);
            captureOutput = useMesaSoftwareOpenGL;

            var startInfo = new ProcessStartInfo()
            {
                FileName = name,
                Arguments = args,
                WorkingDirectory = pwd,
                UseShellExecute = !captureOutput,
                CreateNoWindow = true,
                RedirectStandardOutput = captureOutput,
                RedirectStandardError = captureOutput
            };

            if (useMesaSoftwareOpenGL)
                startInfo.Environment["GALLIUM_DRIVER"] = "llvmpipe";

            process = new Process
            {
                StartInfo = startInfo
            };
            if (captureOutput)
            {
                process.OutputDataReceived += (_, e) => AppendOutput(standardOutput, e.Data);
                process.ErrorDataReceived += (_, e) => AppendOutput(standardError, e.Data);
            }

            Console.WriteLine($"Running {name} with [{args}]");
            process.Start();
            if (captureOutput)
            {
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
            }

            timer = new Timer((s) =>
            {
                if (!process.HasExited)
                    Kill();
            }, null, closeDelay, -1);
        }

        public RunGodotWithOutput(string name, string godot_args = "", string user_args = "") : this(name, godot_args, user_args, 60 * 1000) { }

        static bool DeployMesaSoftwareOpenGL(string applicationDirectory, string godotArgs)
        {
            if (!OperatingSystem.IsWindows() || !godotArgs.Contains("--no-window", StringComparison.Ordinal))
                return false;

            string? mesaDirectory = Environment.GetEnvironmentVariable("GODOT3_MESA_GL_DIR");
            if (string.IsNullOrWhiteSpace(mesaDirectory))
                return false;

            mesaDirectory = Path.GetFullPath(mesaDirectory);
            if (!Directory.Exists(mesaDirectory))
                throw new DirectoryNotFoundException($"Mesa3D runtime directory does not exist: {mesaDirectory}");

            string[] requiredFiles = ["opengl32.dll", "libgallium_wgl.dll"];
            foreach (string file in requiredFiles)
            {
                string source = Path.Combine(mesaDirectory, file);
                if (!File.Exists(source))
                    throw new FileNotFoundException($"Required Mesa3D OpenGL runtime file was not found: {source}", source);
            }

            foreach (string file in requiredFiles)
            {
                string source = Path.Combine(mesaDirectory, file);
                string destination = Path.Combine(applicationDirectory, file);

                if (!Path.GetFullPath(source).Equals(Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
                    File.Copy(source, destination, true);
            }

            Console.WriteLine($"Using Mesa3D llvmpipe software OpenGL for Godot 3: {mesaDirectory}");
            return true;
        }

        void AppendOutput(StringBuilder target, string? line)
        {
            if (line is null)
                return;

            lock (outputLock)
            {
                int remaining = MaxCapturedOutputChars - target.Length;
                if (remaining <= 0)
                    return;

                target.AppendLine(line.Length > remaining ? line[..remaining] : line);
            }
        }

        string GetCapturedOutput(StringBuilder source)
        {
            lock (outputLock)
                return source.ToString();
        }

        void WriteFailureDiagnostics()
        {
            Console.WriteLine($"[Godot process] Exit code: {process.ExitCode}");
            Console.WriteLine($"[Godot process] Result marker: {uid_file}");

            string output = GetCapturedOutput(standardOutput);
            if (!string.IsNullOrWhiteSpace(output))
                Console.WriteLine($"[Godot stdout]\n{output}");

            string error = GetCapturedOutput(standardError);
            if (!string.IsNullOrWhiteSpace(error))
                Console.WriteLine($"[Godot stderr]\n{error}");
        }

        void Kill()
        {
            if (!OperatingSystem.IsWindows())
            {
                var p = Process.Start("pkill", $"-TERM -P {process.Id}");
                p.WaitForExit();
                process.Kill();
            }
            else
            {
                // Sometimes the process does not stop instantly
                // Kill it manually
                var p = Process.Start("taskkill", $"/F /PID {process.Id}");
                p.WaitForExit();
                process.Kill();

                TUtils.WaitForFileUnlock(fileName, 4);
            }
        }

        public bool IsSuccess()
        {
            if (!process.HasExited)
                process.WaitForExit();

            if (File.Exists(uid_file))
            {
                try
                {
                    if (File.ReadAllText(uid_file) == "SUCCESS")
                        return true;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Exception: {ex.GetType().Name}");
                    Console.WriteLine(ex.Message);
                }
            }

            if (captureOutput)
                WriteFailureDiagnostics();
            return false;
        }

        public void Dispose()
        {
            timer.Dispose();
            if (!process.HasExited)
                Kill();
            if (captureOutput)
                process.WaitForExit();
            process.Dispose();

            if (File.Exists(uid_file))
            {
                try
                {
                    File.Delete(uid_file);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"Exception: {ex.GetType().Name}");
                    Console.WriteLine(ex.Message);
                }
            }
        }
    }
}
