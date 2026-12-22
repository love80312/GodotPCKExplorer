using GodotPCKExplorer;
using PCKBruteforcer;
using System.Security.Cryptography;

namespace Tests;

[TestFixture, NonParallelizable]
public sealed class BruteforcerRegressionTests
{
    static readonly byte[] TestKey = Convert.FromHexString("7FDBF68B69B838194A6F1055395225BBA3F1C5689D08D71DCD620A7068F61CBA");

    static string CreateTestDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "GodotPCKExplorerRegression-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    static string CreateEncryptedIndexPCK(string root, PCKVersion version)
    {
        string sourcePath = Path.Combine(root, "indexed-data.bin");
        string pckPath = Path.Combine(root, "encrypted-index.pck");
        byte[] payload = RandomNumberGenerator.GetBytes(8193);
        File.WriteAllBytes(sourcePath, payload);

        var sourceFile = new PCKPackerRegularFile(sourcePath, root);
        sourceFile.UpdateFileInfo(version);

        bool packed = PCKPacker.PackFiles(
            pckPath,
            embed: false,
            files: new PCKPackerFile[] { sourceFile },
            godotVersion: version,
            alignment: 16,
            encKey: TestKey,
            encryptIndex: true);

        Assert.That(packed, Is.True, $"無法建立測試 PCK：{version}");
        return pckPath;
    }

    [OneTimeSetUp]
    public void InitializeCrypto()
    {
        if (!PCKActions.IsInited)
            PCKActions.Init();

        Assert.That(PCKActions.ValidateMbedTLS(), Is.True, "測試需要可正常載入的 mbedTLS AES 原生程式庫。");
    }

    [Test]
    public void ChangeVersion_RejectsPackFormatChangeWithoutTouchingOriginal()
    {
        string root = CreateTestDirectory();
        try
        {
            string sourcePath = Path.Combine(root, "source.bin");
            string pckPath = Path.Combine(root, "test.pck");
            File.WriteAllBytes(sourcePath, RandomNumberGenerator.GetBytes(4096));

            var originalVersion = new PCKVersion(2, 4, 2, 0);
            var sourceFile = new PCKPackerRegularFile(sourcePath, root);
            sourceFile.UpdateFileInfo(originalVersion);

            Assert.That(PCKPacker.PackFiles(pckPath, false, new PCKPackerFile[] { sourceFile }, originalVersion), Is.True);
            byte[] before = File.ReadAllBytes(pckPath);

            Assert.That(PCKActions.ChangeVersion(pckPath, "3.4.5.0"), Is.False);
            Assert.That(File.ReadAllBytes(pckPath), Is.EqualTo(before), "拒絕跨 Pack 格式修改時，原始 PCK 必須逐位元組保持不變。");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Test]
    public void ChangeVersion_UpdatesMetadataOnlyWithinSamePackFormat()
    {
        string root = CreateTestDirectory();
        try
        {
            string sourcePath = Path.Combine(root, "source.bin");
            string pckPath = Path.Combine(root, "test.pck");
            File.WriteAllBytes(sourcePath, RandomNumberGenerator.GetBytes(4096));

            var originalVersion = new PCKVersion(2, 4, 2, 0);
            var targetVersion = new PCKVersion(2, 4, 4, 3);
            var sourceFile = new PCKPackerRegularFile(sourcePath, root);
            sourceFile.UpdateFileInfo(originalVersion);

            Assert.That(PCKPacker.PackFiles(pckPath, false, new PCKPackerFile[] { sourceFile }, originalVersion), Is.True);
            byte[] before = File.ReadAllBytes(pckPath);

            Assert.That(PCKActions.ChangeVersion(pckPath, targetVersion.ToString()), Is.True);
            byte[] after = File.ReadAllBytes(pckPath);
            Assert.That(after.Length, Is.EqualTo(before.Length));
            Assert.That(after.Take(4), Is.EqualTo(before.Take(4)));
            Assert.That(after.Skip(20), Is.EqualTo(before.Skip(20)), "版本修改不得變更 PCK 標頭以外的內容。");

            using var reader = new PCKReader();
            Assert.That(reader.OpenFile(pckPath, logFileNamesProgress: false), Is.True);
            Assert.That(reader.PCK_Version, Is.EqualTo(targetVersion));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Test]
    public void ChangeVersion_RejectsEncryptedIndexWithoutTouchingOriginal()
    {
        string root = CreateTestDirectory();
        try
        {
            string pckPath = CreateEncryptedIndexPCK(root, new PCKVersion(2, 4, 2, 0));
            byte[] before = File.ReadAllBytes(pckPath);

            Assert.That(PCKActions.ChangeVersion(pckPath, "2.4.3.0"), Is.False);
            Assert.That(File.ReadAllBytes(pckPath), Is.EqualTo(before), "拒絕修改加密 PCK 時，原始檔案必須保持不變。");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [TestCase(2, 4, 2, 0)]
    [TestCase(2, 4, 4, 0)]
    [TestCase(3, 4, 5, 0)]
    public void Bruteforcer_FindsEncryptedIndexKeyUsingReadOnlySourceStream(int pack, int major, int minor, int revision)
    {
        string root = CreateTestDirectory();
        try
        {
            var version = new PCKVersion(pack, major, minor, revision);
            string pckPath = CreateEncryptedIndexPCK(root, version);
            string exePath = Path.Combine(root, "game.exe");
            const int keyOffset = 8;
            byte[] executable = RandomNumberGenerator.GetBytes(64);
            TestKey.CopyTo(executable, keyOffset);
            File.WriteAllBytes(exePath, executable);

            Bruteforcer.ResultData found = new();
            var bruteforcer = new Bruteforcer(
                setOutputText_cb: _ => { },
                log_cb: _ => { },
                logException_cb: _ => { },
                foundAlert_cb: result => found = result);

            using var cancellation = new CancellationTokenSource();
            // inMemory=true intentionally exercises the encrypted-index fallback path.
            bruteforcer.Start(exePath, pckPath, 0, keyOffset + 1, 1, inMemory: true, ct: cancellation);

            Assert.That(found.found, Is.True, $"應能在 Pack {pack} / Godot {major}.{minor}.{revision} 的加密索引中找到正確金鑰。");
            Assert.That(found.key, Is.EqualTo(PCKUtils.ByteArrayToHexString(TestKey)));
            Assert.That(found.address, Is.EqualTo(keyOffset));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
