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
    /// Provides one final, DPI-aware layout pass for the virtual file grid and a guarded
    /// GDRE translation round-trip. This is intentionally header-only sizing: it never
    /// scans virtual rows or enables DataGridView content-based autosizing.
    /// </summary>
    public partial class ExplorerMainForm
    {
        private const string GridSafetyMissingKeyPrefix = "<!MissingKey:";
        private bool _gridSafetyInstalled;
        private bool _gridSafetyInstallQueued;
        private bool _gridSafetyLayoutQueued;
        private bool _gridSafetyApplyingLayout;
        private bool _gridSafetyApplyingHeaderHeight;

#pragma warning disable CA2255
        [ModuleInitializer]
        internal static void InitializeGridAndTranslationSafety()
        {
            Application.Idle += GridSafety_ApplicationIdle;
        }
#pragma warning restore CA2255

        private static void GridSafety_ApplicationIdle(object? sender, EventArgs e)
        {
            foreach (Form form in Application.OpenForms.Cast<Form>().ToArray())
            {
                if (form is not ExplorerMainForm explorer || !explorer.Visible ||
                    !explorer.IsHandleCreated || explorer.IsDisposed)
                    continue;

                // RuntimeStability installs the replacement context-menu handler from its
                // own Idle callback. Queue this installer so it always runs afterwards,
                // regardless of module-initializer subscription order.
                if (!explorer._runtimeStabilityInstalled)
                {
                    if (!explorer._gridSafetyInstallQueued)
                    {
                        explorer._gridSafetyInstallQueued = true;
                        try
                        {
                            explorer.BeginInvoke((Action)(() =>
                            {
                                explorer._gridSafetyInstallQueued = false;
                                if (!explorer.IsDisposed && explorer._runtimeStabilityInstalled)
                                    explorer.InstallGridAndTranslationSafety();
                            }));
                        }
                        catch (InvalidOperationException ex)
                        {
                            explorer._gridSafetyInstallQueued = false;
                            Program.Log(ex);
                        }
                    }
                    continue;
                }

                explorer.InstallGridAndTranslationSafety();
                Application.Idle -= GridSafety_ApplicationIdle;
                return;
            }
        }

        private void InstallGridAndTranslationSafety()
        {
            if (_gridSafetyInstalled || IsDisposed || dataGridView1.IsDisposed)
                return;

            _gridSafetyInstalled = true;

            // Remove the two older competing layout queues. The legacy feature handler
            // still applies the selected font, but this class owns the final width/height
            // calculation after the font change and after DPI transitions.
            dataGridView1.FontChanged -= RuntimeGrid_FontChanged;
            dataGridView1.ColumnHeadersHeightChanged -= RuntimeGrid_ColumnHeadersHeightChanged;
            DpiChanged -= RuntimeForm_DpiChanged;
            dataGridView1.FontChanged += GridSafety_QueueLayoutOnEvent;
            dataGridView1.ColumnHeadersHeightChanged += GridSafety_HeaderHeightChanged;
            dataGridView1.ColumnStateChanged += GridSafety_ColumnStateChanged;
            dataGridView1.RowsAdded += GridSafety_RowsChanged;
            dataGridView1.RowsRemoved += GridSafety_RowsChanged;
            DpiChanged += GridSafety_DpiChanged;

            foreach (ToolStripMenuItem item in integrationToolStripMenuItem.DropDownItems.OfType<ToolStripMenuItem>())
            {
                if (item.Text == "介面字型與大小..." || item.Text == "重設介面字型")
                {
                    item.Click -= RuntimeGrid_FontMenuClicked;
                    item.Click -= UserFixesFontMenu_Click;
                    item.Click += GridSafety_QueueLayoutOnEvent;
                }
            }

            GridSafety_ReplaceTranslationMenuHandler();
            GridSafety_ApplyGridLayout();
        }

        private void GridSafety_ReplaceTranslationMenuHandler()
        {
            ToolStripMenuItem? item = cms_table_row.Items
                .OfType<ToolStripMenuItem>()
                .FirstOrDefault(candidate =>
                    candidate.Text?.StartsWith("使用 CSV 修補翻譯", StringComparison.Ordinal) == true);

            if (item == null)
            {
                Program.Log("找不到 CSV 翻譯修補選單；安全回填流程未安裝。");
                return;
            }

            item.Click -= RuntimeFixesPatchTranslation_Click;
            item.Click -= UserFixesPatchTranslation_Click;
            item.Click += GridSafety_PatchTranslation_Click;
            item.Text = "CSV 翻譯安全回填（檢查 key 索引與逐筆回讀）...";
            item.ToolTipText =
                "回填前重新匯出來源翻譯並比對每筆 key／索引；保留 GDRE 的 MissingKey 索引，回填後再逐筆回讀。";

            ToolStripMenuItem? exportItem = cms_table_row.Items
                .OfType<ToolStripMenuItem>()
                .FirstOrDefault(candidate =>
                    candidate.Text?.StartsWith("使用 GDRE 匯出此翻譯為 CSV", StringComparison.Ordinal) == true);
            if (exportItem != null)
                exportItem.ToolTipText = "最佳化 .translation 可能無法還原部分 key 名稱；CSV 會以 MissingKey 索引保留訊息位置，回填時請勿刪改 key 欄。";
        }

        private void GridSafety_QueueLayoutOnEvent(object? sender, EventArgs e)
        {
            GridSafety_QueueGridLayout();
        }

        private void GridSafety_DpiChanged(object? sender, DpiChangedEventArgs e)
        {
            GridSafety_QueueGridLayout();
        }

        private void GridSafety_ColumnStateChanged(object? sender, DataGridViewColumnStateChangedEventArgs e)
        {
            if ((e.StateChanged & DataGridViewElementStates.Visible) != 0)
                GridSafety_QueueGridLayout();
        }

        private void GridSafety_RowsChanged(object? sender, DataGridViewRowsAddedEventArgs e)
        {
            GridSafety_QueueGridLayout();
        }

        private void GridSafety_RowsChanged(object? sender, DataGridViewRowsRemovedEventArgs e)
        {
            GridSafety_QueueGridLayout();
        }

        private void GridSafety_HeaderHeightChanged(object? sender, EventArgs e)
        {
            if (_gridSafetyApplyingLayout || _gridSafetyApplyingHeaderHeight || IsDisposed || dataGridView1.IsDisposed)
                return;

            int minimum = RuntimeGrid_GetMinimumHeaderHeight();
            if (dataGridView1.ColumnHeadersHeight < minimum)
            {
                _gridSafetyApplyingHeaderHeight = true;
                try
                {
                    dataGridView1.ColumnHeadersHeight = minimum;
                }
                finally
                {
                    _gridSafetyApplyingHeaderHeight = false;
                }
            }

            GUIConfig.Instance.MainFormGridHeaderHeight = dataGridView1.ColumnHeadersHeight;
        }

        private void GridSafety_QueueGridLayout()
        {
            if (_gridSafetyLayoutQueued || IsDisposed || !IsHandleCreated || dataGridView1.IsDisposed)
                return;

            _gridSafetyLayoutQueued = true;
            try
            {
                BeginInvoke((Action)(() =>
                {
                    _gridSafetyLayoutQueued = false;
                    if (!IsDisposed && !dataGridView1.IsDisposed)
                        GridSafety_ApplyGridLayout();
                }));
            }
            catch (InvalidOperationException ex)
            {
                _gridSafetyLayoutQueued = false;
                Program.Log(ex);
            }
        }

        private void GridSafety_ApplyGridLayout()
        {
            if (_gridSafetyApplyingLayout || IsDisposed || dataGridView1.IsDisposed ||
                !dataGridView1.IsHandleCreated || dataGridView1.Columns.Count == 0)
                return;

            _gridSafetyApplyingLayout = true;
            bool previousUserFixesGuard = _userFixesApplyingGridLayout;
            _userFixesApplyingGridLayout = true;
            dataGridView1.SuspendLayout();
            try
            {
                GUIConfig config = GUIConfig.Instance;
                config.MainFormGridColumnWidths ??= new Dictionary<string, int>();

                dataGridView1.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;
                dataGridView1.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.None;
                dataGridView1.ScrollBars = ScrollBars.Both;
                dataGridView1.AllowUserToResizeColumns = true;
                dataGridView1.ColumnHeadersVisible = true;
                dataGridView1.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.EnableResizing;
                dataGridView1.ColumnHeadersDefaultCellStyle.WrapMode = DataGridViewTriState.False;
                dataGridView1.ColumnHeadersDefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleLeft;

                int headerPaddingX = GridSafety_Scale(8);
                int headerPaddingY = GridSafety_Scale(3);
                int sortGlyphAllowance = GridSafety_Scale(22);
                int borderAllowance = GridSafety_Scale(4);
                int maximumHeaderTextHeight = 0;
                int maximumHeaderPaddingY = headerPaddingY * 2;

                foreach (DataGridViewColumn column in dataGridView1.Columns)
                {
                    column.AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
                    column.Resizable = DataGridViewTriState.True;
                    column.SortMode = DataGridViewColumnSortMode.Programmatic;
                    column.HeaderCell.Style.WrapMode = DataGridViewTriState.False;
                    column.HeaderCell.Style.Alignment = DataGridViewContentAlignment.MiddleLeft;
                    column.HeaderCell.Style.Padding = new Padding(headerPaddingX, headerPaddingY, headerPaddingX, headerPaddingY);

                    Font headerFont = column.HeaderCell.Style.Font ??
                        dataGridView1.ColumnHeadersDefaultCellStyle.Font ?? dataGridView1.Font;
                    string headerText = column.HeaderText ?? string.Empty;
                    Size measured = TextRenderer.MeasureText(
                        string.IsNullOrEmpty(headerText) ? "Ag" : headerText,
                        headerFont,
                        new Size(8192, Math.Max(100, headerFont.Height * 3)),
                        TextFormatFlags.SingleLine | TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);

                    maximumHeaderTextHeight = Math.Max(maximumHeaderTextHeight, measured.Height);
                    int minimumWidth = checked(measured.Width + headerPaddingX * 2 + sortGlyphAllowance + borderAllowance);
                    minimumWidth = Math.Max(minimumWidth, GridSafety_GetStandardMinimumWidth(column.Name));

                    // WinForms may reject a MinimumWidth larger than the current Width.
                    // Expand the column first, then raise its minimum; this ordering is
                    // important for the legacy 30px encrypted/removal columns.
                    int desiredWidth = minimumWidth;
                    if (column.Name == "path")
                    {
                        bool hasConfiguredPathWidth = config.MainFormGridColumnWidths.TryGetValue("path", out int configuredPathWidth) && configuredPathWidth > 0;
                        bool manualPathWidth = (config.MainFormGridPathColumnManualWidth || _userFixesPathColumnManualWidth) && hasConfiguredPathWidth;
                        if (manualPathWidth)
                            desiredWidth = Math.Max(desiredWidth, configuredPathWidth);
                        else
                            desiredWidth = Math.Max(desiredWidth, column.Width);
                    }
                    else if (config.MainFormGridColumnWidths.TryGetValue(column.Name, out int savedWidth) && savedWidth > 0)
                    {
                        desiredWidth = Math.Max(desiredWidth, savedWidth);
                    }
                    else
                    {
                        desiredWidth = Math.Max(desiredWidth, column.Width);
                    }

                    if (column.Width < desiredWidth)
                        column.Width = desiredWidth;
                    if (column.MinimumWidth != minimumWidth)
                        column.MinimumWidth = minimumWidth;
                    if (column.Width != desiredWidth)
                        column.Width = desiredWidth;
                }

                int measuredHeaderHeight = maximumHeaderTextHeight + maximumHeaderPaddingY + GridSafety_Scale(8);
                int minimumHeaderHeight = Math.Max(32, measuredHeaderHeight);
                int storedHeaderHeight = Math.Max(0, config.MainFormGridHeaderHeight);
                int requestedHeaderHeight = Math.Max(storedHeaderHeight, dataGridView1.ColumnHeadersHeight);
                int targetHeaderHeight = Math.Max(minimumHeaderHeight, Math.Min(requestedHeaderHeight, Math.Max(minimumHeaderHeight, GridSafety_Scale(240))));
                _gridSafetyApplyingHeaderHeight = true;
                try
                {
                    if (dataGridView1.ColumnHeadersHeight != targetHeaderHeight)
                        dataGridView1.ColumnHeadersHeight = targetHeaderHeight;
                }
                finally
                {
                    _gridSafetyApplyingHeaderHeight = false;
                }
                config.MainFormGridHeaderHeight = targetHeaderHeight;

                int rowHeaderMinimum = GridSafety_Scale(48);
                string rowNumberSample = Math.Max(100, dataGridView1.RowCount)
                    .ToString(System.Globalization.CultureInfo.CurrentCulture);
                Size rowNumber = TextRenderer.MeasureText(
                    rowNumberSample,
                    dataGridView1.RowHeadersDefaultCellStyle.Font ?? dataGridView1.Font,
                    new Size(2048, 128),
                    TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
                int rowHeaderWidth = Math.Max(rowHeaderMinimum, rowNumber.Width + GridSafety_Scale(22));
                if (dataGridView1.RowHeadersWidth < rowHeaderWidth)
                    dataGridView1.RowHeadersWidth = rowHeaderWidth;
            }
            catch (Exception ex)
            {
                Program.Log("重新配置檔案清單欄位時發生錯誤：" + ex);
            }
            finally
            {
                dataGridView1.ResumeLayout();
                _userFixesApplyingGridLayout = previousUserFixesGuard;
                _gridSafetyApplyingLayout = false;
            }

            bool hasSavedPathWidth = GUIConfig.Instance.MainFormGridColumnWidths != null &&
                GUIConfig.Instance.MainFormGridColumnWidths.TryGetValue("path", out int savedPathWidth) && savedPathWidth > 0;
            bool pathManual = (GUIConfig.Instance.MainFormGridPathColumnManualWidth || _userFixesPathColumnManualWidth) && hasSavedPathWidth;
            if (!pathManual)
                UserFixesFitPathColumnToAvailableWidth();
            dataGridView1.Invalidate(true);
        }

        private int GridSafety_Scale(int logicalPixels)
        {
            int dpi = dataGridView1.DeviceDpi > 0 ? dataGridView1.DeviceDpi : 96;
            return Math.Max(1, (int)Math.Round(logicalPixels * dpi / 96.0, MidpointRounding.AwayFromZero));
        }

        private int GridSafety_GetStandardMinimumWidth(string columnName) => columnName switch
        {
            "path" => GridSafety_Scale(210),
            "offset" => GridSafety_Scale(104),
            "size" => GridSafety_Scale(78),
            "encrypted" => GridSafety_Scale(88),
            "removal" => GridSafety_Scale(104),
            "extension" => GridSafety_Scale(86),
            _ => GridSafety_Scale(60)
        };

        private void GridSafety_PatchTranslation_Click(object? sender, EventArgs e)
        {
            PCKReaderFile? targetFile = UserFixesGetContextFile();
            if (targetFile == null ||
                !Path.GetExtension(targetFile.FilePath).Equals(".translation", StringComparison.OrdinalIgnoreCase))
            {
                Program.ShowMessage("請先在檔案清單中右鍵選取一個 .translation 檔案。", "CSV 翻譯安全回填", MessageType.Info);
                return;
            }

            string translationPath = targetFile.FilePath.Replace('\\', '/');
            string sourcePackPath = pckReader.PackPath ?? string.Empty;
            string packExtension = Path.GetExtension(sourcePackPath);
            bool supportedPack = packExtension.Equals(".pck", StringComparison.OrdinalIgnoreCase) ||
                packExtension.Equals(".exe", StringComparison.OrdinalIgnoreCase);

            if (!pckReader.IsOpened || !File.Exists(sourcePackPath) || !supportedPack || pckReader.PCK_IsSparseBundle ||
                !translationPath.StartsWith("res://", StringComparison.OrdinalIgnoreCase) ||
                translationPath.IndexOfAny(new[] { '*', '?', '[', ']' }) >= 0 ||
                !pckReader.Files.ContainsKey(translationPath))
            {
                Program.ShowMessage(
                    "目前只支援已開啟的一般 PCK／EXE，且所選 .translation 必須是封包中可精確識別的 res:// 項目。",
                    "翻譯封包或路徑不支援",
                    MessageType.Warning);
                return;
            }

            string? gdreExecutable = FeatureGetGdreExecutablePath();
            if (gdreExecutable == null)
                return;

            using var csvDialog = new OpenFileDialog
            {
                Title = "選取已編輯的翻譯 CSV",
                Filter = "CSV 翻譯檔|*.csv|所有檔案|*.*",
                CheckFileExists = true,
                Multiselect = false,
                InitialDirectory = Path.GetDirectoryName(sourcePackPath) ?? AppContext.BaseDirectory
            };
            if (csvDialog.ShowDialog(this) != DialogResult.OK)
                return;

            string csvPath = Path.GetFullPath(csvDialog.FileName);
            string? sourceCsvPath = UserFixesTryGetSourceVirtualPathFromMetadata(csvPath) ??
                UserFixesFindRememberedTranslationSourcePath(csvPath) ??
                UserFixesPromptTranslationSourcePath(translationPath);
            if (sourceCsvPath == null)
                return;

            if (csvPath.Contains('=') || sourceCsvPath.Contains('='))
            {
                Program.ShowMessage("CSV 本機路徑或 PCK 內部來源路徑含有等號（=），GDRE 命令列無法安全解析；請先移動或更名。", "翻譯來源路徑錯誤", MessageType.Warning);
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
                Program.ShowMessage($"CSV 標題列無法解析：{ex.Message}", "CSV 格式錯誤", MessageType.Error);
                return;
            }

            if (locales.Count == 0 || locales.Any(locale => locale is "?plural" or "?context"))
            {
                Program.ShowMessage(
                    "CSV 必須包含 key 與至少一個語系欄位；目前 GDRE v2.7.4 的回填解析器也不能安全處理 ?plural／?context 欄位。",
                    "CSV 格式不相容",
                    MessageType.Warning);
                return;
            }

            string? pathLocale = UserFixesGetLocaleFromTranslationPath(translationPath);
            string? targetLocale = pathLocale == null
                ? (locales.Count == 1 ? locales[0] : null)
                : locales.FirstOrDefault(locale => locale.Equals(pathLocale, StringComparison.OrdinalIgnoreCase));
            if (targetLocale == null)
            {
                Program.ShowMessage(
                    "無法從 .translation 檔名與 CSV 標題列唯一判斷目標語系。\r\nCSV 語系：" + string.Join(", ", locales),
                    "無法判斷翻譯語系",
                    MessageType.Warning);
                return;
            }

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
                    Program.ShowMessage($"AES-256 金鑰格式錯誤：{ex.Message}", "加密金鑰錯誤", MessageType.Error);
                    return;
                }
                if (encryptionKey is not { Length: 32 })
                {
                    Program.ShowMessage("加密 PCK 必須提供 64 個十六進位字元的 AES-256 金鑰。", "缺少加密金鑰", MessageType.Warning);
                    return;
                }
            }

            DialogResult confirm = MessageBox.Show(
                this,
                $"來源封包：\r\n{sourcePackPath}\r\n\r\n翻譯資源：\r\n{translationPath}\r\n\r\n目標語系：{targetLocale}\r\nCSV 來源：{sourceCsvPath}\r\n\r\n安全回填會先從原始 PCK 重新匯出該翻譯，核對 key／訊息索引，再建立新 PCK 並逐筆回讀。原始封包不會被覆寫。是否繼續？",
                "確認翻譯安全回填",
                MessageBoxButtons.OKCancel,
                MessageBoxIcon.Information,
                MessageBoxDefaultButton.Button1);
            if (confirm != DialogResult.OK)
                return;

            string outputDirectory = Path.GetDirectoryName(sourcePackPath) ?? AppContext.BaseDirectory;
            string outputFileName = Path.GetFileNameWithoutExtension(sourcePackPath) + "_translation_patched.pck";
            using var outputDialog = new SaveFileDialog
            {
                Title = "將翻譯修補後的 PCK 另存新檔",
                Filter = "Godot PCK 封包|*.pck",
                DefaultExt = "pck",
                AddExtension = true,
                OverwritePrompt = true,
                InitialDirectory = outputDirectory,
                FileName = outputFileName
            };
            if (outputDialog.ShowDialog(this) != DialogResult.OK)
                return;

            string outputPath = Path.GetFullPath(outputDialog.FileName);
            if (string.Equals(outputPath, Path.GetFullPath(sourcePackPath), StringComparison.OrdinalIgnoreCase))
            {
                Program.ShowMessage("輸出 PCK 不可與來源封包相同。", "翻譯輸出路徑錯誤", MessageType.Warning);
                return;
            }

            string temporaryDirectory = Path.Combine(GlobalConstants.TempPath, "GDRE_TranslationSafePatch_" + Guid.NewGuid().ToString("N"));
            string baselineDirectory = Path.Combine(temporaryDirectory, "source-baseline");
            try
            {
                Directory.CreateDirectory(temporaryDirectory);
                Directory.CreateDirectory(baselineDirectory);

                string normalizedCsvPath = Path.Combine(temporaryDirectory, Path.GetFileNameWithoutExtension(csvPath) + ".utf8.csv");
                string hintPath = Path.Combine(temporaryDirectory, "translation-key-hints.txt");
                RuntimeFixesWriteUtf8WithoutBom(csvPath, normalizedCsvPath);

                if (!GridSafety_ValidateCsvAndCountMissingKeys(normalizedCsvPath, targetLocale,
                    out int unresolvedKeyCount, out string validationError))
                {
                    Program.ShowMessage(
                        $"CSV 安全檢查未通過，尚未執行回填。\r\n{validationError}\r\n\r\n原始 PCK 未變更。",
                        "翻譯 CSV 安全檢查失敗",
                        MessageType.Warning);
                    UserFixesTryDeleteDirectory(temporaryDirectory);
                    return;
                }

                if (unresolvedKeyCount > 0)
                {
                    DialogResult keepMarkers = MessageBox.Show(
                        this,
                        $"CSV 中有 {unresolvedKeyCount:N0} 筆 GDRE 無法還原原始名稱的 key。\r\n\r\n這些資料使用 <!MissingKey:索引:...> 保留原始訊息索引。回填器會依索引更新，不會把它當一般 key 名稱。\r\n\r\n請勿刪除、清空或改寫 key 欄的這些特殊值；程式會在回填前核對原始 PCK 的索引集合。\r\n\r\n是否繼續進行來源封包核對？",
                        "存在無法還原名稱的翻譯 key",
                        MessageBoxButtons.OKCancel,
                        MessageBoxIcon.Warning,
                        MessageBoxDefaultButton.Button2);
                    if (keepMarkers != DialogResult.OK)
                    {
                        UserFixesTryDeleteDirectory(temporaryDirectory);
                        return;
                    }
                }

                GridSafety_PreflightSourceCsv(
                    gdreExecutable,
                    sourcePackPath,
                    translationPath,
                    targetLocale,
                    hintPath,
                    encryptionKey,
                    baselineDirectory,
                    normalizedCsvPath,
                    outputPath,
                    temporaryDirectory,
                    csvPath,
                    sourceCsvPath,
                    unresolvedKeyCount);
            }
            catch (Exception ex)
            {
                Program.Log(ex);
                Program.ShowMessage(
                    $"翻譯回填前置檢查發生錯誤：{ex.Message}\r\n診斷資料保留於：{temporaryDirectory}",
                    "翻譯安全回填失敗",
                    MessageType.Error);
            }
        }

        private bool GridSafety_ValidateCsvAndCountMissingKeys(
            string csvPath,
            string locale,
            out int unresolvedKeyCount,
            out string error)
        {
            unresolvedKeyCount = 0;
            error = string.Empty;
            try
            {
                List<GridSafetyCsvRow> rows = GridSafety_ReadCsvRows(csvPath, locale, out _);
                var namedKeys = new HashSet<string>(StringComparer.Ordinal);
                var missingIndices = new HashSet<int>();

                foreach (GridSafetyCsvRow row in rows)
                {
                    if (string.IsNullOrEmpty(row.Key))
                    {
                        if (row.HasAnyTranslationValue)
                        {
                            error = $"CSV 第 {row.RowNumber + 1:N0} 筆資料在至少一個語系有翻譯文字，但 key 欄是空白。GDRE 無法安全判定要更新哪個訊息索引。";
                            return false;
                        }
                        continue;
                    }

                    if (row.Key.StartsWith(GridSafetyMissingKeyPrefix, StringComparison.Ordinal))
                    {
                        if (!GridSafety_TryParseMissingKey(row.Key, out int index))
                        {
                            error = $"CSV 第 {row.RowNumber + 1:N0} 筆的 MissingKey 索引格式錯誤：{row.Key}";
                            return false;
                        }
                        if (!missingIndices.Add(index))
                        {
                            error = $"CSV 重複使用 MissingKey 索引 {index}；同一個原始翻譯位置不能被更新兩次。";
                            return false;
                        }
                        unresolvedKeyCount++;
                        continue;
                    }

                    if (row.Key.Contains('\r') || row.Key.Contains('\n'))
                    {
                        error = $"CSV 第 {row.RowNumber + 1:N0} 筆 key 含有換行字元，無法安全建立 GDRE key hint。";
                        return false;
                    }
                    if (!namedKeys.Add(row.Key))
                    {
                        error = $"CSV 有重複的 key「{row.Key}」，GDRE 可能更新到非預期項目。";
                        return false;
                    }
                }

                if (rows.Count == 0)
                {
                    error = "CSV 沒有翻譯資料列。";
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                Program.Log(ex);
                return false;
            }
        }

        private sealed class GridSafetyCsvRow
        {
            public int RowNumber { get; init; }
            public string Key { get; init; } = string.Empty;
            public string Value { get; init; } = string.Empty;
            public bool HasAnyTranslationValue { get; init; }
        }

        private static List<GridSafetyCsvRow> GridSafety_ReadCsvRows(string csvPath, string locale, out int dataRowCount)
        {
            List<List<string>> records = UserFixesReadCsvRecords(csvPath);
            if (records.Count == 0)
                throw new InvalidDataException("CSV 缺少標題列。");

            List<string> header = records[0];
            if (header.Count < 2)
                throw new InvalidDataException("CSV 標題列至少要有 key 與一個語系欄位。");

            // Ignore only surplus blank lines at the end of the file. A blank
            // translation slot exported by GDRE still contains all CSV columns.
            while (records.Count > 1 && records[^1].Count == 1 &&
                string.IsNullOrEmpty(records[^1][0]))
            {
                records.RemoveAt(records.Count - 1);
            }

            int keyIndex = header.FindIndex(value => value.Equals("key", StringComparison.Ordinal));
            int localeIndex = header.FindIndex(value => value.Equals(locale, StringComparison.Ordinal));
            if (keyIndex < 0 || header.FindLastIndex(value => value.Equals("key", StringComparison.Ordinal)) != keyIndex)
                throw new InvalidDataException("CSV 必須包含唯一且大小寫完全相同的 key 欄位。");
            if (localeIndex < 0 || header.FindLastIndex(value => value.Equals(locale, StringComparison.Ordinal)) != localeIndex)
                throw new InvalidDataException($"CSV 必須包含唯一的目標語系欄位「{locale}」。");

            int[] translationColumns = Enumerable.Range(0, header.Count)
                .Where(index => index != keyIndex)
                .ToArray();
            dataRowCount = records.Count - 1;
            var rows = new List<GridSafetyCsvRow>(Math.Max(0, dataRowCount));
            for (int i = 1; i < records.Count; i++)
            {
                List<string> record = records[i];
                if (record.Count != header.Count)
                    throw new InvalidDataException(
                        $"CSV 第 {i + 1:N0} 筆資料有 {record.Count:N0} 欄，但標題列有 {header.Count:N0} 欄。請勿刪除逗號欄位或增加額外欄位。資料形狀不一致時無法安全回填。");
                if (keyIndex >= record.Count)
                    throw new InvalidDataException($"CSV 第 {i + 1:N0} 筆資料缺少 key 欄位。");
                string key = record[keyIndex];
                string value = localeIndex < record.Count ? record[localeIndex] : string.Empty;
                value = value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
                bool hasAnyTranslationValue = translationColumns.Any(index =>
                    index < record.Count && !string.IsNullOrEmpty(record[index]));
                rows.Add(new GridSafetyCsvRow
                {
                    RowNumber = i - 1,
                    Key = key,
                    Value = value,
                    HasAnyTranslationValue = hasAnyTranslationValue
                });
            }
            return rows;
        }

        private static bool GridSafety_TryParseMissingKey(string key, out int messageIndex)
        {
            messageIndex = -1;
            int separator = key.IndexOf(':', GridSafetyMissingKeyPrefix.Length);
            if (separator <= GridSafetyMissingKeyPrefix.Length || !key.EndsWith('>'))
                return false;

            string indexText = key[GridSafetyMissingKeyPrefix.Length..separator];
            return int.TryParse(indexText,
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,
                out messageIndex) && messageIndex >= 0;
        }

        private void GridSafety_PreflightSourceCsv(
            string gdreExecutable,
            string sourcePackPath,
            string translationPath,
            string locale,
            string hintPath,
            byte[]? encryptionKey,
            string baselineDirectory,
            string normalizedCsvPath,
            string outputPath,
            string temporaryDirectory,
            string originalCsvPath,
            string sourceCsvVirtualPath,
            int unresolvedKeyCount)
        {
            ProcessStartInfo startInfo = FeatureCreateGdreProcessStartInfo(gdreExecutable);
            startInfo.ArgumentList.Add("--headless");
            startInfo.ArgumentList.Add($"--recover={sourcePackPath}");
            startInfo.ArgumentList.Add($"--include={translationPath}");
            // Do NOT feed edited CSV keys into the source baseline recovery. Doing so
            // would let a renamed/forged key influence the very baseline used to accept it.
            // First recover with GDRE's original heuristic, then build a hint only from
            // names independently confirmed by that source-PCK baseline.
            startInfo.ArgumentList.Add($"--output={baselineDirectory}");
            if (encryptionKey is { Length: 32 })
                startInfo.ArgumentList.Add($"--key={Convert.ToHexString(encryptionKey)}");

            UserFixesRunGdreProcess(startInfo, exitCode =>
            {
                if (exitCode != 0)
                {
                    GridSafety_ShowFailure(
                        $"GDRE 無法重新匯出來源 PCK 的指定翻譯，結束代碼 {exitCode}。\r\n原始封包未變更。",
                        "來源翻譯核對失敗",
                        temporaryDirectory);
                    return;
                }

                try
                {
                    string[] csvFiles = Directory.GetFiles(baselineDirectory, "*.csv", SearchOption.AllDirectories);
                    if (csvFiles.Length != 1)
                    {
                        GridSafety_ShowFailure(
                            $"來源 PCK 的指定翻譯預期產生 1 個 CSV，實際產生 {csvFiles.Length} 個。無法確定索引基準。",
                            "來源翻譯核對失敗",
                            temporaryDirectory);
                        return;
                    }

                    List<GridSafetyCsvRow> baselineRows = GridSafety_ReadCsvRows(csvFiles[0], locale, out int baselineRowCount);
                    List<GridSafetyCsvRow> editedRows = GridSafety_ReadCsvRows(normalizedCsvPath, locale, out _);
                    if (!GridSafety_BuildIndexMap(baselineRows, baselineRowCount, out Dictionary<string, int> baselineNamedKeys,
                        out HashSet<int> baselineIndices, out string mapError))
                    {
                        GridSafety_ShowFailure(mapError, "來源翻譯索引不完整", temporaryDirectory);
                        return;
                    }

                    if (!GridSafety_MapEditedRows(editedRows, baselineNamedKeys, baselineRowCount,
                        out Dictionary<int, string> expectedByIndex, out HashSet<int> editedIndices, out string editedError))
                    {
                        GridSafety_ShowFailure(editedError, "編輯後 CSV 索引不安全", temporaryDirectory);
                        return;
                    }

                    if (!baselineIndices.SetEquals(editedIndices))
                    {
                        int missing = baselineIndices.Except(editedIndices).Count();
                        int extra = editedIndices.Except(baselineIndices).Count();
                        GridSafety_ShowFailure(
                            $"編輯後 CSV 與原始 PCK 的 key／訊息索引集合不一致。\r\n缺少原始索引：{missing:N0} 筆；多出或錯置索引：{extra:N0} 筆。\r\n這通常代表 CSV 刪除了資料列、改寫 key，或改變了無法還原名稱的 MissingKey 索引。已停止回填。",
                            "翻譯資料列不完整",
                            temporaryDirectory);
                        return;
                    }

                    // Now that every edited key has been matched to an independently
                    // recovered source key/index, persist only these trusted key hints
                    // for the post-patch readback. This stabilizes GDRE's heuristic
                    // without allowing edited key names to define their own baseline.
                    File.WriteAllLines(hintPath, baselineNamedKeys.Keys, new UTF8Encoding(false));

                    GridSafety_RunPatch(
                        gdreExecutable, sourcePackPath, translationPath, sourceCsvVirtualPath, locale,
                        outputPath, normalizedCsvPath, hintPath, encryptionKey, temporaryDirectory,
                        originalCsvPath, baselineNamedKeys, expectedByIndex, baselineIndices, unresolvedKeyCount);
                }
                catch (Exception ex)
                {
                    Program.Log(ex);
                    GridSafety_ShowFailure($"比對原始翻譯 CSV 時發生錯誤：{ex.Message}", "翻譯來源核對失敗", temporaryDirectory);
                }
            });
        }

        private static bool GridSafety_BuildIndexMap(
            IReadOnlyList<GridSafetyCsvRow> rows,
            int rowCount,
            out Dictionary<string, int> namedKeys,
            out HashSet<int> indices,
            out string error)
        {
            namedKeys = new Dictionary<string, int>(StringComparer.Ordinal);
            indices = new HashSet<int>();
            error = string.Empty;

            foreach (GridSafetyCsvRow row in rows)
            {
                if (string.IsNullOrEmpty(row.Key))
                {
                    if (!string.IsNullOrEmpty(row.Value))
                    {
                        error = $"來源 PCK 匯出的第 {row.RowNumber + 1:N0} 筆翻譯有文字卻沒有 key／索引。";
                        return false;
                    }
                    continue;
                }

                int index;
                if (row.Key.StartsWith(GridSafetyMissingKeyPrefix, StringComparison.Ordinal))
                {
                    if (!GridSafety_TryParseMissingKey(row.Key, out index))
                    {
                        error = $"來源 CSV 的 MissingKey 格式無效：{row.Key}";
                        return false;
                    }
                }
                else
                {
                    index = row.RowNumber;
                    if (!namedKeys.TryAdd(row.Key, index))
                    {
                        error = $"來源 CSV 有重複 key「{row.Key}」，不能建立唯一索引基準。";
                        return false;
                    }
                }

                if (index >= rowCount || !indices.Add(index))
                {
                    error = $"來源 CSV 的訊息索引 {index} 超出範圍或重複；資料列數為 {rowCount:N0}。";
                    return false;
                }
            }

            if (indices.Count == 0)
            {
                error = "來源 CSV 沒有可核對的翻譯 key／訊息索引。";
                return false;
            }
            return true;
        }

        private static bool GridSafety_MapEditedRows(
            IReadOnlyList<GridSafetyCsvRow> rows,
            IReadOnlyDictionary<string, int> baselineNamedKeys,
            int baselineRowCount,
            out Dictionary<int, string> valuesByIndex,
            out HashSet<int> indices,
            out string error)
        {
            valuesByIndex = new Dictionary<int, string>();
            indices = new HashSet<int>();
            error = string.Empty;

            foreach (GridSafetyCsvRow row in rows)
            {
                if (string.IsNullOrEmpty(row.Key))
                {
                    if (row.HasAnyTranslationValue)
                    {
                        error = $"CSV 第 {row.RowNumber + 1:N0} 筆至少一個語系有翻譯文字但 key 欄空白，不能安全回填。";
                        return false;
                    }
                    continue;
                }

                int index;
                if (row.Key.StartsWith(GridSafetyMissingKeyPrefix, StringComparison.Ordinal))
                {
                    if (!GridSafety_TryParseMissingKey(row.Key, out index))
                    {
                        error = $"CSV 第 {row.RowNumber + 1:N0} 筆的 MissingKey 索引格式錯誤。";
                        return false;
                    }
                }
                else if (!baselineNamedKeys.TryGetValue(row.Key, out index))
                {
                    error = $"CSV 的 key「{row.Key}」不在原始 PCK 的 key 清單中；請勿新增、改名 key 欄。";
                    return false;
                }

                if (index < 0 || index >= baselineRowCount)
                {
                    error = $"CSV 的訊息索引 {index} 超出原始翻譯範圍（{baselineRowCount:N0} 筆）。";
                    return false;
                }
                if (!indices.Add(index))
                {
                    error = $"CSV 有兩筆資料指向同一個原始訊息索引 {index}，已停止以避免覆寫錯誤項目。";
                    return false;
                }

                valuesByIndex.Add(index, row.Value);
            }
            return true;
        }

        private void GridSafety_RunPatch(
            string gdreExecutable,
            string sourcePackPath,
            string translationPath,
            string sourceCsvVirtualPath,
            string locale,
            string outputPath,
            string normalizedCsvPath,
            string hintPath,
            byte[]? encryptionKey,
            string temporaryDirectory,
            string originalCsvPath,
            Dictionary<string, int> baselineNamedKeys,
            Dictionary<int, string> expectedByIndex,
            HashSet<int> baselineIndices,
            int unresolvedKeyCount)
        {
            ProcessStartInfo patchInfo = FeatureCreateGdreProcessStartInfo(gdreExecutable);
            patchInfo.ArgumentList.Add("--headless");
            patchInfo.ArgumentList.Add($"--pck-patch={sourcePackPath}");
            patchInfo.ArgumentList.Add($"--patch-translations={normalizedCsvPath}={sourceCsvVirtualPath}");
            patchInfo.ArgumentList.Add($"--locales={locale}");
            patchInfo.ArgumentList.Add($"--output={outputPath}");
            if (encryptionKey is { Length: 32 })
                patchInfo.ArgumentList.Add($"--key={Convert.ToHexString(encryptionKey)}");

            UserFixesRunGdreProcess(patchInfo, exitCode =>
            {
                if (exitCode != 0 || !File.Exists(outputPath) || new FileInfo(outputPath).Length == 0)
                {
                    GridSafety_ShowFailure(
                        $"GDRE 翻譯修補沒有成功產生非空 PCK。結束代碼：{exitCode}。",
                        "GDRE 翻譯修補失敗",
                        temporaryDirectory);
                    return;
                }

                RuntimeFixesVerifyPckStructure(outputPath, translationPath, encryptionKey,
                    (structureVerified, structureMessage) =>
                    {
                        if (!structureVerified)
                        {
                            GridSafety_ShowFailure(
                                "新 PCK 結構或目標翻譯資源 MD5 檢查未通過。\r\n" + structureMessage,
                                "PCK 結構驗證失敗",
                                temporaryDirectory,
                                outputPath);
                            return;
                        }

                        GridSafety_VerifyPatchedTranslation(
                            gdreExecutable, outputPath, translationPath, locale, hintPath,
                            encryptionKey, temporaryDirectory, baselineNamedKeys, expectedByIndex,
                            baselineIndices, structureMessage,
                            (verified, readbackMessage) =>
                            {
                                if (!verified)
                                {
                                    GridSafety_ShowFailure(
                                        "PCK 結構檢查通過，但逐筆翻譯回讀不一致。\r\n" + readbackMessage +
                                        "\r\n\r\n請勿用新 PCK 取代原始封包。",
                                        "翻譯內容驗證失敗",
                                        temporaryDirectory,
                                        outputPath);
                                    return;
                                }

                                UserFixesRememberTranslationSourcePath(originalCsvPath, sourceCsvVirtualPath);
                                UserFixesTryDeleteDirectory(temporaryDirectory);

                                Program.ShowMessage(
                                    $"翻譯 PCK 已建立並通過資料回讀驗證。\r\n\r\n" +
                                    $"目標語系：{locale}\r\n" +
                                    $"回讀比對：{expectedByIndex.Count:N0} 個原始訊息索引\r\n" +
                                    $"GDRE 無法還原原始名稱的 key：{unresolvedKeyCount:N0} 筆（以索引方式保留，逐筆回讀一致）\r\n" +
                                    "PCK 結構：通過；目標 .translation 解壓與 MD5：通過\r\n" +
                                    "原始 PCK：未覆寫\r\n" +
                                    "注意：這是封包與翻譯資料驗證，尚未啟動遊戲測試執行時語系。\r\n\r\n" +
                                    $"{readbackMessage}\r\n\r\n新 PCK：\r\n{outputPath}",
                                    "翻譯 PCK 建立及驗證完成",
                                    MessageType.Info);
                                UserFixesOpenContainingDirectory(outputPath);
                            });
                    });
            });
        }

        private void GridSafety_VerifyPatchedTranslation(
            string gdreExecutable,
            string patchedPackPath,
            string translationPath,
            string locale,
            string hintPath,
            byte[]? encryptionKey,
            string temporaryDirectory,
            IReadOnlyDictionary<string, int> baselineNamedKeys,
            IReadOnlyDictionary<int, string> expectedByIndex,
            IReadOnlySet<int> baselineIndices,
            string structureMessage,
            Action<bool, string> completed)
        {
            string readbackDirectory = Path.Combine(temporaryDirectory, "semantic-readback");
            Directory.CreateDirectory(readbackDirectory);
            ProcessStartInfo verifyInfo = FeatureCreateGdreProcessStartInfo(gdreExecutable);
            verifyInfo.ArgumentList.Add("--headless");
            verifyInfo.ArgumentList.Add($"--recover={patchedPackPath}");
            verifyInfo.ArgumentList.Add($"--include={translationPath}");
            if (File.Exists(hintPath) && new FileInfo(hintPath).Length > 0)
                verifyInfo.ArgumentList.Add($"--translation-hint={hintPath}");
            verifyInfo.ArgumentList.Add($"--output={readbackDirectory}");
            if (encryptionKey is { Length: 32 })
                verifyInfo.ArgumentList.Add($"--key={Convert.ToHexString(encryptionKey)}");

            UserFixesRunGdreProcess(verifyInfo, exitCode =>
            {
                if (exitCode != 0)
                {
                    completed(false, $"GDRE 回讀新 PCK 失敗，結束代碼 {exitCode}。結構檢查：{structureMessage}");
                    return;
                }

                try
                {
                    string[] csvFiles = Directory.GetFiles(readbackDirectory, "*.csv", SearchOption.AllDirectories);
                    if (csvFiles.Length != 1)
                    {
                        completed(false, $"新 PCK 回讀預期得到一個 CSV，實際得到 {csvFiles.Length} 個。");
                        return;
                    }

                    List<GridSafetyCsvRow> actualRows = GridSafety_ReadCsvRows(csvFiles[0], locale, out int actualRowCount);
                    if (!GridSafety_MapEditedRows(actualRows, baselineNamedKeys, actualRowCount,
                        out Dictionary<int, string> actualByIndex, out HashSet<int> actualIndices, out string mapError))
                    {
                        completed(false, "新 PCK 回讀 CSV 的 key／索引無法對應原始清單：" + mapError);
                        return;
                    }

                    if (!baselineIndices.SetEquals(actualIndices))
                    {
                        int missing = baselineIndices.Except(actualIndices).Count();
                        int extra = actualIndices.Except(baselineIndices).Count();
                        completed(false, $"新 PCK 回讀的索引集合不一致。缺少 {missing:N0} 筆，多出 {extra:N0} 筆。");
                        return;
                    }

                    foreach (KeyValuePair<int, string> expected in expectedByIndex)
                    {
                        if (!actualByIndex.TryGetValue(expected.Key, out string? actualValue))
                        {
                            completed(false, $"新 PCK 回讀結果缺少原始訊息索引 {expected.Key}。");
                            return;
                        }
                        if (!string.Equals(expected.Value, actualValue, StringComparison.Ordinal))
                        {
                            completed(false, $"原始訊息索引 {expected.Key} 的翻譯文字與編輯後 CSV 不一致。\r\nCSV：{expected.Value}\r\nPCK：{actualValue}");
                            return;
                        }
                    }

                    UserFixesTryDeleteDirectory(readbackDirectory);
                    completed(true,
                        $"已用同一份 key hint 重新匯出，並依原始索引逐筆比對 {expectedByIndex.Count:N0} 筆翻譯；所有值一致。");
                }
                catch (Exception ex)
                {
                    Program.Log(ex);
                    completed(false, "解析新 PCK 回讀 CSV 時發生錯誤：" + ex.Message);
                }
            });
        }

        private void GridSafety_ShowFailure(string message, string title, string temporaryDirectory, string? outputPath = null)
        {
            string details = message + "\r\n\r\n原始 PCK 未覆寫。";
            if (!string.IsNullOrWhiteSpace(outputPath) && File.Exists(outputPath))
                details += "\r\n未通過完整驗證的新 PCK 保留於：\r\n" + outputPath;
            details += "\r\n診斷資料保留於：\r\n" + temporaryDirectory;
            Program.ShowMessage(details, title, MessageType.Warning);
            if (!string.IsNullOrWhiteSpace(outputPath) && File.Exists(outputPath))
                UserFixesOpenContainingDirectory(outputPath);
        }
    }
}
