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
        private readonly record struct FeaturePathParts(string Path, string Root, int RelativeStart);

        private static readonly object FeatureLazyNodeTag = new();
        private static readonly object FeatureLoadingNodeTag = new();

        private const int FeatureBackgroundThreshold = 4096;

        private bool _featureUiInitialized;
        private bool _featureIsClosing;
        private bool _featureSuppressPackEvents;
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
        private SplitContainer? _featureContentSplit;
        private TreeView? _featureFolderTree;
        private Label? _featureBreadcrumb;

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);

            if (_featureUiInitialized)
                return;

            _featureUiInitialized = true;
            InitializeFeatureBrowser();
            InitializeFeatureGdreSelection();
            InitializeFeatureFontSettings();
            RestoreFeatureWindowBounds();

            TextChanged += FeaturePackTitleChanged;
            tssl_version_and_stats.TextChanged += FeaturePackStatusChanged;

            // Route all primary UI entry points through the PE-section-aware opener.
            openFileToolStripMenuItem.Click -= openFileToolStripMenuItem_Click;
            openFileToolStripMenuItem.Click += FeatureOpenFileDialog_Click;
            if (Delegate.CreateDelegate(typeof(EventHandler), this, "ExplorerMainForm_Shown",
                    ignoreCase: false, throwOnBindFailure: false) is EventHandler legacyShownHandler)
            {
                Shown -= legacyShownHandler;
            }
            Shown += FeatureApplyLayoutAfterShown;
            Shown += FeatureExplorerMainForm_Shown;
            closeFileToolStripMenuItem.Click += FeatureReleaseExternalReaderAfterClose;
            recentToolStripMenuItem.DropDownOpening += FeatureRefreshRecentMenu;

            // The designer registered Form1_FormClosing before this partial class loads.
            // Cancel background scans and save settings before CloseFile releases the PCK reader.
            FormClosing -= Form1_FormClosing;
            FormClosing += FeatureSaveWindowBounds;
            FormClosing += Form1_FormClosing;

            ReloadFeatureBrowserForCurrentPack();
        }

        private void InitializeFeatureBrowser()
        {
            Control? host = DetachEnhancedPreviewPanel();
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
                Scrollable = true,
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

            _featureContentSplit = new SplitContainer
            {
                Name = "featureContentSplit",
                Dock = DockStyle.Fill,
                Orientation = Orientation.Horizontal,
                BorderStyle = BorderStyle.FixedSingle,
                SplitterWidth = 5,
                FixedPanel = FixedPanel.Panel2,
                TabStop = false
            };

            dataGridView1.Dock = DockStyle.Fill;
            dataGridView1.ColumnHeadersVisible = true;
            dataGridView1.RowHeadersVisible = true;
            dataGridView1.RowHeadersWidth = 42;
            dataGridView1.RowHeadersWidthSizeMode = DataGridViewRowHeadersWidthSizeMode.DisableResizing;
            dataGridView1.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
            dataGridView1.ColumnHeadersHeight = Math.Max(dataGridView1.ColumnHeadersHeight, 42);
            dataGridView1.ColumnHeadersDefaultCellStyle.WrapMode = DataGridViewTriState.False;
            dataGridView1.RowTemplate.Height = Math.Max(dataGridView1.RowTemplate.Height, 28);
            dataGridView1.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;
            dataGridView1.ScrollBars = ScrollBars.Both;
            EnsureFeatureExtensionColumn();
            dataGridView1.CellValueNeeded -= FeatureGrid_ExtensionCellValueNeeded;
            dataGridView1.CellValueNeeded += FeatureGrid_ExtensionCellValueNeeded;
            ConfigureFeatureGridColumnWidths();
            dataGridView1.CellFormatting += FeatureGrid_CellFormatting;
            dataGridView1.CellToolTipTextNeeded += FeatureGrid_CellToolTipTextNeeded;
            dataGridView1.RowPostPaint += FeatureGrid_RowPostPaint;
            foreach (DataGridViewColumn column in dataGridView1.Columns)
                column.SortMode = DataGridViewColumnSortMode.Programmatic;

            _featureBrowseSplit.Panel1.Controls.Add(_featureFolderTree);
            _featureBrowseSplit.Panel2.Controls.Add(_featureContentSplit);
            _featureContentSplit.Panel1.Controls.Add(dataGridView1);
            if (_enhancedPreviewTabs != null)
                _featureContentSplit.Panel2.Controls.Add(_enhancedPreviewTabs);
            else
                _featureContentSplit.Panel2.Controls.Add(new Label
                {
                    Dock = DockStyle.Fill,
                    Text = "預覽面板初始化失敗。",
                    TextAlign = ContentAlignment.MiddleCenter
                });

            // The previous summary label and the new breadcrumb both displayed an
            // "尚未載入 PCK" message. Keep the old label object for legacy helper methods,
            // but remove it from the visible hierarchy so only one path/status row remains.
            if (_enhancedPackSummary != null)
            {
                host.Controls.Remove(_enhancedPackSummary);
                _enhancedPackSummary.Visible = false;
            }

            host.Controls.Add(_featureBrowseSplit);
            host.Controls.Add(_featureBreadcrumb);
            host.Controls.SetChildIndex(_featureBreadcrumb, 0);
            host.Controls.SetChildIndex(_featureBrowseSplit, 1);

            // Do not set SplitterDistance here: at OnLoad the docked host can still have
            // its temporary 150px design-time width. Set final dimensions in Shown instead.

            // Replace the original single-pattern filter handlers with the extended wildcard
            // grammar. The parser still treats all user input as escaped wildcard text.
            toolStripMenuItem_filterButton.Click -= toolStripMenuItem_filter_Click;
            toolStripMenuItem_filterButton.Click += FeatureFilterRequested;
            if (Delegate.CreateDelegate(typeof(EventHandler), this, "toolStripMenuItem_clearFilter_Click",
                    ignoreCase: false, throwOnBindFailure: false) is EventHandler legacyClearFilterHandler)
            {
                toolStripMenuItem_clearFilter.Click -= legacyClearFilterHandler;
            }
            toolStripMenuItem_clearFilter.Click += FeatureClearFilter;
            tsmi_match_case_filter.Click -= tsmi_match_case_filter_Click;
            tsmi_match_case_filter.CheckOnClick = true;
            tsmi_match_case_filter.Click += FeatureToggleMatchCase;
            UpdateFeatureMatchCaseButtonState();
            searchText.KeyDown -= searchText_KeyDown;
            searchText.KeyDown += FeatureSearchText_KeyDown;
            searchText.CueBanner = "篩選：player、*.png、*.png;!backup";
            searchText.ToolTipText =
                "範例：player（找路徑含 player）、*.png（只顯示 PNG）、*.png;!backup（顯示 PNG 並排除 backup）。完整說明請開啟「說明」→「篩選使用說明」。";

            var filterHelpItem = new ToolStripMenuItem("篩選使用說明...")
            {
                ToolTipText = "查看篩選輸入範例，以及如何包含或排除檔案。"
            };
            filterHelpItem.Click += (_, _) => ShowFeatureFilterHelpDialog();
            helpToolStripMenuItem.DropDownItems.Add(new ToolStripSeparator());
            helpToolStripMenuItem.DropDownItems.Add(filterHelpItem);

            // Use the DataGridView's native header-click event. The explicit virtual-row
            // reset below invalidates cached cell values after the backing list is replaced.
            dataGridView1.ColumnHeaderMouseClick -= dataGridView1_ColumnHeaderMouseClick;
            dataGridView1.ColumnHeaderMouseClick -= FeatureGrid_ColumnHeaderMouseClick;
            dataGridView1.ColumnHeaderMouseClick += FeatureGrid_ColumnHeaderMouseClick;
            UpdateFeatureSortGlyphs();

            var previewToggleItem = new ToolStripMenuItem("顯示預覽面板")
            {
                CheckOnClick = true,
                Checked = true,
                ToolTipText = "顯示或隱藏下方的預覽、Hex、項目資訊與 PCK 資訊面板。"
            };
            previewToggleItem.CheckedChanged += (_, _) =>
            {
                if (_featureContentSplit != null && !_featureContentSplit.IsDisposed)
                    _featureContentSplit.Panel2Collapsed = !previewToggleItem.Checked;
            };
            integrationToolStripMenuItem.DropDownItems.Insert(0, new ToolStripSeparator());
            integrationToolStripMenuItem.DropDownItems.Insert(0, previewToggleItem);

            var extractContextItem = new ToolStripMenuItem("解壓選取項目...");
            extractContextItem.Click += (_, _) => extractFileToolStripMenuItem_Click(this, EventArgs.Empty);
            cms_table_row.Items.Insert(0, new ToolStripSeparator());
            cms_table_row.Items.Insert(0, extractContextItem);

            ReplaceLegacyDragDropHandlers();
        }
        private Control? DetachEnhancedPreviewPanel()
        {
            if (_enhancedMainSplit == null)
                return null;

            SplitContainer oldSplit = _enhancedMainSplit;
            Control? host = oldSplit.Parent;

            // Keep the existing preview tabs and their selection-change handler alive.
            // Only reparent the controls; disposing the old split must not dispose its children.
            oldSplit.Panel1.Controls.Remove(dataGridView1);
            if (_enhancedPreviewTabs != null)
                oldSplit.Panel2.Controls.Remove(_enhancedPreviewTabs);
            if (host != null)
                host.Controls.Remove(oldSplit);
            oldSplit.Dispose();
            _enhancedMainSplit = null;

            if (_enhancedPackSummary != null)
            {
                host?.Controls.Remove(_enhancedPackSummary);
                _enhancedPackSummary.Visible = false;
            }

            return host;
        }

        private void ReplaceLegacyDragDropHandlers()
        {
            RemoveLegacyDragDropHandlersRecursively(this);
            // WinForms drag events do not bubble from child controls to the Form.
            // Register on every visible control so dropping on the tree, grid, preview,
            // toolbar area, or empty form content reaches the same path opener.
            AttachFeatureDragDropHandlersRecursively(this);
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
                extension.Equals(".dll", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".bin", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".apk", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".aab", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".sparsepck", StringComparison.OrdinalIgnoreCase);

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
                    "APK／AAB 拖放解析暫緩。請使用「檔案 → 開啟檔案」測試既有 Android Sparse Bundle 讀取流程。",
                    "APK／AAB 拖放暫緩",
                    MessageType.Info);
                return;
            }

            Program.Log($"收到檔案拖放：{files[0]}");
            OpenFeaturePath(files[0]);
        }

        private void ConfigureFeatureGridColumnWidths()
        {
            if (dataGridView1.IsDisposed || dataGridView1.Columns.Count == 0)
                return;

            Font headerFont = dataGridView1.ColumnHeadersDefaultCellStyle.Font ?? dataGridView1.Font;

            static int MeasureWidth(string headerText, Font font, int minimum)
            {
                Size measured = TextRenderer.MeasureText(
                    headerText,
                    font,
                    new Size(4000, 200),
                    TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
                // Never cap the measured width: user-selected fonts and Windows DPI
                // scaling must not clip the header. Leave room for the sort glyph,
                // cell padding and DPI rounding.
                return Math.Max(minimum, checked(measured.Width + 48));
            }

            if (dataGridView1.Columns["path"] is DataGridViewColumn pathColumn)
            {
                pathColumn.HeaderText = "名稱／相對路徑";
                pathColumn.AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
                pathColumn.MinimumWidth = MeasureWidth(pathColumn.HeaderText, headerFont, 210);
                pathColumn.FillWeight = 100F;
                pathColumn.Resizable = DataGridViewTriState.True;
                pathColumn.HeaderCell.Style.WrapMode = DataGridViewTriState.False;
                pathColumn.HeaderCell.Style.Padding = new Padding(6, 0, 6, 0);
            }

            SetMeasuredColumn("offset", headerFont, 96);
            SetMeasuredColumn("size", headerFont, 70);
            SetMeasuredColumn("encrypted", headerFont, 84);
            SetMeasuredColumn("removal", headerFont, 98);
            SetMeasuredColumn("extension", headerFont, 84);

            int rowNumberWidth = MeasureWidth("000", headerFont, 46);
            dataGridView1.RowHeadersWidth = rowNumberWidth;
            dataGridView1.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
            dataGridView1.ColumnHeadersHeight = Math.Max(42, headerFont.Height + 20);

            void SetMeasuredColumn(string name, Font font, int minimum)
            {
                if (dataGridView1.Columns[name] is not DataGridViewColumn column)
                    return;

                int width = MeasureWidth(column.HeaderText, font, minimum);
                column.AutoSizeMode = DataGridViewAutoSizeColumnMode.None;
                column.MinimumWidth = width;
                column.Width = width;
                column.Resizable = DataGridViewTriState.True;
                column.HeaderCell.Style.WrapMode = DataGridViewTriState.False;
                column.HeaderCell.Style.Padding = new Padding(6, 0, 6, 0);
            }
        }

        private void EnsureFeatureExtensionColumn()
        {
            if (dataGridView1.Columns.Contains("extension"))
                return;

            dataGridView1.Columns.Add(new DataGridViewTextBoxColumn
            {
                Name = "extension",
                HeaderText = "副檔名",
                ReadOnly = true,
                SortMode = DataGridViewColumnSortMode.Programmatic,
                AutoSizeMode = DataGridViewAutoSizeColumnMode.None,
                MinimumWidth = 84,
                Width = 84
            });
        }

        private void FeatureGrid_ExtensionCellValueNeeded(object? sender, DataGridViewCellValueEventArgs e)
        {
            if (e.RowIndex < 0 || e.ColumnIndex < 0 ||
                dataGridView1.Columns[e.ColumnIndex].Name != "extension" ||
                GetVisibleFileAtRow(e.RowIndex) is not PCKReaderFile file)
                return;

            e.Value = Path.GetExtension(file.FilePath);
        }

        private void FeaturePackTitleChanged(object? sender, EventArgs e)
        {
            if (_featureSuppressPackEvents)
                return;

            if (string.Equals(Text, FormBaseTitle, StringComparison.Ordinal))
                ReleaseFeatureExternalPckReader();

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
            if (_featureIsClosing || _featureSuppressPackEvents || !_featureReloadPending ||
                (tssl_version_and_stats.Text?.StartsWith("正在載入", StringComparison.Ordinal) ?? false))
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
                        (tssl_version_and_stats.Text?.StartsWith("正在載入", StringComparison.Ordinal) ?? false))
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
            UpdateFeatureSortGlyphs();
            if (!string.IsNullOrEmpty(searchText.Text))
                searchText.Text = string.Empty;

            if (_featureFolderTree != null)
            {
                TreeNode root = new("PCK 封包")
                {
                    Tag = _featureCurrentFolder
                };

                _featureFolderTree.BeginUpdate();
                try
                {
                    _featureFolderTree.Nodes.Clear();
                    _featureFolderTree.Nodes.Add(root);
                    // AfterExpand requires exactly one lazy marker. A second marker makes
                    // the handler return immediately and leaves the directory tree empty.
                    if (pckReader.IsOpened && _featureAllFiles.Count > 0)
                    {
                        root.Nodes.Add(CreateFeatureLazyNode());
                    }
                    else
                    {
                        string emptyLabel = pckReader.IsOpened
                            ? "封包沒有可列出的檔案"
                            : "載入封包後顯示目錄";
                        root.Nodes.Add(new TreeNode(emptyLabel) { Tag = FeatureLoadingNodeTag });
                    }

                    _featureFolderTree.SelectedNode = root;
                }
                finally
                {
                    _featureFolderTree.EndUpdate();
                }

                if (pckReader.IsOpened && _featureAllFiles.Count > 0)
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
            TreeNode? node = e.Node;
            if (node == null || node.Tag is not FeatureFolder folder || node.Nodes.Count != 1 ||
                !ReferenceEquals(node.Nodes[0].Tag, FeatureLazyNodeTag))
                return;

            node.Nodes[0].Text = "載入中…";
            node.Nodes[0].Tag = FeatureLoadingNodeTag;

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
                    _featureFolderTree == null || node.TreeView != _featureFolderTree)
                    return;

                if (!node.IsExpanded)
                {
                    node.Nodes.Clear();
                    node.Nodes.Add(CreateFeatureLazyNode());
                    return;
                }

                _featureFolderTree.BeginUpdate();
                try
                {
                    node.Nodes.Clear();
                    foreach (FeatureDirectory child in children)
                    {
                        var childNode = new TreeNode(child.Name)
                        {
                            Tag = child.Folder
                        };
                        if (child.HasChildren)
                            childNode.Nodes.Add(CreateFeatureLazyNode());
                        node.Nodes.Add(childNode);
                    }
                }
                finally
                {
                    _featureFolderTree.EndUpdate();
                }

            }
            catch (OperationCanceledException)
            {
                // A new PCK has replaced this index; the new tree is built separately.
            }
            catch (Exception ex)
            {
                Program.Log(ex);
                if (!IsDisposed && generation == _featurePackGeneration && node.TreeView == _featureFolderTree)
                {
                    node.Nodes.Clear();
                    node.Nodes.Add(new TreeNode("載入失敗，重新展開重試") { Tag = FeatureLazyNodeTag });
                }
            }
        }


        private void FeatureFolderTree_AfterCollapse(object? sender, TreeViewEventArgs e)
        {
            TreeNode? node = e.Node;
            if (_featureFolderTree == null || node == null || node.Nodes.Count == 0 ||
                !node.Nodes.Cast<TreeNode>().Any(child => child.Tag is FeatureFolder))
                return;

            if (IsFeatureTreeDescendant(_featureFolderTree.SelectedNode, node))
                _featureFolderTree.SelectedNode = node;

            // Drop collapsed child nodes and keep only a lightweight lazy-load marker.
            node.Nodes.Clear();
            node.Nodes.Add(CreateFeatureLazyNode());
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

                    FeaturePathParts parts = GetFeaturePathParts(file.FilePath);
                    ReadOnlySpan<char> relative = parts.Path.AsSpan(parts.RelativeStart);
                    if (relative.Length == 0)
                        continue;

                    if (!roots.ContainsKey(parts.Root))
                        roots.Add(parts.Root, false);
                    if (relative.IndexOf('/') >= 0)
                        roots[parts.Root] = true;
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

                FeaturePathParts parts = GetFeaturePathParts(file.FilePath);
                ReadOnlySpan<char> relative = parts.Path.AsSpan(parts.RelativeStart);
                if (!string.Equals(parts.Root, parent.Root, StringComparison.Ordinal) ||
                    !relative.StartsWith(prefix.AsSpan(), StringComparison.Ordinal))
                    continue;

                ReadOnlySpan<char> remainder = relative[prefix.Length..];
                int separator = remainder.IndexOf('/');
                if (separator <= 0)
                    continue;

                string name = remainder[..separator].ToString();
                bool hasNestedFolder = remainder[(separator + 1)..].IndexOf('/') >= 0;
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

        private static FeaturePathParts GetFeaturePathParts(string path)
        {
            // Most PCK paths are already normalized with forward slashes. Avoid allocating
            // a replacement string for every file while scanning large indexes.
            string normalized = path.IndexOf('\\') >= 0 ? path.Replace('\\', '/') : path;
            if (normalized.StartsWith("res://", StringComparison.Ordinal))
                return new FeaturePathParts(normalized, "res://", 6);
            if (normalized.StartsWith("user://", StringComparison.Ordinal))
                return new FeaturePathParts(normalized, "user://", 7);

            // Godot PCK packers normally store project paths without the res:// prefix.
            return new FeaturePathParts(normalized, "res://", 0);
        }

        private static string FeatureRootLabel(string root) => root;

        private void FeatureFolderTree_AfterSelect(object? sender, TreeViewEventArgs e)
        {
            TreeNode? node = e.Node;
            if (node == null || node.Tag is not FeatureFolder folder)
                return;

            // Keep the selected folder visible after the lazy tree is rebuilt or scrolled.
            node.EnsureVisible();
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
            GUIConfig.Instance.MainFormMatchCaseFilter = tsmi_match_case_filter.Checked;
            GUIConfig.Instance.Save();
            UpdateFeatureMatchCaseButtonState();
            _ = ApplyFeatureFilterAsync();
        }

        private void UpdateFeatureMatchCaseButtonState()
        {
            bool matchCase = GUIConfig.Instance.MainFormMatchCaseFilter;
            tsmi_match_case_filter.Checked = matchCase;
            tsmi_match_case_filter.ToolTipText = matchCase
                ? "目前：區分大小寫。按一下切換為不區分大小寫。"
                : "目前：不區分大小寫。按一下切換為區分大小寫。";
            tsmi_match_case_filter.AccessibleName = matchCase ? "區分大小寫" : "不區分大小寫";
            if (_featureUiFont != null)
                tsmi_match_case_filter.Font = matchCase ? _featureUiFont : (_featureMatchCaseStrikeoutFont ?? _featureUiFont);
            else
                UpdateMatchCaseFilterButton();
        }

        private void FeatureSearchText_KeyDown(object? sender, KeyEventArgs e)
        {
            if (e.KeyCode != Keys.Enter)
                return;
            e.Handled = true;
            e.SuppressKeyPress = true;
            _ = ApplyFeatureFilterAsync();
        }

        private void ShowFeatureFilterHelpDialog()
        {
            const string helpText =
                "篩選比對的是 PCK 項目的完整路徑，不只是清單上顯示的檔名。以下範例可直接輸入篩選欄。\r\n\r\n" +
                "一、直接找文字\r\n" +
                "輸入：player\r\n" +
                "結果：顯示完整路徑中任何位置含有 player 的項目。\r\n\r\n" +
                "二、指定副檔名\r\n" +
                "輸入：*.png\r\n" +
                "結果：只顯示路徑以 .png 結尾的檔案。\r\n" +
                "* 代表任意長度的文字；? 代表任意一個字元。\r\n\r\n" +
                "三、一次找多種類型\r\n" +
                "輸入：*.png;*.wav\r\n" +
                "結果：顯示 PNG 或 WAV；符合其中一種就會顯示。\r\n" +
                "多個條件只能用英文分號 ; 分隔，請不要使用 |。\r\n\r\n" +
                "四、排除不想看的項目\r\n" +
                "輸入：!backup\r\n" +
                "結果：隱藏完整路徑中含有 backup 的項目。\r\n" +
                "輸入：!*.import\r\n" +
                "結果：隱藏路徑以 .import 結尾的項目。\r\n" +
                "在條件最前面加 !，代表隱藏符合該條件的項目。\r\n\r\n" +
                "五、同時使用顯示與排除條件\r\n" +
                "輸入：*.png;!backup\r\n" +
                "結果：只顯示 PNG，並隱藏路徑中含有 backup 的項目。\r\n" +
                "排除條件優先；只要符合任一排除條件，就會被隱藏。\r\n\r\n" +
                "六、!.png 與 !*.png 的差別\r\n" +
                "!.png：路徑任何位置含有 .png 就隱藏，也會隱藏 .png.import。\r\n" +
                "!*.png：只有路徑以 .png 結尾才隱藏。\r\n" +
                "若只想排除 PNG 和 WAV 副檔名，請輸入：!*.png;!*.wav\r\n\r\n" +
                "其他注意事項\r\n" +
                "空格不會分隔條件；例如 player enemy 會搜尋包含這段空格文字的路徑。\r\n" +
                "目前不支援「同時包含 A 和 B」的條件，也不支援逗號或一般正規表示式。\r\n" +
                "是否區分大小寫由工具列的「區分大小寫」選項決定。\r\n" +
                "清空輸入欄或使用「清除篩選」，即可恢復顯示全部項目。";

            using var dialog = new Form
            {
                Text = "篩選使用說明",
                StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.Sizable,
                MinimizeBox = false,
                MinimumSize = new Size(560, 420),
                Size = new Size(700, 560),
                ShowInTaskbar = false
            };

            var layout = new TableLayoutPanel
            {
                Dock = DockStyle.Fill,
                ColumnCount = 1,
                RowCount = 2,
                Padding = new Padding(8)
            };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
            layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 48F));

            var content = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                WordWrap = true,
                ScrollBars = ScrollBars.Vertical,
                Dock = DockStyle.Fill,
                BorderStyle = BorderStyle.FixedSingle,
                Text = helpText,
                Font = _featureUiFont ?? Font,
                BackColor = SystemColors.Window,
                ForeColor = SystemColors.WindowText
            };
            var buttonPanel = new FlowLayoutPanel
            {
                Dock = DockStyle.Fill,
                FlowDirection = FlowDirection.RightToLeft,
                WrapContents = false,
                Padding = new Padding(0, 6, 0, 0)
            };
            var closeButton = new Button
            {
                Text = "關閉",
                DialogResult = DialogResult.OK,
                AutoSize = true,
                MinimumSize = new Size(88, 30)
            };
            buttonPanel.Controls.Add(closeButton);
            layout.Controls.Add(content, 0, 0);
            layout.Controls.Add(buttonPanel, 0, 1);

            dialog.Controls.Add(layout);
            dialog.AcceptButton = closeButton;
            dialog.ShowDialog(this);
        }

        private static List<FeatureFilterClause> ParseFeatureFilter(string input, bool matchCase)
        {
            var clauses = new List<FeatureFilterClause>();
            // A semicolon separates conditions. Positive conditions are alternatives;
            // any matching exclusion hides the file. User input is escaped wildcard text,
            // never a regular expression.
            RegexOptions options = RegexOptions.NonBacktracking;
            if (!matchCase)
                options |= RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

            foreach (string rawPart in input.Split(';', StringSplitOptions.RemoveEmptyEntries))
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
                if (!IsDisposed)
                    Program.ShowMessage($"篩選條件無法解析。\r\n{ex.Message}", "篩選條件錯誤", MessageType.Warning);
                if (ReferenceEquals(_featureFilterCancellation, cancellation))
                    _featureFilterCancellation = null;
                cancellation.Dispose();
                return;
            }

            bool hasFilter = clauses.Count > 0;
            int sortColumn = virtualSortColumn;
            bool sortAscending = virtualSortAscending;
            string filterText = searchText.Text.Trim();

            try
            {
                List<PCKReaderFile> result;
                // The unfiltered archive root is already the stable full-file snapshot.
                // Reuse that exact list instead of allocating and filling a second list
                // after every PCK open; this matters for large packs on memory-constrained PCs.
                if (folder.IsArchiveRoot && !hasFilter && sortColumn < 0)
                {
                    token.ThrowIfCancellationRequested();
                    result = source;
                }
                else if (source.Count >= FeatureBackgroundThreshold)
                {
                    await _featureBackgroundWorkGate.WaitAsync(token);
                    try
                    {
                        result = await Task.Run(
                            () => BuildFeatureFilteredFiles(source, folder, clauses, hasFilter,
                                sortColumn, sortAscending, token),
                            token);
                    }
                    finally
                    {
                        _featureBackgroundWorkGate.Release();
                    }
                }
                else
                {
                    result = BuildFeatureFilteredFiles(source, folder, clauses, hasFilter,
                        sortColumn, sortAscending, token);
                }

                if (IsDisposed || token.IsCancellationRequested || generation != _featureFilterGeneration)
                    return;

                visibleFiles = result;
                _featureDisplayedFolder = folder;
                UpdateFeatureSortGlyphs();
                _featureHasActiveFilter = hasFilter;
                RefreshFeatureGridRows();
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

        private static List<PCKReaderFile> BuildFeatureFilteredFiles(
            IReadOnlyList<PCKReaderFile> source,
            FeatureFolder folder,
            IReadOnlyList<FeatureFilterClause> clauses,
            bool hasFilter,
            int sortColumn,
            bool sortAscending,
            CancellationToken token)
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

                FeaturePathParts parts = GetFeaturePathParts(file.FilePath);
                ReadOnlySpan<char> relative = parts.Path.AsSpan(parts.RelativeStart);
                if (!folder.IsArchiveRoot)
                {
                    if (!string.Equals(parts.Root, folder.Root, StringComparison.Ordinal) ||
                        !relative.StartsWith(prefix.AsSpan(), StringComparison.Ordinal))
                        continue;

                    ReadOnlySpan<char> remainder = relative[prefix.Length..];
                    if (!hasFilter && remainder.IndexOf('/') >= 0)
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
                5 => (left, right) => CompareFeatureExtensions(left.FilePath, right.FilePath),
                _ => (left, right) => 0
            };

            files.Sort(ascending ? comparison : (left, right) => comparison(right, left));
        }

        private static int CompareFeatureExtensions(string leftPath, string rightPath)
        {
            ReadOnlySpan<char> leftExtension = GetFeatureExtensionSpan(leftPath);
            ReadOnlySpan<char> rightExtension = GetFeatureExtensionSpan(rightPath);
            int comparison = leftExtension.CompareTo(rightExtension, StringComparison.OrdinalIgnoreCase);
            if (comparison != 0)
                return comparison;

            // Keep files with the same extension grouped, and make their order stable
            // without allocating a new extension string for every sort comparison.
            comparison = StringComparer.CurrentCultureIgnoreCase.Compare(leftPath, rightPath);
            return comparison != 0
                ? comparison
                : StringComparer.Ordinal.Compare(leftPath, rightPath);
        }

        private static ReadOnlySpan<char> GetFeatureExtensionSpan(string path)
        {
            ReadOnlySpan<char> value = path.AsSpan();
            int separator = Math.Max(value.LastIndexOf('/'), value.LastIndexOf('\\'));
            int dot = value.LastIndexOf('.');

            // Match Path.GetExtension semantics while handling both slash styles used
            // by Godot virtual paths. A trailing dot does not produce an extension.
            return dot > separator && dot < value.Length - 1
                ? value[dot..]
                : ReadOnlySpan<char>.Empty;
        }

        private void FeatureGrid_ColumnHeaderMouseClick(object? sender, DataGridViewCellMouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left)
                return;
            FeatureSortByColumn(e.ColumnIndex);
        }

        private void FeatureSortByColumn(int columnIndex)
        {
            if (columnIndex < 0 || columnIndex >= dataGridView1.Columns.Count || visibleFiles.Count < 2)
                return;

            string columnName = dataGridView1.Columns[columnIndex].Name;
            if (columnName is not ("path" or "offset" or "size" or "encrypted" or "removal" or "extension"))
                return;

            if (virtualSortColumn == columnIndex)
                virtualSortAscending = !virtualSortAscending;
            else
            {
                virtualSortColumn = columnIndex;
                virtualSortAscending = true;
            }

            UpdateFeatureSortGlyphs();
            if (_featureBreadcrumb != null)
            {
                string direction = virtualSortAscending ? "升冪" : "降冪";
                _featureBreadcrumb.Text = $"正在依「{dataGridView1.Columns[columnIndex].HeaderText}」{direction}排序…";
            }
            _ = SortFeatureVisibleFilesAsync();
        }

        private async Task SortFeatureVisibleFilesAsync()
        {
            if (IsDisposed || visibleFiles.Count < 2)
                return;

            _featureFilterCancellation?.Cancel();
            var cancellation = new CancellationTokenSource();
            _featureFilterCancellation = cancellation;
            CancellationToken token = cancellation.Token;
            int generation = ++_featureFilterGeneration;
            List<PCKReaderFile> source = visibleFiles;
            bool sourceIsArchiveSnapshot = ReferenceEquals(source, _featureAllFiles);
            int sortColumn = virtualSortColumn;
            bool sortAscending = virtualSortAscending;

            List<PCKReaderFile> target;
            try
            {
                if (source.Count >= FeatureBackgroundThreshold)
                {
                    // Wait before allocating. Both the reference-list copy and sort run
                    // off the UI thread, and the grid keeps reading the old stable list.
                    await _featureBackgroundWorkGate.WaitAsync(token);
                    try
                    {
                        target = await Task.Run(() =>
                        {
                            token.ThrowIfCancellationRequested();
                            var copy = new List<PCKReaderFile>(source);
                            SortFeatureFiles(copy, sortColumn, sortAscending);
                            token.ThrowIfCancellationRequested();
                            return copy;
                        }, token);
                    }
                    finally
                    {
                        _featureBackgroundWorkGate.Release();
                    }
                }
                else
                {
                    token.ThrowIfCancellationRequested();
                    // Small filtered/folder lists are sorted in place on the UI thread,
                    // matching the original low-allocation path. Only clone the master
                    // archive snapshot, which is also used by lazy folder scans.
                    target = sourceIsArchiveSnapshot ? new List<PCKReaderFile>(source) : source;
                    SortFeatureFiles(target, sortColumn, sortAscending);
                }

                if (IsDisposed || token.IsCancellationRequested || generation != _featureFilterGeneration ||
                    !ReferenceEquals(visibleFiles, source))
                    return;

                visibleFiles = target;
                RefreshFeatureGridRows();
                UpdateFeatureSortGlyphs();
                UpdateStatuStrip();
                if (_featureBreadcrumb != null)
                {
                    string folderName = GetFeatureFolderDisplayPath(_featureDisplayedFolder);
                    string direction = sortAscending ? "升冪" : "降冪";
                    string heading = dataGridView1.Columns[sortColumn].HeaderText;
                    _featureBreadcrumb.Text = $"{folderName}  |  依「{heading}」{direction}排序，共 {visibleFiles.Count:N0} 個檔案";
                }
            }
            catch (OperationCanceledException)
            {
                // A newer filter, folder selection, or sort request superseded this operation.
            }
            catch (Exception ex)
            {
                Program.Log(ex);
                if (!IsDisposed && generation == _featureFilterGeneration)
                    Program.ShowMessage($"排序檔案清單時發生錯誤。\r\n{ex.Message}", "排序失敗", MessageType.Error);
            }
            finally
            {
                if (ReferenceEquals(_featureFilterCancellation, cancellation))
                    _featureFilterCancellation = null;
                cancellation.Dispose();
            }
        }

        private void RefreshFeatureGridRows()
        {
            int rowCount = visibleFiles.Count;
            dataGridView1.SuspendLayout();
            try
            {
                dataGridView1.ClearSelection();
                dataGridView1.CurrentCell = null;

                // In VirtualMode, RowCount can remain unchanged after replacing the
                // backing list. Resetting the virtual row index forces CellValueNeeded
                // to retrieve the newly sorted records instead of showing stale cells.
                dataGridView1.RowCount = 0;
                if (rowCount > 0)
                    dataGridView1.RowCount = rowCount;
                dataGridView1.Invalidate(true);
            }
            finally
            {
                dataGridView1.ResumeLayout();
            }
        }

        private void UpdateFeatureSortGlyphs()
        {
            foreach (DataGridViewColumn column in dataGridView1.Columns)
            {
                column.SortMode = DataGridViewColumnSortMode.Programmatic;
                column.HeaderCell.ToolTipText = "點擊欄位標題排序；再次點擊可切換升冪／降冪。";
                column.HeaderCell.SortGlyphDirection = column.Index == virtualSortColumn
                    ? (virtualSortAscending ? SortOrder.Ascending : SortOrder.Descending)
                    : SortOrder.None;
            }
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
            FeaturePathParts parts = GetFeaturePathParts(file.FilePath);
            ReadOnlySpan<char> relative = parts.Path.AsSpan(parts.RelativeStart);
            if (_featureDisplayedFolder.IsArchiveRoot)
                return parts.Root + relative.ToString();

            string prefix = _featureDisplayedFolder.RelativePath.Length == 0
                ? string.Empty
                : _featureDisplayedFolder.RelativePath + "/";
            ReadOnlySpan<char> remainder = string.Equals(parts.Root, _featureDisplayedFolder.Root, StringComparison.Ordinal) &&
                relative.StartsWith(prefix.AsSpan(), StringComparison.Ordinal)
                ? relative[prefix.Length..]
                : file.FilePath.AsSpan();

            if (_featureHasActiveFilter)
                return remainder.ToString();

            int separator = remainder.LastIndexOf('/');
            return (separator >= 0 ? remainder[(separator + 1)..] : remainder).ToString();
        }

        private void FeatureGrid_CellToolTipTextNeeded(object? sender, DataGridViewCellToolTipTextNeededEventArgs e)
        {
            if (e.RowIndex < 0 || e.ColumnIndex < 0 ||
                dataGridView1.Columns[e.ColumnIndex].Name != "path")
                return;

            if (GetVisibleFileAtRow(e.RowIndex) is PCKReaderFile file)
                e.ToolTipText = file.FilePath;
        }

        private void FeatureGrid_RowPostPaint(object? sender, DataGridViewRowPostPaintEventArgs e)
        {
            if (!dataGridView1.RowHeadersVisible || e.RowIndex < 0)
                return;

            Rectangle headerBounds = dataGridView1.GetCellDisplayRectangle(-1, e.RowIndex, false);
            if (headerBounds.Width <= 0 || headerBounds.Height <= 0)
                return;

            string rowNumber = (e.RowIndex + 1).ToString(System.Globalization.CultureInfo.CurrentCulture);
            TextRenderer.DrawText(
                e.Graphics,
                rowNumber,
                dataGridView1.RowHeadersDefaultCellStyle.Font ?? dataGridView1.Font,
                headerBounds,
                dataGridView1.RowHeadersDefaultCellStyle.ForeColor.IsEmpty
                    ? dataGridView1.ForeColor
                    : dataGridView1.RowHeadersDefaultCellStyle.ForeColor,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        private void FeatureApplyLayoutAfterShown(object? sender, EventArgs e)
        {
            if (_featureBrowseSplit == null || _featureBrowseSplit.IsDisposed)
                return;

            int width = _featureBrowseSplit.ClientSize.Width;
            int splitter = _featureBrowseSplit.SplitterWidth;
            if (width < 2)
                return;

            int leftMinimum = Math.Min(170, Math.Max(125, width / 6));
            int rightMinimum = Math.Min(560, Math.Max(460, width - leftMinimum - splitter));
            if (leftMinimum + rightMinimum + splitter > width)
            {
                leftMinimum = Math.Max(80, width / 3);
                rightMinimum = Math.Max(80, width - leftMinimum - splitter);
            }

            try
            {
                // SplitterDistance defaults to 50px. Move it into a valid range before
                // raising Panel1MinSize; otherwise WinForms can reject the minima and
                // leave a nearly invisible left pane.
                int initialDistance = Math.Clamp(width / 3, 25, Math.Max(25, width - splitter - 25));
                _featureBrowseSplit.SplitterDistance = initialDistance;
                _featureBrowseSplit.Panel1MinSize = leftMinimum;
                _featureBrowseSplit.Panel2MinSize = rightMinimum;
                int maxLeft = width - rightMinimum - splitter;
                if (maxLeft >= leftMinimum)
                    _featureBrowseSplit.SplitterDistance = Math.Clamp(190, leftMinimum, maxLeft);
            }
            catch (ArgumentOutOfRangeException ex)
            {
                // Small restored windows must still show both panels; relax the minima once.
                Program.Log(ex);
                try
                {
                    _featureBrowseSplit.Panel1MinSize = 25;
                    _featureBrowseSplit.Panel2MinSize = 25;
                    _featureBrowseSplit.SplitterDistance = Math.Clamp(width / 3, 25, Math.Max(25, width - splitter - 25));
                }
                catch (ArgumentOutOfRangeException retryException)
                {
                    Program.Log(retryException);
                }
            }

            ConfigureFeatureContentSplit();
            ConfigureFeatureGridColumnWidths();
            dataGridView1.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
            dataGridView1.ColumnHeadersVisible = true;
            dataGridView1.RowHeadersVisible = true;
            dataGridView1.Invalidate();
        }

        private void ConfigureFeatureContentSplit()
        {
            SplitContainer? split = _featureContentSplit;
            if (split == null || split.IsDisposed)
                return;

            int height = split.ClientSize.Height;
            int splitter = split.SplitterWidth;
            if (height <= splitter + 2)
                return;

            int minimumList = 160;
            int minimumPreview = 110;
            int available = height - splitter;
            try
            {
                if (available >= minimumList + minimumPreview)
                {
                    int initialDistance = Math.Clamp((int)(available * 0.66), 25, available - 25);
                    split.SplitterDistance = initialDistance;
                    split.Panel1MinSize = minimumList;
                    split.Panel2MinSize = minimumPreview;
                    int maxList = available - minimumPreview;
                    if (maxList >= minimumList)
                        split.SplitterDistance = Math.Clamp(initialDistance, minimumList, maxList);
                }
                else
                {
                    split.Panel1MinSize = 25;
                    split.Panel2MinSize = 25;
                    split.SplitterDistance = Math.Clamp(available * 2 / 3, 25, Math.Max(25, available - 25));
                }
            }
            catch (ArgumentOutOfRangeException ex)
            {
                Program.Log(ex);
                try
                {
                    split.Panel1MinSize = 25;
                    split.Panel2MinSize = 25;
                    split.SplitterDistance = Math.Clamp(available / 2, 25, Math.Max(25, available - 25));
                }
                catch (ArgumentOutOfRangeException retryException)
                {
                    Program.Log(retryException);
                }
            }
        }

        private void RestoreFeatureWindowBounds()
        {
            GUIConfig config = GUIConfig.Instance;
            StartPosition = FormStartPosition.Manual;
            int requestedWidth = Math.Max(config.MainFormWindowWidth > 0 ? config.MainFormWindowWidth : 1040, 980);
            int requestedHeight = Math.Max(config.MainFormWindowHeight > 0 ? config.MainFormWindowHeight : 700, 640);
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

            int width = Math.Clamp(requestedWidth, Math.Min(980, area.Width), area.Width);
            int height = Math.Clamp(requestedHeight, Math.Min(600, area.Height), area.Height);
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
            ReleaseFeatureExternalPckReader();

            _featureReloadPending = false;
            _featureReloadRequest++;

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
