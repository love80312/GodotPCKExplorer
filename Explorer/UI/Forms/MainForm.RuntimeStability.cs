using System;
using System.IO;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Drawing;
using System.Linq;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Threading;
using System.Windows.Forms;
using GodotPCKExplorer.GlobalShared;

namespace GodotPCKExplorer.UI
{
    /// <summary>
    /// Applies the final Explorer grid layout after all legacy Shown handlers have run,
    /// and routes translation patching through GDRE resource generation followed by the
    /// existing GodotPCKExplorer PCK writer. The original GDRE recovery/export command
    /// remains unchanged and continues to produce CSV files.
    /// </summary>
    public partial class ExplorerMainForm
    {
        private bool _runtimeStabilityInstalled;
        private bool _runtimeGridLayoutApplying;
        private bool _runtimeHeaderHeightApplying;
        private bool _runtimeHeaderUserResizing;

#pragma warning disable CA2255 // This is a WinForms application module; installation waits for its main form.
        [ModuleInitializer]
        internal static void InitializeRuntimeStability()
        {
            Application.Idle += RuntimeStability_ApplicationIdle;
        }
#pragma warning restore CA2255

        private static void RuntimeStability_ApplicationIdle(object? sender, EventArgs e)
        {
            foreach (Form form in Application.OpenForms.Cast<Form>().ToArray())
            {
                if (form is not ExplorerMainForm explorer || !explorer.Visible ||
                    !explorer.IsHandleCreated || explorer.IsDisposed)
                    continue;

                explorer.InstallRuntimeStability();
                Application.Idle -= RuntimeStability_ApplicationIdle;
                return;
            }
        }

        private void InstallRuntimeStability()
        {
            if (_runtimeStabilityInstalled || IsDisposed || dataGridView1.IsDisposed ||
                cms_table_row.IsDisposed)
                return;

            _runtimeStabilityInstalled = true;

            // The legacy Shown/layout handlers can reapply fixed header sizing. Install after the
            // initial form display so the final user-configured state wins.
            dataGridView1.AllowUserToResizeColumns = true;
            dataGridView1.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.EnableResizing;
            dataGridView1.ColumnHeadersDefaultCellStyle.WrapMode = DataGridViewTriState.False;
            dataGridView1.ColumnHeadersDefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleLeft;

            dataGridView1.ColumnHeadersHeightChanged += RuntimeGrid_ColumnHeadersHeightChanged;
            dataGridView1.MouseDown += RuntimeGrid_MouseDown;
            dataGridView1.MouseUp += RuntimeGrid_MouseUp;
            dataGridView1.MouseCaptureChanged += RuntimeGrid_MouseCaptureChanged;

            // Font changes call ConfigureFeatureGridColumnWidths again. Reapply saved
            // widths after the original menu action has completed.
            foreach (ToolStripMenuItem item in integrationToolStripMenuItem.DropDownItems.OfType<ToolStripMenuItem>())
            {
                if (item.Text == "介面字型與大小..." || item.Text == "重設介面字型")
                    item.Click += RuntimeGrid_FontMenuClicked;
            }

            ReplaceTranslationPatchMenuHandler();
            RuntimeGrid_ApplySavedLayout();
        }

        private void ReplaceTranslationPatchMenuHandler()
        {
            ToolStripMenuItem? patchItem = cms_table_row.Items
                .OfType<ToolStripMenuItem>()
                .FirstOrDefault(item =>
                    item.Text?.StartsWith("使用 CSV 修補翻譯", StringComparison.Ordinal) == true ||
                    item.Text?.StartsWith("CSV → GDRE", StringComparison.Ordinal) == true);

            if (patchItem == null)
            {
                Program.Log("找不到既有的 CSV 翻譯修補選單；未安裝新的翻譯回填流程。");
                return;
            }

            // Remove only the previous application handler. The item and its existing
            // context-menu enable/disable logic are retained.
            patchItem.Click -= UserFixesPatchTranslation_Click;
            patchItem.Click += RuntimeFixesPatchTranslation_Click;
            patchItem.Text = "CSV → GDRE 產生 .translation → Explorer 建立新 PCK...";
            patchItem.ToolTipText = "GDRE 負責讀取 CSV 並產生 .translation；GodotPCKExplorer 只替換所選 PCK 項目並重新封裝、驗證。";
        }

