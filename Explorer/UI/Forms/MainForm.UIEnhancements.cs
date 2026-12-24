using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace GodotPCKExplorer.UI
{
    /// <summary>
    /// UI-only enhancements for ExplorerMainForm.
    /// This partial class deliberately leaves PCK parsing, extraction and packing logic unchanged.
    /// </summary>
    public partial class ExplorerMainForm
    {
        private const long MaxImagePreviewBytes = 32L * 1024 * 1024;
        private const long MaxTextPreviewBytes = 2L * 1024 * 1024;
        private const long MaxEncryptedHexPreviewBytes = 16L * 1024 * 1024;
        private const int HexPreviewLength = 4096;

        private bool _enhancedUiInitialized;
        private bool _enhancedTreeRefreshPending;
        private bool _enhancedPreviewRefreshPending;
        private bool _enhancedTreeSelectionChanging;
        private byte[]? _enhancedPreviewEncryptionKey;
        private string? _enhancedPreviewEncryptionKeyPackPath;

        private SplitContainer? _enhancedMainSplit;
        private SplitContainer? _enhancedRightSplit;
        private TreeView? _enhancedFileTree;
        private Label? _enhancedPackSummary;
        private TabControl? _enhancedPreviewTabs;
        private TabPage? _enhancedPreviewTab;
        private TabPage? _enhancedHexTab;
        private TabPage? _enhancedFileInfoTab;
        private TabPage? _enhancedPackInfoTab;
        private PictureBox? _enhancedPictureBox;
        private RichTextBox? _enhancedTextPreview;
        private RichTextBox? _enhancedHexPreview;
        private Label? _enhancedPreviewPlaceholder;
        private ListView? _enhancedFileInfoList;
        private ListView? _enhancedPackInfoList;
        private readonly Dictionary<string, TreeNode> _enhancedFileNodesByPath = new(StringComparer.OrdinalIgnoreCase);

        private sealed class EnhancedTreeNodeInfo
        {
            public string Path { get; }
            public bool IsDirectory { get; }

            public EnhancedTreeNodeInfo(string path, bool isDirectory)
            {
                Path = path;
                IsDirectory = isDirectory;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);

            if (_enhancedUiInitialized)
                return;

            _enhancedUiInitialized = true;
            InitializeEnhancedUi();
        }

        private void InitializeEnhancedUi()
        {
            int originalGridIndex = Controls.GetChildIndex(dataGridView1);
            Controls.Remove(dataGridView1);

            _enhancedMainSplit = new SplitContainer
            {
                Name = "enhancedMainSplit",
                Dock = DockStyle.Fill,
                Orientation = Orientation.Vertical,
                BorderStyle = BorderStyle.FixedSingle,
                SplitterWidth = 5,
                TabStop = false
            };

            var leftPanel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(0) };
            var leftHeader = new Label
            {
                Text = "封包檔案樹",
                Dock = DockStyle.Top,
                Height = 30,
                TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(8, 0, 0, 0),
                Font = new Font(Font, FontStyle.Bold),
                BackColor = SystemColors.Control
            };

            _enhancedFileTree = new TreeView
            {
                Name = "enhancedFileTree",
                Dock = DockStyle.Fill,
                HideSelection = false,
                FullRowSelect = true,
                ShowNodeToolTips = true,
                BorderStyle = BorderStyle.FixedSingle,
                Sorted = true,
                Indent = 18
            };
            _enhancedFileTree.AfterSelect += EnhancedFileTree_AfterSelect;

            leftPanel.Controls.Add(_enhancedFileTree);
            leftPanel.Controls.Add(leftHeader);
            _enhancedMainSplit.Panel1.Controls.Add(leftPanel);

            var rightHost = new Panel { Dock = DockStyle.Fill, Padding = new Padding(0) };
            _enhancedPackSummary = new Label
            {
                Name = "enhancedPackSummary",
                Dock = DockStyle.Top,
                Height = 40,
                Text = "尚未載入 PCK 封包",
                TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(8, 3, 8, 3),
                AutoEllipsis = true,
                BackColor = SystemColors.Control
            };

            _enhancedRightSplit = new SplitContainer
            {
                Name = "enhancedRightSplit",
                Dock = DockStyle.Fill,
                Orientation = Orientation.Horizontal,
                BorderStyle = BorderStyle.FixedSingle,
                SplitterWidth = 5,
                TabStop = false
            };

            dataGridView1.Dock = DockStyle.Fill;
            dataGridView1.Anchor = AnchorStyles.None;
            dataGridView1.SelectionChanged += EnhancedDataGridView_SelectionChanged;
            dataGridView1.RowsAdded += (_, _) => ScheduleEnhancedTreeRefresh();
            dataGridView1.RowsRemoved += (_, _) => ScheduleEnhancedTreeRefresh();
            openFileToolStripMenuItem.Click += (_, _) => ScheduleEnhancedTreeRefresh();
            closeFileToolStripMenuItem.Click += (_, _) => ScheduleEnhancedTreeRefresh();
            recentToolStripMenuItem.DropDownItemClicked += (_, _) => ScheduleEnhancedTreeRefresh();
            DragDrop += (_, _) => ScheduleEnhancedTreeRefresh();
            _enhancedRightSplit.Panel1.Controls.Add(dataGridView1);

            BuildEnhancedPreviewTabs();
            _enhancedRightSplit.Panel2.Controls.Add(_enhancedPreviewTabs!);

            rightHost.Controls.Add(_enhancedRightSplit);
            rightHost.Controls.Add(_enhancedPackSummary);
            _enhancedMainSplit.Panel2.Controls.Add(rightHost);
            EnableEnhancedDragDrop(_enhancedMainSplit);

            Controls.Add(_enhancedMainSplit);
            Controls.SetChildIndex(_enhancedMainSplit, Math.Min(originalGridIndex, Controls.Count - 1));

            integrationToolStripMenuItem.DropDownItems.Add(new ToolStripSeparator());
            var openGdreItem = new ToolStripMenuItem("以 GDRE 開啟目前封包...")
            {
                ToolTipText = "使用 GDRE Tools 開啟目前的 PCK、EXE 或 Android 封包，以進行資源預覽、還原及 GDScript 處理。"
            };
            openGdreItem.Click += OpenCurrentPackInGdre_Click;
            integrationToolStripMenuItem.DropDownItems.Add(openGdreItem);
            var openAnyGdreItem = new ToolStripMenuItem("選取檔案並以 GDRE 開啟...")
            {
                ToolTipText = "不必先由 GodotPCKExplorer 解析；可直接將 EXE、PCK、APK、AAB 或其他檔案交給 GDRE Tools。"
            };
            openAnyGdreItem.Click += OpenSelectedFileInGdre_Click;
            integrationToolStripMenuItem.DropDownItems.Add(openAnyGdreItem);

            Shown += EnhancedForm_Shown;
            FormClosing += (_, _) =>
            {
                ClearEnhancedPreviewImage();
                ClearEnhancedPreviewEncryptionKey();
            };

            _enhancedFileTree.BeginUpdate();
            _enhancedFileTree.Nodes.Clear();
            _enhancedFileTree.EndUpdate();
            RefreshEnhancedPackSummary();
            RefreshEnhancedPackInfo();
            RebuildEnhancedFileTree();
        }

        private void EnableEnhancedDragDrop(Control parent)
        {
            parent.AllowDrop = true;
            parent.DragEnter += Form1_DragEnter;
            parent.DragDrop += Form1_DragDrop;
            foreach (Control child in parent.Controls)
                EnableEnhancedDragDrop(child);
        }

        private void BuildEnhancedPreviewTabs()
        {
            _enhancedPreviewTabs = new TabControl
            {
                Name = "enhancedPreviewTabs",
                Dock = DockStyle.Fill,
                HotTrack = true
            };

            _enhancedPreviewTab = new TabPage("預覽");
            _enhancedHexTab = new TabPage("Hex") { AutoScroll = false };
            _enhancedFileInfoTab = new TabPage("項目資訊");
            _enhancedPackInfoTab = new TabPage("PCK 資訊");

            var previewHost = new Panel { Dock = DockStyle.Fill };
            _enhancedPictureBox = new PictureBox
            {
                Dock = DockStyle.Fill,
                SizeMode = PictureBoxSizeMode.Zoom,
                BackColor = SystemColors.ControlDark,
                Visible = false
            };
            _enhancedTextPreview = new RichTextBox
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                DetectUrls = true,
                WordWrap = false,
                BorderStyle = BorderStyle.None,
                Font = new Font("Consolas", 9F),
                Visible = false
            };
            _enhancedPreviewPlaceholder = new Label
            {
                Dock = DockStyle.Fill,
                Text = "選取封包中的檔案以檢視預覽與資訊。",
                TextAlign = ContentAlignment.MiddleCenter,
                Padding = new Padding(16),
                AutoEllipsis = true
            };
            previewHost.Controls.Add(_enhancedPictureBox);
            previewHost.Controls.Add(_enhancedTextPreview);
            previewHost.Controls.Add(_enhancedPreviewPlaceholder);
            _enhancedPreviewTab.Controls.Add(previewHost);

            _enhancedHexPreview = new RichTextBox
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                WordWrap = false,
                BorderStyle = BorderStyle.None,
                Font = new Font("Consolas", 9F),
                DetectUrls = false
            };
            _enhancedHexTab.Controls.Add(_enhancedHexPreview);

            _enhancedFileInfoList = CreateEnhancedDetailsList();
            _enhancedFileInfoTab.Controls.Add(_enhancedFileInfoList);

            _enhancedPackInfoList = CreateEnhancedDetailsList();
            _enhancedPackInfoTab.Controls.Add(_enhancedPackInfoList);

            _enhancedPreviewTabs.TabPages.AddRange(new[]
            {
                _enhancedPreviewTab,
                _enhancedHexTab,
                _enhancedFileInfoTab,
                _enhancedPackInfoTab
            });
            _enhancedPreviewTabs.SelectedIndexChanged += (_, _) => RefreshEnhancedSelectedContentForActiveTab();
        }

        private static ListView CreateEnhancedDetailsList()
        {
            var list = new ListView
            {
                Dock = DockStyle.Fill,
                View = View.Details,
                FullRowSelect = true,
                GridLines = true,
                HideSelection = false,
                HeaderStyle = ColumnHeaderStyle.Nonclickable
            };
            list.Columns.Add("欄位", 190, HorizontalAlignment.Left);
            list.Columns.Add("值", 680, HorizontalAlignment.Left);
            return list;
        }

        private void EnhancedForm_Shown(object? sender, EventArgs e)
        {
            ApplyEnhancedSplitterDistances();
            RebuildEnhancedFileTree();
            RefreshEnhancedPackSummary();
            RefreshEnhancedPackInfo();
        }

        private void ApplyEnhancedSplitterDistances()
        {
            if (_enhancedMainSplit == null || _enhancedRightSplit == null)
                return;

            try
            {
                _enhancedMainSplit.Panel1MinSize = 155;
                _enhancedMainSplit.Panel2MinSize = 300;
                int mainMaximum = _enhancedMainSplit.ClientSize.Width - _enhancedMainSplit.Panel2MinSize - _enhancedMainSplit.SplitterWidth;
                if (mainMaximum >= _enhancedMainSplit.Panel1MinSize)
                    _enhancedMainSplit.SplitterDistance = Math.Clamp(245, _enhancedMainSplit.Panel1MinSize, mainMaximum);

                _enhancedRightSplit.Panel1MinSize = 105;
                _enhancedRightSplit.Panel2MinSize = 105;
                int rightMaximum = _enhancedRightSplit.ClientSize.Height - _enhancedRightSplit.Panel2MinSize - _enhancedRightSplit.SplitterWidth;
                if (rightMaximum >= _enhancedRightSplit.Panel1MinSize)
                    _enhancedRightSplit.SplitterDistance = Math.Clamp(190, _enhancedRightSplit.Panel1MinSize, rightMaximum);
            }
            catch (ArgumentOutOfRangeException)
            {
                // A very small initial window can temporarily be below the minimum split size.
                // The normal splitter layout will become available after the user resizes it.
            }
        }

        private void ScheduleEnhancedTreeRefresh()
        {
            if (!_enhancedUiInitialized || _enhancedFileTree == null || IsDisposed || !IsHandleCreated || _enhancedTreeRefreshPending)
                return;

            _enhancedTreeRefreshPending = true;
            BeginInvoke((Action)(() =>
            {
                _enhancedTreeRefreshPending = false;
                if (!IsDisposed)
                {
                    RebuildEnhancedFileTree();
                    RefreshEnhancedPackSummary();
                    RefreshEnhancedPackInfo();
                }
            }));
        }

        private void RebuildEnhancedFileTree()
        {
            if (_enhancedFileTree == null || IsDisposed)
                return;

            string? previousPath = (_enhancedFileTree.SelectedNode?.Tag as EnhancedTreeNodeInfo)?.Path;
            _enhancedFileNodesByPath.Clear();
            var foldersByPath = new Dictionary<string, TreeNode>(StringComparer.OrdinalIgnoreCase);

            _enhancedFileTree.BeginUpdate();
            _enhancedFileTree.Nodes.Clear();

            int visibleFileCount = dataGridView1.Rows.Count;
            var root = new TreeNode($"封包內容 ({visibleFileCount:N0})")
            {
                Tag = new EnhancedTreeNodeInfo(string.Empty, true),
                ToolTipText = "選取以顯示目前篩選結果中的所有檔案。"
            };
            _enhancedFileTree.Nodes.Add(root);
            foldersByPath[string.Empty] = root;

            foreach (DataGridViewRow row in dataGridView1.Rows)
            {
                if (row.IsNewRow || row.Cells.Count == 0)
                    continue;

                string filePath = Convert.ToString(row.Cells[0].Value, CultureInfo.InvariantCulture) ?? string.Empty;
                if (string.IsNullOrWhiteSpace(filePath))
                    continue;

                string normalized = filePath.Replace('\\', '/');
                string prefix = normalized.StartsWith(PCKUtils.PathPrefixUser, StringComparison.Ordinal)
                    ? PCKUtils.PathPrefixUser
                    : normalized.StartsWith(PCKUtils.PathPrefixRes, StringComparison.Ordinal)
                        ? PCKUtils.PathPrefixRes
                        : string.Empty;
                string relative = prefix.Length > 0 ? normalized.Substring(prefix.Length) : normalized;
                string[] parts = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0)
                    continue;

                TreeNode parent = root;
                string relativeFolder = string.Empty;
                for (int i = 0; i < parts.Length - 1; i++)
                {
                    relativeFolder = relativeFolder.Length == 0
                        ? parts[i]
                        : relativeFolder + "/" + parts[i];
                    string folderPath = prefix + relativeFolder + "/";

                    if (!foldersByPath.TryGetValue(folderPath, out TreeNode? folderNode))
                    {
                        folderNode = new TreeNode(parts[i])
                        {
                            Tag = new EnhancedTreeNodeInfo(folderPath, true),
                            ToolTipText = folderPath
                        };
                        parent.Nodes.Add(folderNode);
                        foldersByPath[folderPath] = folderNode;
                    }

                    parent = folderNode;
                }

                TreeNode fileNode = new TreeNode(parts[^1])
                {
                    Tag = new EnhancedTreeNodeInfo(filePath, false),
                    ToolTipText = filePath
                };
                parent.Nodes.Add(fileNode);
                _enhancedFileNodesByPath[filePath] = fileNode;
            }

            root.Expand();
            if (!string.IsNullOrEmpty(previousPath))
            {
                TreeNode? restore = null;
                if (!_enhancedFileNodesByPath.TryGetValue(previousPath, out restore))
                    foldersByPath.TryGetValue(previousPath, out restore);
                if (restore != null)
                {
                    _enhancedTreeSelectionChanging = true;
                    _enhancedFileTree.SelectedNode = restore;
                    _enhancedTreeSelectionChanging = false;
                }
            }

            _enhancedFileTree.EndUpdate();
        }

        private void EnhancedFileTree_AfterSelect(object? sender, TreeViewEventArgs e)
        {
            if (_enhancedTreeSelectionChanging || e.Node?.Tag is not EnhancedTreeNodeInfo info)
                return;

            _enhancedTreeSelectionChanging = true;
            try
            {
                dataGridView1.ClearSelection();
                DataGridViewRow? firstMatch = null;
                foreach (DataGridViewRow row in dataGridView1.Rows)
                {
                    if (row.IsNewRow || row.Cells.Count == 0)
                        continue;

                    string path = Convert.ToString(row.Cells[0].Value, CultureInfo.InvariantCulture) ?? string.Empty;
                    bool matches = info.IsDirectory
                        ? path.StartsWith(info.Path, StringComparison.OrdinalIgnoreCase)
                        : string.Equals(path, info.Path, StringComparison.OrdinalIgnoreCase);
                    if (!matches)
                        continue;

                    row.Selected = true;
                    firstMatch ??= row;
                    if (!info.IsDirectory)
                        break;
                }

                if (firstMatch != null)
                {
                    dataGridView1.CurrentCell = firstMatch.Cells[0];
                    if (firstMatch.Index >= 0 && firstMatch.Index < dataGridView1.RowCount)
                        dataGridView1.FirstDisplayedScrollingRowIndex = firstMatch.Index;
                }
            }
            finally
            {
                _enhancedTreeSelectionChanging = false;
            }

            UpdateStatuStrip();
            RefreshEnhancedSelectedContentForActiveTab();
        }

        private void EnhancedDataGridView_SelectionChanged(object? sender, EventArgs e)
        {
            if (_enhancedTreeSelectionChanging)
                return;

            PCKReaderFile? selectedFile = GetSelectedEnhancedFile();
            if (_enhancedFileTree != null && selectedFile != null &&
                _enhancedFileNodesByPath.TryGetValue(selectedFile.FilePath, out TreeNode? selectedNode) &&
                _enhancedFileTree.SelectedNode != selectedNode)
            {
                _enhancedTreeSelectionChanging = true;
                try
                {
                    _enhancedFileTree.SelectedNode = selectedNode;
                }
                finally
                {
                    _enhancedTreeSelectionChanging = false;
                }
            }

            RefreshEnhancedSelectedContentForActiveTab();
        }

        private void RefreshEnhancedSelectedContentForActiveTab()
        {
            if (_enhancedPreviewTabs?.SelectedTab == _enhancedPreviewTab)
            {
                ScheduleEnhancedPreviewRefresh();
            }
            else if (_enhancedPreviewTabs?.SelectedTab == _enhancedHexTab)
            {
                RefreshEnhancedFileInfoForCurrentSelection();
                RefreshEnhancedHexPreview(GetSelectedEnhancedFile());
            }
            else if (_enhancedPreviewTabs?.SelectedTab == _enhancedFileInfoTab)
            {
                RefreshEnhancedFileInfoForCurrentSelection();
            }
            else if (_enhancedPreviewTabs?.SelectedTab == _enhancedPackInfoTab)
            {
                RefreshEnhancedPackInfo();
            }
        }

        private void RefreshEnhancedFileInfoForCurrentSelection()
        {
            PCKReaderFile? file = GetSelectedEnhancedFile();
            if (pckReader.IsOpened && file != null)
                RefreshEnhancedFileInfo(file, null);
            else if (_enhancedFileInfoList != null)
                _enhancedFileInfoList.Items.Clear();
        }

        private void ScheduleEnhancedPreviewRefresh()
        {
            if (!_enhancedUiInitialized || _enhancedPreviewTabs == null || IsDisposed || !IsHandleCreated || _enhancedPreviewRefreshPending)
                return;

            _enhancedPreviewRefreshPending = true;
            BeginInvoke((Action)(() =>
            {
                _enhancedPreviewRefreshPending = false;
                if (!IsDisposed)
                    RefreshEnhancedSelectedFile();
            }));
        }

        private PCKReaderFile? GetSelectedEnhancedFile()
        {
            DataGridViewRow? row = dataGridView1.SelectedRows
                .Cast<DataGridViewRow>()
                .OrderBy(r => r.Index)
                .FirstOrDefault();
            row ??= dataGridView1.CurrentRow;
            if (row == null || row.Cells.Count == 0)
                return null;

            string path = Convert.ToString(row.Cells[0].Value, CultureInfo.InvariantCulture) ?? string.Empty;
            if (pckReader.Files.TryGetValue(path, out PCKReaderFile? file))
                return file;

            return pckReader.Files.Values.FirstOrDefault(f =>
                string.Equals(f.FilePath, path, StringComparison.OrdinalIgnoreCase));
        }

        private void RefreshEnhancedSelectedFile()
        {
            if (_enhancedPreviewTabs?.SelectedTab != _enhancedPreviewTab)
                return;

            PCKReaderFile? file = GetSelectedEnhancedFile();
            if (!pckReader.IsOpened || file == null)
            {
                ClearEnhancedPreviewImage();
                if (_enhancedTextPreview != null)
                {
                    _enhancedTextPreview.Clear();
                    _enhancedTextPreview.Visible = false;
                }
                if (_enhancedPictureBox != null)
                    _enhancedPictureBox.Visible = false;
                if (_enhancedPreviewPlaceholder != null)
                {
                    _enhancedPreviewPlaceholder.Text = pckReader.IsOpened
                        ? "請在上方檔案清單或左側檔案樹選取檔案。"
                        : "尚未載入 PCK 封包。";
                    _enhancedPreviewPlaceholder.Visible = true;
                }
                if (_enhancedFileInfoList != null)
                    _enhancedFileInfoList.Items.Clear();
                if (_enhancedHexPreview != null)
                    _enhancedHexPreview.Clear();
                return;
            }

            RefreshEnhancedFileInfo(file, null);
            ShowEnhancedPreviewPlaceholder($"{file.FilePath}\r\n\r\n資源型別：{DetectGodotResourceType(file.FilePath, null)}\r\n此檔案目前沒有可直接顯示的預覽。\r\n可切換至「Hex」檢視資料，或使用 GDRE 檢視 Godot 專用資源。", false);

            string extension = Path.GetExtension(file.FilePath).ToLowerInvariant();
            bool isImage = IsImagePreviewExtension(extension);
            bool isText = IsTextPreviewExtension(extension);
            if (file.IsRemoval)
            {
                ShowEnhancedPreviewPlaceholder("這是 PCK 移除項目，沒有可預覽的檔案內容。", false);
            }
            else if (isImage || isText)
            {
                long maxSize = isImage ? MaxImagePreviewBytes : MaxTextPreviewBytes;
                if (file.Size > maxSize)
                {
                    ShowEnhancedPreviewPlaceholder($"檔案大小為 {FormatEnhancedSize(file.Size)}，超過預覽上限 {FormatEnhancedSize(maxSize)}。\r\n仍可查看項目資訊，或使用 GDRE／外部工具處理。", false);
                }
                else if (TryExtractEnhancedPreviewFile(file, out string extractedPath, out string tempDirectory, out string? error))
                {
                    try
                    {
                        string actualMd5 = ComputeEnhancedMd5(extractedPath);
                        if (isImage)
                        {
                            RefreshEnhancedFileInfo(file, actualMd5);
                            LoadEnhancedImagePreview(extractedPath, file.FilePath);
                        }
                        else
                        {
                            string textContent = File.ReadAllText(extractedPath);
                            RefreshEnhancedFileInfo(file, actualMd5, textContent);
                            LoadEnhancedTextPreview(textContent, file.FilePath);
                        }
                    }
                    catch (Exception ex)
                    {
                        ShowEnhancedPreviewPlaceholder($"無法預覽此檔案：\r\n{ex.Message}", false);
                    }
                    finally
                    {
                        TryDeleteEnhancedTempDirectory(tempDirectory);
                    }
                }
                else
                {
                    ShowEnhancedPreviewPlaceholder(error ?? "無法解壓目前選取的檔案以產生預覽。", false);
                }
            }

        }

        private void ShowEnhancedPreviewPlaceholder(string message, bool keepImage)
        {
            if (!keepImage)
                ClearEnhancedPreviewImage();
            if (_enhancedTextPreview != null)
            {
                _enhancedTextPreview.Clear();
                _enhancedTextPreview.Visible = false;
            }
            if (_enhancedPictureBox != null)
                _enhancedPictureBox.Visible = keepImage && _enhancedPictureBox.Image != null;
            if (_enhancedPreviewPlaceholder != null)
            {
                _enhancedPreviewPlaceholder.Text = message;
                _enhancedPreviewPlaceholder.Visible = !keepImage;
            }
        }

        private void LoadEnhancedImagePreview(string path, string virtualPath)
        {
            using Image source = Image.FromFile(path);
            long pixels = (long)source.Width * source.Height;
            if (source.Width <= 0 || source.Height <= 0 || pixels > 64_000_000L)
                throw new InvalidDataException("圖片尺寸過大，為避免大量記憶體占用而停止預覽。");

            var clone = new Bitmap(source);
            ClearEnhancedPreviewImage();
            _enhancedPictureBox!.Image = clone;
            _enhancedPictureBox.Visible = true;
            _enhancedTextPreview!.Visible = false;
            _enhancedPreviewPlaceholder!.Visible = false;
            _enhancedPreviewPlaceholder.Text = $"{virtualPath}（{source.Width} × {source.Height}）";
        }

        private void LoadEnhancedTextPreview(string content, string virtualPath)
        {
            string resourceType = DetectGodotResourceType(virtualPath, content);

            ClearEnhancedPreviewImage();
            _enhancedTextPreview!.Text = content;
            _enhancedTextPreview.Visible = true;
            _enhancedPreviewPlaceholder!.Visible = false;
            _enhancedPreviewPlaceholder.Text = $"{virtualPath}\r\n資源型別：{resourceType}";
        }

        private bool TryExtractEnhancedPreviewFile(PCKReaderFile file, out string extractedPath, out string tempDirectory, out string? error)
        {
            extractedPath = string.Empty;
            error = null;
            tempDirectory = Path.Combine(Path.GetTempPath(), "GodotPCKExplorerPreview", Guid.NewGuid().ToString("N"));

            byte[]? key = null;
            if (file.IsEncrypted)
            {
                key = GetEnhancedPreviewEncryptionKey();
                if (key == null)
                {
                    error = "此檔案已加密，預覽需要正確的 256 位元 AES 金鑰。";
                    return false;
                }
            }

            try
            {
                Directory.CreateDirectory(tempDirectory);
                bool success = file.ExtractFile(
                    tempDirectory,
                    out extractedPath,
                    out _,
                    overwriteExisting: true,
                    encKey: key,
                    noKeyMode: PCKExtractNoEncryptionKeyMode.Cancel,
                    checkMD5: true);
                if (!success || !File.Exists(extractedPath))
                {
                    if (file.IsEncrypted)
                        ClearEnhancedPreviewEncryptionKey();
                    error = "無法解壓檔案；請檢查加密金鑰、封包完整性與檔案索引。";
                    TryDeleteEnhancedTempDirectory(tempDirectory);
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                if (file.IsEncrypted)
                    ClearEnhancedPreviewEncryptionKey();
                error = ex.Message;
                TryDeleteEnhancedTempDirectory(tempDirectory);
                return false;
            }
        }

        private byte[]? GetEnhancedPreviewEncryptionKey()
        {
            if (!string.Equals(_enhancedPreviewEncryptionKeyPackPath, pckReader.PackPath, StringComparison.OrdinalIgnoreCase))
                ClearEnhancedPreviewEncryptionKey();

            if (_enhancedPreviewEncryptionKey is { Length: 32 })
                return _enhancedPreviewEncryptionKey;
            if (pckReader.ReceivedEncryptionKey is { Length: 32 } receivedKey)
                return receivedKey;

            PCKReaderEncryptionKeyResult result = GetEncryptionKey();
            if (result.IsCancelled)
                return null;

            try
            {
                byte[]? key = result.KeyBytes ?? PCKUtils.HexStringToByteArray(result.Key);
                if (key == null || key.Length != 32)
                {
                    Program.ShowMessage("加密金鑰格式不正確；AES-256 金鑰必須為 32 位元組。", "錯誤", MessageType.Error);
                    return null;
                }

                _enhancedPreviewEncryptionKey = key;
                _enhancedPreviewEncryptionKeyPackPath = pckReader.PackPath;
                return key;
            }
            catch (Exception ex)
            {
                Program.ShowMessage(ex.Message, "錯誤", MessageType.Error);
                return null;
            }
        }

        private void RefreshEnhancedHexPreview(PCKReaderFile? file)
        {
            if (_enhancedHexPreview == null)
                return;
            if (!pckReader.IsOpened || file == null)
            {
                _enhancedHexPreview.Text = "請選取檔案。";
                return;
            }
            if (file.IsRemoval || file.Size <= 0)
            {
                _enhancedHexPreview.Text = "此項目沒有可讀取的內容。";
                return;
            }

            try
            {
                byte[] bytes;
                if (file.IsEncrypted)
                {
                    if (file.Size > MaxEncryptedHexPreviewBytes)
                    {
                        _enhancedHexPreview.Text = $"加密檔案大小為 {FormatEnhancedSize(file.Size)}，超過 Hex 解密預覽上限 {FormatEnhancedSize(MaxEncryptedHexPreviewBytes)}。";
                        return;
                    }
                    if (!TryExtractEnhancedPreviewFile(file, out string extractedPath, out string tempDirectory, out string? error))
                    {
                        _enhancedHexPreview.Text = error ?? "無法解密此檔案。";
                        return;
                    }
                    try
                    {
                        bytes = ReadEnhancedFilePrefix(extractedPath, HexPreviewLength);
                    }
                    finally
                    {
                        TryDeleteEnhancedTempDirectory(tempDirectory);
                    }
                }
                else
                {
                    using var buffer = new MemoryStream(HexPreviewLength);
                    foreach (ReadOnlyMemory<byte> block in file.ReadMemoryBlocks())
                    {
                        int count = Math.Min(block.Length, HexPreviewLength - (int)buffer.Length);
                        if (count > 0)
                            buffer.Write(block.Span[..count]);
                        if (buffer.Length >= HexPreviewLength)
                            break;
                    }
                    bytes = buffer.ToArray();
                }

                _enhancedHexPreview.Text = FormatEnhancedHex(bytes, file.Size);
            }
            catch (Exception ex)
            {
                _enhancedHexPreview.Text = $"讀取 Hex 資料失敗：{ex.Message}";
            }
        }

        private static byte[] ReadEnhancedFilePrefix(string path, int maxBytes)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            byte[] buffer = new byte[(int)Math.Min(stream.Length, maxBytes)];
            int totalRead = 0;
            while (totalRead < buffer.Length)
            {
                int count = stream.Read(buffer, totalRead, buffer.Length - totalRead);
                if (count <= 0)
                    break;
                totalRead += count;
            }
            if (totalRead == buffer.Length)
                return buffer;
            Array.Resize(ref buffer, totalRead);
            return buffer;
        }

        private static string FormatEnhancedHex(byte[] bytes, long totalSize)
        {
            var builder = new StringBuilder(bytes.Length * 4);
            for (int offset = 0; offset < bytes.Length; offset += 16)
            {
                int count = Math.Min(16, bytes.Length - offset);
                builder.Append(offset.ToString("X8", CultureInfo.InvariantCulture));
                builder.Append("  ");
                for (int i = 0; i < 16; i++)
                {
                    if (i < count)
                        builder.Append(bytes[offset + i].ToString("X2", CultureInfo.InvariantCulture));
                    else
                        builder.Append("  ");
                    builder.Append(i == 7 ? "  " : " ");
                }
                builder.Append(" | ");
                for (int i = 0; i < count; i++)
                {
                    byte value = bytes[offset + i];
                    builder.Append(value is >= 32 and <= 126 ? (char)value : '.');
                }
                builder.AppendLine();
            }

            if (totalSize > bytes.Length)
                builder.AppendLine($"\r\n... 僅顯示前 {bytes.Length:N0} 位元組（檔案總大小：{totalSize:N0} 位元組）");
            return builder.ToString();
        }

        private void RefreshEnhancedFileInfo(PCKReaderFile file, string? actualMd5, string? previewText = null)
        {
            if (_enhancedFileInfoList == null)
                return;
            _enhancedFileInfoList.BeginUpdate();
            _enhancedFileInfoList.Items.Clear();

            string type = DetectGodotResourceType(file.FilePath, previewText);
            AddEnhancedInfoRow(_enhancedFileInfoList, "封包內路徑", file.FilePath);
            AddEnhancedInfoRow(_enhancedFileInfoList, "Godot 資源型別推測", type);
            AddEnhancedInfoRow(_enhancedFileInfoList, "檔案大小（索引）", $"{file.Size:N0} bytes ({FormatEnhancedSize(file.Size)})");
            string actualSize;
            try
            {
                actualSize = $"{file.ActualSize:N0} bytes ({FormatEnhancedSize(file.ActualSize)})";
            }
            catch (Exception ex)
            {
                actualSize = "無法取得：" + ex.Message;
            }
            AddEnhancedInfoRow(_enhancedFileInfoList, "封包內實際大小", actualSize);
            AddEnhancedInfoRow(_enhancedFileInfoList, "資料偏移位址", file.IsSparseBundle ? "外部 Sparse Bundle 資產" : $"{file.Offset:N0} (0x{file.Offset:X})");
            AddEnhancedInfoRow(_enhancedFileInfoList, "索引偏移欄位位址", $"{file.PositionOfOffsetValue:N0} (0x{file.PositionOfOffsetValue:X})");
            AddEnhancedInfoRow(_enhancedFileInfoList, "檔案旗標（十進位）", file.Flags.ToString(CultureInfo.InvariantCulture));
            AddEnhancedInfoRow(_enhancedFileInfoList, "檔案旗標（十六進位）", $"0x{file.Flags:X8}");
            AddEnhancedInfoRow(_enhancedFileInfoList, "已加密", file.IsEncrypted ? "是" : "否");
            AddEnhancedInfoRow(_enhancedFileInfoList, "移除項目", file.IsRemoval ? "是" : "否");
            AddEnhancedInfoRow(_enhancedFileInfoList, "Sparse Bundle 外部資產", file.IsSparseBundle ? "是" : "否");
            AddEnhancedInfoRow(_enhancedFileInfoList, "索引 MD5", PCKUtils.ByteArrayToHexString(file.MD5, " "));
            AddEnhancedInfoRow(_enhancedFileInfoList, "實際檔案 MD5", actualMd5 ?? "尚未讀取完整檔案");
            AddEnhancedInfoRow(_enhancedFileInfoList, "封裝格式版本", file.Version.Pack.ToString(CultureInfo.InvariantCulture));
            AddEnhancedInfoRow(_enhancedFileInfoList, "Godot 版本", $"{file.Version.Major}.{file.Version.Minor}.{file.Version.Revision}");

            _enhancedFileInfoList.AutoResizeColumns(ColumnHeaderAutoResizeStyle.ColumnContent);
            _enhancedFileInfoList.Columns[0].Width = Math.Max(180, _enhancedFileInfoList.Columns[0].Width);
            _enhancedFileInfoList.Columns[1].Width = Math.Max(360, _enhancedFileInfoList.ClientSize.Width - _enhancedFileInfoList.Columns[0].Width - 24);
            _enhancedFileInfoList.EndUpdate();
        }

        private void RefreshEnhancedPackSummary()
        {
            if (_enhancedPackSummary == null)
                return;
            if (!pckReader.IsOpened)
            {
                _enhancedPackSummary.Text = "尚未載入 PCK 封包";
                toolTip1.SetToolTip(_enhancedPackSummary, string.Empty);
                return;
            }

            int headerFlags = pckReader.PCK_Version.Pack >= (int)PCKUtils.PACK_VERSION.Godot_4
                ? pckReader.PCK_Flags
                : -1;
            string flags = headerFlags < 0 ? "N/A" : $"0x{headerFlags:X8}";
            string status = string.Join("、", new[]
            {
                pckReader.PCK_Embedded ? "內嵌 PCK" : string.Empty,
                pckReader.IsEncryptedIndex ? "索引加密" : string.Empty,
                pckReader.IsEncryptedFiles ? "檔案加密" : string.Empty,
                pckReader.PCK_IsSparseBundle ? "Sparse Bundle" : string.Empty
            }.Where(s => !string.IsNullOrEmpty(s)));
            if (status.Length == 0)
                status = "一般封包";

            _enhancedPackSummary.Text =
                $"PCK 格式 {pckReader.PCK_Version.Pack}  |  Godot {pckReader.PCK_Version.Major}.{pckReader.PCK_Version.Minor}.{pckReader.PCK_Version.Revision}  |  " +
                $"檔案 {pckReader.Files.Count:N0}  |  總大小 {FormatEnhancedSize(pckReader.Files.Values.Sum(f => f.Size))}  |  旗標 {flags}  |  {status}";
            toolTip1.SetToolTip(_enhancedPackSummary, BuildEnhancedPackInformationText());
        }

        private void RefreshEnhancedPackInfo()
        {
            if (_enhancedPackInfoList == null)
                return;
            _enhancedPackInfoList.BeginUpdate();
            _enhancedPackInfoList.Items.Clear();
            if (!pckReader.IsOpened)
            {
                AddEnhancedInfoRow(_enhancedPackInfoList, "狀態", "尚未載入封包");
            }
            else
            {
                AddEnhancedInfoRow(_enhancedPackInfoList, "來源檔案", pckReader.PackPath);
                AddEnhancedInfoRow(_enhancedPackInfoList, "封裝格式版本", pckReader.PCK_Version.Pack.ToString(CultureInfo.InvariantCulture));
                AddEnhancedInfoRow(_enhancedPackInfoList, "Godot 版本欄位", $"{pckReader.PCK_Version.Major}.{pckReader.PCK_Version.Minor}.{pckReader.PCK_Version.Revision}");
                AddEnhancedInfoRow(_enhancedPackInfoList, "格式名稱", GetEnhancedPackFormatName(pckReader.PCK_Version.Pack));
                int headerFlags = pckReader.PCK_Version.Pack >= (int)PCKUtils.PACK_VERSION.Godot_4
                    ? pckReader.PCK_Flags
                    : -1;
                AddEnhancedInfoRow(_enhancedPackInfoList, "PCK 標頭旗標", headerFlags < 0 ? "此格式沒有此欄位" : $"{headerFlags} (0x{headerFlags:X8})");
                AddEnhancedInfoRow(_enhancedPackInfoList, "旗標解讀", GetEnhancedPackFlagsText(headerFlags));
                AddEnhancedInfoRow(_enhancedPackInfoList, "封包內嵌", pckReader.PCK_Embedded ? "是" : "否");
                AddEnhancedInfoRow(_enhancedPackInfoList, "封包起始位址", $"{pckReader.PCK_StartPosition:N0} (0x{pckReader.PCK_StartPosition:X})");
                AddEnhancedInfoRow(_enhancedPackInfoList, "封包結束位址", $"{pckReader.PCK_EndPosition:N0} (0x{pckReader.PCK_EndPosition:X})");
                AddEnhancedInfoRow(_enhancedPackInfoList, "封包區段大小", $"{Math.Max(0, pckReader.PCK_EndPosition - pckReader.PCK_StartPosition):N0} bytes");
                AddEnhancedInfoRow(_enhancedPackInfoList, "檔案數量（索引）", pckReader.PCK_FileCount.ToString("N0", CultureInfo.InvariantCulture));
                AddEnhancedInfoRow(_enhancedPackInfoList, "檔案數量（成功載入）", pckReader.Files.Count.ToString("N0", CultureInfo.InvariantCulture));
                AddEnhancedInfoRow(_enhancedPackInfoList, "檔案內容總大小", $"{pckReader.Files.Values.Sum(f => f.Size):N0} bytes ({FormatEnhancedSize(pckReader.Files.Values.Sum(f => f.Size))})");
                AddEnhancedInfoRow(_enhancedPackInfoList, "檔案基底位址欄位位置", pckReader.PCK_Version.Pack >= (int)PCKUtils.PACK_VERSION.Godot_4 ? FormatEnhancedAddress(pckReader.PCK_FileBaseAddressOffset) : "此格式沒有此欄位");
                AddEnhancedInfoRow(_enhancedPackInfoList, "檔案基底位址", pckReader.PCK_Version.Pack >= (int)PCKUtils.PACK_VERSION.Godot_4 ? FormatEnhancedAddress(pckReader.PCK_FileBase) : "此格式沒有此欄位");
                AddEnhancedInfoRow(_enhancedPackInfoList, "索引基底位址欄位位置", FormatEnhancedAddress(pckReader.PCK_IndexBaseAddressOffset));
                AddEnhancedInfoRow(_enhancedPackInfoList, "索引基底位址", FormatEnhancedAddress(pckReader.PCK_IndexBase));
                AddEnhancedInfoRow(_enhancedPackInfoList, "索引加密", pckReader.IsEncryptedIndex ? "是" : "否");
                AddEnhancedInfoRow(_enhancedPackInfoList, "含有加密檔案", pckReader.IsEncryptedFiles ? "是" : "否");
                AddEnhancedInfoRow(_enhancedPackInfoList, "含有移除項目", pckReader.IsRemovalFiles ? "是" : "否");
                AddEnhancedInfoRow(_enhancedPackInfoList, "相對檔案基底位址", pckReader.IsRelativeFileBase ? "是" : "否");
                AddEnhancedInfoRow(_enhancedPackInfoList, "Sparse Bundle", pckReader.PCK_IsSparseBundle ? "是" : "否");
                AddEnhancedInfoRow(_enhancedPackInfoList, "Sparse Bundle Salt", PCKUtils.ByteArrayToHexString(pckReader.PCK_SaltData, " "));
                if (File.Exists(pckReader.PackPath))
                {
                    try
                    {
                        var info = new FileInfo(pckReader.PackPath);
                        AddEnhancedInfoRow(_enhancedPackInfoList, "來源檔案大小", $"{info.Length:N0} bytes ({FormatEnhancedSize(info.Length)})");
                        AddEnhancedInfoRow(_enhancedPackInfoList, "來源檔案最後修改時間", info.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture));
                    }
                    catch (Exception ex)
                    {
                        AddEnhancedInfoRow(_enhancedPackInfoList, "來源檔案資訊", "無法讀取：" + ex.Message);
                    }
                }
            }

            _enhancedPackInfoList.AutoResizeColumns(ColumnHeaderAutoResizeStyle.ColumnContent);
            _enhancedPackInfoList.Columns[0].Width = Math.Max(190, _enhancedPackInfoList.Columns[0].Width);
            _enhancedPackInfoList.Columns[1].Width = Math.Max(380, _enhancedPackInfoList.ClientSize.Width - _enhancedPackInfoList.Columns[0].Width - 24);
            _enhancedPackInfoList.EndUpdate();
        }

        private string BuildEnhancedPackInformationText()
        {
            if (!pckReader.IsOpened)
                return string.Empty;
            return string.Join(Environment.NewLine, new[]
            {
                $"來源：{pckReader.PackPath}",
                $"格式：{GetEnhancedPackFormatName(pckReader.PCK_Version.Pack)}",
                $"Godot：{pckReader.PCK_Version.Major}.{pckReader.PCK_Version.Minor}.{pckReader.PCK_Version.Revision}",
                $"標頭旗標：{GetEnhancedPackFlagsText(pckReader.PCK_Version.Pack >= (int)PCKUtils.PACK_VERSION.Godot_4 ? pckReader.PCK_Flags : -1)}",
                $"檔案基底：{(pckReader.PCK_Version.Pack >= (int)PCKUtils.PACK_VERSION.Godot_4 ? FormatEnhancedAddress(pckReader.PCK_FileBase) : "N/A")}",
                $"索引基底：{FormatEnhancedAddress(pckReader.PCK_IndexBase)}",
                $"封包範圍：{FormatEnhancedAddress(pckReader.PCK_StartPosition)} - {FormatEnhancedAddress(pckReader.PCK_EndPosition)}"
            });
        }

        private static string GetEnhancedPackFormatName(int packVersion) => packVersion switch
        {
            0 => "Godot 2 / Pack 0",
            1 => "Godot 3 / Pack 1",
            2 => "Godot 4.0–4.4 / Pack 2",
            3 => "Godot 4.5–4.6 / Pack 3",
            4 => "Godot 4.7+ / Pack 4",
            _ => $"未知格式（Pack {packVersion}）"
        };

        private static string GetEnhancedPackFlagsText(int flags)
        {
            if (flags < 0)
                return "此格式沒有可讀取的標頭旗標";

            var names = new List<string>();
            if ((flags & (int)PCKUtils.PCK_FLAG.DIR_ENCRYPTED) != 0)
                names.Add("DIR_ENCRYPTED（索引加密）");
            if ((flags & (int)PCKUtils.PCK_FLAG.REL_FILEBASE) != 0)
                names.Add("REL_FILEBASE（相對檔案基底）");
            if ((flags & (int)PCKUtils.PCK_FLAG.SPARSE_BUNDLE) != 0)
                names.Add("SPARSE_BUNDLE（外部資產）");

            int known = (int)(PCKUtils.PCK_FLAG.DIR_ENCRYPTED | PCKUtils.PCK_FLAG.REL_FILEBASE | PCKUtils.PCK_FLAG.SPARSE_BUNDLE);
            int unknown = flags & ~known;
            if (unknown != 0)
                names.Add($"未知旗標 0x{unknown:X8}");
            return names.Count == 0 ? "無旗標" : string.Join("、", names);
        }

        private static string FormatEnhancedAddress(long value) => value < 0
            ? "N/A"
            : $"{value:N0} (0x{value:X})";

        private static string FormatEnhancedSize(long bytes)
        {
            if (bytes < 0)
                return "未知大小";
            string[] units = ["B", "KB", "MB", "GB", "TB"];
            double size = bytes;
            int unit = 0;
            while (size >= 1024 && unit < units.Length - 1)
            {
                size /= 1024;
                unit++;
            }
            return unit == 0 ? $"{bytes:N0} B" : $"{size:0.##} {units[unit]}";
        }

        private static string ComputeEnhancedMd5(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return Convert.ToHexString(MD5.HashData(stream));
        }

        private static void AddEnhancedInfoRow(ListView list, string name, string value)
        {
            var item = new ListViewItem(name);
            item.SubItems.Add(value ?? string.Empty);
            list.Items.Add(item);
        }

        private static bool IsImagePreviewExtension(string extension) => extension is
            ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".tif" or ".tiff" or ".ico";

        private static bool IsTextPreviewExtension(string extension) => extension is
            ".txt" or ".json" or ".cfg" or ".ini" or ".log" or ".gd" or ".tres" or ".tscn" or
            ".godot" or ".import" or ".gdextension" or ".csv" or ".xml" or ".md" or ".yml" or ".yaml" or
            ".shader" or ".gdshader" or ".gdshaderinc" or ".cs" or ".remap";

        private static string DetectGodotResourceType(string path, string? textContent)
        {
            string extension = Path.GetExtension(path).ToLowerInvariant();
            if (IsImagePreviewExtension(extension))
                return "圖片／紋理檔";
            if (extension is ".ogg" or ".mp3" or ".wav" or ".flac" or ".opus" or ".mid" or ".midi")
                return "音訊檔／音訊串流";
            if (extension is ".ttf" or ".otf" or ".woff" or ".woff2" or ".fnt" or ".fontdata")
                return "字型資源";
            if (extension is ".glb" or ".gltf" or ".obj" or ".fbx" or ".dae" or ".blend")
                return "3D 模型／場景來源檔";
            if (extension == ".mesh")
                return "Godot Mesh 資源";
            if (extension == ".tres" && !string.IsNullOrEmpty(textContent))
            {
                Match match = Regex.Match(textContent, @"\[\s*gd_resource\b[^\]]*\btype\s*=\s*""([^""]+)""", RegexOptions.IgnoreCase);
                if (match.Success)
                    return "Godot 文字資源（" + match.Groups[1].Value + "）";
            }
            if (extension == ".tscn")
                return "Godot 文字場景（PackedScene）";
            if (extension == ".gd")
                return "GDScript 原始碼";
            if (extension is ".gdc" or ".gde")
                return extension == ".gde" ? "加密 GDScript 位元碼" : "GDScript 位元碼";
            if (extension == ".res")
                return "Godot 二進位資源";
            if (extension == ".scn")
                return "Godot 二進位場景";
            if (extension is ".ctex" or ".stex")
                return "Godot 紋理資源";
            if (extension == ".translation")
                return "Godot Translation 資源";
            if (extension is ".gdshader" or ".shader")
                return "Godot Shader 原始碼";
            if (extension == ".godot")
                return "Godot 專案設定";
            if (extension == ".import")
                return "Godot 匯入設定";
            if (extension == ".gdextension")
                return "Godot GDExtension 設定";
            if (extension == ".gdshaderinc")
                return "Godot Shader 引入檔";
            if (extension == ".remap")
                return "Godot 資源重新導向檔";
            if (!string.IsNullOrEmpty(textContent))
            {
                if (Regex.IsMatch(textContent, @"^\s*\[\s*gd_scene\b", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                    return "Godot 文字場景（PackedScene）";
                if (Regex.IsMatch(textContent, @"^\s*\[\s*gd_resource\b", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                    return "Godot 文字資源";
            }
            return extension.Length > 0 ? $"一般檔案（{extension}）" : "一般檔案";
        }

        private void ClearEnhancedPreviewEncryptionKey()
        {
            if (_enhancedPreviewEncryptionKey != null)
                CryptographicOperations.ZeroMemory(_enhancedPreviewEncryptionKey);
            _enhancedPreviewEncryptionKey = null;
            _enhancedPreviewEncryptionKeyPackPath = null;
        }

        private void ClearEnhancedPreviewImage()
        {
            if (_enhancedPictureBox?.Image is Image oldImage)
            {
                _enhancedPictureBox.Image = null;
                oldImage.Dispose();
            }
            if (_enhancedPictureBox != null)
                _enhancedPictureBox.Visible = false;
        }

        private static void TryDeleteEnhancedTempDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
            }
            catch
            {
                // Preview temp cleanup is best-effort and must not hide the preview result.
            }
        }

        private void OpenCurrentPackInGdre_Click(object? sender, EventArgs e)
        {
            if (!pckReader.IsOpened || string.IsNullOrWhiteSpace(pckReader.PackPath) || !File.Exists(pckReader.PackPath))
            {
                Program.ShowMessage("請先開啟有效的 PCK 或含有可辨識 PCK 的檔案；也可以使用「選取檔案並以 GDRE 開啟」。", "GDRE 整合", MessageType.Info);
                return;
            }

            SelectGdreExecutableAndLaunch(pckReader.PackPath);
        }

        private void OpenSelectedFileInGdre_Click(object? sender, EventArgs e)
        {
            using var inputDialog = new OpenFileDialog
            {
                Title = "選取要交給 GDRE Tools 開啟的檔案",
                Filter = "Godot 遊戲與封包|*.exe;*.bin;*.pck;*.apk;*.aab;*.xapk;*.sparsepck|所有檔案|*.*",
                CheckFileExists = true,
                Multiselect = false
            };
            if (inputDialog.ShowDialog(this) != DialogResult.OK)
                return;

            SelectGdreExecutableAndLaunch(inputDialog.FileName);
        }

        private void SelectGdreExecutableAndLaunch(string inputPath)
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

            try
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = dialog.FileName,
                    UseShellExecute = false,
                    WorkingDirectory = Path.GetDirectoryName(dialog.FileName) ?? AppContext.BaseDirectory
                };
                startInfo.ArgumentList.Add(inputPath);
                Process.Start(startInfo);
            }
            catch (Exception ex)
            {
                Program.ShowMessage($"無法啟動 GDRE Tools。\r\n{ex.Message}", "GDRE 整合失敗", MessageType.Error);
            }
        }
    }
}
