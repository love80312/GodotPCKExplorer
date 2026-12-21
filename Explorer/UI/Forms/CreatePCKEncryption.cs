using System.Security.Cryptography;

namespace GodotPCKExplorer.UI
{
    public partial class CreatePCKEncryption : Form
    {
        public CreatePCKEncryption()
        {
            InitializeComponent();

            tb_key.Text = GUIConfig.PackEncryptionKey;
            cb_encrypt_index.Checked = GUIConfig.Instance.PackEncryptIndex;
            cb_encrypt_files.Checked = GUIConfig.Instance.PackEncryptFiles;
        }

        private void btn_ok_Click(object? sender, EventArgs e)
        {
            if (!string.IsNullOrWhiteSpace(tb_key.Text) && !PCKUtils.HexStringValidate(tb_key.Text, 256 / 8))
            {
                Program.ShowMessage($"金鑰「{tb_key.Text}」無效！\n金鑰必須是有效的 AES-256 金鑰。", "無效的金鑰");
                return;
            }

            GUIConfig.PackEncryptionKey = tb_key.Text;
            GUIConfig.Instance.PackEncryptIndex = cb_encrypt_index.Checked;
            GUIConfig.Instance.PackEncryptFiles = cb_encrypt_files.Checked;
            GUIConfig.Instance.Save();

            Close();
        }

        private void button1_Click(object? sender, EventArgs e)
        {
            using var aes = Aes.Create();
            aes.GenerateKey();
            tb_key.Text = PCKUtils.ByteArrayToHexString(aes.Key);
        }
    }
}
