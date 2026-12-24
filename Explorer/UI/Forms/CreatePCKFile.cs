using static GodotPCKExplorer.UI.UIComponents.PCKVersionSelector;
using System.Globalization;
using System.Text.RegularExpressions;

namespace GodotPCKExplorer.UI
{
    public partial class CreatePCKFile : Form
    {
        Dictionary<string, PCKPackerFile> filesToPack = [];
        List<KeyValuePair<string, PCKPackerFile>> visiblePackEntries = [];
        long allPackSize;
        long visiblePackSize;
        bool visiblePreviewPaths;
        bool visiblePatchEnabled;
        int virtualSortColumn = -1;
        bool virtualSortAscending = true;
        readonly Font MatchCaseNormal;
        readonly Font MatchCaseStrikeout;

        readonly List<Control> patchModeControls = [];

        string currentSelectedDir = "";
        string currentSelectedPrefix = "";
        PCKReader pckReader = new();
        string? loadedPatchEncryptionKey;
        long loadedPatchTargetLength = -1;
        DateTime loadedPatchTargetLastWriteUtc;

        DataGridViewCellStyle styleNormalFile = new DataGridViewCellStyle();
        DataGridViewCellStyle styleRealFile = new DataGridViewCellStyle();
        DataGridViewCellStyle stylePCKFile = new DataGridViewCellStyle();
        DataGridViewCellStyle styleNormalFileSize = new DataGridViewCellStyle();
        DataGridViewCellStyle styleRealFileSize = new DataGridViewCellStyle();
        DataGridViewCellStyle stylePCKFileSize = new DataGridViewCellStyle();

        public CreatePCKFile()
        {
            InitializeComponent();
            Icon = Properties.Resources.icon;

            {
                styleNormalFile = dataGridView1.DefaultCellStyle.Clone();
                styleRealFile = dataGridView1.DefaultCellStyle.Clone();
                stylePCKFile = dataGridView1.DefaultCellStyle.Clone();

                styleRealFile.ForeColor = SystemColors.ControlText;
                styleRealFile.Font = new Font(styleRealFile.Font, FontStyle.Bold);

                stylePCKFile.ForeColor = SystemColors.ControlDarkDark;

                styleNormalFileSize = styleNormalFile.Clone();
                styleNormalFileSize.Alignment = DataGridViewContentAlignment.MiddleRight;
                styleRealFileSize = styleRealFile.Clone();
                styleRealFileSize.Alignment = DataGridViewContentAlignment.MiddleRight;
                stylePCKFileSize = stylePCKFile.Clone();
                stylePCKFileSize.Alignment = DataGridViewContentAlignment.MiddleRight;
            }

            tb_folder_path.Text = currentSelectedDir = GUIConfig.Instance.PackFolderPath;
            tb_prefix.Text = currentSelectedPrefix = GUIConfig.Instance.PackPathPrefix;

            MatchCaseNormal = btn_match_case.Font;
            MatchCaseStrikeout = new Font(btn_match_case.Font, FontStyle.Strikeout);
            UpdateMatchCaseFilterButton();

            cb_packFiltered.Checked = GUIConfig.Instance.PackOnlyFiltered;
            cb_previewPaths.Checked = GUIConfig.Instance.PackPreviewPaths;

            var ver = GUIConfig.Instance.PackVersion;
            pckVersionSelector1.SetVersion(ver);
            pckVersionSelector1.VersionChanged += PckVersionSelector1_VersionChanged;

            cb_embed.Checked = GUIConfig.Instance.PackEmbedPCK;

            nud_alignment.Value = GUIConfig.Instance.PackPCKAlignment;
            cb_enable_encryption.Checked = GUIConfig.Instance.PackEncryptPCK;

            cb_enable_patching.Checked = GUIConfig.Instance.PackPatchingEnabled;
            tb_patch_target.Text = GUIConfig.Instance.PackPatchingTarget;
            patchModeControls.Add(tb_patch_target);
            patchModeControls.Add(btn_browse_patch_target);
            UpdatePatchModeControls();
            CalculatePCKSize();

            cb_packFiltered.CheckedChanged += cb_packFiltered_CheckedChanged;
            cb_previewPaths.CheckedChanged += cb_previewPaths_CheckedChanged;
            cb_enable_patching.CheckedChanged += cb_enable_patching_CheckedChanged;

            dataGridView1.VirtualMode = true;
            dataGridView1.AllowUserToAddRows = false;
            dataGridView1.AllowUserToDeleteRows = false;
            dataGridView1.CellValueNeeded += dataGridView1_CellValueNeeded;
            dataGridView1.CellFormatting += dataGridView1_CellFormatting;
            dataGridView1.ColumnHeaderMouseClick += dataGridView1_ColumnHeaderMouseClick;
            dataGridView1.KeyDown += dataGridView1_KeyDown;
            foreach (DataGridViewColumn column in dataGridView1.Columns)
                column.SortMode = DataGridViewColumnSortMode.Programmatic;
            dataGridView1.RowCount = 0;
        }

