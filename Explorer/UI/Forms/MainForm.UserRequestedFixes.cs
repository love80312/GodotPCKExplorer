using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using GodotPCKExplorer.GlobalShared;

namespace GodotPCKExplorer.UI
{
    public partial class ExplorerMainForm
    {
        private const string TranslationExtension = ".translation";
        private bool _userRequestedFixesInitialized;
        private bool _userFixesApplyingGridLayout;
        private bool _userFixesPathColumnManualWidth;
        private bool _userFixesPathFitPending;
        private bool _userFixesApplyingHeaderHeight;

        // Apply after the existing Shown handlers have finished configuring the grid.
        // The base call raises Shown, so the feature layout is settled before we restore
        // persisted user column widths and header settings.
        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            InitializeUserRequestedFixes();
        }

        private void InitializeUserRequestedFixes()
        {
            if (_userRequestedFixesInitialized || IsDisposed)
                return;

            _userRequestedFixesInitialized = true;

            // Put the filename action first in the existing row context menu.
            var copyFileNameItem = new ToolStripMenuItem("複製檔名")
            {
                ToolTipText = "只複製檔案名稱及副檔名，不包含資料夾路徑。"
            };
            copyFileNameItem.Click += UserFixesCopyFileName_Click;

            var exportTranslationItem = new ToolStripMenuItem("使用 GDRE 匯出此翻譯為 CSV...")
            {
                ToolTipText = "只保留所選 .translation 對應的 CSV，不會把整個還原資料夾交給你。"
            };
            exportTranslationItem.Click += UserFixesExportTranslation_Click;

            var patchTranslationItem = new ToolStripMenuItem("使用 CSV 修補翻譯並輸出 .translation／新 PCK...")
            {
                ToolTipText = "依右鍵選取的 .translation 自動判定單一目標語系，只更新該語系；可輸出翻譯資源或另存新 PCK。"
            };
            patchTranslationItem.Click += UserFixesPatchTranslation_Click;

            ToolStripMenuItem? recoverContextItem = cms_table_row.Items
                .OfType<ToolStripMenuItem>()
                .FirstOrDefault(item => item.Text?.StartsWith("使用 GDRE 反編譯／還原此項目", StringComparison.Ordinal) == true);

            cms_table_row.Opening += (_, _) =>
            {
                int rowIndex = cms_table_row.Tag is int taggedRow ? taggedRow : -1;
                Point clientPoint = dataGridView1.PointToClient(Cursor.Position);
                DataGridView.HitTestInfo hit = dataGridView1.HitTest(clientPoint.X, clientPoint.Y);
                if (hit.RowIndex >= 0)
                    rowIndex = hit.RowIndex;

                bool isTranslation = GetVisibleFileAtRow(rowIndex) is PCKReaderFile contextFile &&
                    Path.GetExtension(contextFile.FilePath).Equals(TranslationExtension, StringComparison.OrdinalIgnoreCase);
                exportTranslationItem.Enabled = isTranslation;
                patchTranslationItem.Enabled = isTranslation;
                if (recoverContextItem != null)
                {
                    recoverContextItem.Enabled = !isTranslation;
                    recoverContextItem.ToolTipText = isTranslation
                        ? "翻譯資源請使用上方「匯出此翻譯為 CSV」；一般資源則使用 GDRE 還原。"
                        : "使用 GDRE 完整還原目前右鍵指向的資源項目。";
                }
            };

            cms_table_row.Items.Insert(0, new ToolStripSeparator());
            cms_table_row.Items.Insert(0, patchTranslationItem);
            cms_table_row.Items.Insert(0, exportTranslationItem);
            cms_table_row.Items.Insert(0, new ToolStripSeparator());
            cms_table_row.Items.Insert(0, copyFileNameItem);

            dataGridView1.ColumnWidthChanged += UserFixesGrid_ColumnWidthChanged;
            dataGridView1.ColumnHeadersHeightChanged += UserFixesGrid_ColumnHeadersHeightChanged;
            dataGridView1.Resize += UserFixesGrid_Resize;
            FormClosing += UserFixesSaveGridLayout;

            // Font selection/reset runs ConfigureFeatureGridColumnWidths again, which
            // previously reset header sizing, wrapping and saved column widths. Reapply
            // this layout after the existing menu handlers have completed.
            foreach (ToolStripMenuItem item in integrationToolStripMenuItem.DropDownItems.OfType<ToolStripMenuItem>())
            {
                if (item.Text == "介面字型與大小..." || item.Text == "重設介面字型")
                    item.Click += UserFixesFontMenu_Click;
            }

            UserFixesApplyGridLayout();
        }

        private void UserFixesFontMenu_Click(object? sender, EventArgs e)
        {
            if (IsDisposed || !IsHandleCreated)
                return;

            try
            {
                BeginInvoke((Action)UserFixesApplyGridLayout);
            }
            catch (InvalidOperationException ex)
            {
                Program.Log(ex);
            }
        }

        private PCKReaderFile? UserFixesGetContextFile()
        {
            return cms_table_row.Tag is int rowIndex
                ? GetVisibleFileAtRow(rowIndex)
                : null;
        }

        private void UserFixesCopyFileName_Click(object? sender, EventArgs e)
        {
            PCKReaderFile? file = UserFixesGetContextFile();
            if (file == null)
            {
                Program.ShowMessage("無法取得右鍵指向的檔案。", "複製檔名", MessageType.Warning);
                return;
            }

            try
            {
                Clipboard.SetText(UserFixesGetVirtualFileName(file.FilePath));
            }
            catch (Exception ex)
            {
                Program.Log(ex);
                Program.ShowMessage($"無法複製檔名。\r\n{ex.Message}", "複製檔名失敗", MessageType.Error);
            }
        }

        private static string UserFixesGetVirtualFileName(string path)
        {
            string normalized = path.Replace('\\', '/');
            int separator = normalized.LastIndexOf('/');
            return separator >= 0 ? normalized[(separator + 1)..] : normalized;
        }

        private void UserFixesExportTranslation_Click(object? sender, EventArgs e)
        {
            PCKReaderFile? file = UserFixesGetContextFile();
            if (file == null)
            {
                Program.ShowMessage("請先在檔案清單中右鍵選取一個 .translation 檔案。", "翻譯 CSV 匯出", MessageType.Info);
                return;
            }

            UserFixesStartTranslationExport(file);
        }

