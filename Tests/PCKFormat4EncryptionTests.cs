using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using GodotPCKExplorer;
using NUnit.Framework;

namespace Tests;

/// <summary>
/// Regression coverage for Godot 4.7 PCK Format 4 encryption and Sparse Bundles.
/// The Sparse Bundle fixtures are generated from PCKPacker output, then the
/// external asset layout is constructed to match the Godot Android archive layout.
/// </summary>
[TestFixture, NonParallelizable]
public sealed class PCKFormat4EncryptionTests
{
    static readonly PCKVersion Format4Version = new(
        (int)PCKUtils.PACK_VERSION.Godot_4_7,
        4, 7, 0);

    static readonly byte[] EncryptionKey = Enumerable.Range(0, 32)
        .Select(index => (byte)(index * 7 + 3))
        .ToArray();

    static readonly byte[] Payload = Encoding.UTF8.GetBytes(
        "Godot 4.7 Format 4 AES-256-CFB and Sparse Bundle regression payload. " +
        "This content is longer than one AES block and exercises the padded tail.");

    [TestCase(false, false, TestName = "Format4_Unencrypted")]
    [TestCase(true, false, TestName = "Format4_EncryptedDirectoryOnly")]
    [TestCase(false, true, TestName = "Format4_EncryptedIndividualFileOnly")]
    [TestCase(true, true, TestName = "Format4_EncryptedDirectoryAndIndividualFile")]
    public void PCKReader_DecryptsAndExtractsGodot47Format4(
        bool encryptDirectory,
        bool encryptIndividualFile)
    {
        string root = CreateTemporaryDirectory();
        string sourceDirectory = Path.Combine(root, "source");
        string pckPath = Path.Combine(root, "format4-encrypted.pck");
        string extractionDirectory = Path.Combine(root, "extracted");

        try
        {
            PCKActions.Init();
            if (encryptDirectory || encryptIndividualFile)
                AssertNativeEncryptionAvailable();

            List<PCKPackerRegularFile> files = CreateSourceFiles(sourceDirectory, encryptIndividualFile);
            Assert.That(
                PCKPacker.PackFiles(
                    outPck: pckPath,
                    embed: false,
                    files: files,
                    godotVersion: Format4Version,
                    alignment: 16,
                    encKey: EncryptionKey,
                    encryptIndex: encryptDirectory),
                Is.True,
                "PCKPacker 必須成功產生 Format 4 封包。");

            using var reader = new PCKReader();
            Assert.That(
                reader.OpenFile(
                    pckPath,
                    show_NotPCKError: false,
                    getEncryptionKey: () => new PCKReaderEncryptionKeyResult
                    {
                        KeyBytes = EncryptionKey
                    }),
                Is.True,
                "PCKReader 必須成功讀取 Format 4 封包及必要的加密目錄。");

            Assert.That(reader.PCK_Version, Is.EqualTo(Format4Version));
            Assert.That(reader.PCK_IsSparseBundle, Is.False);
            Assert.That(reader.IsRelativeFileBase, Is.True,
                "Godot 4.5+ 的一般 Format 4 封包使用 REL_FILEBASE（旗標 2），不應誤判為 Sparse Bundle。");
            Assert.That(reader.IsEncryptedIndex, Is.EqualTo(encryptDirectory));
            Assert.That(reader.IsEncryptedFiles, Is.EqualTo(encryptIndividualFile));
            Assert.That(reader.Files, Has.Count.EqualTo(1));

            PCKReaderFile entry = reader.Files.Values.Single();
            Assert.That(entry.FilePath, Is.EqualTo("sample.txt"));
            Assert.That(entry.Size, Is.EqualTo(Payload.Length));
            Assert.That(entry.IsEncrypted, Is.EqualTo(encryptIndividualFile));

            Directory.CreateDirectory(extractionDirectory);
            Assert.That(
                entry.ExtractFile(
                    extractionDirectory,
                    out string extractedPath,
                    out bool skippedExisted,
                    overwriteExisting: true,
                    encKey: encryptIndividualFile ? EncryptionKey : null,
                    checkMD5: true),
                Is.True,
                "解密及提取必須成功，且內部 MD5 驗證必須通過。");

            Assert.That(skippedExisted, Is.False);
            Assert.That(File.ReadAllBytes(extractedPath), Is.EqualTo(Payload));
            Assert.That(PCKUtils.GetFileMD5(extractedPath), Is.EqualTo(MD5.HashData(Payload)));
        }
        finally
        {
            PCKActions.Cleanup();
            DeleteTemporaryDirectory(root);
        }
    }

