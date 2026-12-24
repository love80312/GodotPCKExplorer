using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace GodotPCKExplorer
{
    public class PCKPackerFile
    {
        public string Path { get; protected set; }
        public long Size { get; protected set; } = 0;
        public long IndexOffsetPosition = 0;

        public byte[]? MD5 { get; protected set; } = null;
        public bool IsEncrypted = false;
        public bool IsRemoval = false;

        public PCKPackerFile(string path)
        {
            Path = path;
            IndexOffsetPosition = 0;
        }

        public virtual void CalculateMD5()
        {

        }

        public virtual IEnumerable<ReadOnlyMemory<byte>> ReadMemoryBlocks()
        {
            yield break;
        }
    }

    public sealed class PCKPackerRegularFile : PCKPackerFile
    {
        public string OriginalPath { get; }
        readonly long originalSize = 0;
        readonly string rootFolder;

        public PCKPackerRegularFile(string o_path, string base_path) : base("")
        {
            OriginalPath = System.IO.Path.GetFullPath(o_path);
            originalSize = new FileInfo(OriginalPath).Length;
            rootFolder = System.IO.Path.GetFullPath(base_path);
        }

        public void UpdateFileInfo(PCKVersion version, string prefix = "")
        {
            // added Removal flag in 4.4. file_access_pack.h:53 https://github.com/godotengine/godot/commit/d76fbb7a40c56fa4b10edc017dc33a2d668c5c0d

            prefix = prefix.Replace("\\", "/").Trim('/');
            var file_path = System.IO.Path.GetRelativePath(rootFolder, OriginalPath).Replace('\\', '/');
            if (file_path == ".." || file_path.StartsWith("../", StringComparison.Ordinal) || System.IO.Path.IsPathRooted(file_path))
                throw new InvalidDataException("來源檔案位於所選封裝資料夾之外。");

            bool is_user = file_path.StartsWith(PCKUtils.PathPrefixUser, StringComparison.Ordinal);
            if (file_path.StartsWith(PCKUtils.PathExtractPrefixUser, StringComparison.Ordinal))
                Path = PCKUtils.PathPrefixUser + file_path.Substring(PCKUtils.PathExtractPrefixUser.Length);
            else if (is_user)
                Path = file_path;
            else
                Path = PCKUtils.GetResFilePathInPCK(string.IsNullOrEmpty(prefix) ? file_path : prefix + "/" + file_path, version);

            if (Path.EndsWith(PCKUtils.PathExtractTagRemoval, StringComparison.Ordinal))
            {
                Path = Path.Substring(0, Path.Length - PCKUtils.PathExtractTagRemoval.Length);
                IsRemoval = true;
            }
            else
            {
                IsRemoval = false;
            }

            if (IsRemoval)
            {
                Size = 0;
            }
            else
            {
                Size = originalSize;
            }
        }

        public override void CalculateMD5()
        {
            if (IsRemoval)
            {
                // Fill with 0
                MD5 = new byte[16];
            }
            else
            {
                MD5 = PCKUtils.GetFileMD5(OriginalPath);
            }
        }

        public override IEnumerable<ReadOnlyMemory<byte>> ReadMemoryBlocks()
        {
            if (IsRemoval)
            {
                // If something unexpected happens, prevent the Removal file from being written.
                yield break;
            }

            using var stream = File.Open(OriginalPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            foreach (var block in PCKUtils.ReadStreamAsMemoryBlocks(stream))
            {
                yield return block;
            }
        }
    }

    public sealed class PCKPackerPCKFile : PCKPackerFile
    {
        public PCKReaderFile OriginalFile;

        public PCKPackerPCKFile(PCKReaderFile o_file) : base(o_file.FilePath)
        {
            OriginalFile = o_file;
            Size = o_file.Size;
            IsEncrypted = o_file.IsEncrypted;
            IsRemoval = o_file.IsRemoval;
        }

        public override void CalculateMD5()
        {
            MD5 = OriginalFile.MD5;
        }

        public override IEnumerable<ReadOnlyMemory<byte>> ReadMemoryBlocks()
        {
            foreach (var block in OriginalFile.ReadMemoryBlocks())
            {
                yield return block;
            }
        }
    }

    public static class PCKPacker
    {
        // 16 bytes for MD5
        // 8 bytes for size of data
        // 16 bytes for IV
        internal const int ENCRYPTED_HEADER_SIZE = 16 + 8 + mbedTLS.CHUNK_SIZE;

        [ThreadStatic]
        static byte[]? temp_encryption_output_buffer;

        static void CloseAndDeleteFile(BinaryWriter? writer, string out_pck)
        {
            writer?.Close();

            try
            {
                File.Delete(out_pck);
            }
            catch (Exception ex)
            {
                PCKActions.progress?.ShowMessage(ex, MessageType.Error);
            }
        }

        /// <summary>
        /// Create a new PCK file from existing files.
        /// </summary>
        /// <param name="outPck">Output file. It can be a new or an existing file.</param>
        /// <param name="embed">If enabled and an existing <see cref="outPck"/> is specified, then the PCK will be embedded into this file.</param>
        /// <param name="files">Enumeration of <see cref="PCKPackerRegularFile"/> files to be packed. Must be in a valid "res://" or "user://" format.</param>
        /// <param name="godotVersion">PCK file version.</param>
        /// <param name="alignment">The address of each file will be aligned to this value.</param>
        /// <param name="encKey">Specify the encryption key if you want the file to be encrypted. To specify a <see cref="string"/>, look at <seealso cref="PCKUtils.HexStringToByteArray(string?)"/></param>
        /// <param name="encryptIndex">Whether to encrypt the index (list of contents).</param>
        /// <param name="cancellationToken">Cancellation token to interrupt the extraction process.</param>
        /// <returns><c>true</c> if successful</returns>
        public static bool PackFiles(string outPck, bool embed, IEnumerable<PCKPackerFile> files, PCKVersion godotVersion, uint alignment = 16, byte[]? encKey = null, bool encryptIndex = false, CancellationToken? cancellationToken = null)
        {
            if (files == null)
                throw new ArgumentNullException(nameof(files));
            List<PCKPackerFile> fileList = files.ToList();
            files = fileList;
            var start_time = DateTime.UtcNow;
            byte[]? EncryptionKey = encKey;

            const string baseOp = "封裝檔案";
            var op = baseOp;

            if (!PCKUtils.IsPCKVersionStructurallySupported(godotVersion))
            {
                PCKActions.progress?.ShowMessage($"不支援或不正確的 PCK 版本：{godotVersion}。", "錯誤", MessageType.Error);
                return false;
            }

            // Validate every virtual archive path before creating or replacing an output file.
            foreach (var item in files)
                PCKUtils.ValidatePCKVirtualPath(item.Path);

            bool encryptFiles = files.Any(f => f is PCKPackerRegularFile && f.IsEncrypted);

            if (godotVersion.Pack <= (int)PCKUtils.PACK_VERSION.Godot_3)
            {
                if (EncryptionKey != null || encryptIndex || encryptFiles)
                {
                    PCKActions.progress?.ShowMessage("Godot 2 與 Godot 3（PCK 格式版本 0、1）不支援 PCK 加密。", "錯誤", MessageType.Error);
                    return false;
                }
            }

            if (embed)
            {
                if (!File.Exists(outPck))
                {
                    PCKActions.progress?.ShowMessage("無法將 PCK 嵌入不存在的檔案。", "錯誤", MessageType.Error);
                    return false;
                }
                else
                {
                    var pck = new PCKReader();
                    if (pck.OpenFile(outPck, false) || pck.IsEncrypted)
                    {
                        pck.Close();
                        PCKActions.progress?.ShowMessage("無法將 PCK 嵌入已包含 PCK 的檔案或一般 .pck 檔案。", "錯誤", MessageType.Error);
                        return false;
                    }
                }
            }

            if (encryptIndex || encryptFiles)
            {
                if (EncryptionKey == null)
                {
                    PCKActions.progress?.ShowMessage("已啟用加密，但尚未指定加密金鑰。", "錯誤", MessageType.Error);
                    return false;
                }
                if (EncryptionKey.Length != 32)
                {
                    PCKActions.progress?.ShowMessage("AES-256 加密金鑰必須是 32 位元組。", "錯誤", MessageType.Error);
                    return false;
                }
            }

            string finalOutPck;
            string? workingOutPck = null;
            try
            {
                finalOutPck = System.IO.Path.GetFullPath(outPck);
                string? outputDirectory = System.IO.Path.GetDirectoryName(finalOutPck);
                if (string.IsNullOrEmpty(outputDirectory))
                    throw new ArgumentException("輸出檔案路徑沒有上層資料夾。", nameof(outPck));
                Directory.CreateDirectory(outputDirectory);
                workingOutPck = System.IO.Path.Combine(outputDirectory, ".godotpck-" + Guid.NewGuid().ToString("N") + ".tmp");

                // Build into a sibling temporary file. For embedded PCKs, copy the original
                // executable first so a failed operation can never delete or truncate it.
                if (embed)
                    File.Copy(finalOutPck, workingOutPck, false);
                outPck = workingOutPck;
            }
            catch (Exception ex)
            {
                if (!string.IsNullOrEmpty(workingOutPck))
                {
                    try { if (File.Exists(workingOutPck)) File.Delete(workingOutPck); }
                    catch (Exception cleanupException) { PCKActions.progress?.Log(cleanupException); }
                }
                PCKActions.progress?.ShowMessage(ex, MessageType.Error);
                return false;
            }

            BinaryWriter? binWriter = null;
            try
            {
                PCKActions.progress?.LogProgress(op, "正在開始。");
                PCKActions.progress?.LogProgress(op, $"版本：{godotVersion}");
                PCKActions.progress?.LogProgress(op, $"對齊方式：{alignment}");
                if (encryptIndex || encryptFiles)
                {
                    PCKActions.progress?.LogProgress(op, "已設定 32 位元組 AES-256 加密金鑰。");
                    PCKActions.progress?.LogProgress(op, $"加密索引：{encryptIndex}");
                    PCKActions.progress?.LogProgress(op, $"加密檔案：{encryptFiles}");
                }

                // delete if not embedding
                if (!embed)
                {
                    try
                    {
                        if (File.Exists(outPck))
                            File.Delete(outPck);
                    }
                    catch (Exception ex)
                    {
                        PCKActions.progress?.ShowMessage(ex, MessageType.Error);
                        return false;
                    }
                }

                try
                {
                    binWriter = new BinaryWriter(File.Open(outPck, FileMode.OpenOrCreate, FileAccess.ReadWrite));
                }
                catch (Exception ex)
                {
                    CloseAndDeleteFile(binWriter, outPck);
                    PCKActions.progress?.ShowMessage(ex, MessageType.Error);
                    return false;
                }

                long embed_start = 0;
                if (embed)
                {
                    binWriter.BaseStream.Seek(0, SeekOrigin.End);
                    embed_start = binWriter.BaseStream.Position;

                    // Godot's 779a5e56218b7fa2ab34ab22ab5b1b2aaa19346f editor_export.cpp:994
                    // Ensure embedded PCK starts at a 64-bit multiple
                    try
                    {
                        PCKUtils.AddPadding(binWriter, PCKUtils.GetPaddingToAlignment(binWriter.BaseStream.Position, 8));
                    }
                    catch (Exception ex)
                    {
                        CloseAndDeleteFile(binWriter, outPck);
                        PCKActions.progress?.ShowMessage(ex, MessageType.Error);
                        return false;
                    }

                }

                long pck_start = binWriter.BaseStream.Position;

                try
                {
                    PCKActions.progress?.LogProgress(op, "正在寫入 PCK 標頭");

                    binWriter.Write(PCKUtils.PCK_MAGIC);
                    binWriter.Write(godotVersion.Pack);
                    binWriter.Write(godotVersion.Major);
                    binWriter.Write(godotVersion.Minor);
                    binWriter.Write(godotVersion.Revision);

                    int pack_flags = 0;
                    long file_base_address = -1;
                    long index_base_address = -1; // 4.5+

                    if (godotVersion.Pack >= (int)PCKUtils.PACK_VERSION.Godot_4)
                    {
                        if (encryptIndex)
                            pack_flags |= (int)PCKUtils.PCK_FLAG.DIR_ENCRYPTED;

                        // https://github.com/godotengine/godot/commit/7e65fd87253fecb630151bbc4c6ac31d5cfa01a0 4.3+
                        if (embed && (godotVersion.Major > 4 || (godotVersion.Major == 4 && godotVersion.Minor >= 3)))
                            pack_flags |= (int)PCKUtils.PCK_FLAG.REL_FILEBASE;

                        if (godotVersion.Pack >= (int)PCKUtils.PACK_VERSION.Godot_4_5)
                            pack_flags |= (int)PCKUtils.PCK_FLAG.REL_FILEBASE;


                        binWriter.Write(pack_flags); // pack_flags

                        file_base_address = binWriter.BaseStream.Position;
                        binWriter.Write((long)0); // file_base

                        if (godotVersion.Pack >= (int)PCKUtils.PACK_VERSION.Godot_4_5)
                        {
                            index_base_address = binWriter.BaseStream.Position;
                            binWriter.Write((long)0); // index_base
                        }
                    }

                    PCKUtils.AddPadding(binWriter, 16 * sizeof(int)); // reserved

                    if (godotVersion.Pack < (int)PCKUtils.PACK_VERSION.Godot_4_5)
                    {
                        // write the files count
                        binWriter.Write((int)fileList.Count);
                        index_base_address = binWriter.BaseStream.Position;
                    }
                    else
                    {
                        // alignment for file_base
                        PCKUtils.AddPaddingAlignedByAddress(binWriter, binWriter.BaseStream.Position, alignment, encryptFiles);
                    }


                    var index_writer = binWriter;
                    bool index_at_the_bottom = godotVersion.Pack >= (int)PCKUtils.PACK_VERSION.Godot_4_5;

                    long total_size = 0;

                    {
                        if (encryptIndex || index_at_the_bottom)
                            index_writer = new BinaryWriter(new MemoryStream());

                        // Multi-threaded MD5 pre-calculation
                        if (godotVersion.Pack >= (int)PCKUtils.PACK_VERSION.Godot_4)
                        {
                            Parallel.ForEach(files, (f) =>
                            {
                                f.CalculateMD5();
                                PCKActions.progress?.LogProgress(op, $"已計算 MD5：{f.Path}\n{PCKUtils.ByteArrayToHexString(f.MD5, " ")}");
                            });
                        }

                        if (!index_at_the_bottom)
                            op = baseOp + "，正在寫入索引";
                        else
                            op = baseOp + "，正在產生索引";

                        // write pck index
                        int file_idx = 0;
                        foreach (var file in files)
                        {
                            // cancel packing
                            if (cancellationToken?.IsCancellationRequested ?? false)
                            {
                                CloseAndDeleteFile(binWriter, outPck);
                                return false;
                            }

                            file_idx++;
                            var str = Encoding.UTF8.GetBytes(file.Path).ToList();
                            var str_len = str.Count;

                            // Godot 4's PCK uses padding for some reason...
                            if (godotVersion.Pack >= (int)PCKUtils.PACK_VERSION.Godot_4)
                                str_len = (int)PCKUtils.AlignAddress(str_len, 4); // align with 4

                            // store pascal string (size, data)
                            index_writer.Write(str_len);
                            index_writer.Write(str.ToArray());

                            // Add padding for string
                            if (godotVersion.Pack >= (int)PCKUtils.PACK_VERSION.Godot_4)
                                PCKUtils.AddPadding(index_writer, str_len - str.Count);

                            file.IndexOffsetPosition = index_writer.BaseStream.Position;
                            index_writer.Write((long)0); // offset for later use
                            index_writer.Write((long)file.Size); // size

                            total_size += file.Size; // for progress bar

                            if (godotVersion.Pack <= (int)PCKUtils.PACK_VERSION.Godot_3)
                            {
                                // # empty md5
                                PCKUtils.AddPadding(index_writer, 16 * sizeof(byte));
                            }
                            else
                            {
                                byte[] md5 = file.MD5
                                    ?? throw new InvalidDataException($"檔案「{file.Path}」尚未計算 MD5，無法寫入 PCK 索引。");
                                if (md5.Length != 16)
                                    throw new InvalidDataException($"檔案「{file.Path}」的 MD5 長度錯誤：{md5.Length}。");
                                index_writer.Write(md5);

                                int flags = 0;
                                if (file.IsEncrypted)
                                    flags |= (int)PCKUtils.PCK_FILE.FLAG_ENCRYPTED;

                                if (file.IsRemoval)
                                    flags |= (int)PCKUtils.PCK_FILE.FLAG_REMOVAL;

                                index_writer.Write(flags);
                            }

                            PCKActions.progress?.LogProgress(op, (int)(((double)file_idx / fileList.Count) * 100));
                        }

                        if (encryptIndex && !index_at_the_bottom)
                        {
                            // Fill index with zeroes
                            // Later it will be encrypted and the data size will be aligned to 16 + encrypted header
                            PCKUtils.AddPadding(binWriter, PCKUtils.AlignAddress(index_writer.BaseStream.Length, mbedTLS.CHUNK_SIZE) + ENCRYPTED_HEADER_SIZE);
                        }
                    }

                    // approximate size of the output file for displaying progress
                    total_size += binWriter.BaseStream.Position;

                    // file_base or individual offset
                    long offset = binWriter.BaseStream.Position;
                    offset = PCKUtils.AlignAddress(offset, alignment);

                    // end of index or header
                    PCKUtils.AddPadding(binWriter, offset - binWriter.BaseStream.Position, encryptIndex); // fill random bytes between index and files

                    long file_base = offset;
                    if (godotVersion.Pack >= (int)PCKUtils.PACK_VERSION.Godot_4)
                    {
                        // update actual address of file_base in the header
                        long file_base_store = file_base;
                        if ((pack_flags & (int)PCKUtils.PCK_FLAG.REL_FILEBASE) != 0)
                            file_base_store -= pck_start;

                        binWriter.BaseStream.Seek(file_base_address, SeekOrigin.Begin);
                        binWriter.Write(file_base_store);
                        binWriter.BaseStream.Seek(offset, SeekOrigin.Begin);
                    }

                    // write actual files data
                    PCKActions.progress?.LogProgress(op, "正在寫入檔案內容");
                    op = baseOp + "，正在寫入檔案內容";

                    int count = 0;
                    foreach (var file in files)
                    {
                        // cancel packing
                        if (cancellationToken?.IsCancellationRequested ?? false)
                        {
                            CloseAndDeleteFile(binWriter, outPck);
                            return false;
                        }

                        PCKActions.progress?.LogProgress(op, file.Path);

                        if (file.IsRemoval)
                        {
                            PCKActions.progress?.LogProgress(op, "- 此檔案已標記為移除項目，略過。");
                            continue;
                        }

                        // go back to store the file's offset
                        {
                            long pos = index_writer.BaseStream.Position;
                            index_writer.BaseStream.Seek(file.IndexOffsetPosition, SeekOrigin.Begin);

                            if (godotVersion.Pack <= (int)PCKUtils.PACK_VERSION.Godot_3)
                            {
                                index_writer.Write((long)offset);
                            }
                            else
                            {
                                index_writer.Write((long)offset - file_base);
                            }

                            index_writer.BaseStream.Seek(pos, SeekOrigin.Begin);
                        }

                        long actual_file_size = file.Size;
                        bool ignore_encryption = false;

                        if (file is PCKPackerPCKFile pck_file)
                        {
                            actual_file_size = pck_file.OriginalFile.ActualSize;
                            ignore_encryption = true; // Ignore any encryption for PCKFiles
                        }

                        if (file.IsEncrypted && !ignore_encryption)
                        {
                            var result_size = PackStreamEncrypted(binWriter, file.Size, file.ReadMemoryBlocks(), EncryptionKey ?? throw new NullReferenceException(nameof(EncryptionKey)), file.MD5 ?? throw new NullReferenceException(nameof(file.MD5)), () =>
                            {
                                PCKActions.progress?.LogProgress(op, (int)((double)binWriter.BaseStream.Position / total_size * 100)); // update progress bar
                                return !(cancellationToken?.IsCancellationRequested ?? false);
                            });

                            // canceled
                            if (result_size == -1 || Math.Abs(result_size - actual_file_size) > ENCRYPTED_HEADER_SIZE + mbedTLS.CHUNK_SIZE)
                            {
                                CloseAndDeleteFile(binWriter, outPck);
                                return false;
                            }

                            actual_file_size = result_size;
                        }
                        else
                        {
                            foreach (var block in file.ReadMemoryBlocks())
                            {
                                binWriter.Write(block.Span);
                                PCKActions.progress?.LogProgress(op, (int)((double)binWriter.BaseStream.Position / total_size * 100)); // update progress bar

                                // cancel packing
                                if (cancellationToken?.IsCancellationRequested ?? false)
                                {
                                    CloseAndDeleteFile(binWriter, outPck);
                                    return false;
                                }
                            }
                        }

                        // get offset of the next file and add some padding
                        offset = PCKUtils.AlignAddress(offset + actual_file_size, alignment);
                        PCKUtils.AddPadding(binWriter, offset - binWriter.BaseStream.Position, encryptFiles); // fill random bytes between files

                        count += 1;
                    }

                    // TODO add PCK validation

                    // If the index is encrypted or the index must be at the end,
                    // then it must be written after all other operations in order to properly handle file offsets
                    if (index_at_the_bottom)
                    {
                        PCKActions.progress?.LogProgress(op, "正在寫入索引！");

                        PCKUtils.AddPaddingAlignedByAddress(binWriter, binWriter.BaseStream.Position, alignment, encryptFiles);

                        long index_base = binWriter.BaseStream.Position;
                        // write the files count
                        binWriter.Write((int)fileList.Count);

                        // update actual address of index_base in the header
                        long pos = binWriter.BaseStream.Position;
                        binWriter.BaseStream.Seek(index_base_address, SeekOrigin.Begin);
                        binWriter.Write(index_base - pck_start);// always relative
                        // back to the end of file
                        binWriter.BaseStream.Seek(pos, SeekOrigin.Begin);

                        if (encryptIndex)
                        {
                            PackStreamEncrypted(binWriter, index_writer.BaseStream.Length, PCKUtils.ReadStreamAsMemoryBlocks(index_writer.BaseStream), EncryptionKey ?? throw new NullReferenceException(nameof(EncryptionKey)), PCKUtils.GetStreamMD5(index_writer.BaseStream));
                        }
                        else
                        {
                            foreach (var block in PCKUtils.ReadStreamAsMemoryBlocks(index_writer.BaseStream))
                                binWriter.Write(block.Span);
                        }

                        index_writer.Close();
                        index_writer.Dispose();
                        index_writer = null;
                    }
                    else
                    {
                        // The encrypted Index is written at the beginning of the file, but after all operations.
                        if (encryptIndex)
                        {
                            // Move to start of index
                            long pos = binWriter.BaseStream.Position;
                            binWriter.BaseStream.Seek(index_base_address, SeekOrigin.Begin);

                            PackStreamEncrypted(binWriter, index_writer.BaseStream.Length, PCKUtils.ReadStreamAsMemoryBlocks(index_writer.BaseStream), EncryptionKey ?? throw new NullReferenceException(nameof(EncryptionKey)), PCKUtils.GetStreamMD5(index_writer.BaseStream));
                            index_writer.Close();
                            index_writer.Dispose();
                            index_writer = null;

                            binWriter.BaseStream.Seek(pos, SeekOrigin.Begin);
                        }
                    }

                    if (embed)
                    {
                        // Godot's 779a5e56218b7fa2ab34ab22ab5b1b2aaa19346f editor_export.cpp:1073
                        // Ensure embedded data ends at a 64-bit multiple
                        long embed_end = binWriter.BaseStream.Position - embed_start + 12;
                        PCKUtils.AddPadding(binWriter, PCKUtils.GetPaddingToAlignment(embed_end, 8));

                        long pck_size = binWriter.BaseStream.Position - pck_start;
                        binWriter.Write((long)pck_size);
                        binWriter.Write((int)PCKUtils.PCK_MAGIC);
                    }

                    PCKActions.progress?.LogProgress(op, 100);
                    PCKActions.progress?.LogProgress(op, "已完成！");
                }
                catch (Exception ex)
                {
                    PCKActions.progress?.ShowMessage(ex, MessageType.Error);
                    CloseAndDeleteFile(binWriter, outPck);
                    return false;
                }

                binWriter.Close();
                binWriter = null;

                // Re-open the temporary package before replacing the user's existing file.
                // This validates the emitted header, index, encrypted index (when enabled),
                // and every file's declared data range using the same reader used at runtime.
                using (var verificationReader = new PCKReader())
                {
                    bool isValid = verificationReader.OpenFile(
                        outPck,
                        show_NotPCKError: false,
                        readOnlyHeaderGodot4: false,
                        logFileNamesProgress: false,
                        disableExceptions: false,
                        getEncryptionKey: () => new PCKReaderEncryptionKeyResult { KeyBytes = EncryptionKey });

                    if (!isValid)
                        throw new InvalidDataException("封裝後的 PCK 無法重新開啟，已取消取代原始輸出檔。");
                    if (verificationReader.Files.Count != fileList.Count)
                        throw new InvalidDataException("封裝後的 PCK 檔案數量與輸入項目不一致，已取消取代原始輸出檔。");
                }

                // Commit only after the package has been written and successfully re-opened.
                if (File.Exists(finalOutPck))
                    File.Replace(outPck, finalOutPck, null, true);
                else
                    File.Move(outPck, finalOutPck);

                PCKActions.progress?.Log($"PCK 封裝完成！耗時： {(DateTime.UtcNow - start_time).TotalSeconds:F2}s.");
                return true;
            }
            catch (Exception ex)
            {
                PCKActions.progress?.Log(ex);
                return false;
            }
            finally
            {
                binWriter?.Dispose();
                binWriter = null;
                try
                {
                    if (File.Exists(outPck))
                        File.Delete(outPck);
                }
                catch (Exception cleanupException)
                {
                    PCKActions.progress?.Log(cleanupException);
                }
            }
        }

        static long PackStreamEncrypted(BinaryWriter binWriter, long dataSize, IEnumerable<ReadOnlyMemory<byte>> dataBlocks, byte[] key, byte[] md5, Func<bool>? onStep = null)
        {
            if (PCKUtils.BUFFER_MAX_SIZE % mbedTLS.CHUNK_SIZE != 0)
                throw new ArgumentException($"{nameof(PCKUtils.BUFFER_MAX_SIZE)} 必須是 {mbedTLS.CHUNK_SIZE} 的倍數。");

            temp_encryption_output_buffer ??= new byte[PCKUtils.BUFFER_MAX_SIZE];
            var output_buffer = new Memory<byte>(temp_encryption_output_buffer, 0, PCKUtils.BUFFER_MAX_SIZE);

            binWriter.Write(md5);
            binWriter.Write((long)dataSize); // original size

            var iv = new byte[mbedTLS.CHUNK_SIZE];
            RandomNumberGenerator.Fill(iv);

            binWriter.Write(iv);
            long total_size = 0;

            using var mtls = new mbedTLS();

            mtls.set_key(key);

            foreach (var block in dataBlocks)
            {
                if (!mtls.encrypt_cfb(iv, block, output_buffer, out long out_size))
                    throw new CryptographicException("原生 AES 加密失敗。");
                binWriter.Write(output_buffer[..checked((int)out_size)].Span);
                total_size += out_size;

                if (onStep != null)
                {
                    if (!onStep.Invoke())
                        return -1;
                }
            }

            return total_size + ENCRYPTED_HEADER_SIZE;
        }
    }
}
