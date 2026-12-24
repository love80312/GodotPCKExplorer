using System.Globalization;
using System.Text.RegularExpressions;
using GodotPCKExplorer.GlobalShared;

namespace GodotPCKExplorer.UI
{
    public partial class ExplorerMainForm : Form
    {
        readonly PCKReader pckReader = new();
        readonly string FormBaseTitle = "";
        readonly Font MatchCaseNormal;
        readonly Font MatchCaseStrikeout;
        readonly VersionCheckerGitHub versionCheckerGitHub = new("DmitriySalnikov", "GodotPCKExplorer", GlobalConstants.ProjectName, ShowMessageBoxForVersionCheck);
        readonly List<ToolStripMenuItem> noEncKeyModeMenus = [];

        string onLoadOpenPCKFile = "";
        string? onLoadOpenPCKFileEncKey = null;

        long TotalOpenedSize = 0;
        List<PCKReaderFile> visibleFiles = new();
        int virtualSortColumn = -1;
        bool virtualSortAscending = true;
        bool isOpeningFile;

        public ExplorerMainForm(string openFile = "", string? encKey = null)
        {
            onLoadOpenPCKFile = openFile;
            onLoadOpenPCKFileEncKey = encKey;

            InitializeComponent();
            Icon = Properties.Resources.icon;
            FormBaseTitle = Text;

            MatchCaseNormal = tsmi_match_case_filter.Font;
            MatchCaseStrikeout = new Font(tsmi_match_case_filter.Font, FontStyle.Strikeout);

            overwriteExported.Checked = GUIConfig.Instance.ExtractOverwrite;
            checkMD5OnExportToolStripMenuItem.Checked = GUIConfig.Instance.ExtractCheckMD5;

            noEncKeyModeMenus.Add(ifNoEncKeyMode_Cancel);
            noEncKeyModeMenus.Add(ifNoEncKeyMode_Skip);
            noEncKeyModeMenus.Add(ifNoEncKeyMode_AsIs);
            UpdateIfNoEncKeyModeMenus();

            showConsoleToolStripMenuItem.Checked = GUIConfig.Instance.MainFormShowConsole;
            UpdateRecentList();

            UpdateShellReigstrationButton();
            UpdateShowConsole();

            UpdateStatuStrip();
            UpdateMatchCaseFilterButton();

            dataGridView1.VirtualMode = true;
            dataGridView1.AllowUserToAddRows = false;
            dataGridView1.CellValueNeeded += dataGridView1_CellValueNeeded;
            dataGridView1.ColumnHeaderMouseClick += dataGridView1_ColumnHeaderMouseClick;
            foreach (DataGridViewColumn column in dataGridView1.Columns)
                column.SortMode = DataGridViewColumnSortMode.Programmatic;

            UpdateListOfPCKContent();

            dataGridView1.SelectionChanged += (o, e) => UpdateStatuStrip();
            extractToolStripMenuItem.Enabled = false;

            copyPathToolStripMenuItem.Click += (o, e) => CopyVirtualFileValue(file => file.FilePath);
            copyOffsetToolStripMenuItem.Click += (o, e) => CopyVirtualFileValue(file => file.Offset.ToString(CultureInfo.InvariantCulture));
            copySizeToolStripMenuItem.Click += (o, e) => CopyVirtualFileValue(file => Utils.SizeSuffix(file.Size));
            copySizeInBytesToolStripMenuItem.Click += (o, e) => CopyVirtualFileValue(file => file.Size.ToString(CultureInfo.InvariantCulture));
            copyMD5ToolStripMenuItem.Click += (o, e) => CopyVirtualFileValue(file => PCKUtils.ByteArrayToHexString(file.MD5, ""));

            searchText.KeyDown += new KeyEventHandler(searchText_KeyDown);

            versionCheckerGitHub.VersionSkippedByUser += (s, e) =>
            {
                GUIConfig.Instance.SkipVersion = e.SkippedVersion.ToString();
                GUIConfig.Instance.Save();
            };

            CheckVersion(true);
        }

        private void aboutToolStripMenuItem_Click(object? sender, EventArgs e)
        {
            using var tmpAbout = new AboutBox1();
            tmpAbout.ShowDialog(this);
        }

        private void checkForUpdates_tstb_Click(object sender, EventArgs e)
        {
            CheckVersion(false, false);
        }

        private void openFileToolStripMenuItem_Click(object? sender, EventArgs e)
        {
            var res = ofd_open_pack.ShowDialog(this);

            if (res == DialogResult.OK)
            {
                OpenFile(ofd_open_pack.FileName);
            }
        }

