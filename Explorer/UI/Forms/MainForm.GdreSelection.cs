using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace GodotPCKExplorer.UI
{
    public partial class ExplorerMainForm
    {
        private bool _featureGdreSelectionInitialized;

        private void InitializeFeatureGdreSelection()
        {
            if (_featureGdreSelectionInitialized)
                return;
            _featureGdreSelectionInitialized = true;

            // Remove/replace legacy menu items without directly binding nullable
            // ToolStripItem values to non-nullable variables.
            for (int i = integrationToolStripMenuItem.DropDownItems.Count - 1; i >= 0; i--)
            {
                ToolStripItem? dropDownItem = integrationToolStripMenuItem.DropDownItems[i];
                if (dropDownItem is not ToolStripMenuItem item)
                    continue;

                if (item.Text.StartsWith("選取檔案並以 GDRE 開啟", StringComparison.Ordinal))
                {
                    integrationToolStripMenuItem.DropDownItems.RemoveAt(i);
                }
                else if (item.Text.StartsWith("以 GDRE 開啟目前封包", StringComparison.Ordinal))
                {
                    item.Click -= OpenCurrentPackInGdre_Click;
                    item.Click += FeatureOpenCurrentPackInGdre_Click;
                    item.Text = "以 GDRE 開啟整個封包...";
                    item.ToolTipText = "以 GDRE 開啟目前載入的 PCK／EXE 封包；不會定位到清單中的單一資源。";
                }
            }

            var recoverSelectedItem = new ToolStripMenuItem("使用 GDRE 反編譯／還原選取項目...")
            {
                ToolTipText = "使用 GDRE 完整還原所選資源；包含 GDScript 位元碼反編譯及可還原資源的文字化。支援多選。"
            };
            recoverSelectedItem.Click += FeatureGdreMenuRecoverSelected_Click;

            var patchSelectedItem = new ToolStripMenuItem("以修改檔案替換選取項目並另存 PCK...")
            {
                ToolTipText = "選取一個 PCK 項目與修改後的本機檔案，使用 GDRE 修補並輸出新的 PCK；不覆寫原封包。"
            };
            patchSelectedItem.Click += FeatureGdreMenuPatchSelected_Click;

            var setGdrePathItem = new ToolStripMenuItem("設定 GDRE Tools 執行檔...")
            {
                ToolTipText = "設定一次 GDRE Tools 執行檔路徑，之後不必每次重新選取。"
            };
            setGdrePathItem.Click += FeatureSetGdreExecutable_Click;

            integrationToolStripMenuItem.DropDownItems.Add(new ToolStripSeparator());
            integrationToolStripMenuItem.DropDownItems.Add(recoverSelectedItem);
            integrationToolStripMenuItem.DropDownItems.Add(patchSelectedItem);
            integrationToolStripMenuItem.DropDownItems.Add(setGdrePathItem);

            var recoverContextItem = new ToolStripMenuItem("使用 GDRE 反編譯／還原此項目...")
            {
                ToolTipText = "只還原目前右鍵指向的資源項目。"
            };
            recoverContextItem.Click += FeatureGdreContextRecoverSelected_Click;

            var patchContextItem = new ToolStripMenuItem("以修改檔案替換此項目並另存 PCK...")
            {
                ToolTipText = "將修改後的本機檔案替換目前右鍵指向的 PCK 項目，另存新 PCK。"
            };
            patchContextItem.Click += FeatureGdreContextPatchSelected_Click;

            cms_table_row.Items.Insert(0, new ToolStripSeparator());
            cms_table_row.Items.Insert(0, patchContextItem);
            cms_table_row.Items.Insert(0, recoverContextItem);
        }

        private void FeatureSetGdreExecutable_Click(object? sender, EventArgs e)
        {
            using var dialog = new OpenFileDialog
            {
                Title = "選取 GDRE Tools 執行檔",
                Filter = "GDRE Tools 執行檔|*.exe|所有檔案|*.*",
                CheckFileExists = true,
                Multiselect = false
            };
            if (dialog.ShowDialog(this) != DialogResult.OK)
                return;

            GUIConfig.Instance.MainFormGdreExecutablePath = dialog.FileName;
            GUIConfig.Instance.Save();
            Program.ShowMessage("GDRE Tools 執行檔路徑已保存。", "GDRE 整合", MessageType.Info);
        }

        private string? FeatureGetGdreExecutablePath()
        {
            string savedPath = GUIConfig.Instance.MainFormGdreExecutablePath;
            if (!string.IsNullOrWhiteSpace(savedPath) && File.Exists(savedPath))
                return savedPath;

            if (!string.IsNullOrWhiteSpace(savedPath))
                Program.ShowMessage("先前保存的 GDRE Tools 執行檔已不存在，請重新指定。", "GDRE 整合", MessageType.Warning);

            using var dialog = new OpenFileDialog
            {
                Title = "選取 GDRE Tools 執行檔（只需設定一次）",
                Filter = "GDRE Tools 執行檔|*.exe|所有檔案|*.*",
                CheckFileExists = true,
                Multiselect = false
            };
            if (dialog.ShowDialog(this) != DialogResult.OK)
                return null;

            GUIConfig.Instance.MainFormGdreExecutablePath = dialog.FileName;
            GUIConfig.Instance.Save();
            return dialog.FileName;
        }

        private void FeatureOpenCurrentPackInGdre_Click(object? sender, EventArgs e)
        {
            if (!pckReader.IsOpened || string.IsNullOrWhiteSpace(pckReader.PackPath) || !File.Exists(pckReader.PackPath))
            {
                Program.ShowMessage("目前沒有可交給 GDRE Tools 開啟的封包檔案。", "GDRE 整合", MessageType.Info);
                return;
            }

            string? executable = FeatureGetGdreExecutablePath();
            if (executable == null)
                return;

            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = executable,
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(executable) ?? AppContext.BaseDirectory
                };
                startInfo.ArgumentList.Add(pckReader.PackPath);
                Process.Start(startInfo);
            }
            catch (Exception ex)
            {
                Program.ShowMessage($"無法啟動 GDRE Tools。\r\n{ex.Message}", "GDRE 整合失敗", MessageType.Error);
            }
        }

        private List<PCKReaderFile> FeatureGetSelectedGdreFiles()
        {
            List<PCKReaderFile> selected = dataGridView1.SelectedRows
                .Cast<DataGridViewRow>()
                .OrderBy(row => row.Index)
                .Select(row => GetVisibleFileAtRow(row.Index))
                .Where(file => file != null)
                .Cast<PCKReaderFile>()
                .ToList();

            if (selected.Count == 0 && dataGridView1.CurrentRow != null &&
                GetVisibleFileAtRow(dataGridView1.CurrentRow.Index) is PCKReaderFile current)
            {
                selected.Add(current);
            }

            return selected;
        }

        private void FeatureGdreMenuRecoverSelected_Click(object? sender, EventArgs e)
        {
            FeatureStartGdreRecovery(FeatureGetSelectedGdreFiles());
        }

        private void FeatureGdreContextRecoverSelected_Click(object? sender, EventArgs e)
        {
            if (cms_table_row.Tag is int rowIndex && GetVisibleFileAtRow(rowIndex) is PCKReaderFile file)
                FeatureStartGdreRecovery(new List<PCKReaderFile> { file });
            else
                FeatureGdreMenuRecoverSelected_Click(sender, e);
        }

        private void FeatureStartGdreRecovery(IReadOnlyList<PCKReaderFile> selectedFiles)
        {
            if (selectedFiles.Count == 0)
            {
                Program.ShowMessage("請先在檔案清單選取要反編譯／還原的項目。", "GDRE 還原", MessageType.Info);
                return;
            }

            if (!pckReader.IsOpened || string.IsNullOrWhiteSpace(pckReader.PackPath) || !File.Exists(pckReader.PackPath))
            {
                Program.ShowMessage("目前封包沒有可供 GDRE Tools 重新讀取的實體檔案路徑。", "GDRE 還原", MessageType.Warning);
                return;
            }

            if (selectedFiles.Any(file => file.IsRemoval))
            {
                Program.ShowMessage("選取項目包含 PCK 移除紀錄，這類項目沒有實際檔案內容。請取消選取移除項目後再執行。", "GDRE 還原", MessageType.Warning);
                return;
            }

            string[] includePaths = selectedFiles
                .Select(file => file.FilePath)
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            // GDRE's --include parameter is a glob. Refuse glob metacharacters rather
            // than accidentally recovering a wider set than the user selected.
            if (includePaths.Any(path => path.IndexOfAny(new[] { '*', '?', '[', ']' }) >= 0))
            {
                Program.ShowMessage(
                    "選取路徑含有 GDRE glob 保留字（*、?、[、]），無法保證只匹配該項目。請改用本程式的「解壓選取項目」。",
                    "GDRE 還原",
                    MessageType.Warning);
                return;
            }

            byte[]? encryptionKey = pckReader.ReceivedEncryptionKey;
            if (pckReader.IsEncrypted && (encryptionKey == null || encryptionKey.Length != 32))
            {
                Program.ShowMessage(
                    "此封包含有加密內容，但本程式目前沒有可提供給 GDRE 的 32 位元組 AES 金鑰。\r\n" +
                    "請先在 GDRE Tools 設定正確金鑰，再使用 GDRE 的專案還原功能。",
                    "GDRE 還原需要金鑰",
                    MessageType.Warning);
                return;
            }

            string? executable = FeatureGetGdreExecutablePath();
            if (executable == null)
                return;

            string documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            string defaultOutputRoot = Path.Combine(documents, "GodotPCKExplorer_GDRE");
            try
            {
                Directory.CreateDirectory(defaultOutputRoot);
            }
            catch (Exception ex)
            {
                Program.Log(ex);
                Program.ShowMessage($"無法建立 GDRE 預設輸出資料夾。\r\n{ex.Message}", "GDRE 還原", MessageType.Error);
                return;
            }

            using var folderDialog = new FolderBrowserDialog
            {
                Description = "選取 GDRE 反編譯／還原結果的儲存位置",
                SelectedPath = defaultOutputRoot,
                ShowNewFolderButton = true
            };
            if (folderDialog.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(folderDialog.SelectedPath))
                return;

            string packName = Path.GetFileNameWithoutExtension(pckReader.PackPath);
            if (string.IsNullOrWhiteSpace(packName))
                packName = "PCK";
            foreach (char invalid in Path.GetInvalidFileNameChars())
                packName = packName.Replace(invalid, '_');

            string outputFolderName = $"{packName}_GDRE_Recovered_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}";
            if (outputFolderName.Length > 120)
                outputFolderName = outputFolderName[..120];
            string outputDirectory = Path.Combine(folderDialog.SelectedPath, outputFolderName);

            try
            {
                Directory.CreateDirectory(outputDirectory);
                var startInfo = FeatureCreateGdreProcessStartInfo(executable);
                startInfo.ArgumentList.Add("--headless");
                startInfo.ArgumentList.Add($"--recover={pckReader.PackPath}");
                foreach (string includePath in includePaths)
                    startInfo.ArgumentList.Add($"--include={includePath}");
                if (encryptionKey is { Length: 32 })
                    startInfo.ArgumentList.Add($"--key={Convert.ToHexString(encryptionKey)}");
                startInfo.ArgumentList.Add($"--output={outputDirectory}");

                FeatureRunGdreProcess(
                    startInfo,
                    $"GDRE 已完成 {includePaths.Length} 個選取項目的反編譯／還原。",
                    outputDirectory,
                    openResultPath: true);
                Program.ShowMessage(
                    $"已交由 GDRE 執行反編譯／還原，共 {includePaths.Length} 個選取項目。\r\n" +
                    "這次使用 --recover，不是只複製原始位元組的 --extract。\r\n完成後會開啟輸出資料夾。",
                    "GDRE 還原",
                    MessageType.Info);
            }
            catch (Exception ex)
            {
                Program.Log(ex);
                Program.ShowMessage($"無法執行 GDRE 反編譯／還原。\r\n{ex.Message}", "GDRE 還原失敗", MessageType.Error);
            }
        }

        private void FeatureGdreMenuPatchSelected_Click(object? sender, EventArgs e)
        {
            List<PCKReaderFile> selected = FeatureGetSelectedGdreFiles();
            if (selected.Count != 1)
            {
                Program.ShowMessage(
                    "回封裝時請只選取一個目標 PCK 項目，避免修改檔案與封包內部路徑配對錯誤。",
                    "GDRE 回封裝",
                    MessageType.Info);
                return;
            }

            FeatureStartGdrePatch(selected[0]);
        }

        private void FeatureGdreContextPatchSelected_Click(object? sender, EventArgs e)
        {
            if (cms_table_row.Tag is int rowIndex && GetVisibleFileAtRow(rowIndex) is PCKReaderFile file)
                FeatureStartGdrePatch(file);
            else
                FeatureGdreMenuPatchSelected_Click(sender, e);
        }

        private void FeatureStartGdrePatch(PCKReaderFile targetFile)
        {
            if (targetFile.IsRemoval)
            {
                Program.ShowMessage("PCK 移除紀錄沒有實際內容，不能作為回封裝目標。", "GDRE 回封裝", MessageType.Warning);
                return;
            }

            if (!pckReader.IsOpened || string.IsNullOrWhiteSpace(pckReader.PackPath) || !File.Exists(pckReader.PackPath))
            {
                Program.ShowMessage("目前沒有可供 GDRE 修補的實體封包檔案。", "GDRE 回封裝", MessageType.Warning);
                return;
            }

            if (!Path.GetExtension(pckReader.PackPath).Equals(".pck", StringComparison.OrdinalIgnoreCase) ||
                pckReader.PCK_IsSparseBundle)
            {
                Program.ShowMessage(
                    "目前的來源不是一般 .pck 封包，或屬於 Sparse Bundle。此功能目前只處理一般 .pck；EXE、APK／AAB 與 Sparse Bundle 請使用 GDRE Tools 原生介面。",
                    "GDRE 回封裝格式限制",
                    MessageType.Warning);
                return;
            }

            byte[]? encryptionKey = pckReader.ReceivedEncryptionKey;
            if (pckReader.IsEncrypted && (encryptionKey == null || encryptionKey.Length != 32))
            {
                Program.ShowMessage(
                    "此 PCK 含有加密內容，但本程式沒有可提供給 GDRE 的 32 位元組 AES 金鑰，無法安全修補。",
                    "GDRE 回封裝需要金鑰",
                    MessageType.Warning);
                return;
            }

            using var sourceDialog = new OpenFileDialog
            {
                Title = $"選取要寫入「{targetFile.FilePath}」的修改後檔案",
                Filter = "所有檔案|*.*",
                CheckFileExists = true,
                Multiselect = false
            };
            if (sourceDialog.ShowDialog(this) != DialogResult.OK)
                return;

            string sourceFile = Path.GetFullPath(sourceDialog.FileName);
            string destinationPath = FeatureNormalizeGdreVirtualPath(targetFile.FilePath);
            if (sourceFile.IndexOf('=') >= 0 || destinationPath.IndexOf('=') >= 0)
            {
                Program.ShowMessage(
                    "來源檔案路徑或 PCK 內部路徑包含等號（=），與 GDRE --patch-file 的參數格式衝突。請先將來源檔案移至不含等號的路徑。",
                    "GDRE 回封裝路徑限制",
                    MessageType.Warning);
                return;
            }

            string packDirectory = Path.GetDirectoryName(pckReader.PackPath) ?? AppContext.BaseDirectory;
            string packName = Path.GetFileNameWithoutExtension(pckReader.PackPath);
            using var outputDialog = new SaveFileDialog
            {
                Title = "將修補後的 PCK 另存新檔",
                Filter = "Godot PCK 封包|*.pck",
                DefaultExt = "pck",
                AddExtension = true,
                OverwritePrompt = true,
                InitialDirectory = packDirectory,
                FileName = $"{packName}_patched.pck"
            };
            if (outputDialog.ShowDialog(this) != DialogResult.OK)
                return;

            string outputPck = Path.GetFullPath(outputDialog.FileName);
            if (string.Equals(outputPck, Path.GetFullPath(pckReader.PackPath), StringComparison.OrdinalIgnoreCase))
            {
                Program.ShowMessage("為避免損毀原始封包，修補結果必須另存為不同檔案。", "GDRE 回封裝", MessageType.Warning);
                return;
            }

            string? executable = FeatureGetGdreExecutablePath();
            if (executable == null)
                return;

            try
            {
                var startInfo = FeatureCreateGdreProcessStartInfo(executable);
                startInfo.ArgumentList.Add("--headless");
                startInfo.ArgumentList.Add($"--pck-patch={pckReader.PackPath}");
                startInfo.ArgumentList.Add($"--output={outputPck}");
                startInfo.ArgumentList.Add($"--patch-file={sourceFile}={destinationPath}");
                if (encryptionKey is { Length: 32 })
                    startInfo.ArgumentList.Add($"--key={Convert.ToHexString(encryptionKey)}");

                FeatureRunGdreProcess(
                    startInfo,
                    $"GDRE 已完成回封裝。\r\n輸出 PCK：\r\n{outputPck}",
                    outputPck,
                    openResultPath: false);
                Program.ShowMessage(
                    $"已交由 GDRE 修補 PCK 項目：\r\n{destinationPath}\r\n" +
                    $"修改來源：\r\n{sourceFile}\r\n\r\n" +
                    $"新封包：\r\n{outputPck}\r\n原始 PCK 不會被覆寫。",
                    "GDRE 回封裝",
                    MessageType.Info);
            }
            catch (Exception ex)
            {
                Program.Log(ex);
                Program.ShowMessage($"無法執行 GDRE PCK 修補。\r\n{ex.Message}", "GDRE 回封裝失敗", MessageType.Error);
            }
        }

        private static string FeatureNormalizeGdreVirtualPath(string path)
        {
            string normalized = path.Replace('\\', '/');
            if (normalized.StartsWith("res://", StringComparison.Ordinal) ||
                normalized.StartsWith("user://", StringComparison.Ordinal))
            {
                return normalized;
            }

            return "res://" + normalized.TrimStart('/');
        }

        private static ProcessStartInfo FeatureCreateGdreProcessStartInfo(string executable)
        {
            return new ProcessStartInfo
            {
                FileName = executable,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.GetDirectoryName(executable) ?? AppContext.BaseDirectory
            };
        }

        private void FeatureRunGdreProcess(
            ProcessStartInfo startInfo,
            string successMessage,
            string resultPath,
            bool openResultPath)
        {
            var process = new Process { StartInfo = startInfo };
            process.OutputDataReceived += (_, args) =>
            {
                if (!string.IsNullOrWhiteSpace(args.Data))
                    Program.Log("[GDRE] " + args.Data);
            };
            process.ErrorDataReceived += (_, args) =>
            {
                if (!string.IsNullOrWhiteSpace(args.Data))
                    Program.Log("[GDRE] " + args.Data);
            };

            if (!process.Start())
            {
                process.Dispose();
                throw new InvalidOperationException("GDRE Tools 程序沒有成功啟動。");
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            // Wait off the UI thread, and wait for redirected output to drain before
            // disposing the Process object or showing the result.
            _ = Task.Run(() =>
            {
                try
                {
                    process.WaitForExit();
                    int exitCode = process.ExitCode;

                    if (IsDisposed || !IsHandleCreated)
                        return;

                    BeginInvoke((Action)(() =>
                    {
                        if (exitCode == 0)
                        {
                            Program.ShowMessage(successMessage, "GDRE 完成", MessageType.Info);
                            string pathToOpen = openResultPath
                                ? resultPath
                                : (Path.GetDirectoryName(resultPath) ?? AppContext.BaseDirectory);
                            Process.Start(new ProcessStartInfo
                            {
                                FileName = pathToOpen,
                                UseShellExecute = true
                            });
                        }
                        else
                        {
                            Program.ShowMessage(
                                $"GDRE 執行失敗，結束代碼：{exitCode}。\r\n請查看主控台／程式記錄。\r\n輸出位置：{resultPath}",
                                "GDRE 執行失敗",
                                MessageType.Error);
                        }
                    }));
                }
                catch (Exception ex)
                {
                    Program.Log(ex);
                    try
                    {
                        if (!IsDisposed && IsHandleCreated)
                        {
                            BeginInvoke((Action)(() =>
                                Program.ShowMessage(
                                    $"監看 GDRE 程序時發生錯誤。\r\n{ex.Message}",
                                    "GDRE 整合錯誤",
                                    MessageType.Error)));
                        }
                    }
                    catch (InvalidOperationException)
                    {
                        // The form may close before the external process finishes.
                    }
                }
                finally
                {
                    process.Dispose();
                }
            });
        }
    }
}
