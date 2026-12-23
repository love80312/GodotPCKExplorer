using System.Security.Cryptography;
using System.Text;
using GodotPCKExplorer;
using NUnit.Framework;

namespace Tests;

/// <summary>
/// Regression coverage for the Godot 4.0-4.4 PCK Format 2 layout and AES-256-CFB.
/// These tests use small temporary PCK files; no external game PCK is required.
/// </summary>
[TestFixture, NonParallelizable]
public sealed class PCKFormat2EncryptionTests
{
    static readonly byte[] EncryptionKey = Enumerable.Range(0, 32)
        .Select(index => (byte)(index * 7 + 3))
        .ToArray();

    static readonly byte[] WrongEncryptionKey = Enumerable.Range(0, 32)
        .Select(index => (byte)(index * 11 + 9))
        .ToArray();

    static readonly byte[] Payload = Encoding.UTF8.GetBytes(
        "Godot 4.0-4.4 PCK Format 2 AES-256-CFB compatibility regression payload. " +
        "This deliberately crosses AES block boundaries.");

    static IEnumerable<TestCaseData> Format2EncryptionCases()
    {
        (int Major, int Minor, int Revision)[] versions =
        [
            (4, 0, 0),
            (4, 2, 0),
            (4, 4, 0),
        ];

        foreach ((int major, int minor, int revision) in versions)
        {
            foreach (bool encryptIndex in new[] { false, true })
            {
                foreach (bool encryptFile in new[] { false, true })
                {
                    string name = $"Godot{major}_{minor}_Format2_Index{(encryptIndex ? "Encrypted" : "Plain")}_File{(encryptFile ? "Encrypted" : "Plain")}";

                    yield return new TestCaseData(
                        major,
                        minor,
                        revision,
                        encryptIndex,
                        encryptFile)
                        .SetName(name);
                }
            }
        }
    }

    [Test]
    public void MbedTLS_AES256CFB_MatchesNistCfb128KnownAnswerVector()
    {
        // NIST SP 800-38A, AES-256-CFB128 test vector.
        // This is independent of PCKPacker and PCKReader, so matching it
        // validates the native AES primitive and the managed interop wrapper.
        byte[] key = Convert.FromHexString(
            "603deb1015ca71be2b73aef0857d7781" +
            "1f352c073b6108d72d9810a30914dff4");

        byte[] initialIv = Convert.FromHexString(
            "000102030405060708090a0b0c0d0e0f");

        byte[] plaintext = Convert.FromHexString(
            "6bc1bee22e409f96e93d7e117393172a" +
            "ae2d8a571e03ac9c9eb76fac45af8e51" +
            "30c81c46a35ce411e5fbc1191a0a52ef" +
            "f69f2445df4f9b17ad2b417be66c3710");

        byte[] expectedCiphertext = Convert.FromHexString(
            "dc7e84bfda79164b7ecd8486985d3860" +
            "39ffed143b28b1c832113c6331e5407b" +
            "df10132415e54b92a13ed0a8267ae2f9" +
            "75a385741ab9cef82031623d55b1e471");

        PCKActions.Init();

        try
        {
            Assert.That(
                PCKActions.IsMbedTLSLibLoaded,
                Is.True,
                "測試前必須成功載入專案的原生 AES 程式庫。");

            byte[] actualCiphertext = new byte[plaintext.Length];
            byte[] encryptIv = initialIv.ToArray();

            using (var encryptor = new mbedTLS())
            {
                encryptor.set_key(key);

                Assert.That(
                    encryptor.encrypt_cfb(
                        encryptIv,
                        plaintext,
                        actualCiphertext,
                        out long encryptedSize),
                    Is.True);

                Assert.That(
                    encryptedSize,
                    Is.EqualTo(expectedCiphertext.Length));
            }

            Assert.That(
                actualCiphertext,
                Is.EqualTo(expectedCiphertext),
                "AES-256-CFB128 加密結果必須符合獨立 NIST 測試向量。");

            byte[] actualPlaintext = new byte[expectedCiphertext.Length];
            byte[] decryptIv = initialIv.ToArray();

            using (var decryptor = new mbedTLS())
            {
                decryptor.set_key(key);

                Assert.That(
                    decryptor.decrypt_cfb(
                        decryptIv,
                        expectedCiphertext,
                        actualPlaintext),
                    Is.True);
            }

            Assert.That(
                actualPlaintext,
                Is.EqualTo(plaintext),
                "AES-256-CFB128 解密結果必須符合獨立 NIST 測試向量。");
        }
        finally
        {
            PCKActions.Cleanup();
        }
    }