        internal void CheckVersion(bool isSilent = true, bool useSkipVersion = true)
        {
            if (useSkipVersion)
            {
                // Get SkipVersion for updater
                try
                {
                    if (!string.IsNullOrWhiteSpace(GUIConfig.Instance.SkipVersion))
                        versionCheckerGitHub.SkipVersion = new Version(GUIConfig.Instance.SkipVersion);
                }
                catch (Exception ex)
                {
                    Program.Log(ex);
                }
            }
            else
            {
                versionCheckerGitHub.SkipVersion = default;
            }

            versionCheckerGitHub.CheckForUpdates(isSilent);
        }

        static VersionCheckerGitHub.MSGDialogResult ShowMessageBoxForVersionCheck(VersionCheckerGitHub.MSGType type, Dictionary<string, string> customData, Exception? ex)
        {
            string text = "";
            string caption = "";
            MessageType msg_type = MessageType.None;
            MessageBoxButtons buttons = MessageBoxButtons.OK;

            switch (type)
            {
                case VersionCheckerGitHub.MSGType.InfoUpdateAvailable:
                    text = $"目前版本：{customData["current_version"]}\n新版本：{customData["new_version"]}\n要前往下載頁面嗎？\n\n選擇「否」可略過此版本。";
                    caption = $"{GlobalConstants.ProjectName} 有新版本可供下載";
                    msg_type = MessageType.Info;
                    buttons = MessageBoxButtons.YesNoCancel;
                    break;
                case VersionCheckerGitHub.MSGType.InfoUsingLatestVersion:
                    text = $"目前已是最新版本：{customData["current_version"]}";
                    msg_type = MessageType.Info;
                    break;
                case VersionCheckerGitHub.MSGType.FailedToRequestInfo:
                    text = $"無法取得新版本資訊。\n{ex?.Message}";
                    caption = "錯誤";
                    msg_type = MessageType.Error;
                    break;
                case VersionCheckerGitHub.MSGType.FailedToGetInfo:
                    text = $"無法取得新版本資訊。\n狀態碼：{customData["respose"]}";
                    caption = "錯誤";
                    msg_type = MessageType.Error;
                    break;
                case VersionCheckerGitHub.MSGType.FailedToProcessData:
                    text = $"檢查更新時發生錯誤。\n{ex?.Message}";
                    caption = "錯誤";
                    msg_type = MessageType.Error;
                    break;
                case VersionCheckerGitHub.MSGType.FailedAlreadyRequesting:
                    text = $"無法提出請求：目前已有另一個請求正在執行。";
                    caption = "錯誤";
                    msg_type = MessageType.Error;
                    break;
            }

            return (VersionCheckerGitHub.MSGDialogResult)Program.ShowMessage(text, caption, msg_type, buttons, DialogResult.Cancel);
        }

        static void UpdateShowConsole()
        {
            if (GUIConfig.Instance.MainFormShowConsole)
            {
                Program.ShowConsole();
            }
            else
            {
                Program.HideConsole();
            }
        }

        void UpdateShellReigstrationButton()
        {
            if (ShellIntegration.IsRegistered())
            {
                registerProgram_ToolStripMenuItem.Text = "從檔案總管取消註冊";
                registerProgram_ToolStripMenuItem.Checked = true;
            }
            else
            {
                registerProgram_ToolStripMenuItem.Text = "在檔案總管註冊 PCK 開啟功能";
                registerProgram_ToolStripMenuItem.Checked = false;
            }
        }

        string GetEncryptionStatusString()
        {
            var enc_text = "";
            if (pckReader.IsEncrypted)
            {
                if (pckReader.IsEncryptedIndex != pckReader.IsEncryptedFiles)
                {
                    if (pckReader.IsEncryptedIndex)
                        enc_text = "索引已加密";
                    else
                        enc_text = "檔案已加密";
                }
                else
                {
                    enc_text = "已加密";
                }
            }
            if (enc_text != "")
                enc_text = " " + enc_text;
            return enc_text;
        }

        PCKReaderEncryptionKeyResult GetEncryptionKey()
        {
            PCKReaderEncryptionKeyResult res = new();
            using var d = new OpenWithPCKEncryption();
            var dlg_res = d.ShowDialog(this);

            if (dlg_res == DialogResult.Cancel)
            {
                res.IsCancelled = true;
            }

            res.Key = d.EncryptionKey;
            return res;
        }

        void UpdateIfNoEncKeyModeMenus()
        {
            for (int i = 0; i < noEncKeyModeMenus.Count; i++)
            {
                var menu = noEncKeyModeMenus[i];
                if (i == (int)GUIConfig.Instance.ExtractIfNoEncryptionKeyMode)
                {
                    menu.Checked = true;
                }
                else
                {
                    menu.Checked = false;
                }
            }
        }

