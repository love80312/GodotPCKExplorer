using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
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

            // The old "select a file" item opened a second file picker and ignored the
            // selected PCK row. Remove it; the replacement uses the actual selected entries.
            for (int i = integrationToolStripMenuItem.DropDownItems.Count - 1; i >= 0; i--)
            {
                if (integrationToolStripMenuItem.DropDownItems[i] is ToolStripMenuItem item &&
                    item.Text.StartsWith("選取檔案並以 GDRE 開啟", StringComparison.Ordinal))
                {
                    integrationToolStripMenuItem.DropDownItems.RemoveAt(i);
                }
                else if (integrationToolStripMenuItem.DropDownItems[i] is ToolStripMenuItem currentPackItem &&
                    currentPackItem.Text.StartsWith("以 GDRE 開啟目前封包", StringComparison.Ordinal))
                {
                    currentPackItem.Click -= OpenCurrentPackInGdre_Click;
                    currentPackItem.Click += FeatureOpenCurrentPackInGdre_Click;
                    currentPackItem.Text = "以 GDRE 開啟整個封包...";
                    currentPackItem.ToolTipText = "以 GDRE 開啟目前載入的 PCK／EXE 封包；不會定位到清單中的單一資源。";
                }
            }

            var extractSelectedItem = new ToolStripMenuItem("使用 GDRE 擷取選取項目...")
            {
                ToolTipText = "將檔案清單中選取的項目交給 GDRE CLI 精準擷取；支援多選。"
            };
            extractSelectedItem.Click += FeatureGdreMenuExtractSelected_Click;

            var setGdrePathItem = new ToolStripMenuItem("設定 GDRE Tools 執行檔...")
            {
                ToolTipText = "設定一次 GDRE Tools 執行檔路徑，之後不必每次重新選取。"
            };
            setGdrePathItem.Click += FeatureSetGdreExecutable_Click;

            integrationToolStripMenuItem.DropDownItems.Add(new ToolStripSeparator());
            integrationToolStripMenuItem.DropDownItems.Add(extractSelectedItem);
            integrationToolStripMenuItem.DropDownItems.Add(setGdrePathItem);

            var contextItem = new ToolStripMenuItem("使用 GDRE 擷取此選取項目...")
            {
                ToolTipText = "只擷取目前右鍵指向的檔案項目。"
            };
            contextItem.Click += FeatureGdreContextExtractSelected_Click;
            cms_table_row.Items.Insert(0, new ToolStripSeparator());
            cms_table_row.Items.Insert(0, contextItem);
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

        private void FeatureGdreMenuExtractSelected_Click(object? sender, EventArgs e)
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
                selected.Add(current);

            FeatureStartGdreExtraction(selected);
        }

        private void FeatureGdreContextExtractSelected_Click(object? sender, EventArgs e)
        {
            if (cms_table_row.Tag is int rowIndex && GetVisibleFileAtRow(rowIndex) is PCKReaderFile file)
                FeatureStartGdreExtraction(new List<PCKReaderFile> { file });
            else
                FeatureGdreMenuExtractSelected_Click(sender, e);
        }

        private void FeatureStartGdreExtraction(IReadOnlyList<PCKReaderFile> selectedFiles)
        {
            if (selectedFiles.Count == 0)
            {
                Program.ShowMessage("請先在檔案清單選取要擷取的項目。", "GDRE 擷取", MessageType.Info);
                return;
            }

            if (!pckReader.IsOpened || string.IsNullOrWhiteSpace(pckReader.PackPath) || !File.Exists(pckReader.PackPath))
            {
                Program.ShowMessage("目前封包沒有可供 GDRE Tools 重新讀取的實體檔案路徑。", "GDRE 擷取", MessageType.Warning);
                return;
            }

            if (selectedFiles.Any(file => file.IsRemoval))
            {
                Program.ShowMessage("選取項目包含 PCK 移除紀錄，這類項目沒有實際檔案內容。請取消選取移除項目後再執行。", "GDRE 擷取", MessageType.Warning);
                return;
            }

            string[] includePaths = selectedFiles
                .Select(file => file.FilePath)
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            // GDRE's --include parameter is a glob. Refuse glob metacharacters rather
            // than accidentally extracting a wider set than the user selected.
            if (includePaths.Any(path => path.IndexOfAny(new[] { '*', '?', '[', ']' }) >= 0))
            {
                Program.ShowMessage(
                    "選取路徑含有 GDRE glob 保留字（*、?、[、]），無法保證只匹配該單一項目。請改用本程式的「解壓選取項目」。",
                    "GDRE 擷取",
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
                Program.ShowMessage($"無法建立 GDRE 預設輸出資料夾。\r\n{ex.Message}", "GDRE 擷取", MessageType.Error);
                return;
            }

            using var folderDialog = new FolderBrowserDialog
            {
                Description = "選取 GDRE 擷取結果的儲存資料夾",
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

            string outputFolderName = $"{packName}_GDRE_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}";
            if (outputFolderName.Length > 120)
                outputFolderName = outputFolderName[..120];
            string outputDirectory = Path.Combine(folderDialog.SelectedPath, outputFolderName);

            try
            {
                Directory.CreateDirectory(outputDirectory);
                var startInfo = new ProcessStartInfo
                {
                    FileName = executable,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    WorkingDirectory = Path.GetDirectoryName(executable) ?? AppContext.BaseDirectory
                };
                startInfo.ArgumentList.Add("--headless");
                startInfo.ArgumentList.Add($"--extract={pckReader.PackPath}");
                foreach (string includePath in includePaths)
                    startInfo.ArgumentList.Add($"--include={includePath}");
                startInfo.ArgumentList.Add($"--output={outputDirectory}");

                var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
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
                process.Exited += (_, _) =>
                {
                    int exitCode;
                    try { exitCode = process.ExitCode; }
                    catch { exitCode = -1; }

                    try
                    {
                        if (!IsDisposed && IsHandleCreated)
                        {
                            BeginInvoke((Action)(() =>
                            {
                                if (exitCode == 0)
                                {
                                    Program.ShowMessage(
                                        $"GDRE 已擷取 {includePaths.Length} 個選取項目。\r\n輸出位置：\r\n{outputDirectory}",
                                        "GDRE 擷取完成",
                                        MessageType.Info);
                                    Process.Start(new ProcessStartInfo
                                    {
                                        FileName = outputDirectory,
                                        UseShellExecute = true
                                    });
                                }
                                else
                                {
                                    Program.ShowMessage(
                                        $"GDRE 擷取失敗，結束代碼：{exitCode}。\r\n請查看主控台／程式記錄。\r\n輸出位置：{outputDirectory}",
                                        "GDRE 擷取失敗",
                                        MessageType.Error);
                                }
                            }));
                        }
                    }
                    catch (InvalidOperationException)
                    {
                        // The form may close before the external process finishes.
                    }
                    finally
                    {
                        process.Dispose();
                    }
                };

                if (!process.Start())
                    throw new InvalidOperationException("GDRE Tools 程序沒有成功啟動。");

                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                Program.ShowMessage(
                    $"已交由 GDRE 擷取 {includePaths.Length} 個選取項目。完成後會開啟輸出資料夾。",
                    "GDRE 擷取",
                    MessageType.Info);
            }
            catch (Exception ex)
            {
                Program.Log(ex);
                Program.ShowMessage($"無法執行 GDRE 擷取。\r\n{ex.Message}", "GDRE 擷取失敗", MessageType.Error);
            }
        }
    }
}
