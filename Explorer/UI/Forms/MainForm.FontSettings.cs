using System;
using System.Drawing;
using System.Windows.Forms;

namespace GodotPCKExplorer.UI
{
    public partial class ExplorerMainForm
    {
        private Font? _featureUiFont;
        private Font? _featureMatchCaseStrikeoutFont;
        private Font? _featureHexFont;
        private string _featureFilterHelpText = string.Empty;
        private bool _featureFontSettingsInitialized;

        private void InitializeFeatureFontSettings()
        {
            if (_featureFontSettingsInitialized)
                return;
            _featureFontSettingsInitialized = true;

            var chooseFontItem = new ToolStripMenuItem("介面字型與大小...")
            {
                ToolTipText = "調整目錄樹、檔案清單、提示文字及預覽字體。"
            };
            chooseFontItem.Click += FeatureChooseUiFont_Click;

            var resetFontItem = new ToolStripMenuItem("重設介面字型")
            {
                ToolTipText = "恢復預設字型與大小。"
            };
            resetFontItem.Click += (_, _) =>
            {
                GUIConfig.Instance.MainFormUiFontName = "Microsoft JhengHei UI";
                GUIConfig.Instance.MainFormUiFontSize = 12F;
                GUIConfig.Instance.MainFormUiFontStyle = (int)FontStyle.Regular;
                GUIConfig.Instance.Save();
                ApplyFeatureUiFontFromConfig();
            };

            integrationToolStripMenuItem.DropDownItems.Insert(0, new ToolStripSeparator());
            integrationToolStripMenuItem.DropDownItems.Insert(0, resetFontItem);
            integrationToolStripMenuItem.DropDownItems.Insert(0, chooseFontItem);

            _featureFilterHelpText = searchText.ToolTipText ?? string.Empty;
            searchText.ToolTipText = string.Empty;
            toolTip1.OwnerDraw = true;
            toolTip1.InitialDelay = 350;
            toolTip1.ReshowDelay = 100;
            toolTip1.AutoPopDelay = 15000;
            toolTip1.Popup += FeatureFilterToolTip_Popup;
            toolTip1.Draw += FeatureFilterToolTip_Draw;
            toolTip1.SetToolTip(searchText.Control, _featureFilterHelpText);

            ApplyFeatureUiFontFromConfig();
            Disposed += (_, _) =>
            {
                _featureHexFont?.Dispose();
                _featureHexFont = null;
                _featureMatchCaseStrikeoutFont?.Dispose();
                _featureMatchCaseStrikeoutFont = null;
                _featureUiFont?.Dispose();
                _featureUiFont = null;
            };
        }

        private void FeatureChooseUiFont_Click(object? sender, EventArgs e)
        {
            using var dialog = new FontDialog
            {
                Font = _featureUiFont ?? Font,
                MinSize = 9,
                MaxSize = 24,
                ShowColor = false,
                ShowEffects = false
            };

            if (dialog.ShowDialog(this) != DialogResult.OK)
                return;

            GUIConfig.Instance.MainFormUiFontName = dialog.Font.FontFamily.Name;
            GUIConfig.Instance.MainFormUiFontSize = dialog.Font.SizeInPoints;
            GUIConfig.Instance.MainFormUiFontStyle = (int)dialog.Font.Style;
            GUIConfig.Instance.Save();
            ApplyFeatureUiFontFromConfig();
        }

