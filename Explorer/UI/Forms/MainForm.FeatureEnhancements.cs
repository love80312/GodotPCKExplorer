using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using GodotPCKExplorer.GlobalShared;

namespace GodotPCKExplorer.UI
{
    /// <summary>
    /// Lightweight Explorer UI improvements. This partial class only changes the UI layer;
    /// PCK parsing, encryption, extraction and packing remain in the existing implementation.
    /// </summary>
    public partial class ExplorerMainForm
    {
        private sealed record FeatureFolder(string Root, string RelativePath, bool IsArchiveRoot = false);
        private sealed record FeatureDirectory(string Name, FeatureFolder Folder, bool HasChildren);
        private sealed record FeatureFilterClause(bool Exclude, Regex Expression);

        private static readonly object FeatureLazyNodeTag = new();
        private static readonly object FeatureLoadingNodeTag = new();

        private const string FeatureOtherRoot = "__other";
        private const int FeatureBackgroundThreshold = 4096;

        private bool _featureUiInitialized;
        private bool _featureIsClosing;
        private bool _featureReloadPending;
        private bool _featureHasActiveFilter;
        private int _featurePackGeneration;
        private int _featureFilterGeneration;
        private int _featureReloadRequest;
        private List<PCKReaderFile> _featureAllFiles = new();
        private FeatureFolder _featureCurrentFolder = new("", "", true);
        private FeatureFolder _featureDisplayedFolder = new("", "", true);
        private CancellationTokenSource? _featurePackCancellation;
        private CancellationTokenSource? _featureFilterCancellation;
        private readonly SemaphoreSlim _featureBackgroundWorkGate = new(1, 1);
        private SplitContainer? _featureBrowseSplit;
        private TreeView? _featureFolderTree;
        private Label? _featureBreadcrumb;

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);

            if (_featureUiInitialized)
                return;

            _featureUiInitialized = true;
            InitializeFeatureBrowser();
            RestoreFeatureWindowBounds();

            TextChanged += FeaturePackTitleChanged;
            tssl_version_and_stats.TextChanged += FeaturePackStatusChanged;

            // The designer registered Form1_FormClosing before this partial class loads.
            // Cancel background scans and save settings before CloseFile releases the PCK reader.
            FormClosing -= Form1_FormClosing;
            FormClosing += FeatureSaveWindowBounds;
            FormClosing += Form1_FormClosing;