        private void CreatePCKFile_Shown(object sender, EventArgs e)
        {
            RefreshFilesList();
        }

        void RefreshFilesList()
        {
            SetFolderPath(tb_folder_path.Text);
        }

        public void SetFolderPath(string path)
        {
            currentSelectedDir = path;
            RegenerateFilesToPackList();
        }

        void RegenerateFilesToPackList()
        {
            bool patchEnabled = cb_enable_patching.Checked && !string.IsNullOrWhiteSpace(tb_patch_target.Text);
            string targetPath = string.Empty;
            if (patchEnabled)
            {
                try
                {
                    targetPath = Path.GetFullPath(tb_patch_target.Text);
                }
                catch (Exception ex)
                {
                    Program.ShowMessage($"修補 PCK 路徑無效：\n{ex.Message}", "錯誤", MessageType.Error);
                    return;
                }
            }
            string encryptionKey = GUIConfig.PackEncryptionKey ?? string.Empty;
            PCKVersion version = pckVersionSelector1.GetVersion(true);
            string sourceDirectory = currentSelectedDir;
            string pathPrefix = tb_prefix.Text;

            // A new source/patch generation invalidates the previous virtual row map.
            // If the user cancels the new filter operation, never leave stale rows
            // that could accidentally be packed from the previous source selection.
            visiblePackEntries = [];
            visiblePackSize = 0;
            dataGridView1.RowCount = 0;
            dataGridView1.ClearSelection();

            if (patchEnabled && !File.Exists(targetPath))
            {
                Program.DoTaskWithProgressBar(_ => pckReader.Close(), this);
                loadedPatchEncryptionKey = null;
                loadedPatchTargetLength = -1;
                filesToPack = [];
                allPackSize = 0;
                UpdateTableContent();
                Program.ShowMessage("要修補的 PCK 檔案不存在。", "錯誤", MessageType.Error);
                return;
            }

            bool sameLoadedTarget = patchEnabled && pckReader.IsOpened &&
                string.Equals(pckReader.PackPath, targetPath, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(loadedPatchEncryptionKey, encryptionKey, StringComparison.Ordinal) &&
                File.Exists(targetPath) &&
                loadedPatchTargetLength == new FileInfo(targetPath).Length &&
                loadedPatchTargetLastWriteUtc == File.GetLastWriteTimeUtc(targetPath);

            Dictionary<string, PCKPackerFile>? preparedFiles = null;
            long preparedTotalSize = 0;
            bool cancelled = false;
            bool patchOpenFailed = false;
            bool invalidVersion = !version.IsValid();

            if (!patchEnabled && !pckReader.IsOpened && !Directory.Exists(sourceDirectory))
            {
                filesToPack = [];
                allPackSize = 0;
                UpdateTableContent();
                return;
            }

            Program.DoTaskWithProgressBar(token =>
            {
                if (token.IsCancellationRequested)
                {
                    cancelled = true;
                    return;
                }

                if (patchEnabled && !sameLoadedTarget)
                {
                    PCKReaderEncryptionKeyResult getEncKey()
                    {
                        return new PCKReaderEncryptionKeyResult { Key = encryptionKey };
                    }

                    if (!pckReader.OpenFile(
                        targetPath,
                        logFileNamesProgress: false,
                        getEncryptionKey: getEncKey,
                        cancellationToken: token))
                    {
                        patchOpenFailed = !token.IsCancellationRequested;
                        cancelled = token.IsCancellationRequested;
                        return;
                    }
                }
                else if (!patchEnabled)
                {
                    // A large dictionary can take noticeable time to clear; keep it off
                    // the UI thread when patch mode is disabled.
                    pckReader.Close();
                }

                if (invalidVersion)
                {
                    preparedFiles = new Dictionary<string, PCKPackerFile>();
                    return;
                }

                var result = new Dictionary<string, PCKPackerFile>(
                    pckReader.IsOpened ? pckReader.Files.Count : 0,
                    StringComparer.Ordinal);
                int processed = 0;
                int progressInterval = Math.Max(4096, (pckReader.IsOpened ? pckReader.Files.Count : 0) / 100);

                // Wrap existing PCK entries while the source reader is already on the
                // worker. The UI never walks a large patch dictionary synchronously.
                if (pckReader.IsOpened)
                {
                    foreach (var entry in pckReader.Files)
                    {
                        result[entry.Key] = new PCKPackerPCKFile(entry.Value);
                        preparedTotalSize += entry.Value.Size;
                        processed++;
                        if (processed % progressInterval == 0)
                            Program.LogProgress("整理修補清單", processed, "已處理：");
                        if ((processed & 4095) == 0 && token.IsCancellationRequested)
                        {
                            cancelled = true;
                            pckReader.Close();
                            return;
                        }
                    }
                }

                // Folder enumeration also runs on this worker. GetListOfFilesToPack
                // retains its existing safe path checks and cancellation behavior.
                if (Directory.Exists(sourceDirectory))
                {
                    var scannedFiles = PCKUtils.GetListOfFilesToPack(
                        Path.GetFullPath(sourceDirectory), version, pathPrefix, cancellationToken: token);
                    int scannedCount = 0;
                    foreach (var file in scannedFiles)
                    {
                        if (result.TryGetValue(file.Path, out PCKPackerFile? replaced))
                            preparedTotalSize -= replaced.Size;
                        result[file.Path] = file;
                        preparedTotalSize += file.Size;
                        scannedCount++;
                        if ((scannedCount & 4095) == 0 && token.IsCancellationRequested)
                        {
                            cancelled = true;
                            if (!sameLoadedTarget)
                                pckReader.Close();
                            return;
                        }
                    }
                }

                if (token.IsCancellationRequested)
                {
                    cancelled = true;
                    if (!sameLoadedTarget)
                        pckReader.Close();
                    return;
                }

                preparedFiles = result;
            }, this);

            if (cancelled)
            {
                filesToPack = [];
                allPackSize = 0;
                UpdateTableContent();
                return;
            }

            if (patchOpenFailed)
            {
                pckReader.Close();
                loadedPatchEncryptionKey = null;
                loadedPatchTargetLength = -1;
                filesToPack = [];
                allPackSize = 0;
                UpdateTableContent();
                Program.ShowMessage("無法開啟要修補的 PCK 檔案。\n若檔案包含加密資料，請在「加密設定」中輸入加密金鑰。", "錯誤", MessageType.Error);
                return;
            }

            if (patchEnabled && !sameLoadedTarget && pckReader.IsOpened)
            {
                loadedPatchEncryptionKey = encryptionKey;
                loadedPatchTargetLength = new FileInfo(targetPath).Length;
                loadedPatchTargetLastWriteUtc = File.GetLastWriteTimeUtc(targetPath);
            }
            else if (!patchEnabled)
            {
                loadedPatchEncryptionKey = null;
                loadedPatchTargetLength = -1;
            }

            filesToPack = preparedFiles ?? [];
            allPackSize = preparedTotalSize;
            virtualSortColumn = -1;
            virtualSortAscending = true;
            UpdateTableContent();
        }

        IEnumerable<PCKPackerFile> GetFilesList(bool packFiltered)
        {
            return packFiltered
                ? visiblePackEntries.Select(entry => entry.Value)
                : filesToPack.Values;
        }

        void CalculatePCKSize()
        {
            long size = cb_packFiltered.Checked ? visiblePackSize : allPackSize;
            l_total_size.Text = $"總大小：約{Utils.SizeSuffix(size)}";
            l_total_count.Text = $"檔案數量： {filesToPack.Count}";
        }

        void UpdateTableContent()
        {
            bool preview = cb_previewPaths.Checked;
            bool patchEnabled = cb_enable_patching.Checked && pckReader.IsOpened;
            string filter = searchText.Text;
            bool hasFilter = !string.IsNullOrWhiteSpace(filter);
            bool matchCase = GUIConfig.Instance.MatchCaseFilterPackingForm;
            List<KeyValuePair<string, PCKPackerFile>>? preparedEntries = null;
            long preparedVisibleSize = 0;
            bool containsRemoval = false;
            bool completed = true;

            void BuildVisibleEntries(CancellationToken token)
            {
                Regex? filterRegex = null;
                if (hasFilter)
                {
                    string pattern = Utils.WildCardToRegular(matchCase ? filter : filter.ToLowerInvariant());
                    filterRegex = new Regex(pattern, matchCase ? RegexOptions.None : RegexOptions.CultureInvariant);
                }

                var entries = new List<KeyValuePair<string, PCKPackerFile>>(
                    Math.Min(filesToPack.Count, 8192));
                int processed = 0;
                int progressInterval = Math.Max(4096, filesToPack.Count / 100);
                long visibleSize = 0;
                bool hasRemoval = false;

                foreach (var entry in filesToPack)
                {
                    hasRemoval |= entry.Value.IsRemoval;
                    bool matches = !hasFilter || filterRegex!.IsMatch(
                        matchCase ? entry.Key : entry.Key.ToLowerInvariant());
                    if (matches && (!patchEnabled || preview || entry.Value is PCKPackerRegularFile))
                    {
                        entries.Add(entry);
                        visibleSize += entry.Value.Size;
                    }

                    processed++;
                    if (processed % progressInterval == 0 || processed == filesToPack.Count)
                        Program.LogProgress("整理封裝清單", processed, "已處理：");
                    if ((processed & 4095) == 0 && token.IsCancellationRequested)
                    {
                        completed = false;
                        return;
                    }
                }

                if (token.IsCancellationRequested)
                {
                    completed = false;
                    return;
                }

                SortVisiblePackEntries(entries, preview);
                if (token.IsCancellationRequested)
                {
                    completed = false;
                    return;
                }
                preparedEntries = entries;
                preparedVisibleSize = visibleSize;
                containsRemoval = hasRemoval;
            }

            if (filesToPack.Count >= 50_000 && IsHandleCreated && !IsDisposed)
                Program.DoTaskWithProgressBar(BuildVisibleEntries, this);
            else
                BuildVisibleEntries(CancellationToken.None);

            if (!completed || preparedEntries == null)
                return;

            visiblePackEntries = preparedEntries;
            visiblePackSize = preparedVisibleSize;
            visiblePreviewPaths = preview;
            visiblePatchEnabled = patchEnabled;
            dataGridView1.Columns["patch"]!.Visible = patchEnabled;
            dataGridView1.Columns["removal"]!.Visible = containsRemoval;
            dataGridView1.RowCount = visiblePackEntries.Count;
            dataGridView1.ClearSelection();
            dataGridView1.Invalidate();
            CalculatePCKSize();
        }

        private void dataGridView1_CellValueNeeded(object? sender, DataGridViewCellValueEventArgs e)
        {
            if (e.RowIndex < 0 || e.RowIndex >= visiblePackEntries.Count ||
                e.ColumnIndex < 0 || e.ColumnIndex >= dataGridView1.Columns.Count)
                return;

            PCKPackerFile file = visiblePackEntries[e.RowIndex].Value;
            e.Value = dataGridView1.Columns[e.ColumnIndex].Name switch
            {
                "filePath" => file is PCKPackerRegularFile regular && !visiblePreviewPaths
                    ? regular.OriginalPath : file.Path,
                "size" => GetPackFileSizeDisplay(file),
                "patch" => file is PCKPackerRegularFile ? "*" : string.Empty,
                "removal" => file.IsRemoval ? "*" : string.Empty,
                _ => null
            };
        }

        private string GetPackFileSizeDisplay(PCKPackerFile file)
        {
            if (file is PCKPackerRegularFile regular &&
                pckReader.Files.TryGetValue(regular.Path, out PCKReaderFile? original))
                return $"{Utils.SizeSuffix(original.Size)} -> {Utils.SizeSuffix(file.Size)}";
            return Utils.SizeSuffix(file.Size);
        }

        private void dataGridView1_CellFormatting(object? sender, DataGridViewCellFormattingEventArgs e)
        {
            if (e.RowIndex < 0 || e.RowIndex >= visiblePackEntries.Count)
                return;

            bool isRegular = visiblePackEntries[e.RowIndex].Value is PCKPackerRegularFile;
            if (e.ColumnIndex == 0)
                e.CellStyle = !visiblePatchEnabled ? styleNormalFile : isRegular ? styleRealFile : stylePCKFile;
            else if (e.ColumnIndex == 1)
                e.CellStyle = !visiblePatchEnabled ? styleNormalFileSize : isRegular ? styleRealFileSize : stylePCKFileSize;
        }

        private void dataGridView1_ColumnHeaderMouseClick(object? sender, DataGridViewCellMouseEventArgs e)
        {
            if (e.ColumnIndex < 0 || e.ColumnIndex >= dataGridView1.Columns.Count || visiblePackEntries.Count < 2)
                return;

            if (virtualSortColumn == e.ColumnIndex)
                virtualSortAscending = !virtualSortAscending;
            else
            {
                virtualSortColumn = e.ColumnIndex;
                virtualSortAscending = true;
            }

            if (visiblePackEntries.Count >= 50_000)
            {
                var sortedEntries = new List<KeyValuePair<string, PCKPackerFile>>(visiblePackEntries);
                bool sortCompleted = false;
                Program.DoTaskWithProgressBar(token =>
                {
                    if (token.IsCancellationRequested)
                        return;
                    Program.LogProgress("排序封裝清單", PCKUtils.UnknownProgressStatus);
                    SortVisiblePackEntries(sortedEntries, visiblePreviewPaths);
                    sortCompleted = !token.IsCancellationRequested;
                }, this);

                if (!sortCompleted)
                    return;
                visiblePackEntries = sortedEntries;
            }
            else
            {
                SortVisiblePackEntries(visiblePackEntries, visiblePreviewPaths);
            }

            dataGridView1.ClearSelection();
            dataGridView1.Invalidate();
        }

        private void SortVisiblePackEntries(List<KeyValuePair<string, PCKPackerFile>> entries, bool preview)
        {
            if (virtualSortColumn < 0 || entries.Count < 2)
                return;

            Comparison<KeyValuePair<string, PCKPackerFile>> comparison = virtualSortColumn switch
            {
                0 => (left, right) => StringComparer.CurrentCulture.Compare(
                    GetPackFileDisplayPath(left.Value, preview), GetPackFileDisplayPath(right.Value, preview)),
                1 => (left, right) => left.Value.Size.CompareTo(right.Value.Size),
                2 => (left, right) => (left.Value is PCKPackerRegularFile).CompareTo(right.Value is PCKPackerRegularFile),
                3 => (left, right) => left.Value.IsRemoval.CompareTo(right.Value.IsRemoval),
                _ => (left, right) => 0
            };

            if (virtualSortAscending)
                entries.Sort(comparison);
            else
                entries.Sort((left, right) => comparison(right, left));
        }

        private static string GetPackFileDisplayPath(PCKPackerFile file, bool preview)
        {
            return file is PCKPackerRegularFile regular && !preview ? regular.OriginalPath : file.Path;
        }

        private void dataGridView1_KeyDown(object? sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Delete || dataGridView1.SelectedRows.Count == 0)
                return;

            string[] selectedPaths = dataGridView1.SelectedRows
                .Cast<DataGridViewRow>()
                .Select(row => row.Index >= 0 && row.Index < visiblePackEntries.Count
                    ? visiblePackEntries[row.Index].Key : string.Empty)
                .Where(path => path.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (selectedPaths.Length == 0)
                return;

            foreach (string path in selectedPaths)
            {
                if (filesToPack.TryGetValue(path, out PCKPackerFile? file))
                {
                    allPackSize -= file.Size;
                    filesToPack.Remove(path);
                }
            }
            e.Handled = true;
            e.SuppressKeyPress = true;
            UpdateTableContent();
        }

        void UpdateMatchCaseFilterButton()
        {
            if (GUIConfig.Instance.MatchCaseFilterPackingForm)
                btn_match_case.Font = MatchCaseNormal;
            else
                btn_match_case.Font = MatchCaseStrikeout;
        }

        void UpdatePatchModeControls()
        {
            foreach (var c in patchModeControls)
            {
                c.Enabled = cb_enable_patching.Checked;
            }
        }

        private void CreatePCKFile_FormClosed(object sender, FormClosedEventArgs e)
        {
            pckReader.Close();
        }

        private void btn_create_Click(object? sender, EventArgs e)
        {
            var ver = pckVersionSelector1.GetVersion();
            if (!ver.IsValid())
                return;

            DialogResult res = DialogResult.No;
            string file = "";
            string prefix = tb_prefix.Text;

            if (cb_embed.Checked)
            {
                res = ofd_pack_into.ShowDialog(this);
                file = ofd_pack_into.FileName;
            }
            else
            {
                res = sfd_save_pack.ShowDialog(this);
                file = sfd_save_pack.FileName;
            }

            if (res == DialogResult.OK)
            {
                bool p_res = false;

                // Snapshot UI options before entering the worker. Large source lists
                // are enumerated and prepared only on the background thread.
                bool packFiltered = cb_packFiltered.Checked;
                bool encryptPack = cb_enable_encryption.Checked;
                bool encryptFiles = encryptPack && GUIConfig.Instance.PackEncryptFiles;
                bool encryptIndex = encryptPack && GUIConfig.Instance.PackEncryptIndex;
                bool embedPack = cb_embed.Checked;
                uint alignment = (uint)nud_alignment.Value;
                string? encryptionKey = encryptPack ? GUIConfig.PackEncryptionKey : null;
                string versionText = ver.ToString();

                Program.DoTaskWithProgressBar((t) =>
                {
                    foreach (PCKPackerRegularFile regularFile in filesToPack.Values.OfType<PCKPackerRegularFile>())
                        regularFile.IsEncrypted = encryptFiles;

                    p_res = PCKActions.Pack(
                        GetFilesList(packFiltered),
                        file,
                        versionText,
                        alignment,
                        embedPack,
                        encryptionKey,
                        encryptIndex,
                        t);
                }, this);

                GUIConfig.Instance.PackVersion = ver;
                GUIConfig.Instance.PackEmbedPCK = cb_embed.Checked;
                GUIConfig.Instance.PackFolderPath = tb_folder_path.Text;
                GUIConfig.Instance.PackPathPrefix = prefix;
                GUIConfig.Instance.PackPCKAlignment = (uint)nud_alignment.Value;
                GUIConfig.Instance.PackOnlyFiltered = cb_packFiltered.Checked;
                GUIConfig.Instance.PackPreviewPaths = cb_previewPaths.Checked;
                GUIConfig.Instance.PackEncryptPCK = cb_enable_encryption.Checked;
                GUIConfig.Instance.PackPatchingEnabled = cb_enable_patching.Checked;
                GUIConfig.Instance.PackPatchingTarget = tb_patch_target.Text;

                GUIConfig.Instance.Save();
            }
        }

        private void tb_folder_path_KeyDown(object? sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter)
            {
                RefreshFilesList();
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
        }

        private void tb_prefix_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter)
            {
                currentSelectedPrefix = tb_prefix.Text;
                RegenerateFilesToPackList();
                e.Handled = true;
                e.SuppressKeyPress = true;
            }
        }

