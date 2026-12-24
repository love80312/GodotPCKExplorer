namespace GodotPCKExplorer.UI
{
    public partial class ChangePCKVersion : Form
    {
        string FilePath = "";

        public ChangePCKVersion()
        {
            InitializeComponent();
        }

        public void ShowAndOpenFile(string filePath, Form? owner = null)
        {
            if (File.Exists(filePath))
            {
                PCKVersion originalVersion;
                bool openSucceeded = false;
                using (var pck = new PCKReader())
                {
                    Program.DoTaskWithProgressBar(token =>
                    {
                        openSucceeded = pck.OpenFile(
                            filePath,
                            logFileNamesProgress: false,
                            readOnlyHeaderGodot4: true,
                            cancellationToken: token);
                    }, owner);

                    if (!openSucceeded)
                        return;

                    originalVersion = pck.PCK_Version;
                }

                FilePath = filePath;
                l_path.Text = $"檔案路徑：\n{Utils.GetShortPath(filePath, 50)}";
                l_version.Text = $"原始版本：\n{originalVersion}";
                pckVersionSelector1.SetVersion(originalVersion);
                pckVersionSelector1.PackVersionSelectionEnabled = false;
                if (owner != null)
                    ShowDialog(owner);
                else
                    ShowDialog();
                return;
            }
            else
            {
                Program.ShowMessage($"指定的檔案不存在！ '{filePath}'", "錯誤", MessageType.Error);
                return;
            }
        }

        private void btn_ok_Click(object? sender, EventArgs e)
        {
            var ver = pckVersionSelector1.GetVersion();
            if (!ver.IsValid())
                return;

            bool changeSucceeded = false;
            Program.DoTaskWithProgressBar(token =>
            {
                changeSucceeded = PCKActions.ChangeVersion(FilePath, $"{ver}", cancellationToken: token);
            }, this);

            if (changeSucceeded)
                Close();
        }
    }
}