            ReloadFeatureBrowserForCurrentPack();
        }

        private void InitializeFeatureBrowser()
        {
            Control? host = RemoveEnhancedPreviewPanel();
            if (host == null)
            {
                Program.Log("無法初始化目錄瀏覽器：找不到主清單容器。");
                return;
            }

            _featureBrowseSplit = new SplitContainer
            {
                Name = "featureBrowseSplit",
                Dock = DockStyle.Fill,
                Orientation = Orientation.Vertical,
                BorderStyle = BorderStyle.FixedSingle,
                SplitterWidth = 5,
                FixedPanel = FixedPanel.Panel1,
                TabStop = false
            };

            _featureFolderTree = new TreeView
            {
                Name = "featureFolderTree",
                Dock = DockStyle.Fill,
                BorderStyle = BorderStyle.None,
                HideSelection = false,
                HotTracking = true,
                ShowLines = true,
                ShowPlusMinus = true,
                ShowRootLines = true,
                FullRowSelect = true,
                TabStop = true
            };
            _featureFolderTree.AfterExpand += FeatureFolderTree_AfterExpand;
            _featureFolderTree.AfterCollapse += FeatureFolderTree_AfterCollapse;
            _featureFolderTree.AfterSelect += FeatureFolderTree_AfterSelect;

            _featureBreadcrumb = new Label
            {
                Name = "featureBreadcrumb",
                Dock = DockStyle.Top,
                Height = 27,
                Text = "尚未載入 PCK 封包",
                TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(8, 2, 8, 2),
                AutoEllipsis = true,
                BackColor = SystemColors.Control
            };

            dataGridView1.Dock = DockStyle.Fill;
            dataGridView1.RowHeadersVisible = false;
            dataGridView1.ColumnHeadersHeight = Math.Max(dataGridView1.ColumnHeadersHeight, 28);
            dataGridView1.RowTemplate.Height = Math.Max(dataGridView1.RowTemplate.Height, 24);
            if (dataGridView1.Columns["path"] is DataGridViewColumn pathColumn)
                pathColumn.HeaderText = "名稱／相對路徑";
            dataGridView1.CellFormatting += FeatureGrid_CellFormatting;
            dataGridView1.CellToolTipTextNeeded += FeatureGrid_CellToolTipTextNeeded;

            _featureBrowseSplit.Panel1.Controls.Add(_featureFolderTree);
            _featureBrowseSplit.Panel2.Controls.Add(dataGridView1);

            host.Controls.Add(_featureBrowseSplit);
            host.Controls.Add(_featureBreadcrumb);
            if (_enhancedPackSummary != null)
                host.Controls.SetChildIndex(_enhancedPackSummary, 0);
            host.Controls.SetChildIndex(_featureBreadcrumb, _enhancedPackSummary == null ? 0 : 1);
            host.Controls.SetChildIndex(_featureBrowseSplit, host.Controls.Count - 1);

            try
            {
                _featureBrowseSplit.Panel1MinSize = 155;
                _featureBrowseSplit.Panel2MinSize = 260;
                int usableWidth = _featureBrowseSplit.ClientSize.Width -
                    _featureBrowseSplit.Panel1MinSize - _featureBrowseSplit.Panel2MinSize -
                    _featureBrowseSplit.SplitterWidth;
                if (usableWidth >= 0)
                    _featureBrowseSplit.SplitterDistance = Math.Clamp(220,
                        _featureBrowseSplit.Panel1MinSize,
                        _featureBrowseSplit.ClientSize.Width - _featureBrowseSplit.Panel2MinSize - _featureBrowseSplit.SplitterWidth);
            }
            catch (ArgumentOutOfRangeException)
            {
                // The split distance will be recalculated by WinForms after the form is shown.
            }

            // Replace the original single-pattern filter handlers with the extended wildcard
            // grammar. The parser still treats all user input as escaped wildcard text.
            toolStripMenuItem_filterButton.Click -= toolStripMenuItem_filter_Click;
            toolStripMenuItem_filterButton.Click += FeatureFilterRequested;
            toolStripMenuItem_clearFilter.Click -= toolStripMenuItem_clearFilter_Click;
            toolStripMenuItem_clearFilter.Click += FeatureClearFilter;
            tsmi_match_case_filter.Click -= tsmi_match_case_filter_Click;
            tsmi_match_case_filter.Click += FeatureToggleMatchCase;
            searchText.KeyDown -= searchText_KeyDown;
            searchText.KeyDown += FeatureSearchText_KeyDown;
            searchText.CueBanner = "篩選（*、?；! 排除；以 ; 分隔）";
            searchText.ToolTipText = "支援 *、? 萬用字元；以 ! 開頭代表排除；多個條件以分號分隔。按 Enter 套用。";

            dataGridView1.ColumnHeaderMouseClick -= dataGridView1_ColumnHeaderMouseClick;
            dataGridView1.ColumnHeaderMouseClick += FeatureGrid_ColumnHeaderMouseClick;

            var extractContextItem = new ToolStripMenuItem("解壓選取項目...");
            extractContextItem.Click += (_, _) => extractFileToolStripMenuItem_Click(this, EventArgs.Empty);
            cms_table_row.Items.Insert(0, new ToolStripSeparator());
            cms_table_row.Items.Insert(0, extractContextItem);

            ReplaceLegacyDragDropHandlers(host);
        }

        private Control? RemoveEnhancedPreviewPanel()
        {
            if (_enhancedMainSplit == null)
                return null;

            var oldSplit = _enhancedMainSplit;
            var host = oldSplit.Parent;

            ClearEnhancedPreviewImage();
            ClearEnhancedPreviewEncryptionKey();
            dataGridView1.SelectionChanged -= EnhancedDataGridView_SelectionChanged;

            // Detach the virtual grid before disposing the old preview container.
            oldSplit.Panel1.Controls.Remove(dataGridView1);
            if (host != null)
                host.Controls.Remove(oldSplit);
            oldSplit.Dispose();

            _enhancedMainSplit = null;
            _enhancedPreviewTabs = null;
            _enhancedPreviewTab = null;
            _enhancedHexTab = null;
            _enhancedFileInfoTab = null;
            _enhancedPackInfoTab = null;
            _enhancedPictureBox = null;
            _enhancedTextPreview = null;
            _enhancedHexPreview = null;
            _enhancedPreviewPlaceholder = null;
            _enhancedFileInfoList = null;
            _enhancedPackInfoList = null;
            return host;
        }

        private void ReplaceLegacyDragDropHandlers(Control host)
        {
            RemoveLegacyDragDropHandlersRecursively(this);

            AllowDrop = true;
            DragEnter += FeatureDragEnter;
            DragDrop += FeatureDragDrop;
            AttachFeatureDragDropHandlersRecursively(host);
        }

        private void AttachFeatureDragDropHandlersRecursively(Control parent)
        {
            parent.AllowDrop = true;
            parent.DragEnter += FeatureDragEnter;
            parent.DragDrop += FeatureDragDrop;
            foreach (Control child in parent.Controls)
                AttachFeatureDragDropHandlersRecursively(child);
        }

        private void RemoveLegacyDragDropHandlersRecursively(Control parent)
        {
            parent.DragEnter -= Form1_DragEnter;
            parent.DragDrop -= Form1_DragDrop;
            foreach (Control child in parent.Controls)
                RemoveLegacyDragDropHandlersRecursively(child);
        }

        private void FeatureDragEnter(object? sender, DragEventArgs e)
        {
            if (e.Data == null || !e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                e.Effect = DragDropEffects.None;
                return;
            }

            string[]? files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files is not { Length: 1 })
            {
                e.Effect = DragDropEffects.None;
                return;
            }

            string extension = Path.GetExtension(files[0]);
            bool accepted = extension.Equals(".pck", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".apk", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".aab", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".sparsepck", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".bin", StringComparison.OrdinalIgnoreCase);

            // DragEnter performs no file I/O. The PCK reader validates the actual contents only
            // after drop, on its existing worker thread; this avoids blocking the shell's drag loop.
            e.Effect = accepted ? DragDropEffects.Copy : DragDropEffects.None;
        }

        private void FeatureDragDrop(object? sender, DragEventArgs e)
        {
            if (e.Data == null || !e.Data.GetDataPresent(DataFormats.FileDrop))
                return;

            string[]? files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files is not { Length: 1 })
                return;

            string extension = Path.GetExtension(files[0]);
            if (extension.Equals(".apk", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".aab", StringComparison.OrdinalIgnoreCase))
            {
                Program.ShowMessage(
                    "APK／AAB 拖放的相容性修正先暫緩，避免大型封裝在拖放時造成長時間等待。\r\n\r\n目前可使用「檔案 → 開啟檔案」測試既有的 Android Sparse Bundle 讀取功能。",
                    "APK／AAB 拖放暫緩",
                    MessageType.Info);
                return;
            }

            // DragDrop is itself the acceptance event; do not reject a valid drop because the
            // shell reports a different final effect than DragEnter supplied.
            OpenFile(files[0]);
        }

        private void FeaturePackTitleChanged(object? sender, EventArgs e)
        {
            // Cancel any background work immediately when a new pack starts loading or the
            // current pack closes. The queued reload below captures the final completed index.
            _featurePackGeneration++;
            _featurePackCancellation?.Cancel();
            _featureFilterGeneration++;
            _featureFilterCancellation?.Cancel();

            if (_featureIsClosing || !IsHandleCreated || IsDisposed)
                return;

            _featureReloadPending = true;
            QueueFeatureBrowserReload();
        }

        private void FeaturePackStatusChanged(object? sender, EventArgs e)
        {
            // A title change can be followed by a modal loading dialog. If its queued callback
            // ran while loading, keep the request pending and retry when the final status arrives.
            if (_featureIsClosing || !_featureReloadPending ||
                tssl_version_and_stats.Text.StartsWith("正在載入", StringComparison.Ordinal))
                return;

            QueueFeatureBrowserReload();
        }

        private void QueueFeatureBrowserReload()
        {
            int request = ++_featureReloadRequest;
            if (!IsHandleCreated || IsDisposed || _featureIsClosing)
                return;

            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (IsDisposed || _featureIsClosing || request != _featureReloadRequest ||
                        tssl_version_and_stats.Text.StartsWith("正在載入", StringComparison.Ordinal))
                        return;
                    _featureReloadPending = false;
                    ReloadFeatureBrowserForCurrentPack();
                }));
            }
            catch (InvalidOperationException)
            {
                // The handle may be recreated while the form is closing.
            }
        }

        private void ReloadFeatureBrowserForCurrentPack()
        {
            _featurePackGeneration++;
            _featurePackCancellation?.Cancel();
            _featurePackCancellation?.Dispose();
            _featurePackCancellation = new CancellationTokenSource();
            _featureFilterCancellation?.Cancel();
            _featureFilterCancellation = null;
            _featureFilterGeneration++;

            // Keep the stable file-list snapshot created by the original open workflow.
            // Do not enumerate PCKReader.Files on background tasks: Close() can clear that
            // dictionary while a folder/filter scan is being cancelled.
            _featureAllFiles = visibleFiles;
            _featureCurrentFolder = new FeatureFolder("", "", true);
            _featureDisplayedFolder = _featureCurrentFolder;
            _featureHasActiveFilter = false;
            if (!string.IsNullOrEmpty(searchText.Text))
                searchText.Text = string.Empty;

            if (_featureFolderTree != null)
            {
                _featureFolderTree.BeginUpdate();
                _featureFolderTree.Nodes.Clear();
                var root = new TreeNode("PCK 封包")
                {
                    Tag = _featureCurrentFolder
                };
                root.Nodes.Add(CreateFeatureLazyNode());
                _featureFolderTree.Nodes.Add(root);
                _featureFolderTree.SelectedNode = root;
                _featureFolderTree.EndUpdate();
                root.Expand();
            }

            if (_featureBreadcrumb != null)
                _featureBreadcrumb.Text = pckReader.IsOpened ? "PCK 封包" : "尚未載入 PCK 封包";
        }

        private static TreeNode CreateFeatureLazyNode() => new("載入資料夾…")
        {
            Tag = FeatureLazyNodeTag
        };

        private async void FeatureFolderTree_AfterExpand(object? sender, TreeViewEventArgs e)
        {
            if (e.Node.Tag is not FeatureFolder folder || e.Node.Nodes.Count != 1 ||
                !ReferenceEquals(e.Node.Nodes[0].Tag, FeatureLazyNodeTag))
                return;

            e.Node.Nodes[0].Text = "載入中…";
            e.Node.Nodes[0].Tag = FeatureLoadingNodeTag;

            int generation = _featurePackGeneration;
            List<PCKReaderFile> source = _featureAllFiles;
            CancellationToken token = _featurePackCancellation?.Token ?? CancellationToken.None;

            try
            {
                List<FeatureDirectory> children;
                if (source.Count >= FeatureBackgroundThreshold)
                {
                    await _featureBackgroundWorkGate.WaitAsync(token);
                    try
                    {
                        children = await Task.Run(() => BuildFeatureDirectories(folder, source, token), token);
                    }
                    finally
                    {
                        _featureBackgroundWorkGate.Release();
                    }
                }
                else
                {
                    children = BuildFeatureDirectories(folder, source, token);
                }

                if (IsDisposed || generation != _featurePackGeneration ||
                    _featureFolderTree == null || e.Node.TreeView != _featureFolderTree)
                    return;

                if (!e.Node.IsExpanded)
                {
                    e.Node.Nodes.Clear();
                    e.Node.Nodes.Add(CreateFeatureLazyNode());
                    return;
                }

                _featureFolderTree.BeginUpdate();
                e.Node.Nodes.Clear();
                foreach (FeatureDirectory child in children)
                {
                    var childNode = new TreeNode(child.Name)
                    {
                        Tag = child.Folder
                    };
                    if (child.HasChildren)
                        childNode.Nodes.Add(CreateFeatureLazyNode());
                    e.Node.Nodes.Add(childNode);
                }
                _featureFolderTree.EndUpdate();

            }
            catch (OperationCanceledException)
            {
                // A new PCK has replaced this index; the new tree is built separately.
            }
            catch (Exception ex)
            {
                Program.Log(ex);
                if (!IsDisposed && generation == _featurePackGeneration && e.Node.TreeView == _featureFolderTree)
                {
                    e.Node.Nodes.Clear();
                    e.Node.Nodes.Add(new TreeNode("載入失敗，重新展開重試") { Tag = FeatureLazyNodeTag });
                }
            }
        }


        private void FeatureFolderTree_AfterCollapse(object? sender, TreeViewEventArgs e)
        {
            if (_featureFolderTree == null || e.Node.Nodes.Count == 0 ||
                !e.Node.Nodes.Cast<TreeNode>().Any(node => node.Tag is FeatureFolder))
                return;

            if (IsFeatureTreeDescendant(_featureFolderTree.SelectedNode, e.Node))
                _featureFolderTree.SelectedNode = e.Node;

            // Drop collapsed child nodes and keep only a lightweight lazy-load marker.
            e.Node.Nodes.Clear();
            e.Node.Nodes.Add(CreateFeatureLazyNode());
        }

        private static bool IsFeatureTreeDescendant(TreeNode? node, TreeNode ancestor)
        {
            while (node?.Parent != null)
            {
                if (ReferenceEquals(node.Parent, ancestor))
                    return true;
                node = node.Parent;
            }
            return false;
        }

        private static List<FeatureDirectory> BuildFeatureDirectories(
            FeatureFolder parent,
            IReadOnlyList<PCKReaderFile> files,
            CancellationToken token)
        {
            if (parent.IsArchiveRoot)
            {
                var roots = new Dictionary<string, bool>(StringComparer.Ordinal);
                int processed = 0;
                foreach (PCKReaderFile file in files)
                {
                    if ((processed++ & 2047) == 0)
                        token.ThrowIfCancellationRequested();

                    (string root, string relative) = SplitFeaturePath(file.FilePath);
                    if (relative.Length == 0)
                        continue;

                    if (!roots.ContainsKey(root))
                        roots.Add(root, false);
                    if (relative.Contains('/'))
                        roots[root] = true;
                }

                return roots
                    .Select(pair => new FeatureDirectory(FeatureRootLabel(pair.Key),
                        new FeatureFolder(pair.Key, string.Empty), pair.Value))
                    .OrderBy(item => item.Folder.Root switch
                    {
                        "res://" => 0,
                        "user://" => 1,
                        _ => 2
                    })
                    .ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
                    .ThenBy(item => item.Name, StringComparer.Ordinal)
                    .ToList();
            }

            string prefix = parent.RelativePath.Length == 0
                ? string.Empty
                : parent.RelativePath + "/";
            var directories = new Dictionary<string, bool>(StringComparer.Ordinal);
            int index = 0;

            foreach (PCKReaderFile file in files)
            {
                if ((index++ & 2047) == 0)
                    token.ThrowIfCancellationRequested();

                (string root, string relative) = SplitFeaturePath(file.FilePath);
                if (!string.Equals(root, parent.Root, StringComparison.Ordinal) ||
                    !relative.StartsWith(prefix, StringComparison.Ordinal))
                    continue;

                string remainder = relative[prefix.Length..];
                int separator = remainder.IndexOf('/');
                if (separator <= 0)
                    continue;

                string name = remainder[..separator];
                bool hasNestedFolder = remainder.IndexOf('/', separator + 1) >= 0;
                if (directories.TryGetValue(name, out bool existing))
                    directories[name] = existing || hasNestedFolder;
                else
                    directories.Add(name, hasNestedFolder);
            }

            string relativeBase = parent.RelativePath;
            return directories
                .Select(pair => new FeatureDirectory(pair.Key,
                    new FeatureFolder(parent.Root,
                        relativeBase.Length == 0 ? pair.Key : relativeBase + "/" + pair.Key),
                    pair.Value))
                .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(item => item.Name, StringComparer.Ordinal)
                .ToList();
        }

        private static (string Root, string Relative) SplitFeaturePath(string path)
        {
            string normalized = path.Replace('\\', '/');
            if (normalized.StartsWith("res://", StringComparison.Ordinal))
                return ("res://", normalized[6..]);
            if (normalized.StartsWith("user://", StringComparison.Ordinal))
                return ("user://", normalized[7..]);
            return (FeatureOtherRoot, normalized.TrimStart('/'));
        }

        private static string FeatureRootLabel(string root) =>
            root == FeatureOtherRoot ? "其他路徑" : root;

        private void FeatureFolderTree_AfterSelect(object? sender, TreeViewEventArgs e)
        {
            if (e.Node.Tag is not FeatureFolder folder)
                return;

            _featureCurrentFolder = folder;
            if (_featureBreadcrumb != null)
                _featureBreadcrumb.Text = GetFeatureFolderDisplayPath(folder) + "  |  正在整理清單…";
            _ = ApplyFeatureFilterAsync();
        }

        private static string GetFeatureFolderDisplayPath(FeatureFolder folder)
        {
            if (folder.IsArchiveRoot)
                return "PCK 封包";

            string root = FeatureRootLabel(folder.Root);
            return folder.RelativePath.Length == 0
                ? root
                : root + "/" + folder.RelativePath;
        }

        private void FeatureFilterRequested(object? sender, EventArgs e) => _ = ApplyFeatureFilterAsync();

        private void FeatureClearFilter(object? sender, EventArgs e)
        {
            searchText.Text = string.Empty;
            _ = ApplyFeatureFilterAsync();
        }

        private void FeatureToggleMatchCase(object? sender, EventArgs e)
        {
            GUIConfig.Instance.MainFormMatchCaseFilter = !GUIConfig.Instance.MainFormMatchCaseFilter;
            GUIConfig.Instance.Save();
            UpdateMatchCaseFilterButton();
            _ = ApplyFeatureFilterAsync();
        }

        private void FeatureSearchText_KeyDown(object? sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
                return;
            e.Handled = true;
            e.SuppressKeyPress = true;
            _ = ApplyFeatureFilterAsync();
        }

        private static List<FeatureFilterClause> ParseFeatureFilter(string input, bool matchCase)
        {
            var clauses = new List<FeatureFilterClause>();
            // Wildcard patterns contain only escaped literals plus .* and .; the
            // non-backtracking engine keeps matching predictable on large PCK indexes.
            RegexOptions options = RegexOptions.NonBacktracking;
            if (!matchCase)
                options |= RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

            foreach (string rawPart in input.Split(';'))
            {
                string part = rawPart.Trim();
                if (part.Length == 0)
                    continue;

                bool exclude = part[0] == '!';
                if (exclude)
                    part = part[1..].Trim();
                if (part.Length == 0)
                    continue;

                string wildcardPattern = Utils.WildCardToRegular(part);
                clauses.Add(new FeatureFilterClause(exclude,
                    new Regex(wildcardPattern, options, TimeSpan.FromSeconds(1))));
            }

            return clauses;
        }

        private async Task ApplyFeatureFilterAsync()
        {
            if (!_featureUiInitialized || _featureFolderTree == null || IsDisposed)
                return;

            _featureFilterCancellation?.Cancel();
            var cancellation = new CancellationTokenSource();
            _featureFilterCancellation = cancellation;
            CancellationToken token = cancellation.Token;
            int generation = ++_featureFilterGeneration;

            List<PCKReaderFile> source = _featureAllFiles;
            FeatureFolder folder = _featureCurrentFolder;
            List<FeatureFilterClause> clauses;
            try
            {
                clauses = ParseFeatureFilter(searchText.Text, GUIConfig.Instance.MainFormMatchCaseFilter);
            }
            catch (ArgumentException ex)
            {
                Program.Log(ex);
                if (ReferenceEquals(_featureFilterCancellation, cancellation))
                    _featureFilterCancellation = null;
                cancellation.Dispose();
                return;
            }

            bool hasFilter = clauses.Count > 0;
            int sortColumn = virtualSortColumn;
            bool sortAscending = virtualSortAscending;
            string filterText = searchText.Text.Trim();

            List<PCKReaderFile> BuildResult()
            {
                var result = new List<PCKReaderFile>(Math.Min(source.Count, 4096));
                string prefix = folder.RelativePath.Length == 0
                    ? string.Empty
                    : folder.RelativePath + "/";
                int processed = 0;

                foreach (PCKReaderFile file in source)
                {
                    if ((processed++ & 2047) == 0)
                        token.ThrowIfCancellationRequested();

                    (string root, string relative) = SplitFeaturePath(file.FilePath);
                    string remainder;

                    if (folder.IsArchiveRoot)
                    {
                        remainder = relative;
                        if (!hasFilter && relative.Contains('/'))
                            continue;
                    }
                    else
                    {
                        if (!string.Equals(root, folder.Root, StringComparison.Ordinal) ||
                            !relative.StartsWith(prefix, StringComparison.Ordinal))
                            continue;

                        remainder = relative[prefix.Length..];
                        if (!hasFilter && remainder.Contains('/'))
                            continue;
                    }

                    if (hasFilter)
                    {
                        bool hasPositive = false;
                        bool positiveMatched = false;
                        bool excluded = false;
                        foreach (FeatureFilterClause clause in clauses)
                        {
                            if (clause.Exclude)
                            {
                                if (clause.Expression.IsMatch(file.FilePath))
                                {
                                    excluded = true;
                                    break;
                                }
                            }
                            else
                            {
                                hasPositive = true;
                                if (!positiveMatched && clause.Expression.IsMatch(file.FilePath))
                                    positiveMatched = true;
                            }
                        }

                        if (excluded || (hasPositive && !positiveMatched))
                            continue;
                    }

                    result.Add(file);
                }

                SortFeatureFiles(result, sortColumn, sortAscending);
                return result;
            }

            try
            {
                List<PCKReaderFile> result;
                if (source.Count >= FeatureBackgroundThreshold)
                {
                    await _featureBackgroundWorkGate.WaitAsync(token);
                    try
                    {
                        result = await Task.Run(BuildResult, token);
                    }
                    finally
                    {
                        _featureBackgroundWorkGate.Release();
                    }
                }
                else
                {
                    result = BuildResult();
                }

                if (IsDisposed || token.IsCancellationRequested || generation != _featureFilterGeneration)
                    return;

                visibleFiles = result;
                _featureDisplayedFolder = folder;
                _featureHasActiveFilter = hasFilter;
                ApplyVisibleFilesToGrid();
                extractFilteredToolStripMenuItem.Enabled = hasFilter;
                UpdateStatuStrip();

                if (_featureBreadcrumb != null)
                {
                    string folderName = GetFeatureFolderDisplayPath(folder);
                    _featureBreadcrumb.Text = hasFilter
                        ? $"{folderName}  |  篩選結果：{result.Count:N0} 個檔案（{filterText}）"
                        : $"{folderName}  |  {result.Count:N0} 個檔案";
                }
            }
            catch (OperationCanceledException)
            {
                // Keep the last complete list visible when a newer filter replaces this one.
            }
            catch (Exception ex)
            {
                Program.Log(ex);
                if (!IsDisposed && generation == _featureFilterGeneration)
                    Program.ShowMessage($"篩選檔案時發生錯誤。\r\n{ex.Message}", "篩選失敗", MessageType.Error);
            }
            finally
            {
                if (ReferenceEquals(_featureFilterCancellation, cancellation))
                    _featureFilterCancellation = null;
                cancellation.Dispose();
            }
        }

        private static void SortFeatureFiles(List<PCKReaderFile> files, int sortColumn, bool ascending)
        {
            if (sortColumn < 0 || files.Count < 2)
                return;

            Comparison<PCKReaderFile> comparison = sortColumn switch
            {
                0 => (left, right) => StringComparer.CurrentCulture.Compare(left.FilePath, right.FilePath),
                1 => (left, right) => left.Offset.CompareTo(right.Offset),
                2 => (left, right) => left.Size.CompareTo(right.Size),
                3 => (left, right) => left.IsEncrypted.CompareTo(right.IsEncrypted),
                4 => (left, right) => left.IsRemoval.CompareTo(right.IsRemoval),
                _ => (left, right) => 0
            };

            files.Sort(ascending ? comparison : (left, right) => comparison(right, left));
        }

        private void FeatureGrid_ColumnHeaderMouseClick(object? sender, DataGridViewCellMouseEventArgs e)
        {
            if (e.ColumnIndex < 0 || e.ColumnIndex >= dataGridView1.Columns.Count || _featureAllFiles.Count < 2)
                return;

            if (virtualSortColumn == e.ColumnIndex)
                virtualSortAscending = !virtualSortAscending;
            else
            {
                virtualSortColumn = e.ColumnIndex;
                virtualSortAscending = true;
            }

            _ = ApplyFeatureFilterAsync();
        }

        private void FeatureGrid_CellFormatting(object? sender, DataGridViewCellFormattingEventArgs e)
        {
            if (e.RowIndex < 0 || e.ColumnIndex < 0 ||
                dataGridView1.Columns[e.ColumnIndex].Name != "path" ||
                GetVisibleFileAtRow(e.RowIndex) is not PCKReaderFile file)
                return;

            e.Value = GetFeatureDisplayPath(file);
            e.FormattingApplied = true;
        }

        private string GetFeatureDisplayPath(PCKReaderFile file)
        {
            (string root, string relative) = SplitFeaturePath(file.FilePath);
            if (_featureDisplayedFolder.IsArchiveRoot)
                return root == FeatureOtherRoot ? relative : root + relative;

            string prefix = _featureDisplayedFolder.RelativePath.Length == 0
                ? string.Empty
                : _featureDisplayedFolder.RelativePath + "/";
            string remainder = string.Equals(root, _featureDisplayedFolder.Root, StringComparison.Ordinal) &&
                relative.StartsWith(prefix, StringComparison.Ordinal)
                ? relative[prefix.Length..]
                : file.FilePath;

            if (_featureHasActiveFilter)
                return remainder;

            int separator = remainder.LastIndexOf('/');
            return separator >= 0 ? remainder[(separator + 1)..] : remainder;
        }

        private void FeatureGrid_CellToolTipTextNeeded(object? sender, DataGridViewCellToolTipTextNeededEventArgs e)
        {
            if (e.RowIndex < 0 || e.ColumnIndex < 0 ||
                dataGridView1.Columns[e.ColumnIndex].Name != "path")
                return;

            if (GetVisibleFileAtRow(e.RowIndex) is PCKReaderFile file)
                e.ToolTipText = file.FilePath;
        }

        private void RestoreFeatureWindowBounds()
        {
            GUIConfig config = GUIConfig.Instance;
            StartPosition = FormStartPosition.Manual;
            int requestedWidth = config.MainFormWindowWidth > 0 ? config.MainFormWindowWidth : 900;
            int requestedHeight = config.MainFormWindowHeight > 0 ? config.MainFormWindowHeight : 620;
            bool hasSavedLocation = config.MainFormWindowX != int.MinValue &&
                config.MainFormWindowY != int.MinValue;

            var requested = new Rectangle(
                hasSavedLocation ? config.MainFormWindowX : 0,
                hasSavedLocation ? config.MainFormWindowY : 0,
                requestedWidth,
                requestedHeight);

            // Restore to the monitor that actually contains the saved window, including
            // monitors positioned left/above the primary display (negative coordinates).
            Screen? targetScreen = hasSavedLocation
                ? Screen.AllScreens.FirstOrDefault(screen =>
                    requested.Right > screen.WorkingArea.Left + 80 &&
                    requested.Left < screen.WorkingArea.Right - 80 &&
                    requested.Bottom > screen.WorkingArea.Top + 40 &&
                    requested.Top < screen.WorkingArea.Bottom - 40)
                : null;
            targetScreen ??= Screen.FromControl(this);
            Rectangle area = targetScreen.WorkingArea;

            int width = Math.Clamp(requestedWidth, Math.Min(760, area.Width), area.Width);
            int height = Math.Clamp(requestedHeight, Math.Min(500, area.Height), area.Height);
            int x = hasSavedLocation
                ? Math.Clamp(config.MainFormWindowX, area.Left, Math.Max(area.Left, area.Right - width))
                : area.Left + (area.Width - width) / 2;
            int y = hasSavedLocation
                ? Math.Clamp(config.MainFormWindowY, area.Top, Math.Max(area.Top, area.Bottom - height))
                : area.Top + (area.Height - height) / 2;
            Bounds = new Rectangle(x, y, width, height);
            WindowState = config.MainFormWindowMaximized ? FormWindowState.Maximized : FormWindowState.Normal;
        }

        private void FeatureSaveWindowBounds(object? sender, FormClosingEventArgs e)
        {
            _featureIsClosing = true;
            _featureReloadRequest++;
            _featurePackCancellation?.Cancel();
            _featureFilterCancellation?.Cancel();

            Rectangle bounds = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
            if (bounds.Width > 0 && bounds.Height > 0)
            {
                GUIConfig.Instance.MainFormWindowWidth = bounds.Width;
                GUIConfig.Instance.MainFormWindowHeight = bounds.Height;
                GUIConfig.Instance.MainFormWindowX = bounds.X;
                GUIConfig.Instance.MainFormWindowY = bounds.Y;
            }
            GUIConfig.Instance.MainFormWindowMaximized = WindowState == FormWindowState.Maximized;
            GUIConfig.Instance.Save();
        }
    }
}