    [TestCaseSource(nameof(Format2EncryptionCases))]
    public void PCKReader_DecryptsAndExtractsGodotFormat2(
        int engineMajor,
        int engineMinor,
        int engineRevision,
        bool encryptIndex,
        bool encryptFile)
    {
        string root = CreateTemporaryDirectory();
        string sourceDirectory = Path.Combine(root, "source");
        string pckPath = Path.Combine(root, "format2-encrypted.pck");
        string extractionDirectory = Path.Combine(root, "extracted");

        var version = new PCKVersion(
            (int)PCKUtils.PACK_VERSION.Godot_4,
            engineMajor,
            engineMinor,
            engineRevision);

        try
        {
            PCKActions.Init();

            Assert.That(
                PCKActions.IsMbedTLSLibLoaded,
                Is.True,
                "測試前必須成功載入專案的原生 AES 程式庫。");

            List<PCKPackerRegularFile> files = CreateSourceFiles(
                sourceDirectory,
                version,
                encryptFile);

            Assert.That(
                PCKPacker.PackFiles(
                    outPck: pckPath,
                    embed: false,
                    files: files,
                    godotVersion: version,
                    alignment: 16,
                    encKey: EncryptionKey,
                    encryptIndex: encryptIndex),
                Is.True,
                "PCKPacker 必須成功產生 Godot 4 Format 2 測試封裝。");

            using var reader = new PCKReader();

            Assert.That(
                reader.OpenFile(
                    pckPath,
                    show_NotPCKError: false,
                    logFileNamesProgress: false,
                    getEncryptionKey: () => new PCKReaderEncryptionKeyResult
                    {
                        KeyBytes = EncryptionKey
                    }),
                Is.True,
                "PCKReader 必須能讀取 Format 2 索引。");

            Assert.That(reader.PCK_Version, Is.EqualTo(version));
            Assert.That(reader.PCK_IsSparseBundle, Is.False);

            Assert.That(
                reader.PCK_Flags,
                Is.EqualTo(
                    encryptIndex
                        ? (int)PCKUtils.PCK_FLAG.DIR_ENCRYPTED
                        : 0));

            Assert.That(reader.IsEncryptedIndex, Is.EqualTo(encryptIndex));
            Assert.That(reader.IsEncryptedFiles, Is.EqualTo(encryptFile));
            Assert.That(reader.Files, Has.Count.EqualTo(1));

            PCKReaderFile entry = reader.Files.Values.Single();

            // Godot 4.0-4.3 stores the res:// prefix in PCK paths.
            // Godot 4.4 removed this prefix from exported PCK paths.
            string expectedFilePath = engineMinor >= 4
                ? "sample.bin"
                : "res://sample.bin";

            Assert.That(
                entry.FilePath,
                Is.EqualTo(expectedFilePath),
                "PCK 內的路徑必須符合對應 Godot 版本的格式。");

            Assert.That(entry.Size, Is.EqualTo(Payload.Length));
            Assert.That(entry.IsEncrypted, Is.EqualTo(encryptFile));

            Assert.That(
                entry.Offset,
                Is.GreaterThanOrEqualTo(reader.PCK_FileBase));

            Assert.That(
                entry.Offset + entry.ActualSize,
                Is.LessThanOrEqualTo(reader.PCK_EndPosition));

            Assert.That(
                entry.ExtractFile(
                    extractionDirectory,
                    out string extractedPath,
                    out bool skippedExisted,
                    overwriteExisting: true,
                    encKey: encryptFile ? EncryptionKey : null,
                    checkMD5: true),
                Is.True,
                "Format 2 檔案擷取及 PCK 索引 MD5 驗證必須成功。");

            Assert.That(skippedExisted, Is.False);

            Assert.That(
                File.ReadAllBytes(extractedPath),
                Is.EqualTo(Payload));

            Assert.That(
                PCKUtils.GetFileMD5(extractedPath),
                Is.EqualTo(MD5.HashData(Payload)));
        }
        finally
        {
            PCKActions.Cleanup();
            DeleteTemporaryDirectory(root);
        }
    }