        private void RuntimeGrid_FontMenuClicked(object? sender, EventArgs e)
        {
            if (IsDisposed || !IsHandleCreated)
                return;

            try
            {
                BeginInvoke((Action)RuntimeGrid_ApplySavedLayout);
            }
            catch (InvalidOperationException ex)
            {
                Program.Log(ex);
            }
        }

        private void RuntimeGrid_ApplySavedLayout()
        {
            if (IsDisposed || dataGridView1.IsDisposed || dataGridView1.Columns.Count == 0)
                return;

            GUIConfig config = GUIConfig.Instance;
            config.MainFormGridColumnWidths ??= new Dictionary<string, int>();
            _runtimeGridLayoutApplying = true;
            bool previousGridLayoutState = _userFixesApplyingGridLayout;
            _userFixesApplyingGridLayout = true;
            try
            {
                dataGridView1.AllowUserToResizeColumns = true;
                dataGridView1.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;
                dataGridView1.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.EnableResizing;
                dataGridView1.ColumnHeadersDefaultCellStyle.WrapMode = DataGridViewTriState.False;
                dataGridView1.ColumnHeadersDefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleLeft;

                foreach (DataGridViewColumn column in dataGridView1.Columns)
                {
                    column.HeaderCell.Style.WrapMode = DataGridViewTriState.False;
                    column.HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleLeft;

                    Font font = column.HeaderCell.Style.Font ??
                        dataGridView1.ColumnHeadersDefaultCellStyle.Font ?? dataGridView1.Font;
                    Padding padding = column.HeaderCell.Style.Padding;
                    if (padding == Padding.Empty)
                        padding = dataGridView1.ColumnHeadersDefaultCellStyle.Padding;

                    Size measured = TextRenderer.MeasureText(
                        column.HeaderText ?? string.Empty,
                        font,
                        new Size(4096, Math.Max(100, font.Height * 3)),
                        TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                    int measuredMinimum = checked(measured.Width + padding.Horizontal + 30);
                    int standardMinimum = column.Name switch
                    {
                        "path" => 210,
                        "offset" => 96,
                        "size" => 70,
                        "encrypted" => 84,
                        "removal" => 98,
                        "extension" => 84,
                        _ => 56
                    };
                    int minimumWidth = Math.Max(column.MinimumWidth,
                        Math.Max(standardMinimum, measuredMinimum));

                    // Set a sufficient width before the new minimum to avoid a narrow
                    // restored setting clipping CJK header text.
                    if (column.Width < minimumWidth)
                        column.Width = minimumWidth;
                    column.MinimumWidth = minimumWidth;
                    column.Resizable = DataGridViewTriState.True;
                    column.AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
                }

                bool manualPathWidth = config.MainFormGridPathColumnManualWidth;
                if (dataGridView1.Columns.Contains("path"))
                {
                    DataGridViewColumn pathColumn = dataGridView1.Columns["path"]!;
                    if (manualPathWidth)
                    {
                        pathColumn.AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
                        if (config.MainFormGridColumnWidths.TryGetValue("path", out int savedPathWidth) && savedPathWidth > 0)
                            pathColumn.Width = Math.Max(pathColumn.MinimumWidth, savedPathWidth);
                    }
                    else
                    {
                        pathColumn.AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
                        pathColumn.FillWeight = 100F;
                    }
                }

                foreach (KeyValuePair<string, int> savedWidth in config.MainFormGridColumnWidths)
                {
                    if (savedWidth.Key == "path" && !manualPathWidth)
                        continue;
                    if (savedWidth.Value <= 0 || !dataGridView1.Columns.Contains(savedWidth.Key))
                        continue;

                    DataGridViewColumn column = dataGridView1.Columns[savedWidth.Key]!;
                    column.Width = Math.Max(column.MinimumWidth, savedWidth.Value);
                }

                RuntimeGrid_ApplyHeaderHeight(Math.Max(
                    config.MainFormGridHeaderHeight,
                    RuntimeGrid_GetMinimumHeaderHeight()));
                _userFixesPathColumnManualWidth = manualPathWidth;
            }
            finally
            {
                _userFixesApplyingGridLayout = previousGridLayoutState;
                _runtimeGridLayoutApplying = false;
            }

            if (!_userFixesPathColumnManualWidth)
                UserFixesFitPathColumnToAvailableWidth();

            dataGridView1.Invalidate();
        }

        private int RuntimeGrid_GetMinimumHeaderHeight()
        {
            int maximumTextHeight = 0;
            foreach (DataGridViewColumn column in dataGridView1.Columns)
            {
                if (!column.Visible || string.IsNullOrEmpty(column.HeaderText))
                    continue;

                Font font = column.HeaderCell.Style.Font ??
                    dataGridView1.ColumnHeadersDefaultCellStyle.Font ?? dataGridView1.Font;
                Size measured = TextRenderer.MeasureText(
                    column.HeaderText,
                    font,
                    new Size(4096, Math.Max(100, font.Height * 3)),
                    TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                maximumTextHeight = Math.Max(maximumTextHeight, measured.Height);
            }

            int verticalPadding = dataGridView1.ColumnHeadersDefaultCellStyle.Padding.Vertical;
            foreach (DataGridViewColumn column in dataGridView1.Columns)
            {
                if (column.Visible)
                    verticalPadding = Math.Max(verticalPadding, column.HeaderCell.Style.Padding.Vertical);
            }

            return Math.Max(32, maximumTextHeight + verticalPadding + 8);
        }

        private void RuntimeGrid_ApplyHeaderHeight(int height)
        {
            if (dataGridView1.IsDisposed)
                return;

            int target = Math.Max(32, Math.Max(height, RuntimeGrid_GetMinimumHeaderHeight()));
            if (dataGridView1.ColumnHeadersHeight == target)
                return;

            _runtimeHeaderHeightApplying = true;
            try
            {
                dataGridView1.ColumnHeadersHeight = target;
                dataGridView1.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.EnableResizing;
            }
            finally
            {
                _runtimeHeaderHeightApplying = false;
            }
        }

        private void RuntimeGrid_ColumnHeadersHeightChanged(object? sender, EventArgs e)
        {
            if (_runtimeHeaderHeightApplying || _runtimeGridLayoutApplying || dataGridView1.IsDisposed)
                return;

            int minimum = RuntimeGrid_GetMinimumHeaderHeight();
            GUIConfig config = GUIConfig.Instance;
            if (_runtimeHeaderUserResizing)
            {
                if (dataGridView1.ColumnHeadersHeight < minimum)
                    RuntimeGrid_ApplyHeaderHeight(minimum);
                else
                    config.MainFormGridHeaderHeight = dataGridView1.ColumnHeadersHeight;
                return;
            }

            // Other legacy layout methods still set a fixed 34–42px header. Treat those
            // as layout resets, not as a user resize, and restore the persisted height.
            int required = Math.Max(minimum, config.MainFormGridHeaderHeight);
            if (dataGridView1.ColumnHeadersHeight < required)
                RuntimeGrid_ApplyHeaderHeight(required);
            else if (dataGridView1.ColumnHeadersHeight > config.MainFormGridHeaderHeight)
                config.MainFormGridHeaderHeight = dataGridView1.ColumnHeadersHeight;
        }

        private void RuntimeGrid_MouseDown(object? sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && e.Y >= dataGridView1.ColumnHeadersHeight - 6 &&
                e.Y <= dataGridView1.ColumnHeadersHeight + 6)
                _runtimeHeaderUserResizing = true;
        }

        private void RuntimeGrid_MouseUp(object? sender, MouseEventArgs e)
        {
            if (!_runtimeHeaderUserResizing)
                return;

            _runtimeHeaderUserResizing = false;
            RuntimeGrid_ColumnHeadersHeightChanged(sender, EventArgs.Empty);
        }

        private void RuntimeGrid_MouseCaptureChanged(object? sender, EventArgs e)
        {
            if (!_runtimeHeaderUserResizing || dataGridView1.Capture)
                return;

            _runtimeHeaderUserResizing = false;
            RuntimeGrid_ColumnHeadersHeightChanged(sender, EventArgs.Empty);
        }

        private void RuntimeFixesPatchTranslation_Click(object? sender, EventArgs e)
        {
            PCKReaderFile? targetFile = UserFixesGetContextFile();
            if (targetFile == null ||
                !Path.GetExtension(targetFile.FilePath).Equals(".translation", StringComparison.OrdinalIgnoreCase))
            {
                Program.ShowMessage("請先在檔案清單中右鍵選取一個 .translation 檔案。", "CSV 翻譯修補", MessageType.Info);
                return;
            }

            RuntimeFixesStartTranslationPatch(targetFile);
        }

        private void RuntimeFixesStartTranslationPatch(PCKReaderFile targetFile)
        {
            string translationVirtualPath = targetFile.FilePath.Replace('\\', '/');
            if (!translationVirtualPath.StartsWith("res://", StringComparison.OrdinalIgnoreCase) ||
                translationVirtualPath.IndexOfAny(new[] { '*', '?', '[', ']' }) >= 0)
            {
                Program.ShowMessage("所選翻譯資源沒有可安全對應的 res:// 路徑，或路徑包含 GDRE glob 保留字。", "翻譯修補路徑錯誤", MessageType.Warning);
                return;
            }

            if (!pckReader.IsOpened || string.IsNullOrWhiteSpace(pckReader.PackPath) ||
                !File.Exists(pckReader.PackPath) ||
                !Path.GetExtension(pckReader.PackPath).Equals(".pck", StringComparison.OrdinalIgnoreCase) ||
                pckReader.PCK_Embedded || pckReader.PCK_IsSparseBundle)
            {
                Program.ShowMessage("目前流程只支援一般、非嵌入式的 .pck 封包；EXE、APK／AAB、Sparse Bundle 暫不使用這個重建流程。", "翻譯修補格式限制", MessageType.Warning);
                return;
            }

            if (!pckReader.Files.TryGetValue(translationVirtualPath, out _))
            {
                Program.ShowMessage("所選 .translation 不在目前開啟的 PCK 索引中，已取消以避免替換錯誤檔案。", "翻譯資源不存在", MessageType.Warning);
                return;
            }

            string? executable = FeatureGetGdreExecutablePath();
            if (executable == null)
                return;

            using var csvDialog = new OpenFileDialog
            {
                Title = "選取 GDRE 匯出的翻譯 CSV",
                Filter = "CSV 翻譯檔|*.csv|所有檔案|*.*",
                CheckFileExists = true,
                Multiselect = false,
                InitialDirectory = Path.GetDirectoryName(pckReader.PackPath) ?? AppContext.BaseDirectory
            };
            if (csvDialog.ShowDialog(this) != DialogResult.OK)
                return;

            string csvPath = Path.GetFullPath(csvDialog.FileName);
            string? sourcePath = UserFixesTryGetSourceVirtualPathFromMetadata(csvPath)
                ?? UserFixesFindRememberedTranslationSourcePath(csvPath)
                ?? UserFixesPromptTranslationSourcePath(translationVirtualPath);
            if (sourcePath == null)
                return;

            if (csvPath.Contains('=') || sourcePath.Contains('='))
            {
                Program.ShowMessage("CSV 檔案路徑或 PCK 內部來源路徑包含等號（=），與 GDRE --patch-translations 的參數格式衝突。請先移動／更名。", "翻譯修補路徑限制", MessageType.Warning);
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
                Program.ShowMessage($"無法讀取 CSV 標題或 key 欄位。\r\n{ex.Message}", "CSV 格式錯誤", MessageType.Error);
                return;
            }

            string? detectedLocale = UserFixesGetLocaleFromTranslationPath(translationVirtualPath);
            string? selectedLocale = detectedLocale == null
                ? (locales.Count == 1 ? locales[0] : null)
                : locales.FirstOrDefault(locale => locale.Equals(detectedLocale, StringComparison.OrdinalIgnoreCase));
            if (selectedLocale == null)
            {
                Program.ShowMessage(
                    (detectedLocale == null
                        ? "無法從所選 .translation 檔名判斷語系，且 CSV 含有多個語系欄位。"
                        : $"所選資源的語系為「{detectedLocale}」，但 CSV 沒有完全相同的語系欄位。") +
                    "\r\n\r\nCSV 語系：" + string.Join(", ", locales),
                    "無法判定目標語系",
                    MessageType.Warning);
                return;
            }

            DialogResult confirm = MessageBox.Show(
                this,
                $"來源 PCK：\r\n{pckReader.PackPath}\r\n\r\n替換項目：\r\n{translationVirtualPath}\r\n\r\n目標語系：{selectedLocale}\r\nCSV 來源：{sourcePath}\r\n\r\n流程：GDRE 只產生 .translation；GodotPCKExplorer 替換同一路徑並建立新 PCK。\r\n原始 PCK 不會被覆寫。\r\n\r\n是否繼續？",
                "確認翻譯回填目標",
                MessageBoxButtons.OKCancel,
                MessageBoxIcon.Information,
                MessageBoxDefaultButton.Button1);
            if (confirm != DialogResult.OK)
                return;

            byte[]? encryptionKey = pckReader.ReceivedEncryptionKey;
            if (pckReader.IsEncrypted && encryptionKey is not { Length: 32 })
            {
                PCKReaderEncryptionKeyResult keyResult = GetEncryptionKey();
                if (keyResult.IsCancelled)
                    return;

                try
                {
                    encryptionKey = PCKUtils.HexStringToByteArray(keyResult.Key);
                }
                catch (Exception ex)
                {
                    Program.ShowMessage($"AES-256 金鑰格式錯誤。\r\n{ex.Message}", "加密金鑰錯誤", MessageType.Error);
                    return;
                }

                if (encryptionKey is not { Length: 32 })
                {
                    Program.ShowMessage("此 PCK 含有加密資料，必須提供 64 個十六進位字元的 AES-256 金鑰。", "缺少加密金鑰", MessageType.Warning);
                    return;
                }
            }

            string packDirectory = Path.GetDirectoryName(pckReader.PackPath) ?? AppContext.BaseDirectory;
            string packName = Path.GetFileNameWithoutExtension(pckReader.PackPath);
            using var outputDialog = new SaveFileDialog
            {
                Title = "將替換翻譯後的 PCK 另存新檔",
                Filter = "Godot PCK 封包|*.pck",
                DefaultExt = "pck",
                AddExtension = true,
                OverwritePrompt = true,
                InitialDirectory = packDirectory,
                FileName = packName + "_translation_patched.pck"
            };
            if (outputDialog.ShowDialog(this) != DialogResult.OK)
                return;

            string outputPath = Path.GetFullPath(outputDialog.FileName);
            if (string.Equals(outputPath, Path.GetFullPath(pckReader.PackPath), StringComparison.OrdinalIgnoreCase))
            {
                Program.ShowMessage("輸出 PCK 不可與原始封包相同。", "翻譯修補路徑錯誤", MessageType.Warning);
                return;
            }

            string temporaryDirectory = Path.Combine(GlobalConstants.TempPath,
                "GDRE_TranslationCompile_" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(temporaryDirectory);
                ProcessStartInfo startInfo = FeatureCreateGdreProcessStartInfo(executable);
                startInfo.ArgumentList.Add("--headless");
                // Deliberately use --pck, not --pck-patch. GDRE performs only the
                // CSV-to-Translation resource conversion; Explorer writes the PCK.
                startInfo.ArgumentList.Add($"--pck={pckReader.PackPath}");
                startInfo.ArgumentList.Add($"--patch-translations={csvPath}={sourcePath}");
                startInfo.ArgumentList.Add($"--locales={selectedLocale}");
                startInfo.ArgumentList.Add($"--output={temporaryDirectory}");
                if (encryptionKey is { Length: 32 })
                    startInfo.ArgumentList.Add($"--key={Convert.ToHexString(encryptionKey)}");

                UserFixesRunGdreProcess(startInfo, exitCode =>
                {
                    if (exitCode != 0)
                    {
                        Program.ShowMessage(
                            $"GDRE 將 CSV 編譯成 .translation 失敗，結束代碼：{exitCode}。\r\n暫存輸出保留於：\r\n{temporaryDirectory}\r\n請查看 GDRE 記錄。",
                            "GDRE 翻譯資源產生失敗",
                            MessageType.Error);
                        return;
                    }

                    string relativeTranslationPath = translationVirtualPath["res://".Length..]
                        .Replace('/', Path.DirectorySeparatorChar);
                    string generatedTranslationPath = Path.GetFullPath(Path.Combine(temporaryDirectory, relativeTranslationPath));
                    string normalizedRoot = Path.GetFullPath(temporaryDirectory) + Path.DirectorySeparatorChar;
                    if (!generatedTranslationPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase) ||
                        !File.Exists(generatedTranslationPath) || new FileInfo(generatedTranslationPath).Length == 0)
                    {
                        string[] available = Directory.GetFiles(temporaryDirectory, "*.translation", SearchOption.AllDirectories);
                        Program.ShowMessage(
                            $"GDRE 結束代碼為 0，但沒有在所選資源的原始路徑產生非空 .translation。\r\n目標：{translationVirtualPath}\r\n預期位置：{generatedTranslationPath}\r\nGDRE 產生的翻譯檔：{available.Length}\r\n暫存輸出保留於：{temporaryDirectory}",
                            "翻譯資源路徑不符",
                            MessageType.Warning);
                        return;
                    }

                    UserFixesRememberTranslationSourcePath(csvPath, sourcePath);
                    RuntimeFixesBuildAndVerifyPck(
                        generatedTranslationPath,
                        temporaryDirectory,
                        translationVirtualPath,
                        outputPath,
                        encryptionKey,
                        (verified, message) =>
                        {
                            if (verified)
                            {
                                Program.ShowMessage(
                                    $"翻譯回填完成。\r\n\r\nGDRE：CSV 已產生 .translation\r\nGodotPCKExplorer：已替換相同的 PCK 路徑\r\n驗證：重新開啟新 PCK、解壓目標翻譯並比較 SHA-256，一致\r\n語系：{selectedLocale}\r\n{message}\r\n\r\n新 PCK：\r\n{outputPath}",
                                    "翻譯 PCK 建立及驗證成功",
                                    MessageType.Info);
                                UserFixesTryDeleteDirectory(temporaryDirectory);
                                UserFixesOpenContainingDirectory(outputPath);
                            }
                            else
                            {
                                Program.ShowMessage(
                                    $"新 PCK 未通過驗證，不可取代原始封包。\r\n\r\n原因：{message}\r\n新 PCK：\r\n{outputPath}\r\nGDRE 暫存資源：\r\n{temporaryDirectory}",
                                    "翻譯 PCK 驗證失敗",
                                    MessageType.Warning);
                            }
                        });
                });
            }
            catch (Exception ex)
            {
                Program.Log(ex);
                Program.ShowMessage($"無法啟動 GDRE 翻譯資源產生流程。\r\n{ex.Message}\r\n暫存位置：{temporaryDirectory}", "CSV 翻譯修補失敗", MessageType.Error);
            }
        }