        private void tb_prefix_Leave(object sender, EventArgs e)
        {
            if (currentSelectedPrefix != tb_prefix.Text)
            {
                currentSelectedPrefix = tb_prefix.Text;
                RegenerateFilesToPackList();
            }
        }

        private void btn_browse_Click(object? sender, EventArgs e)
        {
            if (Directory.Exists(tb_folder_path.Text))
                fbd_pack_folder.SelectedPath = tb_folder_path.Text;

            if (fbd_pack_folder.ShowDialog(this) == DialogResult.OK)
            {
                tb_folder_path.Text = Path.GetFullPath(fbd_pack_folder.SelectedPath);
                RefreshFilesList();
            }
        }

        private void btn_refresh_Click(object? sender, EventArgs e)
        {
            RefreshFilesList();
        }

        private void textBoxWithPlaceholder1_KeyDown(object? sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                UpdateTableContent();
            }
        }

        private void btn_clearFilter_Click(object sender, EventArgs e)
        {
            searchText.Text = string.Empty;
            UpdateTableContent();
        }

        private void btn_filter_Click(object? sender, EventArgs e)
        {
            UpdateTableContent();
        }

        private void btn_match_case_Click(object? sender, EventArgs e)
        {
            GUIConfig.Instance.MatchCaseFilterPackingForm = !GUIConfig.Instance.MatchCaseFilterPackingForm;
            GUIConfig.Instance.Save();
            UpdateMatchCaseFilterButton();
            UpdateTableContent();
        }

        private void btn_generate_key_Click(object? sender, EventArgs e)
        {
            using var tmp = new CreatePCKEncryption();
            tmp.ShowDialog(this);
        }

        private void cb_packFiltered_CheckedChanged(object? sender, EventArgs e)
        {
            CalculatePCKSize();
        }

        private void cb_previewPaths_CheckedChanged(object? sender, EventArgs e)
        {
            UpdateTableContent();
        }

        private void cb_enable_patching_CheckedChanged(object? sender, EventArgs e)
        {
            UpdatePatchModeControls();
            RegenerateFilesToPackList();
        }

        private void btn_browse_patch_target_Click(object sender, EventArgs e)
        {
            if (File.Exists(tb_patch_target.Text))
                ofd_patch_target.FileName = tb_patch_target.Text;

            if (ofd_patch_target.ShowDialog(this) == DialogResult.OK)
            {
                tb_patch_target.Text = Path.GetFullPath(ofd_patch_target.FileName);
                RegenerateFilesToPackList();
            }
        }

        private void PckVersionSelector1_VersionChanged(object? sender, VersionChanges e)
        {
            if (e.IsPackChanged || e.IsValidityChanged)
            {
                RefreshFilesList();
            }

            if (e.Value.Pack == (int)PCKUtils.PACK_VERSION.Godot_4 && e.IsMinorChanged)
            {
                RefreshFilesList();
            }
        }
    }
}
