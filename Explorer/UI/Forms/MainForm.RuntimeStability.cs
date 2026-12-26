using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows.Forms;
using GodotPCKExplorer.GlobalShared;

namespace GodotPCKExplorer.UI
{
    /// <summary>
    /// Stabilizes the DataGridView column-header layout and integrates translation
    /// patching with GDRE's supported --pck-patch + --patch-translations workflow.
    /// GDRE compiles the .translation resource and updates project.godot; this
    /// application verifies the generated PCK and the translation values read back by GDRE.
    /// </summary>
    public partial class ExplorerMainForm
    {
        private bool _runtimeStabilityInstalled;
        private bool _runtimeHeaderHeightApplying;

#pragma warning disable CA2255 // Defer WinForms setup until the main form is visible.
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
                if (form is not ExplorerMainForm explorer ||
                    !explorer.Visible ||
                    !explorer.IsHandleCreated ||
                    explorer.IsDisposed)
                {
                    continue;
                }

                explorer.InstallRuntimeStability();
                Application.Idle -= RuntimeStability_ApplicationIdle;
                return;
            }
        }

        private void InstallRuntimeStability()
        {
            if (_runtimeStabilityInstalled ||
                IsDisposed ||
                dataGridView1.IsDisposed ||
                cms_table_row.IsDisposed)
            {
                return;
            }

            _runtimeStabilityInstalled = true;

            dataGridView1.FontChanged += RuntimeGrid_FontChanged;
            dataGridView1.ColumnHeadersHeightChanged += RuntimeGrid_ColumnHeadersHeightChanged;
            DpiChanged += RuntimeForm_DpiChanged;

            // Install after existing font-menu handlers so this final measurement
            // runs after the selected font and legacy layout handlers have completed.
            foreach (ToolStripMenuItem item in integrationToolStripMenuItem.DropDownItems.OfType<ToolStripMenuItem>())
            {
                if (item.Text == "介面字型與大小..." || item.Text == "重設介面字型")
                    item.Click += RuntimeGrid_FontMenuClicked;
            }

            ReplaceTranslationPatchMenuHandler();
            RuntimeGrid_ApplyHeaderLayout();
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
                Program.Log("找不到既有的 CSV 翻譯修補選單；沒有安裝 GDRE 整合式回填流程。");
                return;
            }

            patchItem.Click -= UserFixesPatchTranslation_Click;
            patchItem.Click += RuntimeFixesPatchTranslation_Click;
            patchItem.Text = "使用 CSV 修補翻譯（GDRE 官方整合式 PCK 修補）...";
            patchItem.ToolTipText =
                "GDRE 負責 CSV → .translation、同步處理可讀取的 project.godot 並建立新 PCK；完成後重新開啟封包、檢查 MD5 並回讀翻譯內容。";
        }

        private void RuntimeGrid_FontMenuClicked(object? sender, EventArgs e)
        {
            RuntimeGrid_QueueHeaderLayout();
        }

        private void RuntimeGrid_FontChanged(object? sender, EventArgs e)
        {
            RuntimeGrid_QueueHeaderLayout();
        }

        private void RuntimeForm_DpiChanged(object? sender, DpiChangedEventArgs e)
        {
            RuntimeGrid_QueueHeaderLayout();
        }

        private void RuntimeGrid_QueueHeaderLayout()
        {
            if (IsDisposed || !IsHandleCreated)
                return;

            try
            {
                BeginInvoke((Action)RuntimeGrid_ApplyHeaderLayout);
            }
            catch (InvalidOperationException ex)
            {
                Program.Log(ex);
            }
        }

        private int RuntimeGrid_GetMinimumHeaderHeight()
        {
            int maximumTextHeight = 0;
            int maximumVerticalPadding = dataGridView1.ColumnHeadersDefaultCellStyle.Padding.Vertical;

            foreach (DataGridViewColumn column in dataGridView1.Columns)
            {
                if (!column.Visible || string.IsNullOrEmpty(column.HeaderText))
                    continue;

                Font font = column.HeaderCell.Style.Font ??
                    dataGridView1.ColumnHeadersDefaultCellStyle.Font ??
                    dataGridView1.Font;

                Size measured = TextRenderer.MeasureText(
                    column.HeaderText,
                    font,
                    new Size(4096, Math.Max(100, font.Height * 3)),
                    TextFormatFlags.SingleLine |
                    TextFormatFlags.NoPadding |
                    TextFormatFlags.NoPrefix);

                Padding padding = column.HeaderCell.Style.Padding;
                if (padding == Padding.Empty)
                    padding = dataGridView1.ColumnHeadersDefaultCellStyle.Padding;

                maximumTextHeight = Math.Max(maximumTextHeight, measured.Height);
                maximumVerticalPadding = Math.Max(maximumVerticalPadding, padding.Vertical);
            }

            int existingMinimum = UserFixesGetMinimumGridHeaderHeight();
            int measuredMinimum = maximumTextHeight + maximumVerticalPadding + 14;
            return Math.Max(32, Math.Max(existingMinimum, measuredMinimum));
        }

        private void RuntimeGrid_ApplyHeaderHeight(int height)
        {
            if (dataGridView1.IsDisposed)
                return;

            int minimum = RuntimeGrid_GetMinimumHeaderHeight();
            // Match the original layout's sane upper bound so a damaged or manually
            // edited settings.json value cannot request an invalid WinForms header size.
            int target = Math.Clamp(Math.Max(32, Math.Max(height, minimum)), minimum, 160);
            _runtimeHeaderHeightApplying = true;
            try
            {
                if (dataGridView1.ColumnHeadersHeight != target)
                    dataGridView1.ColumnHeadersHeight = target;

                GUIConfig.Instance.MainFormGridHeaderHeight = target;
            }
            finally
            {
                _runtimeHeaderHeightApplying = false;
            }
        }

        private void RuntimeGrid_ApplyHeaderLayout()
        {
            if (IsDisposed || dataGridView1.IsDisposed || dataGridView1.Columns.Count == 0)
                return;

            dataGridView1.ColumnHeadersHeightSizeMode =
                DataGridViewColumnHeadersHeightSizeMode.EnableResizing;
            dataGridView1.ColumnHeadersDefaultCellStyle.WrapMode = DataGridViewTriState.False;
            dataGridView1.ColumnHeadersDefaultCellStyle.Alignment =
                DataGridViewContentAlignment.MiddleLeft;

            foreach (DataGridViewColumn column in dataGridView1.Columns)
            {
                column.HeaderCell.Style.WrapMode = DataGridViewTriState.False;
                column.HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleLeft;
            }

            GUIConfig config = GUIConfig.Instance;
            int target = Math.Max(
                RuntimeGrid_GetMinimumHeaderHeight(),
                Math.Max(config.MainFormGridHeaderHeight, dataGridView1.ColumnHeadersHeight));

            // The default height is calculated from the actual header font, padding and
            // current DPI. A stale/small value in settings.json can never clip the text.
            // Existing manual height is not reduced during startup or font/DPI changes.
            RuntimeGrid_ApplyHeaderHeight(target);
            dataGridView1.Invalidate();
        }

        private void RuntimeGrid_ColumnHeadersHeightChanged(object? sender, EventArgs e)
        {
            if (_runtimeHeaderHeightApplying || IsDisposed || dataGridView1.IsDisposed)
                return;

            int minimum = RuntimeGrid_GetMinimumHeaderHeight();
            if (dataGridView1.ColumnHeadersHeight < minimum)
            {
                RuntimeGrid_ApplyHeaderHeight(minimum);
                return;
            }

            // Preserve a manually adjusted height. The existing FormClosing handler
            // writes this value to settings.json; no disk write occurs on every drag step.
            GUIConfig.Instance.MainFormGridHeaderHeight = dataGridView1.ColumnHeadersHeight;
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
                Program.ShowMessage(
                    "所選翻譯資源沒有可安全對應的 res:// 路徑，或路徑包含 GDRE glob 保留字。",
                    "翻譯修補路徑錯誤",
                    MessageType.Warning);
                return;
            }

            string sourcePackPath = pckReader.PackPath ?? string.Empty;
            string sourceExtension = Path.GetExtension(sourcePackPath);
            bool supportedInput = sourceExtension.Equals(".pck", StringComparison.OrdinalIgnoreCase) ||
                sourceExtension.Equals(".exe", StringComparison.OrdinalIgnoreCase);

            if (!pckReader.IsOpened ||
                string.IsNullOrWhiteSpace(sourcePackPath) ||
                !File.Exists(sourcePackPath) ||
                !supportedInput ||
                pckReader.PCK_IsSparseBundle)
            {
                Program.ShowMessage(
                    "GDRE CLI 的整合式翻譯修補支援一般 PCK 與含 PCK 的 EXE；目前不支援 APK／AAB／XAPK 或 Sparse Bundle。",
                    "翻譯修補格式限制",
                    MessageType.Warning);
                return;
            }

            if (!pckReader.Files.ContainsKey(translationVirtualPath))
            {
                Program.ShowMessage(
                    "所選 .translation 不在目前開啟的封包索引中，已取消以避免更新錯誤資源。",
                    "翻譯資源不存在",
                    MessageType.Warning);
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
                InitialDirectory = Path.GetDirectoryName(sourcePackPath) ?? AppContext.BaseDirectory
            };
            if (csvDialog.ShowDialog(this) != DialogResult.OK)
                return;

            string csvPath = Path.GetFullPath(csvDialog.FileName);
            string? sourceCsvVirtualPath =
                UserFixesTryGetSourceVirtualPathFromMetadata(csvPath) ??
                UserFixesFindRememberedTranslationSourcePath(csvPath) ??
                UserFixesPromptTranslationSourcePath(translationVirtualPath);

            if (sourceCsvVirtualPath == null)
                return;

            if (csvPath.Contains('=') || sourceCsvVirtualPath.Contains('='))
            {
                Program.ShowMessage(
                    "CSV 本機路徑或 PCK 內部 CSV 路徑包含等號（=），與 GDRE --patch-translations 的參數格式衝突。請先移動或更名。",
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
                Program.ShowMessage(
                    $"無法讀取 CSV 標題或 key 欄位。{Environment.NewLine}{ex.Message}",
                    "CSV 格式錯誤",
                    MessageType.Error);
                return;
            }

            if (locales.Any(locale =>
                locale.Equals("?plural", StringComparison.Ordinal) ||
                locale.Equals("?context", StringComparison.Ordinal)))
            {
                Program.ShowMessage(
                    "此 CSV 含有 Godot 4.6+ 的 ?plural 或 ?context 欄位。GDRE 目前的 patch_translations CSV parser 會把所有非空白欄位都當成語系欄位，無法安全保留這兩種資料；已停止回填，避免靜默改壞翻譯。",
                    "CSV 格式尚未相容",
                    MessageType.Warning);
                return;
            }

            string? detectedLocale = UserFixesGetLocaleFromTranslationPath(translationVirtualPath);
            string? selectedLocale = detectedLocale == null
                ? (locales.Count == 1 ? locales[0] : null)
                : locales.FirstOrDefault(locale =>
                    locale.Equals(detectedLocale, StringComparison.OrdinalIgnoreCase));

            if (selectedLocale == null)
            {
                Program.ShowMessage(
                    (detectedLocale == null
                        ? "無法從所選 .translation 檔名判斷語系，且 CSV 含有多個語系欄位。"
                        : $"所選資源的語系為「{detectedLocale}」，但 CSV 沒有完全相同的語系欄位。") +
                    Environment.NewLine + Environment.NewLine +
                    "CSV 語系：" + string.Join(", ", locales),
                    "無法判定目標語系",
                    MessageType.Warning);
                return;
            }

            DialogResult confirm = MessageBox.Show(
                this,
                $"來源封包：{Environment.NewLine}{sourcePackPath}{Environment.NewLine}{Environment.NewLine}" +
                $"替換項目：{Environment.NewLine}{translationVirtualPath}{Environment.NewLine}{Environment.NewLine}" +
                $"目標語系：{selectedLocale}{Environment.NewLine}" +
                $"CSV 來源：{sourceCsvVirtualPath}{Environment.NewLine}{Environment.NewLine}" +
                "流程：GDRE 依官方整合式流程編譯 CSV、更新 project.godot 並建立新 PCK。" +
                Environment.NewLine + "原始封包不會被覆寫。是否繼續？",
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
                    Program.ShowMessage(
                        $"AES-256 金鑰格式錯誤。{Environment.NewLine}{ex.Message}",
                        "加密金鑰錯誤",
                        MessageType.Error);
                    return;
                }

                if (encryptionKey is not { Length: 32 })
                {
                    Program.ShowMessage(
                        "此封包含有加密資料，必須提供 64 個十六進位字元的 AES-256 金鑰。",
                        "缺少加密金鑰",
                        MessageType.Warning);
                    return;
                }
            }

            string packDirectory = Path.GetDirectoryName(sourcePackPath) ?? AppContext.BaseDirectory;
            string packName = Path.GetFileNameWithoutExtension(sourcePackPath);
            using var outputDialog = new SaveFileDialog
            {
                Title = "將翻譯修補後的 PCK 另存新檔",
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
            if (string.Equals(outputPath, Path.GetFullPath(sourcePackPath), StringComparison.OrdinalIgnoreCase))
            {
                Program.ShowMessage("輸出 PCK 不可與來源封包相同。", "翻譯修補路徑錯誤", MessageType.Warning);
                return;
            }

            string temporaryDirectory = Path.Combine(
                GlobalConstants.TempPath,
                "GDRE_TranslationPatch_" + Guid.NewGuid().ToString("N"));

            try
            {
                Directory.CreateDirectory(temporaryDirectory);
                string normalizedCsvPath = Path.Combine(temporaryDirectory, Path.GetFileNameWithoutExtension(csvPath) + ".utf8.csv");
                RuntimeFixesWriteUtf8WithoutBom(csvPath, normalizedCsvPath);

                ProcessStartInfo startInfo = FeatureCreateGdreProcessStartInfo(executable);
                startInfo.ArgumentList.Add("--headless");
                startInfo.ArgumentList.Add($"--pck-patch={sourcePackPath}");
                startInfo.ArgumentList.Add($"--patch-translations={normalizedCsvPath}={sourceCsvVirtualPath}");
                startInfo.ArgumentList.Add($"--locales={selectedLocale}");
                startInfo.ArgumentList.Add($"--output={outputPath}");

                if (encryptionKey is { Length: 32 })
                    startInfo.ArgumentList.Add($"--key={Convert.ToHexString(encryptionKey)}");

                UserFixesRunGdreProcess(startInfo, exitCode =>
                {
                    if (exitCode != 0)
                    {
                        Program.ShowMessage(
                            $"GDRE 官方整合式翻譯修補失敗，結束代碼：{exitCode}。" +
                            $"{Environment.NewLine}暫存 CSV 與診斷資料保留於：{Environment.NewLine}{temporaryDirectory}" +
                            $"{Environment.NewLine}請查看主控台／程式記錄。",
                            "GDRE 翻譯修補失敗",
                            MessageType.Error);
                        return;
                    }

                    if (!File.Exists(outputPath) || new FileInfo(outputPath).Length == 0)
                    {
                        Program.ShowMessage(
                            $"GDRE 回報成功，但沒有產生非空 PCK：{Environment.NewLine}{outputPath}" +
                            $"{Environment.NewLine}診斷資料保留於：{temporaryDirectory}",
                            "翻譯 PCK 輸出異常",
                            MessageType.Warning);
                        return;
                    }

                    RuntimeFixesVerifyPckStructure(
                        outputPath,
                        translationVirtualPath,
                        encryptionKey,
                        (structureVerified, structureMessage) =>
                        {
                            if (!structureVerified)
                            {
                                Program.ShowMessage(
                                    $"GDRE 已建立輸出檔，但 PCK 結構／目標資源驗證未通過。" +
                                    $"{Environment.NewLine}{Environment.NewLine}{structureMessage}" +
                                    $"{Environment.NewLine}{Environment.NewLine}請勿用此檔取代原始封包。" +
                                    $"{Environment.NewLine}診斷資料保留於：{temporaryDirectory}",
                                    "翻譯 PCK 結構驗證失敗",
                                    MessageType.Warning);
                                return;
                            }

                            UserFixesRememberTranslationSourcePath(csvPath, sourceCsvVirtualPath);
                            UserFixesVerifyPatchedPck(
                                executable,
                                outputPath,
                                translationVirtualPath,
                                selectedLocale,
                                csvPath,
                                encryptionKey,
                                (semanticVerified, semanticMessage) =>
                                {
                                    if (semanticVerified)
                                    {
                                        UserFixesTryDeleteDirectory(temporaryDirectory);
                                        Program.ShowMessage(
                                            $"GDRE 官方整合式回填完成。{Environment.NewLine}{Environment.NewLine}" +
                                            $"目標語系：{selectedLocale}{Environment.NewLine}" +
                                            "PCK 結構：通過（原始項目均保留）" + Environment.NewLine +
                                            "目標翻譯：通過（PCK 解壓及 MD5 檢查）" + Environment.NewLine +
                                            "翻譯文字：通過（GDRE 重新匯出後與 CSV 比對）" + Environment.NewLine +
                                            "project.godot：由 GDRE 官方流程處理（若封包含有可讀取的專案設定）" + Environment.NewLine +
                                            "注意：這是封包與翻譯資料驗證，不代表已啟動遊戲測試執行時語系。" + Environment.NewLine +
                                            $"{semanticMessage}{Environment.NewLine}{Environment.NewLine}" +
                                            $"新 PCK：{Environment.NewLine}{outputPath}",
                                            "翻譯 PCK 建立及驗證完成",
                                            MessageType.Info);
                                    }
                                    else
                                    {
                                        Program.ShowMessage(
                                            $"PCK 結構與目標資源 MD5 已通過，但 GDRE 回讀 CSV 的文字比對未通過。" +
                                            $"{Environment.NewLine}{Environment.NewLine}原因：{semanticMessage}" +
                                            $"{Environment.NewLine}{Environment.NewLine}" +
                                            $"新 PCK 保留於：{Environment.NewLine}{outputPath}" +
                                            $"{Environment.NewLine}正規化 CSV 保留於：{temporaryDirectory}" +
                                            $"{Environment.NewLine}請勿先取代原始封包。",
                                            "翻譯文字尚未驗證成功",
                                            MessageType.Warning);
                                    }

                                    UserFixesOpenContainingDirectory(outputPath);
                                });
                        });
                });
            }
            catch (Exception ex)
            {
                Program.Log(ex);
                Program.ShowMessage(
                    $"無法執行 GDRE 翻譯修補。{Environment.NewLine}{ex.Message}" +
                    $"{Environment.NewLine}暫存資料保留於：{temporaryDirectory}",
                    "CSV 翻譯修補失敗",
                    MessageType.Error);
            }
        }

        private static void RuntimeFixesWriteUtf8WithoutBom(string sourcePath, string destinationPath)
        {
            using var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            Span<byte> signature = stackalloc byte[4];
            int signatureLength = input.Read(signature);

            if (signatureLength == 4 &&
                ((signature[0] == 0x00 && signature[1] == 0x00 && signature[2] == 0xFE && signature[3] == 0xFF) ||
                 (signature[0] == 0xFF && signature[1] == 0xFE && signature[2] == 0x00 && signature[3] == 0x00)))
            {
                throw new InvalidDataException(
                    "CSV 使用 UTF-32 編碼。Godot/GDRE 翻譯 CSV 應使用 UTF-8；請以 UTF-8 重新儲存。");
            }

            if (signatureLength >= 2 &&
                ((signature[0] == 0xFF && signature[1] == 0xFE) ||
                 (signature[0] == 0xFE && signature[1] == 0xFF)))
            {
                throw new InvalidDataException(
                    "CSV 使用 UTF-16 編碼。Godot/GDRE 翻譯 CSV 應使用 UTF-8；請以 UTF-8 重新儲存。");
            }

            bool hasUtf8Bom = signatureLength >= 3 &&
                signature[0] == 0xEF && signature[1] == 0xBB && signature[2] == 0xBF;

            input.Position = hasUtf8Bom ? 3 : 0;

            // Godot's current CSV localization documentation specifies UTF-8 without
            // BOM. Accept a UTF-8 BOM from spreadsheet editors, strip it, and reject
            // invalid UTF-8 instead of silently replacing bytes with U+FFFD.
            using var reader = new StreamReader(
                input,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true),
                detectEncodingFromByteOrderMarks: false,
                bufferSize: 64 * 1024,
                leaveOpen: false);
            using var output = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None);
            using var writer = new StreamWriter(
                output,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                bufferSize: 64 * 1024,
                leaveOpen: false);

            char[] buffer = new char[64 * 1024];
            int read;
            while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
                writer.Write(buffer, 0, read);
        }

        private void RuntimeFixesVerifyPckStructure(
            string outputPath,
            string translationVirtualPath,
            byte[]? encryptionKey,
            Action<bool, string> completed)
        {
            string verifyDirectory = Path.Combine(
                GlobalConstants.TempPath,
                "GDRE_PckStructureVerify_" + Guid.NewGuid().ToString("N"));

            bool verified = false;
            string message = string.Empty;
            string? keyHex = encryptionKey is { Length: 32 }
                ? Convert.ToHexString(encryptionKey)
                : null;

            try
            {
                Directory.CreateDirectory(verifyDirectory);
                Program.DoTaskWithProgressBar(token =>
                {
                    try
                    {
                        if (token.IsCancellationRequested)
                        {
                            message = "PCK 結構驗證已取消。";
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
                            message = "新 PCK 無法由 GodotPCKExplorer 重新開啟。";
                            return;
                        }

                        if (verifyReader.PCK_Version != pckReader.PCK_Version)
                        {
                            message = $"新 PCK 版本不一致。來源：{pckReader.PCK_Version}；輸出：{verifyReader.PCK_Version}。";
                            return;
                        }

                        if (verifyReader.Files.Count < pckReader.Files.Count)
                        {
                            message = $"新 PCK 的項目數少於來源封包。來源：{pckReader.Files.Count:N0}；輸出：{verifyReader.Files.Count:N0}。";
                            return;
                        }

                        if (pckReader.IsEncrypted && !verifyReader.IsEncrypted)
                        {
                            message = "來源封包含有加密資料，但新 PCK 未保留加密狀態。";
                            return;
                        }

                        if (pckReader.IsEncryptedIndex && !verifyReader.IsEncryptedIndex)
                        {
                            message = "來源封包使用加密索引，但新 PCK 未保留索引加密狀態。";
                            return;
                        }

                        foreach (string originalPath in pckReader.Files.Keys)
                        {
                            if (token.IsCancellationRequested)
                            {
                                message = "檢查原始 PCK 項目時已取消。";
                                return;
                            }

                            if (!verifyReader.Files.ContainsKey(originalPath))
                            {
                                message = $"新 PCK 缺少原始項目：{originalPath}";
                                return;
                            }
                        }

                        if (!pckReader.Files.TryGetValue(
                            translationVirtualPath,
                            out PCKReaderFile? originalTranslation))
                        {
                            message = $"來源 PCK 找不到原始翻譯項目：{translationVirtualPath}";
                            return;
                        }

                        if (!verifyReader.Files.TryGetValue(
                            translationVirtualPath,
                            out PCKReaderFile? patchedTranslation))
                        {
                            message = $"新 PCK 索引中找不到目標翻譯：{translationVirtualPath}";
                            return;
                        }

                        if (originalTranslation.IsEncrypted != patchedTranslation.IsEncrypted)
                        {
                            message = "目標 .translation 的單檔加密旗標與來源不一致。";
                            return;
                        }

                        if (patchedTranslation.Size <= 0)
                        {
                            message = "新 PCK 的目標 .translation 是空資源。";
                            return;
                        }

                        foreach (string projectConfigPath in new[] { "res://project.godot", "res://project.binary" })
                        {
                            if (pckReader.Files.ContainsKey(projectConfigPath) &&
                                !verifyReader.Files.ContainsKey(projectConfigPath))
                            {
                                message = $"新 PCK 缺少原始專案設定檔：{projectConfigPath}";
                                return;
                            }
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
                            message =
                                $"目標翻譯無法解壓或 MD5 檢查失敗。成功：{extractedFiles.Count}，失敗：{failedFiles.Count}。";
                            return;
                        }

                        string expectedPath = Path.Combine(
                            verifyDirectory,
                            translationVirtualPath["res://".Length..]
                                .Replace('/', Path.DirectorySeparatorChar));
                        string actualPath = File.Exists(expectedPath)
                            ? expectedPath
                            : extractedFiles.FirstOrDefault(File.Exists) ?? string.Empty;

                        if (string.IsNullOrWhiteSpace(actualPath) || !File.Exists(actualPath))
                        {
                            message = "PCKReader 回報解壓成功，但找不到實際輸出的 .translation 檔案。";
                            return;
                        }

                        verified = true;
                        message =
                            $"新 PCK 已重新開啟，保留原始 {pckReader.Files.Count:N0} 個項目；" +
                            $"目標資源大小 {patchedTranslation.Size:N0} bytes，解壓及 PCK MD5 檢查通過。";
                    }
                    catch (Exception ex)
                    {
                        message = $"PCK 結構／解壓驗證發生例外：{ex.Message}";
                        Program.Log(ex);
                    }
                }, this);

                completed(verified, message);
            }
            catch (Exception ex)
            {
                Program.Log(ex);
                completed(false, $"無法啟動 PCK 結構驗證：{ex.Message}");
            }
            finally
            {
                UserFixesTryDeleteDirectory(verifyDirectory);
            }
        }
    }
}