        private void ApplyFeatureUiFontFromConfig()
        {
            GUIConfig config = GUIConfig.Instance;
            string familyName = string.IsNullOrWhiteSpace(config.MainFormUiFontName)
                ? "Microsoft JhengHei UI"
                : config.MainFormUiFontName;
            float size = float.IsFinite(config.MainFormUiFontSize)
                ? Math.Clamp(config.MainFormUiFontSize, 9F, 24F)
                : 12F;
            const FontStyle validStyles = FontStyle.Bold | FontStyle.Italic | FontStyle.Underline | FontStyle.Strikeout;
            FontStyle style = (FontStyle)(config.MainFormUiFontStyle & (int)validStyles);

            Font newFont;
            try
            {
                using var family = new FontFamily(familyName);
                newFont = new Font(family, size, style, GraphicsUnit.Point);
            }
            catch (Exception ex) when (ex is ArgumentException or System.IO.FileNotFoundException)
            {
                Font fallbackFont = SystemFonts.MessageBoxFont ?? SystemFonts.DefaultFont;
                string fallbackFamily = fallbackFont.FontFamily.Name;
                Program.Log($"無法載入字型「{familyName}」，改用系統預設字型「{fallbackFamily}」。\r\n{ex.Message}");
                newFont = new Font(fallbackFamily, size, style, GraphicsUnit.Point);
                config.MainFormUiFontName = fallbackFamily;
                config.Save();
            }

            Font? oldFont = _featureUiFont;
            Font? oldStrikeout = _featureMatchCaseStrikeoutFont;
            Font? oldHexFont = _featureHexFont;

            _featureUiFont = newFont;
            _featureMatchCaseStrikeoutFont = new Font(newFont, newFont.Style | FontStyle.Strikeout);
            // Keep the hexadecimal columns aligned even when the user chooses a proportional UI font.
            try
            {
                _featureHexFont = new Font("Consolas", size, FontStyle.Regular, GraphicsUnit.Point);
            }
            catch (ArgumentException)
            {
                _featureHexFont = new Font(FontFamily.GenericMonospace, size, FontStyle.Regular, GraphicsUnit.Point);
            }

            ApplyFeatureFontToControlTree(this, newFont);
            if (_enhancedHexPreview != null)
                _enhancedHexPreview.Font = _featureHexFont;
            if (_enhancedTextPreview != null)
                _enhancedTextPreview.Font = newFont;

            if (_featureFolderTree != null)
                _featureFolderTree.ItemHeight = Math.Max(28, newFont.Height + 8);
            if (_featureBreadcrumb != null)
                _featureBreadcrumb.Height = Math.Max(30, newFont.Height + 12);

            dataGridView1.DefaultCellStyle.Font = newFont;
            dataGridView1.ColumnHeadersDefaultCellStyle.Font = newFont;
            dataGridView1.RowHeadersDefaultCellStyle.Font = newFont;
            dataGridView1.RowTemplate.DefaultCellStyle.Font = newFont;
            dataGridView1.RowTemplate.Height = Math.Max(30, newFont.Height + 10);
            dataGridView1.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.EnableResizing;
            dataGridView1.ColumnHeadersHeight = Math.Max(34, newFont.Height + 15);
            foreach (DataGridViewColumn column in dataGridView1.Columns)
            {
                column.DefaultCellStyle.Font = newFont;
                column.HeaderCell.Style.Font = newFont;
            }

            searchText.Font = newFont;
            searchText.Control.Font = newFont;
            UpdateFeatureMatchCaseButtonState();
            toolTip1.SetToolTip(searchText.Control, _featureFilterHelpText);
            dataGridView1.Invalidate(true);
            _featureFolderTree?.Invalidate();

            if (!ReferenceEquals(oldHexFont, _featureHexFont)) oldHexFont?.Dispose();
            if (!ReferenceEquals(oldStrikeout, _featureMatchCaseStrikeoutFont)) oldStrikeout?.Dispose();
            if (!ReferenceEquals(oldFont, _featureUiFont)) oldFont?.Dispose();
        }

        private static void ApplyFeatureFontToControlTree(Control control, Font font)
        {
            control.Font = font;

            if (control is DataGridView grid)
            {
                grid.DefaultCellStyle.Font = font;
                grid.ColumnHeadersDefaultCellStyle.Font = font;
                grid.RowHeadersDefaultCellStyle.Font = font;
            }

            if (control is TreeView tree)
                tree.ItemHeight = Math.Max(28, font.Height + 8);

            if (control is ToolStrip strip)
                ApplyFeatureFontToToolStripItems(strip.Items, font);

            foreach (Control child in control.Controls)
                ApplyFeatureFontToControlTree(child, font);
        }

        private static void ApplyFeatureFontToToolStripItems(ToolStripItemCollection items, Font font)
        {
            foreach (ToolStripItem item in items)
            {
                item.Font = font;
                if (item is ToolStripDropDownItem dropDown && dropDown.DropDownItems.Count > 0)
                    ApplyFeatureFontToToolStripItems(dropDown.DropDownItems, font);
            }
        }

        private void FeatureFilterToolTip_Popup(object? sender, PopupEventArgs e)
        {
            if (_featureUiFont == null)
                return;

            string text = toolTip1.GetToolTip(e.AssociatedControl) ?? string.Empty;
            Size measured = TextRenderer.MeasureText(
                text,
                _featureUiFont,
                new Size(760, 0),
                TextFormatFlags.WordBreak | TextFormatFlags.ExpandTabs | TextFormatFlags.NoPrefix);
            e.ToolTipSize = new Size(
                Math.Min(780, Math.Max(320, measured.Width + 20)),
                Math.Max(70, measured.Height + 18));
        }

        private void FeatureFilterToolTip_Draw(object? sender, DrawToolTipEventArgs e)
        {
            e.DrawBackground();
            e.DrawBorder();

            Font drawFont = _featureUiFont ?? Font;
            Rectangle textBounds = Rectangle.Inflate(e.Bounds, -9, -7);
            TextRenderer.DrawText(
                e.Graphics,
                e.ToolTipText,
                drawFont,
                textBounds,
                SystemColors.InfoText,
                TextFormatFlags.WordBreak | TextFormatFlags.ExpandTabs | TextFormatFlags.NoPrefix);
        }
    }
}