        void UpdateRecentList(string? path = null, bool remove = false, bool isEncrypted = false)
        {
            if (path != null)
            {
                if (!remove)
                {
                    var list = GUIConfig.Instance.MainFormRecentOpenedFiles;
                    var item = list.FirstOrDefault((i) => i.Path == path);

                    // Move to top if already exists
                    if (item != null)
                    {
                        item.IsEncrypted = isEncrypted;

                        list.Remove(item);
                        list.Insert(0, item);
                    }
                    else
                    {
                        list.Insert(0, new RecentFiles(path, isEncrypted));
                        while (list.Count > 16)
                            list.RemoveAt(list.Count - 1);
                    }
                }
                else
                {
                    var list = GUIConfig.Instance.MainFormRecentOpenedFiles;

                    var item = list.FirstOrDefault((i) => i.Path == path);
                    if (item != null)
                        list.Remove(item);
                }

                GUIConfig.Instance.Save();
            }

            recentToolStripMenuItem.DropDownItems.Clear();

            if (GUIConfig.Instance.MainFormRecentOpenedFiles.Count > 0)
            {
                recentToolStripMenuItem.Enabled = true;
                foreach (var f in GUIConfig.Instance.MainFormRecentOpenedFiles)
                {
                    recentToolStripMenuItem.DropDownItems.Add(
                        new ToolStripButton(f.IsEncrypted ? f.Path + " 🔑" : f.Path, null, (s, e) => OpenFile(f.Path)) { Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft });
                }
            }
            else
            {
                recentToolStripMenuItem.Enabled = false;
            }
        }

        public void OpenFile(string path, string? encKey = null)
        {
            if (isOpeningFile || IsDisposed)
                return;

            isOpeningFile = true;
            try
            {
                path = Path.GetFullPath(path);
                PrepareExplorerViewForLoading();
                bool enc_dialog_canceled = false;
                bool load_canceled = false;
                bool openSucceeded = false;
                bool listPrepared = false;
                List<PCKReaderFile>? preparedFiles = null;
                long preparedTotalSize = 0;

                PCKReaderEncryptionKeyResult get_enc_key()
                {
                    if (!string.IsNullOrWhiteSpace(encKey))
                        return new PCKReaderEncryptionKeyResult() { Key = encKey };

                    var res = GetEncryptionKey();
                    enc_dialog_canceled = res.IsCancelled;
                    return res;
                }

                // Parse the PCK and prepare the virtual-list index on the same worker.
                // No per-file DataGridView rows or TreeNodes are created during this pass.
                Program.DoTaskWithProgressBar(token =>
                {
                    // PCKReader.OpenFile closes the previous reader internally;
                    // calling it here keeps the potentially large dictionary clear
                    // on this worker rather than on the WinForms message thread.
                    openSucceeded = pckReader.OpenFile(
                        path,
                        logFileNamesProgress: false,
                        getEncryptionKey: () => InvokeRequired ? (PCKReaderEncryptionKeyResult)Invoke(get_enc_key) : get_enc_key(),
                        cancellationToken: token);

                    if (openSucceeded && !token.IsCancellationRequested)
                    {
                        try
                        {
                            var files = pckReader.Files;
                            preparedFiles = new List<PCKReaderFile>(files.Count);
                            int processed = 0;
                            int progressInterval = Math.Max(4096, files.Count / 100);
                            foreach (var entry in files)
                            {
                                preparedFiles.Add(entry.Value);
                                preparedTotalSize += entry.Value.Size;
                                processed++;

                                if (processed % progressInterval == 0 || processed == files.Count)
                                    Program.LogProgress("整理檔案清單", processed, "已整理：");

                                if ((processed & 4095) == 0 && token.IsCancellationRequested)
                                    break;
                            }

                            if (token.IsCancellationRequested || preparedFiles.Count != files.Count)
                            {
                                preparedFiles = null;
                                pckReader.Close();
                                openSucceeded = false;
                            }
                            else
                            {
                                listPrepared = true;
                            }
                        }
                        catch
                        {
                            preparedFiles = null;
                            pckReader.Close();
                            openSucceeded = false;
                            throw;
                        }
                    }
                    else if (openSucceeded)
                    {
                        // The user cancelled after parsing completed but before the
                        // visible-file index could be prepared.
                        pckReader.Close();
                        openSucceeded = false;
                    }

                    load_canceled = token.IsCancellationRequested;
                }, this);

                if (IsDisposed)
                    return;

                if (openSucceeded && listPrepared && !load_canceled && preparedFiles != null)
                {
                    var enc_text = GetEncryptionStatusString();
                    Text = $"\"{Utils.GetShortPath(pckReader.PackPath, 50)}\" 封裝版本：{pckReader.PCK_Version.Pack}. Godot 版本：{pckReader.PCK_Version.Major}.{pckReader.PCK_Version.Minor}.{pckReader.PCK_Version.Revision}{enc_text}";

                    searchText.Text = string.Empty;
                    extractToolStripMenuItem.Enabled = true;
                    GUIConfig.Instance.Save();
                    UpdateRecentList(path, false, pckReader.IsEncrypted);
                    virtualSortColumn = -1;
                    virtualSortAscending = true;
                    visibleFiles = preparedFiles;
                    TotalOpenedSize = preparedTotalSize;
                    ApplyVisibleFilesToGrid();
                    UpdateStatuStrip();
                    RefreshEnhancedPackSummary();
                    RefreshEnhancedPackInfo();
                }
                else
                {
                    if (!enc_dialog_canceled && !load_canceled)
                    {
                        GUIConfig.Instance.Save();
                        UpdateRecentList(path, true);
                    }

                    UpdateStatuStrip();
                    RefreshEnhancedPackSummary();
                    RefreshEnhancedPackInfo();
                }
            }
            catch (Exception ex)
            {
                Program.Log(ex);
                if (!IsDisposed)
                    Program.ShowMessage(ex, MessageType.Error);
            }
            finally
            {
                isOpeningFile = false;
            }
        }

