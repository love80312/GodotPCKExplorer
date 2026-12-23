using System.Security.Cryptography;
using System.Text;
using GodotPCKExplorer;
using NUnit.Framework;

namespace Tests;

/// <summary>
/// Validates a small, unencrypted Format 4 PCK written by Godot 4.7's own
/// PCKPacker API. The fixture is generated during CI by the official Godot
/// 4.7 Linux editor/runtime and shared with the Windows test job.
/// </summary>
[TestFixture, NonParallelizable]
public sealed class PCKFormat4GodotEngineTests
{
    private const string FixtureEnvironmentVariable = "GODOT_PCK_ENGINE_FIXTURE";

    [Test]
    public void PCKReader_OpensAndExtractsGodot47EngineGeneratedUnencryptedPck()
    {
        string? pckPath = Environment.GetEnvironmentVariable(FixtureEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(pckPath))
        {
            Assert.Ignore($"環境變數 {FixtureEnvironmentVariable} 未設定；此測試需要先由官方 Godot 4.7 引擎產生測試 PCK。");
            return;
        }

        Assert.That(File.Exists(pckPath), Is.True, $"找不到 Godot 4.7 測試 PCK：{pckPath}");
        Assert.That(new FileInfo(pckPath).Length, Is.GreaterThan(0), "Godot 4.7 測試 PCK 不可為空檔案。");

        string temporaryRoot = Path.Combine(
            Path.GetTempPath(),
            "GodotPCKExplorer-Godot47-" + Guid.NewGuid().ToString("N"));
        string extractionDirectory = Path.Combine(temporaryRoot, "extracted");

        try
        {
            Directory.CreateDirectory(extractionDirectory);

            using var reader = new PCKReader();
            Assert.That(
                reader.OpenFile(
                    pckPath,
                    show_NotPCKError: false,
                    logFileNamesProgress: false),
                Is.True,
                "PCKReader 必須能開啟由 Godot 4.7 引擎 PCKPacker 產生的封包。");

            Assert.That(reader.PCK_Version.Pack, Is.EqualTo((int)PCKUtils.PACK_VERSION.Godot_4_7));
            Assert.That(reader.PCK_Version.Major, Is.EqualTo(4));
            Assert.That(reader.PCK_Version.Minor, Is.EqualTo(7));
            Assert.That(reader.PCK_IsSparseBundle, Is.False);
            Assert.That(reader.IsRelativeFileBase, Is.True,
                "Godot 4.7 PCKPacker 應使用相對 FileBase。");
            Assert.That(reader.IsEncryptedIndex, Is.False,
                "本測試封包的目錄索引必須保持未加密。");
            Assert.That(reader.IsEncryptedFiles, Is.False,
                "本測試封包的所有檔案內容必須保持未加密。");
            Assert.That(
                reader.PCK_Flags,
                Is.EqualTo((int)PCKUtils.PCK_FLAG.REL_FILEBASE),
                "無加密、非 Sparse Bundle 的 Godot 4.7 測試封包只應設定 REL_FILEBASE。");

            Dictionary<string, byte[]> expectedFiles = CreateExpectedFiles();
            string[] actualPaths = reader.Files.Keys
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();
            string[] expectedPaths = expectedFiles.Keys
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();

            Assert.That(reader.Files.Count, Is.EqualTo(expectedFiles.Count));
            Assert.That(actualPaths, Is.EqualTo(expectedPaths),
                "PCKReader 解析出的檔案路徑必須與 Godot PCKPacker 寫入的路徑完全一致。");

            foreach ((string relativePath, byte[] expectedContent) in expectedFiles)
            {
                Assert.That(reader.Files.ContainsKey(relativePath), Is.True,
                    $"PCK 索引缺少檔案：{relativePath}");

                PCKReaderFile entry = reader.Files[relativePath];
                Assert.That(entry.FilePath, Is.EqualTo(relativePath));
                Assert.That(entry.Size, Is.EqualTo(expectedContent.LongLength),
                    $"索引檔案大小不正確：{relativePath}");
                Assert.That(entry.IsEncrypted, Is.False,
                    $"無加密測試封包不應包含加密檔案：{relativePath}");
                Assert.That(entry.Offset, Is.GreaterThanOrEqualTo(reader.PCK_FileBase),
                    $"檔案偏移不可位於 FileBase 之前：{relativePath}");
                Assert.That(
                    checked(entry.Offset + entry.ActualSize),
                    Is.LessThanOrEqualTo(reader.PCK_EndPosition),
                    $"檔案資料範圍不可超出 PCK：{relativePath}");
                Assert.That(entry.MD5, Is.EqualTo(MD5.HashData(expectedContent)),
                    $"PCK 索引 MD5 不正確：{relativePath}");

                Assert.That(
                    entry.ExtractFile(
                        extractionDirectory,
                        out string extractedPath,
                        out bool skippedExisted,
                        overwriteExisting: true,
                        encKey: null,
                        checkMD5: true),
                    Is.True,
                    $"無加密檔案解包及索引 MD5 驗證必須成功：{relativePath}");

                Assert.That(skippedExisted, Is.False,
                    $"第一次解包不應跳過既有檔案：{relativePath}");
                Assert.That(File.Exists(extractedPath), Is.True,
                    $"解包後找不到檔案：{relativePath}");

                byte[] actualContent = File.ReadAllBytes(extractedPath);
                Assert.That(actualContent, Is.EqualTo(expectedContent),
                    $"解包內容與 Godot 寫入的原始內容不同：{relativePath}");
                Assert.That(
                    PCKUtils.GetFileMD5(extractedPath),
                    Is.EqualTo(MD5.HashData(expectedContent)),
                    $"解包後檔案 MD5 不正確：{relativePath}");
            }
        }
        finally
        {
            DeleteTemporaryDirectory(temporaryRoot);
        }
    }

    private static Dictionary<string, byte[]> CreateExpectedFiles()
    {
        byte[] binaryPayload = Enumerable.Range(0, 257)
            .Select(index => (byte)((index * 37 + 11) % 256))
            .ToArray();

        return new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["root.txt"] = Encoding.UTF8.GetBytes(
                "Godot 4.7 Engine-generated PCK fixture.\nUTF-8 payload.\n"),
            ["nested/data.bin"] = binaryPayload,
            ["nested/empty.bin"] = Array.Empty<byte>(),
            ["unicode/繁體中文.txt"] = Encoding.UTF8.GetBytes("繁體中文路徑與內容測試。\n"),
        };
    }

    private static void DeleteTemporaryDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Cleanup must not hide the original assertion or extraction failure.
        }
    }
}