        private void UserFixesStartTranslationExport(PCKReaderFile targetFile)
        {
            if (!Path.GetExtension(targetFile.FilePath).Equals(TranslationExtension, StringComparison.OrdinalIgnoreCase))
            {
                Program.ShowMessage("此功能只處理 .translation 資源。", "翻譯 CSV 匯出", MessageType.Info);
                return;
            }

            if (!pckReader.IsOpened || string.IsNullOrWhiteSpace(pckReader.PackPath) || !File.Exists(pckReader.PackPath))
            {
                Program.ShowMessage("目前沒有可供 GDRE 重新讀取的 PCK 實體檔案。", "翻譯 CSV 匯出", MessageType.Warning);
                return;
            }

            string includePath = targetFile.FilePath.Replace('\\', '/');
            if (includePath.IndexOfAny(new[] { '*', '?', '[', ']' }) >= 0)
            {
                Program.ShowMessage(
                    "所選資源路徑含有 GDRE glob 保留字（*、?、[、]），無法保證 --include 只匹配這個檔案。為避免誤匯出其他資源，已取消。",
                    "翻譯 CSV 匯出",
                    MessageType.Warning);
                return;
            }

            byte[]? encryptionKey = pckReader.ReceivedEncryptionKey;
            if (pckReader.IsEncrypted && encryptionKey is not { Length: 32 })
            {
                Program.ShowMessage("此封包已加密，但目前沒有可提供給 GDRE 的 32 位元組 AES 金鑰。", "翻譯 CSV 匯出", MessageType.Warning);
                return;
            }

            string? executable = FeatureGetGdreExecutablePath();
            if (executable == null)
                return;

            string temporaryDirectory = Path.Combine(GlobalConstants.TempPath, "GDRE_TranslationExport_" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(temporaryDirectory);
                var startInfo = FeatureCreateGdreProcessStartInfo(executable);
                startInfo.ArgumentList.Add("--headless");
                startInfo.ArgumentList.Add($"--recover={pckReader.PackPath}");
                // GDRE's partial recovery path filters import metadata by the selected
                // translation destination. Unlike --translation-only, --include processes
                // only this resource and allows ImportExporter to emit its source CSV.
                startInfo.ArgumentList.Add($"--include={includePath}");
                if (encryptionKey is { Length: 32 })
                    startInfo.ArgumentList.Add($"--key={Convert.ToHexString(encryptionKey)}");
                startInfo.ArgumentList.Add($"--output={temporaryDirectory}");

                UserFixesRunGdreProcess(startInfo, exitCode =>
                {
                    if (exitCode != 0)
                    {
                        Program.ShowMessage(
                            $"GDRE 單一翻譯匯出失敗，結束代碼：{exitCode}。\r\n暫存結果保留於：\r\n{temporaryDirectory}\r\n請查看主控台／程式記錄。",
                            "翻譯 CSV 匯出失敗",
                            MessageType.Error);
                        return;
                    }

                    try
                    {
                        string[] csvFiles = Directory.Exists(temporaryDirectory)
                            ? Directory.GetFiles(temporaryDirectory, "*.csv", SearchOption.AllDirectories)
                            : Array.Empty<string>();

                        if (csvFiles.Length != 1)
                        {
                            Program.ShowMessage(
                                csvFiles.Length == 0
                                    ? $"GDRE 已完成所選資源的部分還原，但沒有產生 CSV。\r\n這個 .translation 可能缺少可用的 CSV 匯入資訊。\r\n暫存結果保留於：\r\n{temporaryDirectory}"
                                    : $"GDRE 針對單一 .translation 輸出了 {csvFiles.Length} 個 CSV，無法可靠判定哪一個是來源檔，因此不會自動猜選。\r\n暫存結果保留於：\r\n{temporaryDirectory}",
                                "無法唯一識別翻譯 CSV",
                                MessageType.Warning);
                            return;
                        }

                        string generatedCsv = csvFiles[0];
                        if (new FileInfo(generatedCsv).Length == 0)
                        {
                            Program.ShowMessage(
                                $"GDRE 產生的 CSV 是空檔案，沒有可匯出的翻譯資料。\r\n暫存結果保留於：\r\n{temporaryDirectory}",
                                "翻譯 CSV 為空",
                                MessageType.Warning);
                            return;
                        }

                        List<string> generatedLocales;
                        try
                        {
                            generatedLocales = UserFixesReadTranslationLocales(generatedCsv);
                        }
                        catch (Exception validationException)
                        {
                            Program.Log(validationException);
                            Program.ShowMessage(
                                $"GDRE 產生的 CSV 缺少可辨識的 key／語系標題，無法安全匯出。\r\n{validationException.Message}\r\n暫存結果保留於：\r\n{temporaryDirectory}",
                                "翻譯 CSV 格式異常",
                                MessageType.Warning);
                            return;
                        }
                        if (generatedLocales.Count == 0)
                        {
                            Program.ShowMessage(
                                $"GDRE 產生的 CSV 沒有語系欄位，無法安全匯出。\r\n暫存結果保留於：\r\n{temporaryDirectory}",
                                "翻譯 CSV 格式異常",
                                MessageType.Warning);
                            return;
                        }

                        using var saveDialog = new SaveFileDialog
                        {
                            Title = "儲存所選翻譯的 CSV",
                            Filter = "CSV 翻譯檔|*.csv",
                            DefaultExt = "csv",
                            AddExtension = true,
                            OverwritePrompt = true,
                            FileName = Path.GetFileName(generatedCsv),
                            InitialDirectory = Path.GetDirectoryName(pckReader.PackPath) ?? AppContext.BaseDirectory
                        };
                        if (saveDialog.ShowDialog(this) != DialogResult.OK)
                        {
                            UserFixesTryDeleteDirectory(temporaryDirectory);
                            return;
                        }

                        string destinationFile = Path.GetFullPath(saveDialog.FileName);
                        if (!Path.GetExtension(destinationFile).Equals(".csv", StringComparison.OrdinalIgnoreCase))
                        {
                            Program.ShowMessage("輸出檔案必須使用 .csv 副檔名。", "CSV 檔名錯誤", MessageType.Warning);
                            return;
                        }
                        if (string.Equals(destinationFile, Path.GetFullPath(generatedCsv), StringComparison.OrdinalIgnoreCase))
                        {
                            Program.ShowMessage("輸出位置不能指向程式的暫存 CSV。請選擇其他資料夾。", "CSV 輸出位置錯誤", MessageType.Warning);
                            return;
                        }

                        File.Copy(generatedCsv, destinationFile, overwrite: true);
                        string? sourceVirtualPath = UserFixesTryGetSourceVirtualPath(temporaryDirectory, generatedCsv);
                        if (sourceVirtualPath != null)
                            UserFixesRememberTranslationSourcePath(destinationFile, sourceVirtualPath);

                        Program.ShowMessage(
                            $"已將所選 .translation 匯出為單一 CSV。\r\n\r\n來源資源：\r\n{targetFile.FilePath}\r\n\r\nCSV 檔案：\r\n{destinationFile}" +
                            (sourceVirtualPath == null
                                ? "\r\n\r\n注意：GDRE 將來源 CSV 放在 .assets 路徑，無法由輸出位置還原原始 res:// 路徑；稍後修補時需要手動確認來源路徑。"
                                : $"\r\n\r\n已記錄原始來源路徑：\r\n{sourceVirtualPath}"),
                            "翻譯 CSV 匯出完成",
                            MessageType.Info);
                        UserFixesOpenContainingDirectory(destinationFile);
                        UserFixesTryDeleteDirectory(temporaryDirectory);
                    }
                    catch (Exception ex)
                    {
                        Program.Log(ex);
                        Program.ShowMessage($"整理 GDRE CSV 輸出時發生錯誤。\r\n{ex.Message}\r\n暫存結果保留於：\r\n{temporaryDirectory}", "翻譯 CSV 匯出失敗", MessageType.Error);
                    }
                });
            }
            catch (Exception ex)
            {
                Program.Log(ex);
                UserFixesTryDeleteDirectory(temporaryDirectory);
                Program.ShowMessage($"無法啟動 GDRE 翻譯匯出。\r\n{ex.Message}", "翻譯 CSV 匯出失敗", MessageType.Error);
            }
        }