        private void PrepareExplorerViewForLoading()
        {
            extractToolStripMenuItem.Enabled = false;
            Text = FormBaseTitle;
            TotalOpenedSize = 0;
            virtualSortColumn = -1;
            virtualSortAscending = true;
            visibleFiles = new List<PCKReaderFile>();

            dataGridView1.RowCount = 0;
            dataGridView1.ClearSelection();
            dataGridView1.Columns["encrypted"]!.Visible = false;
            dataGridView1.Columns["removal"]!.Visible = false;
            tssl_selected_size.Text = string.Empty;
            tssl_version_and_stats.Text = "正在載入 PCK 封包…";

            ClearEnhancedPreviewImage();
            ClearEnhancedPreviewEncryptionKey();
            _enhancedTextPreview?.Clear();
            _enhancedTextPreview?.Hide();
            _enhancedHexPreview?.Clear();
            _enhancedFileInfoList?.Items.Clear();
            _enhancedPackInfoList?.Items.Clear();
            if (_enhancedPackSummary != null)
            {
                _enhancedPackSummary.Text = "正在載入 PCK 封包…";
                toolTip1.SetToolTip(_enhancedPackSummary, string.Empty);
            }
            ShowEnhancedPreviewPlaceholder("正在背景讀取 PCK 索引…", false);
        }

        public void CloseFile()
        {
            extractToolStripMenuItem.Enabled = false;

            pckReader.Close();

            Text = FormBaseTitle;
            TotalOpenedSize = 0;
            virtualSortColumn = -1;
            virtualSortAscending = true;

            UpdateListOfPCKContent();
            UpdateStatuStrip();
            RefreshEnhancedPackSummary();
            RefreshEnhancedPackInfo();
        }

