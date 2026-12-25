using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using GodotPCKExplorer;
using NUnit.Framework;

namespace Tests;

[TestFixture, NonParallelizable]
public sealed class PCKMergeOffsetRegressionTests
{
    [TestCase(false, TestName = "MergePCK_Godot42AbsoluteFileBase_FromStandalonePCK")]
    [TestCase(true, TestName = "MergePCK_Godot42AbsoluteFileBase_FromEmbeddedPCK")]
    public void MergePCKFileIntoExe_UsesActualAlignedPckStart(bool sourceIsEmbedded)
    {
        string root = Path.Combine(Path.GetTempPath(), "GodotPCKExplorer-MergeOffset-" + Guid.NewGuid().ToString("N"));
        string sourceDirectory = Path.Combine(root, "source");
        string sourcePck = Path.Combine(root, sourceIsEmbedded ? "source-host.bin" : "source.pck");
        string targetExecutable = Path.Combine(root, "target.exe");
        string extractionDirectory = Path.Combine(root, "extracted");

        // Thirteen bytes forces the destination PCK to start after three padding bytes.
        byte[] targetPrefix = Enumerable.Range(0, 13).Select(i => (byte)(i * 17 + 3)).ToArray();
        byte[] expectedContent = Encoding.UTF8.GetBytes(
            "Godot 4.2 absolute FileBase merge-offset regression payload.\r\n" +
            "This file verifies the rebased PCK data address after embedding.\r\n");

        try
        {
            Directory.CreateDirectory(sourceDirectory);
            File.WriteAllBytes(Path.Combine(sourceDirectory, "merge_payload.txt"), expectedContent);
            File.WriteAllBytes(targetExecutable, targetPrefix);

            if (sourceIsEmbedded)
            {
                // The source PCK begins at a nonzero offset in its original host file.
                File.WriteAllBytes(sourcePck, new byte[] { 0x41, 0x42, 0x43, 0x44, 0x45 });
            }

            var version = new PCKVersion((int)PCKUtils.PACK_VERSION.Godot_4, 4, 2, 0);
            var files = PCKUtils.GetListOfFilesToPack(sourceDirectory, version);
            Assert.That(files, Has.Count.EqualTo(1));
            Assert.That(
                PCKPacker.PackFiles(sourcePck, sourceIsEmbedded, files, version, alignment: 16),
                Is.True,
                "應成功建立 Godot 4.2 測試 PCK。");

            using (var sourceReader = new PCKReader())
            {
                Assert.That(sourceReader.OpenFile(sourcePck, show_NotPCKError: false), Is.True,
                    "應能重新開啟來源 PCK。");
                Assert.That(sourceReader.PCK_Version.Pack, Is.EqualTo(version.Pack));
                Assert.That(sourceReader.PCK_Version.Major, Is.EqualTo(version.Major));
                Assert.That(sourceReader.PCK_Version.Minor, Is.EqualTo(version.Minor));
                Assert.That(sourceReader.IsRelativeFileBase, Is.False,
                    "Godot 4.2 PCK 應使用絕對 FileBase。");
                Assert.That(sourceReader.PCK_Embedded, Is.EqualTo(sourceIsEmbedded));

                Assert.That(
                    sourceReader.MergePCKFileIntoExe(targetExecutable),
                    Is.True,
                    "將 PCK 合併到未對齊的目標檔案應成功。");
            }

            byte[] mergedBytes = File.ReadAllBytes(targetExecutable);
            Assert.That(mergedBytes.AsSpan(0, targetPrefix.Length).ToArray(), Is.EqualTo(targetPrefix),
                "合併操作不得改變目標檔案原有內容。");

            using var mergedReader = new PCKReader();
            Assert.That(mergedReader.OpenFile(targetExecutable, show_NotPCKError: false), Is.True,
                "合併後的 EXE 必須能重新解析為嵌入式 PCK。");
            Assert.That(mergedReader.PCK_Embedded, Is.True);
            Assert.That(mergedReader.PCK_Version.Pack, Is.EqualTo(version.Pack));
            Assert.That(mergedReader.PCK_Version.Major, Is.EqualTo(version.Major));
            Assert.That(mergedReader.PCK_Version.Minor, Is.EqualTo(version.Minor));

            PCKReaderFile entry = mergedReader.Files.Values.Single();
            Assert.That(entry.FilePath, Does.EndWith("merge_payload.txt"));
            Assert.That(entry.Offset, Is.GreaterThanOrEqualTo(mergedReader.PCK_StartPosition));
            Assert.That(
                checked(entry.Offset + entry.ActualSize),
                Is.LessThanOrEqualTo(mergedReader.PCK_EndPosition),
                "FileBase 修正後，檔案資料範圍必須仍位於嵌入式 PCK 內。");

            Assert.That(Directory.Exists(extractionDirectory), Is.False);
            Assert.That(
                entry.ExtractFile(
                    extractionDirectory,
                    out string extractedPath,
                    out bool skippedExisting,
                    overwriteExisting: true,
                    checkMD5: true),
                Is.True,
                "合併後的檔案必須能解壓並通過索引 MD5 驗證。");
            Assert.That(skippedExisting, Is.False);
            Assert.That(File.ReadAllBytes(extractedPath), Is.EqualTo(expectedContent));
            Assert.That(PCKUtils.GetFileMD5(extractedPath), Is.EqualTo(MD5.HashData(expectedContent)));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
}