    [TestCase(".apk", "assets/assets.sparsepck", "assets/", false, TestName = "SparseBundle_APK_SaltedPlainSidecar")]
    [TestCase(".apk", "assets/assets.sparsepck", "assets/", true, TestName = "SparseBundle_APK_SaltedEncryptedSidecar")]
    [TestCase(".aab", "base/assets/assets.sparsepck", "base/assets/", false, TestName = "SparseBundle_AAB_SaltedPlainSidecar")]
    [TestCase(".aab", "base/assets/assets.sparsepck", "base/assets/", true, TestName = "SparseBundle_AAB_SaltedEncryptedSidecar")]
    public void PCKReader_OpensSaltedSparseBundleFromAndroidArchive_AndExtractsExternalAsset(
        string archiveExtension,
        string sparseIndexEntry,
        string assetDirectory,
        bool encryptIndividualFile)
    {
        string root = CreateTemporaryDirectory();
        string sourceDirectory = Path.Combine(root, "source");
        string normalPckPath = Path.Combine(root, "normal-format4.pck");
        string archivePath = Path.Combine(root, "sample" + archiveExtension);
        // Include embedded NUL and high-bit bytes to verify Latin-1 salt handling.
        byte[] saltData = Enumerable.Range(0, 32)
            .Select(value => (byte)(value < 16 ? value : value + 128))
            .ToArray();
        string salt = Encoding.Latin1.GetString(saltData);

        try
        {
            PCKActions.Init();
            AssertNativeEncryptionAvailable();

            List<PCKPackerRegularFile> files = CreateSourceFiles(sourceDirectory, encryptIndividualFile);
            Assert.That(
                PCKPacker.PackFiles(
                    outPck: normalPckPath,
                    embed: false,
                    files: files,
                    godotVersion: Format4Version,
                    alignment: 16,
                    encKey: EncryptionKey,
                    encryptIndex: true),
                Is.True);

            byte[] encodedSidecar;
            string indexedPath;
            using (var originalReader = new PCKReader())
            {
                Assert.That(
                    originalReader.OpenFile(
                        normalPckPath,
                        show_NotPCKError: false,
                        getEncryptionKey: () => new PCKReaderEncryptionKeyResult
                        {
                            KeyBytes = EncryptionKey
                        }),
                    Is.True);
                PCKReaderFile originalEntry = originalReader.Files.Values.Single();
                indexedPath = originalEntry.FilePath;
                using var sidecar = new MemoryStream();
                foreach (ReadOnlyMemory<byte> block in originalEntry.ReadMemoryBlocks())
                    sidecar.Write(block.Span);
                encodedSidecar = sidecar.ToArray();
            }

            byte[] sparsePck = File.ReadAllBytes(normalPckPath);
            PatchSparseHeader(
                sparsePck,
                includeEncryptedDirectory: true,
                fileBase: long.MaxValue,
                salt: saltData);

            // The Android exporter hashes the simplified requested path, which
            // normally includes res://. Some PCK index entries omit that prefix,
            // so the reader must resolve the canonical res:// candidate as fallback.
            string canonicalAssetPath = indexedPath.StartsWith(PCKUtils.PathPrefixRes, StringComparison.Ordinal)
                ? indexedPath
                : PCKUtils.PathPrefixRes + indexedPath;
            string hashedAssetName = PCKBundleSource.ComputeHashedAssetName(canonicalAssetPath, salt);
            Assert.That(hashedAssetName, Has.Length.EqualTo(64));
            Assert.That(hashedAssetName, Is.EqualTo(hashedAssetName.ToLowerInvariant()));
            Assert.That(
                hashedAssetName,
                Is.EqualTo("b576783d71e369609f02ad8e186d0a26ecc02e1cc0f6c2baf3d25756b0ae0ff8"),
                "固定測試向量用 UTF-8(res://sample.txt + Latin-1 salt) 獨立計算，避免資產建立與查找共用同一錯誤演算法仍通過。");
            if (!indexedPath.StartsWith(PCKUtils.PathPrefixRes, StringComparison.Ordinal))
            {
                Assert.That(
                    PCKBundleSource.ComputeHashedAssetName(indexedPath, salt),
                    Is.Not.EqualTo(hashedAssetName),
                    "Godot Android assets are named from the canonical res:// request path.");
            }
            using (var archiveStream = new FileStream(archivePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            using (var archive = new ZipArchive(archiveStream, ZipArchiveMode.Create, leaveOpen: false))
            {
                WriteZipEntry(archive, sparseIndexEntry, sparsePck);
                WriteZipEntry(archive, assetDirectory + hashedAssetName, encodedSidecar);
            }

            using var sparseReader = new PCKReader();
            Assert.That(
                sparseReader.OpenFile(
                    archivePath,
                    show_NotPCKError: false,
                    getEncryptionKey: () => new PCKReaderEncryptionKeyResult
                    {
                        KeyBytes = EncryptionKey
                    }),
                Is.True,
                "PCKReader 必須能從 Android APK/AAB 的 Sparse PCK 路徑載入索引。");

            Assert.That(sparseReader.PCK_IsSparseBundle, Is.True);
            Assert.That(sparseReader.PCK_SaltData, Is.EqualTo(saltData));
            Assert.That(sparseReader.PCK_Salt, Is.EqualTo(salt));
            Assert.That(sparseReader.PCK_FileBase, Is.EqualTo(long.MaxValue),
                "Sparse Bundle 不應對不使用的 file_base 做相對位址加法。");
            Assert.That(sparseReader.Files, Has.Count.EqualTo(1));

            PCKReaderFile sparseEntry = sparseReader.Files.Values.Single();
            Assert.That(sparseEntry.FilePath, Is.EqualTo(indexedPath));
            Assert.That(sparseEntry.IsSparseBundle, Is.True);
            Assert.That(sparseEntry.IsEncrypted, Is.EqualTo(encryptIndividualFile));
            Assert.That(sparseEntry.Size, Is.EqualTo(Payload.Length));
            Assert.That(sparseEntry.ActualSize, Is.EqualTo(encodedSidecar.Length));

            string extractionDirectory = Path.Combine(root, "apk-extracted");
            Assert.That(
                sparseEntry.ExtractFile(
                    extractionDirectory,
                    out string extractedPath,
                    out bool skippedExisted,
                    overwriteExisting: true,
                    encKey: encryptIndividualFile ? EncryptionKey : null,
                    checkMD5: true),
                Is.True,
                "Android Sparse Bundle 的外部資產必須可以讀取；加密項目需完成解密及 MD5 驗證。");
            Assert.That(skippedExisted, Is.False);
            Assert.That(File.ReadAllBytes(extractedPath), Is.EqualTo(Payload));
        }
        finally
        {
            PCKActions.Cleanup();
            DeleteTemporaryDirectory(root);
        }
    }

    [TestCase(false, TestName = "SparseBundle_Directory_UnsaltedPlainAsset")]
    [TestCase(true, TestName = "SparseBundle_Directory_UnsaltedEncryptedAsset")]
    public void PCKReader_OpensUnsaltedSparseBundleFromDirectory(bool encryptIndividualFile)
    {
        string root = CreateTemporaryDirectory();
        string sourceDirectory = Path.Combine(root, "source");
        string normalPckPath = Path.Combine(root, "normal-format4.pck");
        string sparsePckPath = Path.Combine(root, "bundle.sparsepck");
        string externalAssetPath = Path.Combine(root, "sample.txt");

        try
        {
            PCKActions.Init();
            if (encryptIndividualFile)
                AssertNativeEncryptionAvailable();

            List<PCKPackerRegularFile> files = CreateSourceFiles(sourceDirectory, encryptIndividualFile);
            Assert.That(
                PCKPacker.PackFiles(
                    outPck: normalPckPath,
                    embed: false,
                    files: files,
                    godotVersion: Format4Version,
                    alignment: 16,
                    encKey: encryptIndividualFile ? EncryptionKey : null),
                Is.True);

            byte[] encodedSidecar;
            using (var originalReader = new PCKReader())
            {
                Assert.That(originalReader.OpenFile(normalPckPath, show_NotPCKError: false), Is.True);
                PCKReaderFile originalEntry = originalReader.Files.Values.Single();
                using var sidecar = new MemoryStream();
                foreach (ReadOnlyMemory<byte> block in originalEntry.ReadMemoryBlocks())
                    sidecar.Write(block.Span);
                encodedSidecar = sidecar.ToArray();
            }

            byte[] sparsePck = File.ReadAllBytes(normalPckPath);
            PatchSparseHeader(
                sparsePck,
                includeEncryptedDirectory: false,
                fileBase: long.MaxValue,
                salt: null);
            File.WriteAllBytes(sparsePckPath, sparsePck);
            File.WriteAllBytes(externalAssetPath, encodedSidecar);

            using var reader = new PCKReader();
            Assert.That(reader.OpenFile(sparsePckPath, show_NotPCKError: false), Is.True);
            Assert.That(reader.PCK_IsSparseBundle, Is.True);
            Assert.That(reader.PCK_SaltData, Is.Empty);
            Assert.That(reader.PCK_Salt, Is.Empty);
            Assert.That(reader.Files, Has.Count.EqualTo(1));

            PCKReaderFile entry = reader.Files.Values.Single();
            Assert.That(entry.IsSparseBundle, Is.True);
            Assert.That(entry.IsEncrypted, Is.EqualTo(encryptIndividualFile));
            Assert.That(entry.ActualSize, Is.EqualTo(encodedSidecar.Length));

            string extractionDirectory = Path.Combine(root, "directory-extracted");
            Assert.That(
                entry.ExtractFile(
                    extractionDirectory,
                    out string extractedPath,
                    out bool skippedExisted,
                    overwriteExisting: true,
                    encKey: encryptIndividualFile ? EncryptionKey : null,
                    checkMD5: true),
                Is.True,
                "未加 salt 的 Sparse Bundle 應依相對路徑讀取外部資產，並在需要時解密檔案。");
            Assert.That(skippedExisted, Is.False);
            Assert.That(File.ReadAllBytes(extractedPath), Is.EqualTo(Payload));
        }
        finally
        {
            PCKActions.Cleanup();
            DeleteTemporaryDirectory(root);
        }
    }

    [Test]
    public void PCKReader_ValidatesZeroLengthSparseBundleAssets()
    {
        string root = CreateTemporaryDirectory();
        string sourceDirectory = Path.Combine(root, "source");
        string normalPckPath = Path.Combine(root, "normal-format4.pck");
        string sparsePckPath = Path.Combine(root, "bundle.sparsepck");
        string externalAssetPath = Path.Combine(root, "empty.txt");

        try
        {
            PCKActions.Init();
            Directory.CreateDirectory(sourceDirectory);
            File.WriteAllBytes(Path.Combine(sourceDirectory, "empty.txt"), Array.Empty<byte>());
            List<PCKPackerRegularFile> files = PCKUtils.GetListOfFilesToPack(sourceDirectory, Format4Version);
            Assert.That(files, Has.Count.EqualTo(1));
            Assert.That(PCKPacker.PackFiles(
                outPck: normalPckPath,
                embed: false,
                files: files,
                godotVersion: Format4Version,
                alignment: 16,
                encryptIndex: false), Is.True);

            byte[] sparsePck = File.ReadAllBytes(normalPckPath);
            PatchSparseHeader(sparsePck, includeEncryptedDirectory: false, fileBase: long.MaxValue, salt: null);
            File.WriteAllBytes(sparsePckPath, sparsePck);
            File.WriteAllBytes(externalAssetPath, Array.Empty<byte>());

            using var reader = new PCKReader();
            Assert.That(reader.OpenFile(sparsePckPath, show_NotPCKError: false), Is.True);
            PCKReaderFile entry = reader.Files.Values.Single();
            Assert.That(entry.Size, Is.Zero);
            Assert.That(entry.ActualSize, Is.Zero);

            string extractionDirectory = Path.Combine(root, "empty-extracted");
            Assert.That(entry.ExtractFile(
                extractionDirectory,
                out string extractedPath,
                out bool skippedExisted,
                overwriteExisting: true,
                checkMD5: true), Is.True);
            Assert.That(skippedExisted, Is.False);
            Assert.That(File.ReadAllBytes(extractedPath), Is.Empty);
        }
        finally
        {
            PCKActions.Cleanup();
            DeleteTemporaryDirectory(root);
        }
    }

    [TestCase(".apk", "assets/assets.sparsepck", "assets/", false, TestName = "SparseBundle_APK_UnsaltedPlainSidecar")]
    [TestCase(".apk", "assets/assets.sparsepck", "assets/", true, TestName = "SparseBundle_APK_UnsaltedEncryptedSidecar")]
    [TestCase(".aab", "base/assets/assets.sparsepck", "base/assets/", false, TestName = "SparseBundle_AAB_UnsaltedPlainSidecar")]
    [TestCase(".aab", "base/assets/assets.sparsepck", "base/assets/", true, TestName = "SparseBundle_AAB_UnsaltedEncryptedSidecar")]
    public void PCKReader_OpensUnsaltedSparseBundleFromAndroidArchive_AndExtractsExternalAsset(
        string archiveExtension,
        string sparseIndexEntry,
        string assetDirectory,
        bool encryptIndividualFile)
    {
        string root = CreateTemporaryDirectory();
        string sourceDirectory = Path.Combine(root, "source");
        string normalPckPath = Path.Combine(root, "normal-format4.pck");
        string archivePath = Path.Combine(root, "sample" + archiveExtension);

        try
        {
            PCKActions.Init();
            if (encryptIndividualFile)
                AssertNativeEncryptionAvailable();

            List<PCKPackerRegularFile> files = CreateSourceFiles(sourceDirectory, encryptIndividualFile);
            Assert.That(
                PCKPacker.PackFiles(
                    outPck: normalPckPath,
                    embed: false,
                    files: files,
                    godotVersion: Format4Version,
                    alignment: 16,
                    encKey: encryptIndividualFile ? EncryptionKey : null,
                    encryptIndex: false),
                Is.True);

            byte[] encodedSidecar;
            string indexedPath;
            using (var originalReader = new PCKReader())
            {
                Assert.That(originalReader.OpenFile(normalPckPath, show_NotPCKError: false), Is.True);
                PCKReaderFile originalEntry = originalReader.Files.Values.Single();
                indexedPath = originalEntry.FilePath;
                using var sidecar = new MemoryStream();
                foreach (ReadOnlyMemory<byte> block in originalEntry.ReadMemoryBlocks())
                    sidecar.Write(block.Span);
                encodedSidecar = sidecar.ToArray();
            }

            byte[] sparsePck = File.ReadAllBytes(normalPckPath);
            PatchSparseHeader(
                sparsePck,
                includeEncryptedDirectory: false,
                fileBase: long.MaxValue,
                salt: null);

            using (var archiveStream = new FileStream(archivePath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            using (var archive = new ZipArchive(archiveStream, ZipArchiveMode.Create, leaveOpen: false))
            {
                WriteZipEntry(archive, sparseIndexEntry, sparsePck);
                WriteZipEntry(archive, assetDirectory + indexedPath, encodedSidecar);
            }

            using var reader = new PCKReader();
            Assert.That(reader.OpenFile(archivePath, show_NotPCKError: false), Is.True,
                "未加密目錄的 Android Sparse Bundle 應能載入索引與未加 salt 的外部資產。");
            Assert.That(reader.PCK_IsSparseBundle, Is.True);
            Assert.That(reader.PCK_SaltData, Is.Empty);
            Assert.That(reader.PCK_Salt, Is.Empty);

            PCKReaderFile entry = reader.Files.Values.Single();
            Assert.That(entry.FilePath, Is.EqualTo(indexedPath));
            Assert.That(entry.IsSparseBundle, Is.True);
            Assert.That(entry.IsEncrypted, Is.EqualTo(encryptIndividualFile));
            Assert.That(entry.ActualSize, Is.EqualTo(encodedSidecar.Length));

            string extractionDirectory = Path.Combine(root, "archive-extracted");
            Assert.That(
                entry.ExtractFile(
                    extractionDirectory,
                    out string extractedPath,
                    out bool skippedExisted,
                    overwriteExisting: true,
                    encKey: encryptIndividualFile ? EncryptionKey : null,
                    checkMD5: true),
                Is.True);
            Assert.That(skippedExisted, Is.False);
            Assert.That(File.ReadAllBytes(extractedPath), Is.EqualTo(Payload));
        }
        finally
        {
            PCKActions.Cleanup();
            DeleteTemporaryDirectory(root);
        }
    }

    static List<PCKPackerRegularFile> CreateSourceFiles(string sourceDirectory, bool encryptIndividualFile)
    {
        Directory.CreateDirectory(sourceDirectory);
        File.WriteAllBytes(Path.Combine(sourceDirectory, "sample.txt"), Payload);

        List<PCKPackerRegularFile> files = PCKUtils.GetListOfFilesToPack(sourceDirectory, Format4Version);
        Assert.That(files, Has.Count.EqualTo(1));
        files[0].IsEncrypted = encryptIndividualFile;
        return files;
    }

    static void PatchSparseHeader(byte[] pckBytes, bool includeEncryptedDirectory, long fileBase, byte[]? salt)
    {
        const int flagsOffset = 20;
        const int fileBaseOffset = 24;
        const int saltOffset = 40;
        const int saltLength = 32;

        if (pckBytes.Length < saltOffset + 64)
            throw new InvalidDataException("測試 PCK 的標頭長度不足。");
        if (salt != null && salt.Length != saltLength)
            throw new ArgumentException("Sparse salt 必須剛好 32 bytes。", nameof(salt));
        if (includeEncryptedDirectory != (salt != null))
            throw new ArgumentException("只有加密索引的 Sparse Bundle 測試才會寫入 salt。", nameof(salt));

        int flags = (int)PCKUtils.PCK_FLAG.REL_FILEBASE |
            (int)PCKUtils.PCK_FLAG.SPARSE_BUNDLE;
        if (includeEncryptedDirectory)
            flags |= (int)PCKUtils.PCK_FLAG.DIR_ENCRYPTED;

        BinaryPrimitives.WriteInt32LittleEndian(pckBytes.AsSpan(flagsOffset, sizeof(int)), flags);
        BinaryPrimitives.WriteInt64LittleEndian(pckBytes.AsSpan(fileBaseOffset, sizeof(long)), fileBase);
        pckBytes.AsSpan(saltOffset, saltLength).Clear();
        if (salt != null)
            salt.AsSpan().CopyTo(pckBytes.AsSpan(saltOffset, saltLength));
    }

    static void WriteZipEntry(ZipArchive archive, string name, byte[] data)
    {
        ZipArchiveEntry entry = archive.CreateEntry(name, CompressionLevel.NoCompression);
        using Stream output = entry.Open();
        output.Write(data);
    }

    static string CreateTemporaryDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "GodotPCKExplorer-" + Guid.NewGuid().ToString("N"));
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

    static void AssertNativeEncryptionAvailable()
    {
        Assert.That(PCKActions.IsMbedTLSLibLoaded, Is.True,
            "測試前必須成功載入專案的原生 AES 程式庫。");
    }
}