        public void UpdateListOfPCKContent(bool recalculateTotalSize = false)
        {
            if (!pckReader.IsOpened)
            {
                visibleFiles = new List<PCKReaderFile>();
                if (recalculateTotalSize)
                    TotalOpenedSize = 0;
                ApplyVisibleFilesToGrid();
                return;
            }

            string filter = searchText.Text;
            bool hasFilter = !string.IsNullOrWhiteSpace(filter);
            bool matchCase = GUIConfig.Instance.MainFormMatchCaseFilter;
            int fileCount = pckReader.Files.Count;
            List<PCKReaderFile>? filteredFiles = null;
            long filteredTotalSize = recalculateTotalSize ? 0 : TotalOpenedSize;
            bool completed = true;

            void BuildFilteredFiles(CancellationToken token)
            {
                Regex? filterRegex = null;
                if (hasFilter)
                {
                    // Build the wildcard expression once, not once per PCK entry.
                    // The application uses InvariantCulture, matching the previous
                    // lower-case comparison behavior when Match Case is disabled.
                    string pattern = Utils.WildCardToRegular(matchCase ? filter : filter.ToLowerInvariant());
                    filterRegex = new Regex(pattern, matchCase ? RegexOptions.None : RegexOptions.CultureInvariant);
                }

                int initialCapacity = hasFilter ? Math.Min(fileCount, 4096) : fileCount;
                var result = new List<PCKReaderFile>(initialCapacity);
                int progressInterval = Math.Max(4096, fileCount / 100);
                int processed = 0;
                long totalSize = 0;

                foreach (var entry in pckReader.Files)
                {
                    if (recalculateTotalSize)
                        totalSize += entry.Value.Size;

                    if (!hasFilter || filterRegex!.IsMatch(matchCase ? entry.Key : entry.Key.ToLowerInvariant()))
                        result.Add(entry.Value);

                    processed++;
                    if (processed % progressInterval == 0 || processed == fileCount)
                        Program.LogProgress("整理檔案清單", processed, "已處理：");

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

                SortVirtualFileList(result);
                if (token.IsCancellationRequested)
                {
                    completed = false;
                    return;
                }
                filteredFiles = result;
                if (recalculateTotalSize)
                    filteredTotalSize = totalSize;
            }

            // Large searches and list rebuilds must not block the WinForms message loop.
            if (fileCount >= 50_000 && IsHandleCreated && !IsDisposed)
                Program.DoTaskWithProgressBar(BuildFilteredFiles, this);
            else
                BuildFilteredFiles(CancellationToken.None);

            // A cancelled filter keeps the previously displayed list intact.
            if (!completed || filteredFiles == null)
                return;

            visibleFiles = filteredFiles;
            if (recalculateTotalSize)
                TotalOpenedSize = filteredTotalSize;
            ApplyVisibleFilesToGrid();
        }

        private void ApplyVisibleFilesToGrid()
        {
            dataGridView1.SuspendLayout();
            try
            {
                dataGridView1.Columns["encrypted"]!.Visible = pckReader.IsEncryptedFiles;
                dataGridView1.Columns["removal"]!.Visible = pckReader.IsRemovalFiles;
                dataGridView1.RowCount = visibleFiles.Count;
                dataGridView1.ClearSelection();
                dataGridView1.Invalidate();
            }
            finally
            {
                dataGridView1.ResumeLayout();
            }

            extractFilteredToolStripMenuItem.Enabled = !string.IsNullOrWhiteSpace(searchText.Text);
        }

        private void dataGridView1_CellValueNeeded(object? sender, DataGridViewCellValueEventArgs e)
        {
            PCKReaderFile? file = GetVisibleFileAtRow(e.RowIndex);
            if (file == null || e.ColumnIndex < 0 || e.ColumnIndex >= dataGridView1.Columns.Count)
                return;

            string columnName = dataGridView1.Columns[e.ColumnIndex].Name;
            e.Value = columnName switch
            {
                "path" => file.FilePath,
                "offset" => file.Offset,
                "size" => Utils.SizeSuffix(file.Size),
                "encrypted" => file.IsEncrypted ? "*" : string.Empty,
                "removal" => file.IsRemoval ? "*" : string.Empty,
                _ => null
            };
        }

        internal PCKReaderFile? GetVisibleFileAtRow(int rowIndex)
        {
            return rowIndex >= 0 && rowIndex < visibleFiles.Count ? visibleFiles[rowIndex] : null;
        }

        private void CopyVirtualFileValue(Func<PCKReaderFile, string> selector)
        {
            if (cms_table_row.Tag is int rowIndex && GetVisibleFileAtRow(rowIndex) is PCKReaderFile file)
                Clipboard.SetText(selector(file));
        }

        private void dataGridView1_ColumnHeaderMouseClick(object? sender, DataGridViewCellMouseEventArgs e)
        {
            if (e.ColumnIndex < 0 || e.ColumnIndex >= dataGridView1.Columns.Count || visibleFiles.Count < 2)
                return;

            if (virtualSortColumn == e.ColumnIndex)
                virtualSortAscending = !virtualSortAscending;
            else
            {
                virtualSortColumn = e.ColumnIndex;
                virtualSortAscending = true;
            }

            if (visibleFiles.Count >= 50_000)
            {
                var sortedFiles = new List<PCKReaderFile>(visibleFiles);
                bool sortCompleted = false;
                Program.DoTaskWithProgressBar(token =>
                {
                    if (token.IsCancellationRequested)
                        return;
                    Program.LogProgress("排序檔案清單", PCKUtils.UnknownProgressStatus);
                    SortVirtualFileList(sortedFiles);
                    sortCompleted = !token.IsCancellationRequested;
                }, this);

                if (!sortCompleted)
                    return;
                visibleFiles = sortedFiles;
            }
            else
            {
                ApplyVirtualSort();
            }

            dataGridView1.ClearSelection();
            dataGridView1.Invalidate();
            UpdateStatuStrip();
        }

        private void ApplyVirtualSort()
        {
            SortVirtualFileList(visibleFiles);
        }

        private void SortVirtualFileList(List<PCKReaderFile> files)
        {
            if (virtualSortColumn < 0 || files.Count < 2)
                return;

            Comparison<PCKReaderFile> comparison = virtualSortColumn switch
            {
                0 => (left, right) => StringComparer.CurrentCulture.Compare(left.FilePath, right.FilePath),
                1 => (left, right) => left.Offset.CompareTo(right.Offset),
                2 => (left, right) => left.Size.CompareTo(right.Size),
                3 => (left, right) => left.IsEncrypted.CompareTo(right.IsEncrypted),
                4 => (left, right) => left.IsRemoval.CompareTo(right.IsRemoval),
                _ => (left, right) => 0
            };

            if (virtualSortAscending)
                files.Sort(comparison);
            else
                files.Sort((left, right) => comparison(right, left));
        }

        void UpdateStatuStrip()
        {
            if (pckReader.IsOpened)
            {
                long size = 0;

                foreach (DataGridViewRow row in dataGridView1.SelectedRows)
                {
                    if (GetVisibleFileAtRow(row.Index) is PCKReaderFile file)
                        size += file.Size;
                }

                var enc_text = GetEncryptionStatusString();
                tssl_version_and_stats.Text = $"版本：{pckReader.PCK_Version.Pack} {pckReader.PCK_Version.Major}.{pckReader.PCK_Version.Minor}.{pckReader.PCK_Version.Revision}" +
                    $" 檔案數量：{pckReader.Files.Count}" +
                    $" 總大小：{Utils.SizeSuffix(TotalOpenedSize)}" +
                    enc_text;

                if (dataGridView1.SelectedRows.Count > 0)
                    tssl_selected_size.Text = $"已選取：{dataGridView1.SelectedRows.Count} 個，大小：{Utils.SizeSuffix(size)}";
                else
                    tssl_selected_size.Text = "";
            }
            else
            {
                tssl_selected_size.Text = "";
                tssl_version_and_stats.Text = "";
            }
        }

        void UpdateMatchCaseFilterButton()
        {
            if (GUIConfig.Instance.MainFormMatchCaseFilter)
                tsmi_match_case_filter.Font = MatchCaseNormal;
            else
                tsmi_match_case_filter.Font = MatchCaseStrikeout;
        }

        private void ExplorerMainForm_Shown(object sender, EventArgs e)
        {
            if (!string.IsNullOrWhiteSpace(onLoadOpenPCKFile))
            {
                OpenFile(onLoadOpenPCKFile, onLoadOpenPCKFileEncKey);
                onLoadOpenPCKFile = "";
                onLoadOpenPCKFileEncKey = null;
            }
        }

        private void exitToolStripMenuItem_Click(object? sender, EventArgs e)
        {
            Close();
        }

        private void extractFileToolStripMenuItem_Click(object? sender, EventArgs e)
        {
            var res = fbd_extract_folder.ShowDialog(this);
            if (res == DialogResult.OK)
            {
                var selectedPaths = dataGridView1.SelectedRows
                    .Cast<DataGridViewRow>()
                    .Select(row => GetVisibleFileAtRow(row.Index)?.FilePath)
                    .Where(filePath => filePath != null)
                    .Cast<string>()
                    .ToArray();

                ExtractFilesFromPCK(selectedPaths);
            }
        }

        private void extractAllToolStripMenuItem_Click(object? sender, EventArgs e)
        {
            var res = fbd_extract_folder.ShowDialog(this);
            if (res == DialogResult.OK)
            {
                ExtractFilesFromPCK(pckReader.Files.Keys.ToArray());
            }
        }

        private void extractFilteredToolStripMenuItem_Click(object sender, EventArgs e)
        {
            var res = fbd_extract_folder.ShowDialog(this);
            if (res == DialogResult.OK)
            {
                ExtractFilesFromPCK(visibleFiles.Select(file => file.FilePath).ToArray());
            }
        }

        void ExtractFilesFromPCK(IEnumerable<string> files)
        {
            var path = pckReader.PackPath;
            List<string> extractedFiles = [];
            List<string> failedFiles = [];

            bool extract_result = false;
            Program.DoTaskWithProgressBar((t) =>
            {
                extract_result = pckReader.ExtractFiles(
                    names: files,
                    extractedFiles: out extractedFiles,
                    failedFiles: out failedFiles,
                    folder: fbd_extract_folder.SelectedPath,
                    overwriteExisting: overwriteExported.Checked,
                    checkMD5: GUIConfig.Instance.ExtractCheckMD5,
                    getEncryptionKey: () => InvokeRequired ? Invoke(() => GetEncryptionKey()) : GetEncryptionKey(),
                    noKeyMode: GUIConfig.Instance.ExtractIfNoEncryptionKeyMode,
                    cancellationToken: t);
            }, this);

            if (failedFiles.Count > 0)
            {
                string failed = "失敗";
                if (extract_result)
                {
                    switch (GUIConfig.Instance.ExtractIfNoEncryptionKeyMode)
                    {
                        case PCKExtractNoEncryptionKeyMode.Skip:
                            failed = "已略過";
                            break;
                        case PCKExtractNoEncryptionKeyMode.AsIs:
                            failed = "已原樣解壓";
                            break;
                    }
                }
                Program.ShowMessage($"部分檔案未能解壓。\n已解壓：{extractedFiles.Count}\n{failed}：{failedFiles.Count}", "解壓結果", MessageType.Info);
            }

            UpdateRecentList(path, false, pckReader.IsEncrypted);
        }

        private void packFolderToolStripMenuItem_Click(object? sender, EventArgs e)
        {
            using var dlg = new CreatePCKFile();
            dlg.StartPosition = FormStartPosition.CenterParent;
            dlg.ShowDialog(this);
        }

        private void closeFileToolStripMenuItem_Click(object? sender, EventArgs e)
        {
            CloseFile();
        }

        private void Form1_FormClosing(object? sender, FormClosingEventArgs e)
        {
            CloseFile();
        }

        private void registerProgramToOpenPCKInExplorerToolStripMenuItem_Click(object? sender, EventArgs e)
        {
            if (ShellIntegration.IsRegistered())
            {
                ShellIntegration.Unregister();
            }
            else
            {
                ShellIntegration.Register();
            }
            UpdateShellReigstrationButton();
        }

        private void showConsoleToolStripMenuItem_Click(object? sender, EventArgs e)
        {
            GUIConfig.Instance.MainFormShowConsole = showConsoleToolStripMenuItem.Checked;
            GUIConfig.Instance.Save();
            UpdateShowConsole();
        }

        private static bool IsPckDropCandidate(string path)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length < sizeof(int))
                    return false;