        private static string? UserFixesTryGetSourceVirtualPathFromMetadata(string csvPath)
        {
            string metadataPath = csvPath + ".import";
            if (!File.Exists(metadataPath))
                return null;

            try
            {
                string metadata = File.ReadAllText(metadataPath, Encoding.UTF8);
                Match sourceMatch = Regex.Match(
                    metadata,
                    "(?m)^\\s*source_file\\s*=\\s*\"(?<path>(?:[^\"\\\\]|\\\\.)*)\"",
                    RegexOptions.CultureInvariant);
                if (!sourceMatch.Success)
                    return null;

                string sourcePath = sourceMatch.Groups["path"].Value
                    .Replace("\\\"", "\"")
                    .Replace("\\\\", "\\")
                    .Replace('\\', '/');
                return sourcePath.StartsWith("res://", StringComparison.OrdinalIgnoreCase) &&
                    sourcePath.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)
                    ? sourcePath
                    : null;
            }
            catch (Exception ex)
            {
                Program.Log("無法讀取所選 CSV 的 GDRE 匯入中繼資料：" + ex.Message);
                return null;
            }
        }

        private static string? UserFixesTryGetSourceVirtualPath(string outputRoot, string generatedCsv)
        {
            // The shared metadata reader is also used when a user selects a CSV
            // exported directly by GDRE. Keep one parser for both workflows.
            string? metadataSourcePath = UserFixesTryGetSourceVirtualPathFromMetadata(generatedCsv);
            if (metadataSourcePath != null)
                return metadataSourcePath;

            string relativePath = Path.GetRelativePath(outputRoot, generatedCsv).Replace('\\', '/');
            if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath) ||
                relativePath == ".." || relativePath.StartsWith("../", StringComparison.Ordinal) ||
                !relativePath.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) ||
                relativePath.Equals(".assets", StringComparison.OrdinalIgnoreCase) ||
                relativePath.StartsWith(".assets/", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return "res://" + relativePath;
        }

        private static void UserFixesRememberTranslationSourcePath(string csvPath, string sourceVirtualPath)
        {
            GUIConfig config = GUIConfig.Instance;
            config.MainFormTranslationCsvSourcePaths ??= new Dictionary<string, string>();
            string fullCsvPath = Path.GetFullPath(csvPath);
            config.MainFormTranslationCsvSourcePaths[fullCsvPath] = sourceVirtualPath;

            // Keep settings compact and remove only the oldest stored associations.
            while (config.MainFormTranslationCsvSourcePaths.Count > 64)
                config.MainFormTranslationCsvSourcePaths.Remove(config.MainFormTranslationCsvSourcePaths.Keys.First());

            config.Save();
        }

        private static string? UserFixesFindRememberedTranslationSourcePath(string csvPath)
        {
            GUIConfig config = GUIConfig.Instance;
            config.MainFormTranslationCsvSourcePaths ??= new Dictionary<string, string>();
            string fullCsvPath = Path.GetFullPath(csvPath);
            foreach (KeyValuePair<string, string> item in config.MainFormTranslationCsvSourcePaths)
            {
                if (string.Equals(item.Key, fullCsvPath, StringComparison.OrdinalIgnoreCase) &&
                    item.Value.StartsWith("res://", StringComparison.OrdinalIgnoreCase) &&
                    item.Value.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
                {
                    return item.Value;
                }
            }

            return null;
        }

        private void UserFixesPatchTranslation_Click(object? sender, EventArgs e)
        {
            PCKReaderFile? file = UserFixesGetContextFile();
            if (file == null)
            {
                Program.ShowMessage("請先在檔案清單中右鍵選取一個 .translation 檔案。", "CSV 翻譯修補", MessageType.Info);
                return;
            }

            UserFixesStartTranslationPatch(file);
        }

        private void UserFixesStartTranslationPatch(PCKReaderFile targetFile)
        {
            if (!Path.GetExtension(targetFile.FilePath).Equals(TranslationExtension, StringComparison.OrdinalIgnoreCase))
            {
                Program.ShowMessage("此功能只處理 .translation 資源。", "CSV 翻譯修補", MessageType.Info);
                return;
            }

            if (!pckReader.IsOpened || string.IsNullOrWhiteSpace(pckReader.PackPath) || !File.Exists(pckReader.PackPath))
            {
                Program.ShowMessage("目前沒有可供 GDRE 重新讀取的 PCK 實體檔案。", "CSV 翻譯修補", MessageType.Warning);
                return;
            }

            string normalizedTranslationPath = targetFile.FilePath.Replace('\\', '/');
            if (normalizedTranslationPath.IndexOfAny(new[] { '*', '?', '[', ']' }) >= 0)
            {
                Program.ShowMessage("所選 .translation 路徑含有 GDRE glob 保留字（*、?、[、]），無法保證只更新該資源，已取消修補。", "CSV 翻譯修補", MessageType.Warning);
                return;
            }

            byte[]? encryptionKey = pckReader.ReceivedEncryptionKey;
            if (pckReader.IsEncrypted && encryptionKey is not { Length: 32 })
            {
                Program.ShowMessage("此封包已加密，但目前沒有可提供給 GDRE 的 32 位元 AES 金鑰。", "CSV 翻譯修補", MessageType.Warning);
                return;
            }

            string? executable = FeatureGetGdreExecutablePath();
            if (executable == null)
                return;

            using var csvDialog = new OpenFileDialog
            {
                Title = "選取已編輯的翻譯 CSV",
                Filter = "CSV 翻譯檔|*.csv|所有檔案|*.*",
                CheckFileExists = true,
                Multiselect = false,
                InitialDirectory = Path.GetDirectoryName(pckReader.PackPath) ?? AppContext.BaseDirectory
            };
            if (csvDialog.ShowDialog(this) != DialogResult.OK)
                return;

            string csvPath = Path.GetFullPath(csvDialog.FileName);
            // A CSV exported directly from GDRE may have its original .import sidecar
            // even when it was not exported through this application's menu. Prefer
            // that metadata before falling back to the saved association or a guess.
            string? sourcePath = UserFixesTryGetSourceVirtualPathFromMetadata(csvPath)
                ?? UserFixesFindRememberedTranslationSourcePath(csvPath);
            if (sourcePath == null)
                sourcePath = UserFixesPromptTranslationSourcePath(targetFile.FilePath);
            if (sourcePath == null)
                return;

            if (csvPath.Contains('=') || sourcePath.Contains('='))
            {
                Program.ShowMessage(
                    "CSV 檔案路徑或 PCK 內部來源路徑包含等號（=），與 GDRE --patch-translations 的參數格式衝突。請先移動／更名，使路徑不含等號。",
                    "翻譯修補路徑限制",
                    MessageType.Warning);
                return;
            }

            List<string> locales;
            try
            {
                locales = UserFixesReadTranslationLocales(csvPath);
            }
            catch (Exception ex)
            {
                Program.Log(ex);
                Program.ShowMessage($"無法讀取 CSV 標題或找不到 key 欄位。\r\n{ex.Message}", "CSV 格式錯誤", MessageType.Error);
                return;
            }

            if (locales.Count == 0)
            {
                Program.ShowMessage("CSV 沒有可供修補的語系欄位。請確認第一列包含 key 與至少一個語系欄位。", "CSV 格式錯誤", MessageType.Warning);
                return;
            }

            string? detectedLocale = UserFixesGetLocaleFromTranslationPath(targetFile.FilePath);
            string? selectedLocale = detectedLocale == null
                ? (locales.Count == 1 ? locales[0] : null)
                : locales.FirstOrDefault(locale => locale.Equals(detectedLocale, StringComparison.OrdinalIgnoreCase));

            if (selectedLocale == null)
            {
                string reason = detectedLocale == null
                    ? "所選 .translation 檔名沒有可辨識的語系後綴，而且 CSV 含有多個語系。"
                    : $"所選檔案判定為「{detectedLocale}」，但 CSV 標題列沒有完全對應的語系欄位。";
                Program.ShowMessage(
                    reason + "\r\n\r\n為避免把文字寫進錯誤語系，已取消修補。請確認檔名格式為「檔名.語系.translation」，且 CSV 標題未被改名。\r\nCSV 語系：" + string.Join(", ", locales),
                    "無法判定目標語系",
                    MessageType.Warning);
                return;
            }

            // A right-click on one .translation resource identifies exactly one target
            // locale. Never expose a multi-select locale checklist here: it can create
            // a different language resource instead of updating the selected one.
            List<string> selectedLocales = new() { selectedLocale };
            DialogResult confirmTarget = MessageBox.Show(
                this,
                $"要更新的封包項目：\r\n{targetFile.FilePath}\r\n\r\n判定語系：{selectedLocale}\r\nCSV 來源：{sourcePath}\r\n\r\n只會更新這一個語系，不會改動 CSV 的其他語系欄位。是否繼續？",
                "確認翻譯目標",
                MessageBoxButtons.OKCancel,
                MessageBoxIcon.Information,
                MessageBoxDefaultButton.Button1);
            if (confirmTarget != DialogResult.OK)
                return;

            DialogResult outputMode = MessageBox.Show(
                this,
                "選擇翻譯修補輸出方式：\r\n\r\n是：建立新的完整 PCK（原始 PCK 不會被覆寫）。\r\n否：輸出 .translation 資源與更新後的專案設定資料夾。\r\n取消：不執行。",
                "GDRE 翻譯修補輸出方式",
                MessageBoxButtons.YesNoCancel,
                MessageBoxIcon.Question,
                MessageBoxDefaultButton.Button1);

            if (outputMode == DialogResult.Cancel)
                return;

            bool createPck = outputMode == DialogResult.Yes;
            string outputPath;
            string outputDirectory;
            if (createPck)
            {
                if (!Path.GetExtension(pckReader.PackPath).Equals(".pck", StringComparison.OrdinalIgnoreCase) || pckReader.PCK_IsSparseBundle)
                {
                    Program.ShowMessage("建立新 PCK 目前只支援一般 .pck 封包，不支援 EXE、APK／AAB 或 Sparse Bundle。請改選輸出 .translation 資源資料夾。", "GDRE 翻譯修補格式限制", MessageType.Warning);
                    return;
                }

                string packDirectory = Path.GetDirectoryName(pckReader.PackPath) ?? AppContext.BaseDirectory;
                string packName = Path.GetFileNameWithoutExtension(pckReader.PackPath);
                using var outputDialog = new SaveFileDialog
                {
                    Title = "將翻譯修補結果另存為新的 PCK",
                    Filter = "Godot PCK 封包|*.pck",
                    DefaultExt = "pck",
                    AddExtension = true,
                    OverwritePrompt = true,
                    InitialDirectory = packDirectory,
                    FileName = packName + "_translation_patched.pck"
                };
                if (outputDialog.ShowDialog(this) != DialogResult.OK)
                    return;

                outputPath = Path.GetFullPath(outputDialog.FileName);
                if (string.Equals(outputPath, Path.GetFullPath(pckReader.PackPath), StringComparison.OrdinalIgnoreCase))
                {
                    Program.ShowMessage("輸出 PCK 不可與原始封包相同，已取消以避免覆寫來源。", "GDRE 翻譯修補", MessageType.Warning);
                    return;
                }
                outputDirectory = Path.GetDirectoryName(outputPath) ?? AppContext.BaseDirectory;
            }
            else
            {
                using var folderDialog = new FolderBrowserDialog
                {
                    Description = "選取翻譯資源輸出資料夾的上層位置",
                    SelectedPath = Path.GetDirectoryName(pckReader.PackPath) ?? AppContext.BaseDirectory,
                    ShowNewFolderButton = true
                };
                if (folderDialog.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(folderDialog.SelectedPath))
                    return;

                string safeName = Path.GetFileNameWithoutExtension(csvPath);
                foreach (char invalid in Path.GetInvalidFileNameChars())
                    safeName = safeName.Replace(invalid, '_');
                string folderName = $"{safeName}_TranslationPatched_{DateTime.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}";
                if (folderName.Length > 120)
                    folderName = folderName[..120];
                outputDirectory = Path.Combine(folderDialog.SelectedPath, folderName);
                outputPath = outputDirectory;
            }

            try
            {
                if (!createPck)
                    Directory.CreateDirectory(outputDirectory);

                var startInfo = FeatureCreateGdreProcessStartInfo(executable);
                startInfo.ArgumentList.Add("--headless");
                if (createPck)
                    startInfo.ArgumentList.Add($"--pck-patch={pckReader.PackPath}");
                else
                    startInfo.ArgumentList.Add($"--pck={pckReader.PackPath}");

                startInfo.ArgumentList.Add($"--patch-translations={csvPath}={sourcePath}");
                startInfo.ArgumentList.Add($"--locales={string.Join(",", selectedLocales)}");
                startInfo.ArgumentList.Add($"--output={outputPath}");
                if (encryptionKey is { Length: 32 })
                    startInfo.ArgumentList.Add($"--key={Convert.ToHexString(encryptionKey)}");

                UserFixesRunGdreProcess(startInfo, exitCode =>
                {
                    if (exitCode != 0)
                    {
                        Program.ShowMessage(
                            $"GDRE 翻譯修補失敗，結束代碼：{exitCode}。\r\n輸出位置：\r\n{outputPath}\r\n請查看主控台／程式記錄，並確認原始來源路徑與 CSV 語系。",
                            "CSV 翻譯修補失敗",
                            MessageType.Error);
                        return;
                    }

                    if (createPck)
                    {
                        if (!File.Exists(outputPath) || new FileInfo(outputPath).Length == 0)
                        {
                            Program.ShowMessage($"GDRE 回報成功，但沒有找到有效的輸出 PCK：\r\n{outputPath}", "翻譯 PCK 輸出異常", MessageType.Warning);
                            return;
                        }

                        UserFixesRememberTranslationSourcePath(csvPath, sourcePath);
                        UserFixesVerifyPatchedPck(
                            executable,
                            outputPath,
                            targetFile.FilePath,
                            selectedLocale,
                            csvPath,
                            encryptionKey,
                            (verified, verificationMessage) =>
                            {
                                if (verified)
                                {
                                    Program.ShowMessage(
                                        $"已建立新 PCK，並重新讀取封包內的翻譯資源確認修改值。\r\n\r\n目標語系：{selectedLocale}\r\n驗證結果：通過\r\n{verificationMessage}\r\n\r\n新封包：\r\n{outputPath}",
                                        "翻譯 PCK 建立及驗證完成",
                                        MessageType.Info);
                                }
                                else
                                {
                                    Program.ShowMessage(
                                        $"GDRE 已產生新 PCK，但重新讀取驗證未通過，因此不能認定翻譯已正確套用。\r\n\r\n目標語系：{selectedLocale}\r\n原因：{verificationMessage}\r\n\r\n新封包仍保留在：\r\n{outputPath}\r\n請先不要用它取代原始封包。",
                                        "翻譯 PCK 尚未驗證成功",
                                        MessageType.Warning);
                                }

                                UserFixesOpenContainingDirectory(outputPath);
                            });
                    }
                    else
                    {
                        string[] translationOutputs = Directory.Exists(outputDirectory)
                            ? Directory.GetFiles(outputDirectory, "*.translation", SearchOption.AllDirectories)
                            : Array.Empty<string>();

                        if (translationOutputs.Length == 0)
                        {
                            Program.ShowMessage(
                                $"GDRE 結束代碼為 0，但輸出資料夾中沒有找到 .translation 檔案。\r\n請查看 GDRE 記錄。\r\n輸出位置：\r\n{outputDirectory}",
                                "翻譯資源輸出異常",
                                MessageType.Warning);
                            return;
                        }

                        UserFixesRememberTranslationSourcePath(csvPath, sourcePath);
                        Program.ShowMessage(
                            $"已輸出 {translationOutputs.Length} 個 .translation 資源。GDRE 也會在原 PCK 含有可讀專案設定時，一併更新翻譯清單。\r\n\r\n輸出位置：\r\n{outputDirectory}\r\n\r\n更新語系：{string.Join(", ", selectedLocales)}",
                            "翻譯資源輸出完成",
                            MessageType.Info);
                        UserFixesOpenContainingDirectory(outputDirectory);
                    }
                });
            }
            catch (Exception ex)
            {
                Program.Log(ex);
                Program.ShowMessage($"無法啟動 GDRE 翻譯修補。\r\n{ex.Message}", "CSV 翻譯修補失敗", MessageType.Error);
            }
        }

        private static string UserFixesGuessTranslationSourcePath(string translationPath)
        {
            string normalized = (translationPath ?? string.Empty).Trim().Replace('\\', '/');
            if (!normalized.StartsWith("res://", StringComparison.OrdinalIgnoreCase))
                normalized = "res://" + normalized.TrimStart('/');

            if (!normalized.EndsWith(TranslationExtension, StringComparison.OrdinalIgnoreCase))
                return normalized + ".csv";

            string sourceStem = normalized[..^TranslationExtension.Length];
            int slash = sourceStem.LastIndexOf('/');
            int dot = sourceStem.LastIndexOf('.');
            if (dot > slash && dot < sourceStem.Length - 1)
            {
                string possibleLocale = sourceStem[(dot + 1)..];
                if (Regex.IsMatch(possibleLocale, @"^[a-z]{2,3}(?:[_-][a-z0-9]+)*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                    sourceStem = sourceStem[..dot];
            }

            // This is only a convenience suggestion. The UI explicitly asks the user
            // to verify it because arbitrary project naming schemes cannot be inferred.
            return sourceStem + ".csv";
        }

        private string? UserFixesPromptTranslationSourcePath(string selectedTranslationPath)
        {
            string suggestedPath = UserFixesGuessTranslationSourcePath(selectedTranslationPath);
            using var dialog = new Form
            {
                Text = "確認 PCK 內部翻譯來源路徑",
                StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.FixedDialog,
                MinimizeBox = false,
                MaximizeBox = false,
                ShowInTaskbar = false,
                ClientSize = new Size(650, 155)
            };

            var description = new Label
            {
                Text = "GDRE 需要原始 PCK 內的 CSV 來源虛擬路徑，才能找到對應的匯入資訊。\r\n目前沒有這個 CSV 的匯出關聯紀錄；下方只是依 .translation 檔名推算的建議值，請確認或自行修正。",
                AutoSize = false,
                Left = 12,
                Top = 12,
                Width = 626,
                Height = 48
            };
            var sourceText = new TextBox
            {
                Left = 12,
                Top = 68,
                Width = 626,
                Text = suggestedPath,
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            };
            var ok = new Button { Text = "確定", DialogResult = DialogResult.OK, Width = 90, Left = 450, Top = 108 };
            var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, Width = 90, Left = 548, Top = 108 };
            dialog.Controls.AddRange(new Control[] { description, sourceText, ok, cancel });
            dialog.AcceptButton = ok;
            dialog.CancelButton = cancel;

            if (dialog.ShowDialog(this) != DialogResult.OK)
                return null;

            string result = sourceText.Text.Trim().Replace('\\', '/');
            if (!result.StartsWith("res://", StringComparison.OrdinalIgnoreCase) || !result.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
            {
                Program.ShowMessage("來源路徑必須是 res:// 開頭且以 .csv 結尾的 PCK 內部虛擬路徑。", "翻譯來源路徑錯誤", MessageType.Warning);
                return null;
            }
            return result;
        }

        private static List<string> UserFixesReadTranslationLocales(string csvPath)
        {
            using var reader = new StreamReader(csvPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            string? headerLine = reader.ReadLine();
            if (headerLine == null)
                throw new InvalidDataException("CSV 是空檔案。");

            List<string> fields = UserFixesParseCsvRecord(headerLine);
            if (!fields.Any(field => field.Equals("key", StringComparison.Ordinal)))
                throw new InvalidDataException("CSV 第一列必須包含大小寫完全相同的 key 欄位；GDRE 會以此欄位辨識翻譯鍵。");

            List<string> locales = fields
                .Where(field => !string.IsNullOrWhiteSpace(field) && !field.Equals("key", StringComparison.Ordinal))
                .ToList();

            if (locales.Any(locale => !string.Equals(locale, locale.Trim(), StringComparison.Ordinal)))
                throw new InvalidDataException("CSV 語系標題前後含有空白。GDRE 會把空白視為語系名稱的一部分，請移除標題欄位的空白。");

            if (locales.Distinct(StringComparer.Ordinal).Count() != locales.Count)
                throw new InvalidDataException("CSV 有重複的語系標題，無法安全修補。");

            return locales;
        }

        private static List<string> UserFixesParseCsvRecord(string record)
        {
            var fields = new List<string>();
            var field = new StringBuilder();
            bool insideQuotes = false;

            for (int i = 0; i < record.Length; i++)
            {
                char current = record[i];
                if (current == '"')
                {
                    if (insideQuotes && i + 1 < record.Length && record[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                    {
                        insideQuotes = !insideQuotes;
                    }
                }
                else if (current == ',' && !insideQuotes)
                {
                    fields.Add(field.ToString());
                    field.Clear();
                }
                else
                {
                    field.Append(current);
                }
            }

            if (insideQuotes)
                throw new InvalidDataException("CSV 標題列的引號沒有成對。");

            fields.Add(field.ToString());
            return fields;
        }

        private static string? UserFixesGetLocaleFromTranslationPath(string translationPath)
        {
            string fileName = UserFixesGetVirtualFileName(translationPath.Replace('\\', '/'));
            if (!fileName.EndsWith(TranslationExtension, StringComparison.OrdinalIgnoreCase))
                return null;

            string stem = fileName[..^TranslationExtension.Length];
            int dot = stem.LastIndexOf('.');
            if (dot < 0 || dot == stem.Length - 1)
                return null;

            string possibleLocale = stem[(dot + 1)..];
            return Regex.IsMatch(possibleLocale, @"^[a-z]{2,3}(?:[_-][a-z0-9]+)*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                ? possibleLocale
                : null;
        }

        private void UserFixesVerifyPatchedPck(
            string executable,
            string patchedPackPath,
            string translationVirtualPath,
            string locale,
            string expectedCsvPath,
            byte[]? encryptionKey,
            Action<bool, string> completed)
        {
            string temporaryDirectory = Path.Combine(
                GlobalConstants.TempPath,
                "GDRE_TranslationVerify_" + Guid.NewGuid().ToString("N"));

            try
            {
                Directory.CreateDirectory(temporaryDirectory);
                ProcessStartInfo startInfo = FeatureCreateGdreProcessStartInfo(executable);
                startInfo.ArgumentList.Add("--headless");
                startInfo.ArgumentList.Add($"--recover={patchedPackPath}");
                startInfo.ArgumentList.Add($"--include={translationVirtualPath}");
                startInfo.ArgumentList.Add($"--output={temporaryDirectory}");
                if (encryptionKey is { Length: 32 })
                    startInfo.ArgumentList.Add($"--key={Convert.ToHexString(encryptionKey)}");

                UserFixesRunGdreProcess(startInfo, exitCode =>
                {
                    if (exitCode != 0)
                    {
                        completed(false, $"回讀 GDRE 還原失敗，結束代碼 {exitCode}。驗證暫存資料保留於：{temporaryDirectory}");
                        return;
                    }

                    try
                    {
                        string[] csvFiles = Directory.Exists(temporaryDirectory)
                            ? Directory.GetFiles(temporaryDirectory, "*.csv", SearchOption.AllDirectories)
                            : Array.Empty<string>();
                        if (csvFiles.Length != 1)
                        {
                            completed(false, $"回讀所選翻譯後預期得到一個 CSV，實際得到 {csvFiles.Length} 個。驗證暫存資料：{temporaryDirectory}");
                            return;
                        }

                        // OptimizedTranslation does not retain original message keys.
                        // GDRE reconstructs synthetic keys during each export, so compare
                        // those by their encoded message index rather than the heuristic
                        // text suffix. Normal keys are compared by key; row order is only
                        // the fallback when the CSV contains missing or duplicate keys.
                        List<KeyValuePair<string, string>> expected = UserFixesReadTranslationRows(expectedCsvPath, locale);
                        List<KeyValuePair<string, string>> actual = UserFixesReadTranslationRows(csvFiles[0], locale);
                        string? difference = UserFixesFindTranslationDifference(expected, actual);
                        if (difference != null)
                        {
                            completed(false, difference + $"\r\n驗證暫存資料：{temporaryDirectory}");
                            return;
                        }

                        UserFixesTryDeleteDirectory(temporaryDirectory);
                        completed(true, $"回讀比對 {expected.Count:N0} 筆翻譯資料列，目標語系「{locale}」的文字皆一致。");
                    }
                    catch (Exception ex)
                    {
                        Program.Log(ex);
                        completed(false, $"無法解析回讀 CSV：{ex.Message}\r\n驗證暫存資料：{temporaryDirectory}");
                    }
                });
            }
            catch (Exception ex)
            {
                Program.Log(ex);
                completed(false, $"無法啟動新 PCK 回讀驗證：{ex.Message}");
                UserFixesTryDeleteDirectory(temporaryDirectory);
            }
        }

        private static List<KeyValuePair<string, string>> UserFixesReadTranslationRows(string csvPath, string locale)
        {
            List<List<string>> rows = UserFixesReadCsvRecords(csvPath);
            if (rows.Count == 0)
                throw new InvalidDataException("CSV 沒有標題列。");

            List<string> header = rows[0];
            int keyIndex = header.FindIndex(value => value.Equals("key", StringComparison.Ordinal));
            int localeIndex = header.FindIndex(value => value.Equals(locale, StringComparison.Ordinal));
            if (keyIndex < 0)
                throw new InvalidDataException("CSV 缺少大小寫正確的 key 欄位。");
            if (localeIndex < 0)
                throw new InvalidDataException($"CSV 缺少目標語系欄位「{locale}」。");

            var messages = new List<KeyValuePair<string, string>>(Math.Max(0, rows.Count - 1));
            for (int rowIndex = 1; rowIndex < rows.Count; rowIndex++)
            {
                List<string> row = rows[rowIndex];
                // Ignore completely empty trailing lines introduced by spreadsheet
                // editors, but preserve rows with an empty key and an actual message.
                if (row.All(string.IsNullOrEmpty))
                    continue;

                string key = keyIndex < row.Count ? row[keyIndex] : string.Empty;
                string value = localeIndex < row.Count ? row[localeIndex] : string.Empty;
                value = value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
                messages.Add(new KeyValuePair<string, string>(key, value));
            }

            return messages;
        }

        private static List<List<string>> UserFixesReadCsvRecords(string csvPath)
        {
            using var reader = new StreamReader(csvPath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var records = new List<List<string>>();
            var row = new List<string>();
            var field = new StringBuilder();
            bool insideQuotes = false;
            int raw;

            while ((raw = reader.Read()) >= 0)
            {
                char current = (char)raw;
                if (insideQuotes)
                {
                    if (current == '"')
                    {
                        if (reader.Peek() == '"')
                        {
                            reader.Read();
                            field.Append('\"');
                        }
                        else
                        {
                            insideQuotes = false;
                        }
                    }
                    else
                    {
                        field.Append(current);
                    }

                    continue;
                }

                if (current == ',' )
                {
                    row.Add(field.ToString());
                    field.Clear();
                }
                else if (current == '\r' || current == '\n')
                {
                    if (current == '\r' && reader.Peek() == '\n')
                        reader.Read();
                    row.Add(field.ToString());
                    field.Clear();
                    records.Add(row);
                    row = new List<string>();
                }
                else if (current == '"' && field.Length == 0)
                {
                    insideQuotes = true;
                }
                else
                {
                    field.Append(current);
                }
            }

            if (insideQuotes)
                throw new InvalidDataException("CSV 內容有未成對的雙引號。");

            if (field.Length > 0 || row.Count > 0)
            {
                row.Add(field.ToString());
                records.Add(row);
            }

            return records;
        }

        private static string? UserFixesFindTranslationDifference(
            IReadOnlyList<KeyValuePair<string, string>> expected,
            IReadOnlyList<KeyValuePair<string, string>> actual)
        {
            if (expected.Count != actual.Count)
                return $"翻譯資料列數量不一致：編輯後 CSV 為 {expected.Count:N0}，新 PCK 回讀為 {actual.Count:N0}。";

            // Normal recovered keys are stable identifiers. For OptimizedTranslation,
            // GDRE emits synthetic <!MissingKey:index:...> keys; the message text suffix
            // can be reconstructed differently, but the encoded message index is stable.
            // Compare with these stable identities so spreadsheet row sorting and key
            // reconstruction do not create false verification failures.
            List<string?> expectedIds = expected
                .Select(row => UserFixesGetTranslationVerificationKey(row.Key))
                .ToList();
            List<string?> actualIds = actual
                .Select(row => UserFixesGetTranslationVerificationKey(row.Key))
                .ToList();

            bool canCompareByIdentity = expectedIds.All(id => id != null) &&
                actualIds.All(id => id != null) &&
                expectedIds.Distinct(StringComparer.Ordinal).Count() == expectedIds.Count &&
                actualIds.Distinct(StringComparer.Ordinal).Count() == actualIds.Count;

            if (canCompareByIdentity)
            {
                var expectedById = new Dictionary<string, string>(StringComparer.Ordinal);
                var actualById = new Dictionary<string, string>(StringComparer.Ordinal);
                for (int index = 0; index < expected.Count; index++)
                    expectedById.Add(expectedIds[index]!, expected[index].Value);
                for (int index = 0; index < actual.Count; index++)
                    actualById.Add(actualIds[index]!, actual[index].Value);

                foreach (KeyValuePair<string, string> item in expectedById)
                {
                    if (!actualById.TryGetValue(item.Key, out string? actualValue))
                        return $"新 PCK 回讀結果缺少翻譯項目「{item.Key}」。";
                    if (!string.Equals(item.Value, actualValue, StringComparison.Ordinal))
                        return $"翻譯項目「{item.Key}」的文字與 CSV 不一致。";
                }

                return null;
            }

            // When CSV rows have missing/duplicate keys, the only safe fallback is
            // strict row-order comparison, because GDRE may apply those rows by index.
            for (int index = 0; index < expected.Count; index++)
            {
                if (!string.Equals(expected[index].Value, actual[index].Value, StringComparison.Ordinal))
                    return $"第 {index + 1:N0} 筆（依原始資料列順序）翻譯文字與 CSV 不一致。";
            }

            return null;
        }

        private static string? UserFixesGetTranslationVerificationKey(string key)
        {
            const string missingKeyPrefix = "<!MissingKey:";
            if (key.StartsWith(missingKeyPrefix, StringComparison.Ordinal))
            {
                int delimiter = key.IndexOf(':', missingKeyPrefix.Length);
                if (delimiter <= missingKeyPrefix.Length)
                    return null;

                string indexText = key[missingKeyPrefix.Length..delimiter];
                if (!int.TryParse(
                    indexText,
                    System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out int messageIndex))
                {
                    return null;
                }

                return "missing-index:" + messageIndex.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }

            return string.IsNullOrEmpty(key) ? null : "key:" + key;
        }

        private void UserFixesRunGdreProcess(ProcessStartInfo startInfo, Action<int> completed)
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

            try
            {
                if (!process.Start())
                    throw new InvalidOperationException("GDRE Tools 程式沒有成功啟動。");
            }
            catch
            {
                process.Dispose();
                throw;
            }

            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            _ = Task.Run(() =>
            {
                try
                {
                    process.WaitForExit();
                    // The second wait drains asynchronous OutputDataReceived/ErrorDataReceived callbacks.
                    process.WaitForExit();
                    int exitCode = process.ExitCode;
                    if (IsDisposed || !IsHandleCreated)
                        return;

                    try
                    {
                        BeginInvoke((Action)(() => completed(exitCode)));
                    }
                    catch (InvalidOperationException ex)
                    {
                        Program.Log(ex);
                    }
                }
                catch (Exception ex)
                {
                    Program.Log(ex);
                    try
                    {
                        if (!IsDisposed && IsHandleCreated)
                        {
                            BeginInvoke((Action)(() =>
                                Program.ShowMessage($"監看 GDRE 程序時發生錯誤。\r\n{ex.Message}", "GDRE 整合錯誤", MessageType.Error)));
                        }
                    }
                    catch (InvalidOperationException)
                    {
                        // The form may close while GDRE is still running.
                    }
                }
                finally
                {
                    process.Dispose();
                }
            });
        }

        private void UserFixesOpenContainingDirectory(string path)
        {
            string directory = Directory.Exists(path)
                ? path
                : (Path.GetDirectoryName(path) ?? AppContext.BaseDirectory);
            try
            {
                Process.Start(new ProcessStartInfo { FileName = directory, UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Program.Log(ex);
            }
        }

        private static void UserFixesTryDeleteDirectory(string directory)
        {
            try
            {
                if (Directory.Exists(directory))
                    Directory.Delete(directory, recursive: true);
            }
            catch (Exception ex)
            {
                Program.Log("無法清除 GDRE 暫存翻譯資料夾：" + ex.Message);
            }
        }

        private void UserFixesApplyGridLayout()
        {
            if (IsDisposed || dataGridView1.IsDisposed || dataGridView1.Columns.Count == 0)
                return;

            GUIConfig config = GUIConfig.Instance;
            config.MainFormGridColumnWidths ??= new Dictionary<string, int>();
            _userFixesApplyingGridLayout = true;
            try
            {
                dataGridView1.AllowUserToResizeColumns = true;
                dataGridView1.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;
                dataGridView1.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.None;
                dataGridView1.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.EnableResizing;
                dataGridView1.ColumnHeadersDefaultCellStyle.WrapMode = DataGridViewTriState.False;
                dataGridView1.ColumnHeadersDefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleLeft;
                dataGridView1.ColumnHeadersDefaultCellStyle.Padding = new Padding(6, 3, 6, 3);

                // Keep the original Explorer layout model: one-line headers, a wide path
                // column, and compact but readable metadata columns. The previous version
                // enabled WordBreak and allowed 56px columns, which made CJK headers wrap
                // one character per line. Never lower the minimum widths already measured
                // by ConfigureFeatureGridColumnWidths().
                foreach (DataGridViewColumn column in dataGridView1.Columns)
                {
                    column.AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
                    column.Resizable = DataGridViewTriState.True;
                    column.HeaderCell.Style.WrapMode = DataGridViewTriState.False;
                    column.HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleLeft;
                    column.HeaderCell.Style.Padding = new Padding(6, 3, 6, 3);

                    int standardMinimum = column.Name switch
                    {
                        "path" => 180,
                        "offset" => 96,
                        "size" => 70,
                        "encrypted" => 84,
                        "removal" => 98,
                        "extension" => 84,
                        _ => 56
                    };
                    int measuredMinimum = UserFixesMeasureSingleLineHeaderWidth(column);
                    int minimumWidth = Math.Max(Math.Max(column.MinimumWidth, standardMinimum), measuredMinimum);

                    // Increase an undersized column before raising MinimumWidth. This also
                    // repairs older settings.json values without requiring a manual reset.
                    if (column.Width < minimumWidth)
                        column.Width = minimumWidth;
                    column.MinimumWidth = minimumWidth;
                }

                foreach (KeyValuePair<string, int> savedWidth in config.MainFormGridColumnWidths)
                {
                    if (!dataGridView1.Columns.Contains(savedWidth.Key) || savedWidth.Value <= 0)
                        continue;

                    DataGridViewColumn column = dataGridView1.Columns[savedWidth.Key]!;
                    int restoredWidth = Math.Max(column.MinimumWidth, savedWidth.Value);
                    if (column.Width != restoredWidth)
                        column.Width = restoredWidth;
                }

                int minimumHeaderHeight = UserFixesGetMinimumGridHeaderHeight();
                dataGridView1.ColumnHeadersHeight = Math.Max(
                    minimumHeaderHeight,
                    Math.Clamp(config.MainFormGridHeaderHeight, minimumHeaderHeight, 160));
                _userFixesPathColumnManualWidth = config.MainFormGridPathColumnManualWidth;
            }
            finally
            {
                _userFixesApplyingGridLayout = false;
            }

            if (!_userFixesPathColumnManualWidth)
                UserFixesFitPathColumnToAvailableWidth();
        }

        private int UserFixesMeasureSingleLineHeaderWidth(DataGridViewColumn column)
        {
            if (string.IsNullOrEmpty(column.HeaderText))
                return 56;

            Font headerFont = column.HeaderCell.Style.Font ??
                dataGridView1.ColumnHeadersDefaultCellStyle.Font ?? dataGridView1.Font;
            Size measured = TextRenderer.MeasureText(
                column.HeaderText,
                headerFont,
                new Size(4096, Math.Max(100, headerFont.Height * 3)),
                TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

            // Reserve room for cell padding, the sort glyph, and DPI/border rounding.
            Padding padding = column.HeaderCell.Style.Padding;
            return checked(measured.Width + padding.Horizontal + 28);
        }

        private int UserFixesGetMinimumGridHeaderHeight()
        {
            int maximumTextHeight = 0;
            foreach (DataGridViewColumn column in dataGridView1.Columns)
            {
                if (!column.Visible || string.IsNullOrEmpty(column.HeaderText))
                    continue;

                Font headerFont = column.HeaderCell.Style.Font ??
                    dataGridView1.ColumnHeadersDefaultCellStyle.Font ?? dataGridView1.Font;
                Size measured = TextRenderer.MeasureText(
                    column.HeaderText,
                    headerFont,
                    new Size(4096, Math.Max(100, headerFont.Height * 3)),
                    TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                maximumTextHeight = Math.Max(maximumTextHeight, measured.Height);
            }

            if (maximumTextHeight == 0)
            {
                Font headerFont = dataGridView1.ColumnHeadersDefaultCellStyle.Font ?? dataGridView1.Font;
                maximumTextHeight = TextRenderer.MeasureText(
                    "Ag",
                    headerFont,
                    new Size(4096, Math.Max(100, headerFont.Height * 3)),
                    TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Height;
            }

            // No multi-line wrapping: the minimum is one text line plus vertical padding.
            return Math.Clamp(maximumTextHeight + 18, 32, 120);
        }

        private void UserFixesEnsureGridHeaderHeight()
        {
            if (_userFixesApplyingGridLayout || _userFixesApplyingHeaderHeight || dataGridView1.IsDisposed)
                return;

            int minimumHeight = UserFixesGetMinimumGridHeaderHeight();
            if (dataGridView1.ColumnHeadersHeight >= minimumHeight)
                return;

            _userFixesApplyingHeaderHeight = true;
            try
            {
                dataGridView1.ColumnHeadersHeight = minimumHeight;
            }
            finally
            {
                _userFixesApplyingHeaderHeight = false;
            }
        }

        private void UserFixesGrid_ColumnHeadersHeightChanged(object? sender, EventArgs e)
        {
            UserFixesEnsureGridHeaderHeight();
        }

        private void UserFixesGrid_ColumnWidthChanged(object? sender, DataGridViewColumnEventArgs e)
        {
            if (_userFixesApplyingGridLayout || dataGridView1.IsDisposed)
                return;

            UserFixesEnsureGridHeaderHeight();
            GUIConfig.Instance.MainFormGridColumnWidths ??= new Dictionary<string, int>();
            GUIConfig.Instance.MainFormGridColumnWidths[e.Column.Name] = e.Column.Width;

            if (e.Column.Name == "path")
            {
                _userFixesPathColumnManualWidth = true;
                GUIConfig.Instance.MainFormGridPathColumnManualWidth = true;
                return;
            }

            UserFixesSchedulePathColumnFit();
        }

        private void UserFixesSchedulePathColumnFit()
        {
            if (_userFixesPathColumnManualWidth || _userFixesApplyingGridLayout ||
                _userFixesPathFitPending || !IsHandleCreated || IsDisposed)
                return;

            _userFixesPathFitPending = true;
            try
            {
                BeginInvoke((Action)(() =>
                {
                    _userFixesPathFitPending = false;
                    UserFixesFitPathColumnToAvailableWidth();
                }));
            }
            catch (InvalidOperationException ex)
            {
                _userFixesPathFitPending = false;
                Program.Log(ex);
            }
        }

        private void UserFixesGrid_Resize(object? sender, EventArgs e)
        {
            if (!_userFixesPathColumnManualWidth && !_userFixesApplyingGridLayout)
                UserFixesFitPathColumnToAvailableWidth();
            UserFixesEnsureGridHeaderHeight();
        }

        private void UserFixesFitPathColumnToAvailableWidth()
        {
            if (_userFixesPathColumnManualWidth || _userFixesApplyingGridLayout ||
                dataGridView1.IsDisposed || !dataGridView1.IsHandleCreated ||
                !dataGridView1.Columns.Contains("path"))
                return;

            DataGridViewColumn pathColumn = dataGridView1.Columns["path"]!;
            int available = dataGridView1.ClientSize.Width - dataGridView1.RowHeadersWidth - 8;
            foreach (DataGridViewColumn column in dataGridView1.Columns)
            {
                if (column.Visible && column.Name != "path")
                    available -= column.Width;
            }

            int verticalScrollBarWidth = dataGridView1.Controls.OfType<VScrollBar>()
                .Where(scrollBar => scrollBar.Visible)
                .Sum(scrollBar => scrollBar.Width);
            available -= verticalScrollBarWidth;

            _userFixesApplyingGridLayout = true;
            try
            {
                pathColumn.Width = Math.Max(pathColumn.MinimumWidth, available);
            }
            finally
            {
                _userFixesApplyingGridLayout = false;
            }
        }

        private void UserFixesSaveGridLayout(object? sender, FormClosingEventArgs e)
        {
            if (dataGridView1.IsDisposed)
                return;

            GUIConfig config = GUIConfig.Instance;
            config.MainFormGridColumnWidths ??= new Dictionary<string, int>();
            foreach (DataGridViewColumn column in dataGridView1.Columns)
                config.MainFormGridColumnWidths[column.Name] = column.Width;

            config.MainFormGridPathColumnManualWidth = _userFixesPathColumnManualWidth;
            config.MainFormGridHeaderHeight = Math.Max(
                UserFixesGetMinimumGridHeaderHeight(),
                dataGridView1.ColumnHeadersHeight);
            config.Save();
        }
    }
}