    [Test]
    public void PCKReader_RejectsWrongKeyForEncryptedFormat2Directory()
    {
        string root = CreateTemporaryDirectory();
        string sourceDirectory = Path.Combine(root, "source");
        string pckPath = Path.Combine(root, "format2-wrong-index-key.pck");

        var version = new PCKVersion(
            (int)PCKUtils.PACK_VERSION.Godot_4,
            4,
            4,
            0);

        try
        {
            PCKActions.Init();

            List<PCKPackerRegularFile> files = CreateSourceFiles(
                sourceDirectory,
                version,
                encryptFile: false);

            Assert.That(
                PCKPacker.PackFiles(
                    outPck: pckPath,
                    embed: false,
                    files: files,
                    godotVersion: version,
                    alignment: 16,
                    encKey: EncryptionKey,
                    encryptIndex: true),
                Is.True);

            using var reader = new PCKReader();

            Assert.That(
                reader.OpenFile(
                    pckPath,
                    show_NotPCKError: false,
                    logFileNamesProgress: false,
                    getEncryptionKey: () => new PCKReaderEncryptionKeyResult
                    {
                        KeyBytes = WrongEncryptionKey
                    }),
                Is.False,
                "錯誤金鑰不得成功解密 Format 2 的加密索引。");
        }
        finally
        {
            PCKActions.Cleanup();
            DeleteTemporaryDirectory(root);
        }
    }

    [Test]
    public void PCKReader_RejectsWrongKeyForEncryptedFormat2File()
    {
        string root = CreateTemporaryDirectory();
        string sourceDirectory = Path.Combine(root, "source");
        string pckPath = Path.Combine(root, "format2-wrong-file-key.pck");

        var version = new PCKVersion(
            (int)PCKUtils.PACK_VERSION.Godot_4,
            4,
            4,
            0);

        try
        {
            PCKActions.Init();

            List<PCKPackerRegularFile> files = CreateSourceFiles(
                sourceDirectory,
                version,
                encryptFile: true);

            Assert.That(
                PCKPacker.PackFiles(
                    outPck: pckPath,
                    embed: false,
                    files: files,
                    godotVersion: version,
                    alignment: 16,
                    encKey: EncryptionKey,
                    encryptIndex: false),
                Is.True);

            using var reader = new PCKReader();

            Assert.That(
                reader.OpenFile(
                    pckPath,
                    show_NotPCKError: false,
                    logFileNamesProgress: false),
                Is.True);

            PCKReaderFile entry = reader.Files.Values.Single();

            Assert.That(
                entry.ExtractFile(
                    Path.Combine(root, "wrong-key-output"),
                    out _,
                    out _,
                    overwriteExisting: true,
                    encKey: WrongEncryptionKey,
                    checkMD5: true),
                Is.False,
                "錯誤金鑰解密出的內容不得通過 MD5 驗證。");
        }
        finally
        {
            PCKActions.Cleanup();
            DeleteTemporaryDirectory(root);
        }
    }

    static List<PCKPackerRegularFile> CreateSourceFiles(
        string sourceDirectory,
        PCKVersion version,
        bool encryptFile)
    {
        Directory.CreateDirectory(sourceDirectory);

        File.WriteAllBytes(
            Path.Combine(sourceDirectory, "sample.bin"),
            Payload);

        List<PCKPackerRegularFile> files =
            PCKUtils.GetListOfFilesToPack(sourceDirectory, version);

        Assert.That(files, Has.Count.EqualTo(1));

        files[0].IsEncrypted = encryptFile;

        return files;
    }

    static string CreateTemporaryDirectory()
    {
        string path = Path.Combine(
            Path.GetTempPath(),
            "GodotPCKExplorer-Format2-" + Guid.NewGuid().ToString("N"));

        Directory.CreateDirectory(path);

        return path;
    }

    static void DeleteTemporaryDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Cleanup should not hide the assertion or implementation failure.
        }
    }
}