                Span<byte> marker = stackalloc byte[sizeof(int)];
                stream.ReadExactly(marker);
                if (BitConverter.ToInt32(marker) == PCKUtils.PCK_MAGIC)
                    return true;

                string extension = Path.GetExtension(path);
                if ((extension.Equals(".apk", StringComparison.OrdinalIgnoreCase) ||
                     extension.Equals(".aab", StringComparison.OrdinalIgnoreCase)) &&
                    marker[0] == (byte)'P' && marker[1] == (byte)'K')
                    return true;

                stream.Seek(-sizeof(int), SeekOrigin.End);
                stream.ReadExactly(marker);
                return BitConverter.ToInt32(marker) == PCKUtils.PCK_MAGIC;
            }
            catch
            {
                return false;
            }
        }

        private void Form1_DragEnter(object? sender, DragEventArgs e)
        {
            if (e.Data == null || !e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effect = DragDropEffects.None;
                return;
            }

            string[]? files = (string[]?)e.Data.GetData(DataFormats.FileDrop);
            if (files is { Length: 1 } && File.Exists(files[0]) && IsPckDropCandidate(files[0]))
            {
                // DragEnter can fire repeatedly while the pointer crosses child controls.
                // Only inspect a few marker bytes here; full parsing happens on DragDrop.
                e.Effect = DragDropEffects.Copy;
                return;
            }

            e.Effect = DragDropEffects.None;
        }

        static readonly DragDropEffects[] allowedEffects = [DragDropEffects.Copy, DragDropEffects.Link];
        private void Form1_DragDrop(object? sender, DragEventArgs e)
        {
            if (e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop) && allowedEffects.Contains(e.Effect))
            {
                string[]? files = (string[]?)e.Data.GetData(DataFormats.FileDrop);
                if (files != null && files.Length == 1)
                {
                    OpenFile(files[0]);
                }
            }
        }

        private void overwriteExported_Click(object? sender, EventArgs e)
        {
            GUIConfig.Instance.ExtractOverwrite = overwriteExported.Checked;
            GUIConfig.Instance.Save();
        }

        private void checkMD5OnExportToolStripMenuItem_Click(object? sender, EventArgs e)
        {
            GUIConfig.Instance.ExtractCheckMD5 = checkMD5OnExportToolStripMenuItem.Checked;
            GUIConfig.Instance.Save();
        }

        private void ifNoEncKeyMode_Shared_Click(object sender, EventArgs e)
        {
            var idx = noEncKeyModeMenus.IndexOf((ToolStripMenuItem)sender);
            if (idx != -1)
            {
                GUIConfig.Instance.ExtractIfNoEncryptionKeyMode = (PCKExtractNoEncryptionKeyMode)idx;
                UpdateIfNoEncKeyModeMenus();
            }
            else
            {
                throw new NotImplementedException("不支援的模式索引。");
            }
        }

        private void ripPackFromFileToolStripMenuItem_Click(object? sender, EventArgs e)
        {
            if (ofd_rip_select_pck.ShowDialog(this) == DialogResult.OK)
            {
                // PCKActions.Rip validates the embedded-PCK header in the background.
                // Avoid parsing the complete index here and then parsing the file again.
                if (sfd_rip_save_pack.ShowDialog(this) == DialogResult.OK)
                {
                    Program.DoTaskWithProgressBar((t) => PCKActions.Rip(ofd_rip_select_pck.FileName, sfd_rip_save_pack.FileName, cancellationToken: t),
                        this);
                }
            }
        }

        private void splitExeToolStripMenuItem_Click(object? sender, EventArgs e)
        {
            if (ofd_split_exe_open.ShowDialog(this) == DialogResult.OK)
            {
                // PCKActions.Split performs the embedded-PCK validation in its worker.
                // Do not open and parse the same index synchronously before starting it.
                sfd_split_new_file.Filter = $"原始檔案副檔名|*{Path.GetExtension(ofd_split_exe_open.FileName)}|所有檔案|*.*";
                if (sfd_split_new_file.ShowDialog(this) == DialogResult.OK)
                {
                    Program.DoTaskWithProgressBar((t) => PCKActions.Split(ofd_split_exe_open.FileName, sfd_split_new_file.FileName, cancellationToken: t),
                        this);
                }
            }
        }

        private void mergePackIntoFileToolStripMenuItem_Click(object? sender, EventArgs e)
        {
            if (ofd_merge_pck.ShowDialog(this) == DialogResult.OK)
            {
                // PCKActions.Merge validates the source PCK in its worker; a separate
                // synchronous preflight would read the same header/index twice.
                if (ofd_merge_target.ShowDialog(this) == DialogResult.OK)
                {
                    Program.DoTaskWithProgressBar((t) => PCKActions.Merge(ofd_merge_pck.FileName, ofd_merge_target.FileName, cancellationToken: t), this);
                }
            }
        }

        private void removePackFromFileToolStripMenuItem_Click(object? sender, EventArgs e)
        {
            if (ofd_remove_pck_from_exe.ShowDialog(this) == DialogResult.OK)
            {
                Program.DoTaskWithProgressBar((t) => PCKActions.Remove(ofd_remove_pck_from_exe.FileName, cancellationToken: t), this);
            }
        }

        private void splitExeInPlaceToolStripMenuItem_Click(object? sender, EventArgs e)
        {
            if (ofd_split_in_place.ShowDialog(this) == DialogResult.OK)
            {
                Program.DoTaskWithProgressBar((t) => PCKActions.Split(ofd_split_in_place.FileName, null, false, cancellationToken: t), this);
            }
        }

        private void searchText_KeyDown(object? sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                UpdateListOfPCKContent();
            }
        }

        private void toolStripMenuItem_clearFilter_Click(object sender, EventArgs e)
        {
            searchText.Text = string.Empty;
            UpdateListOfPCKContent();
        }

        private void toolStripMenuItem_filter_Click(object? sender, EventArgs e)
        {
            UpdateListOfPCKContent();
        }

        private void dataGridView1_CellMouseClick(object? sender, DataGridViewCellMouseEventArgs e)
        {
            if (e.Button == MouseButtons.Right && e.RowIndex >= 0)
            {
                if (dataGridView1.SelectedRows.Count <= 1)
                {
                    dataGridView1.ClearSelection();
                    dataGridView1.Rows[e.RowIndex].Selected = true;
                }
                cms_table_row.Show(MousePosition);
                cms_table_row.Tag = e.RowIndex;
            }
        }

        private void changePackVersionToolStripMenuItem_Click(object? sender, EventArgs e)
        {
            if (ofd_change_version.ShowDialog(this) == DialogResult.OK)
            {
                var cv = new ChangePCKVersion();
                cv.ShowAndOpenFile(ofd_change_version.FileName, this);
                cv.Dispose();
            }
        }

        private void tsmi_match_case_filter_Click(object? sender, EventArgs e)
        {
            GUIConfig.Instance.MainFormMatchCaseFilter = !GUIConfig.Instance.MainFormMatchCaseFilter;
            GUIConfig.Instance.Save();
            UpdateMatchCaseFilterButton();
            UpdateListOfPCKContent();
        }
    }
}