        private void RuntimeFixesBuildAndVerifyPck(
            string generatedTranslationPath,
            string generatedRoot,
            string translationVirtualPath,
            string outputPath,
            byte[]? encryptionKey,
            Action<bool, string> completed)
        {
            bool packSucceeded = false;
            string packError = string.Empty;
            try
            {
                if (!pckReader.Files.TryGetValue(translationVirtualPath, out PCKReaderFile? originalTarget))
                {
                    completed(false, "重新建立封包前，來源 PCK 已沒有原始目標翻譯項目。");
                    return;
                }

                string? keyHex = encryptionKey is { Length: 32 }
                    ? Convert.ToHexString(encryptionKey)
                    : null;

                // Dictionary creation, MD5 calculation, and all source PCK block reads
                // run under the existing cancellable progress worker, not the UI thread.
                Program.DoTaskWithProgressBar(token =>
                {
                    try
                    {
                        if (token.IsCancellationRequested)
                        {
                            packError = "PCK 封裝已取消。";
                            return;
                        }

                        var replacement = new PCKPackerRegularFile(generatedTranslationPath, generatedRoot);
                        replacement.UpdateFileInfo(pckReader.PCK_Version);
                        if (!string.Equals(replacement.Path, translationVirtualPath, StringComparison.Ordinal))
                        {
                            packError = $"GDRE 產生檔案的封包路徑為「{replacement.Path}」，與右鍵選取的「{translationVirtualPath}」不同；已停止，沒有替換其他項目。";
                            return;
                        }

                        // Preserve the original target entry's per-file encryption flag.
                        // All other entries remain PCKPackerPCKFile objects and are copied
                        // as encoded blocks, without extracting the entire source PCK.
                        replacement.IsEncrypted = originalTarget.IsEncrypted;
                        var files = new Dictionary<string, PCKPackerFile>(pckReader.Files.Count, StringComparer.Ordinal);
                        foreach (KeyValuePair<string, PCKReaderFile> entry in pckReader.Files)
                        {
                            if (token.IsCancellationRequested)
                            {
                                packError = "整理原始 PCK 項目時已取消。";
                                return;
                            }
                            files.Add(entry.Key, new PCKPackerPCKFile(entry.Value));
                        }
                        files[translationVirtualPath] = replacement;

                        packSucceeded = PCKActions.Pack(
                            files.Values,
                            outputPath,
                            pckReader.PCK_Version.ToString(),
                            alignment: 16,
                            embed: false,
                            encKey: keyHex,
                            encIndex: pckReader.IsEncryptedIndex,
                            cancellationToken: token);
                    }
                    catch (Exception ex)
                    {
                        packError = ex.Message;
                        Program.Log(ex);
                    }
                }, this);

                if (!packSucceeded || !File.Exists(outputPath) || new FileInfo(outputPath).Length == 0)
                {
                    completed(false, packError.Length == 0
                        ? "GodotPCKExplorer PCK 封裝失敗或沒有產生非空輸出檔。"
                        : packError);
                    return;
                }

                string verifyDirectory = Path.Combine(GlobalConstants.TempPath,
                    "PCK_TranslationVerify_" + Guid.NewGuid().ToString("N"));
                bool verifySucceeded = false;
                string verifyMessage = string.Empty;
                try
                {
                    Directory.CreateDirectory(verifyDirectory);
                    Program.DoTaskWithProgressBar(token =>
                    {
                        try
                        {
                            if (token.IsCancellationRequested)
                            {
                                verifyMessage = "新 PCK 回讀驗證已取消。";
                                return;
                            }

                            using var verifyReader = new PCKReader();
                            PCKReaderEncryptionKeyResult GetVerifyKey() => new()
                            {
                                Key = keyHex
                            };

                            bool opened = verifyReader.OpenFile(
                                outputPath,
                                show_NotPCKError: false,
                                logFileNamesProgress: false,
                                getEncryptionKey: GetVerifyKey,
                                cancellationToken: token);
                            if (!opened)
                            {
                                verifyMessage = "新 PCK 無法由 GodotPCKExplorer 重新開啟；索引／封包結構驗證失敗。";
                                return;
                            }

                            if (verifyReader.PCK_Version != pckReader.PCK_Version ||
                                verifyReader.Files.Count != pckReader.Files.Count)
                            {
                                verifyMessage =
                                    $"新 PCK 的版本或檔案數量與來源不一致。來源：{pckReader.PCK_Version}／{pckReader.Files.Count:N0}，新檔：{verifyReader.PCK_Version}／{verifyReader.Files.Count:N0}。";
                                return;
                            }

                            if (!verifyReader.Files.TryGetValue(translationVirtualPath, out PCKReaderFile? patchedTranslation))
                            {
                                verifyMessage = $"新 PCK 索引中找不到替換後的翻譯項目：{translationVirtualPath}。";
                                return;
                            }

                            long generatedLength = new FileInfo(generatedTranslationPath).Length;
                            if (patchedTranslation.Size != generatedLength)
                            {
                                verifyMessage =
                                    $"新 PCK 翻譯項目大小不一致。GDRE 產生：{generatedLength:N0} bytes；PCK 索引：{patchedTranslation.Size:N0} bytes。";
                                return;
                            }

                            bool extracted = verifyReader.ExtractFiles(
                                new[] { translationVirtualPath },
                                out List<string> extractedFiles,
                                out List<string> failedFiles,
                                verifyDirectory,
                                overwriteExisting: true,
                                checkMD5: true,
                                getEncryptionKey: GetVerifyKey,
                                noKeyMode: PCKExtractNoEncryptionKeyMode.Cancel,
                                cancellationToken: token);

                            if (!extracted || failedFiles.Count != 0 || extractedFiles.Count != 1)
                            {
                                verifyMessage =
                                    $"新 PCK 的翻譯資源無法成功解壓／MD5 檢查。成功：{extractedFiles.Count}，失敗：{failedFiles.Count}。";
                                return;
                            }

                            string expectedExtractedPath = Path.Combine(
                                verifyDirectory,
                                translationVirtualPath["res://".Length..].Replace('/', Path.DirectorySeparatorChar));
                            string actualExtractedPath = File.Exists(expectedExtractedPath)
                                ? expectedExtractedPath
                                : extractedFiles.FirstOrDefault(File.Exists) ?? string.Empty;
                            if (string.IsNullOrEmpty(actualExtractedPath) || !File.Exists(actualExtractedPath))
                            {
                                verifyMessage = "PCKReader 回報解壓成功，但找不到實際輸出的翻譯檔案。";
                                return;
                            }

                            byte[] sourceHash = RuntimeFixesComputeSha256(generatedTranslationPath);
                            byte[] packedHash = RuntimeFixesComputeSha256(actualExtractedPath);
                            if (!CryptographicOperations.FixedTimeEquals(sourceHash, packedHash))
                            {
                                verifyMessage = "新 PCK 解壓出的 .translation 與 GDRE 產生的檔案 SHA-256 不一致。";
                                return;
                            }

                            verifySucceeded = true;
                            verifyMessage =
                                $"已保留原始 {pckReader.Files.Count:N0} 個 PCK 項目，只替換「{translationVirtualPath}」。目標資源大小 {generatedLength:N0} bytes；解壓後 SHA-256 完全一致。";
                        }
                        catch (Exception ex)
                        {
                            verifyMessage = $"新 PCK 回讀／解壓驗證發生例外：{ex.Message}";
                            Program.Log(ex);
                        }
                    }, this);

                    completed(verifySucceeded, verifyMessage);
                }
                finally
                {
                    UserFixesTryDeleteDirectory(verifyDirectory);
                }
            }
            catch (Exception ex)
            {
                Program.Log(ex);
                completed(false, $"建立或驗證新 PCK 時發生例外：{ex.Message}");
            }
        }

        private static byte[] RuntimeFixesComputeSha256(string path)
        {
            using FileStream stream = File.OpenRead(path);
            return SHA256.HashData(stream);
        }
    }
}
