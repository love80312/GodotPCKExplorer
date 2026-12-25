using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace GodotPCKExplorer
{
    public struct PCKReaderEncryptionKeyResult
    {
        public string? Key;
        public byte[]? KeyBytes;
        public bool IsCancelled;
    }

    public enum PCKExtractNoEncryptionKeyMode
    {
        /// <summary>
        /// Cancel the extraction when encrypted data is encountered
        /// </summary>
        Cancel,
        /// <summary>
        /// Skip encrypted files
        /// </summary>
        Skip,
        /// <summary>
        /// Extract as is, without decryption
        /// </summary>
        AsIs
    }

    public sealed class PCKReader : IDisposable
    {
        // Reuse the strict decoder for every index entry instead of allocating one per file.
        static readonly UTF8Encoding StrictUtf8Encoding = new(false, true);
        BinaryReader? binReader = null;
        // Readers created by OpenFile(path) are owned here. Readers supplied by callers
        // through OpenFile(BinaryReader) remain owned by the caller.
        bool ownsReader = false;
        PCKBundleSource? bundleSource;
        public Dictionary<string, PCKReaderFile> Files = new Dictionary<string, PCKReaderFile>();
        public string PackPath = "";

        public int PCK_FileCount = -1;
        public int PCK_Flags = -1;
        public long PCK_FileBase = 0;
        public long PCK_FileBaseAddressOffset = 0;
        public long PCK_IndexBase = 0;
        public long PCK_IndexBaseAddressOffset = 0;
        public long PCK_StartPosition = 0;
        public long PCK_EndPosition = 0;
        public bool PCK_Embedded = false;
        public bool PCK_ContainsEncryptedFiles = false;
        public bool PCK_ContainsRemovalFiles = false;
        public bool PCK_IsSparseBundle { get; private set; }
        public byte[] PCK_SaltData { get; private set; } = Array.Empty<byte>();
        public string PCK_Salt { get; private set; } = string.Empty;

        public byte[]? ReceivedEncryptionKey { get; private set; } = null;

        public PCKVersion PCK_Version { get; private set; } = new PCKVersion(-1, -1, -1, -1);
        public bool IsOpened { get { return binReader != null; } }

        public bool IsRelativeFileBase
        {
            get => PCK_Flags != -1 && (PCK_Flags & (int)PCKUtils.PCK_FLAG.REL_FILEBASE) != 0;
        }

        public bool IsEncrypted
        {
            get => IsEncryptedIndex || IsEncryptedFiles;
        }
        public bool IsEncryptedIndex
        {
            get => PCK_Flags != -1 && (PCK_Flags & (int)PCKUtils.PCK_FLAG.DIR_ENCRYPTED) != 0;
        }
        public bool IsEncryptedFiles
        {
            get => PCK_ContainsEncryptedFiles;
        }
        public bool IsRemovalFiles
        {
            get => PCK_ContainsRemovalFiles;
        }
        public BinaryReader? ReaderStream
        {
            get => binReader;
        }

        ~PCKReader()
        {
            Close();
        }

        public void Dispose()
        {
            Close();
            GC.SuppressFinalize(this);
        }

        /// <summary>
        /// Close the PCK file and reset the cached values
        /// </summary>
        public void Close()
        {
            if (ownsReader)
                binReader?.Dispose();
            binReader = null;
            ownsReader = false;

            bundleSource?.Dispose();
            bundleSource = null;

            // Dictionary.Clear() keeps its backing arrays. Release unusually large index
            // capacities after closing a pack, without adding work for small dictionaries.
            int previousFileCapacity = Files.EnsureCapacity(0);
            Files.Clear();
            if (previousFileCapacity >= 4096)
                Files.TrimExcess();
            PackPath = "";

            PCK_FileCount = -1;
            PCK_Version = new PCKVersion(-1, -1, -1, -1);
            PCK_Flags = -1;
            PCK_FileBaseAddressOffset = 0;
            PCK_FileBase = 0;
            PCK_IndexBase = 0;
            PCK_IndexBaseAddressOffset = 0;
            PCK_StartPosition = 0;
            PCK_EndPosition = 0;
            PCK_Embedded = false;
            PCK_ContainsEncryptedFiles = false;
            PCK_ContainsRemovalFiles = false;
            PCK_IsSparseBundle = false;
            PCK_SaltData = Array.Empty<byte>();
            PCK_Salt = string.Empty;

            ReceivedEncryptionKey = null;
        }

        byte[]? TryGetEncryptionKey(string operation, Func<PCKReaderEncryptionKeyResult>? getEncryptionKeyFunc = null, bool disableExceptions = false)
        {
            PCKActions.progress?.LogProgress(operation, "封裝包含加密資料，請指定加密金鑰！");
            byte[]? key = null;

            if (getEncryptionKeyFunc != null)
            {
                var res = getEncryptionKeyFunc();
                if (!res.IsCancelled)
                {
                    if (res.KeyBytes != null)
                    {
                        key = res.KeyBytes;
                    }
                    else
                    {
                        key = PCKUtils.HexStringToByteArray(res.Key);
                    }
                }
                else
                {
                    var errStr = "已取消取得加密金鑰。";
                    if (disableExceptions)
                    {
                        PCKActions.progress?.LogProgress(operation, errStr);
                        return null;
                    }
                    else
                        throw new OperationCanceledException(errStr);
                }
            }

            if (key == null)
            {
                var errStr = "加密金鑰為空值。";
                PCKActions.progress?.LogProgress(operation, errStr);
                return null;
                /*
                if (disableExceptions)
                {
                    PCKActions.progress?.LogProgress(operation, errStr);
                    return null;
                }
                else
                    throw new ArgumentNullException(errStr);
                */
            }

            if (key.Length != 256 / 8)
            {
                var errStr = "加密金鑰格式不正確。";
                if (disableExceptions)
                {
                    PCKActions.progress?.LogProgress(operation, errStr);
                    return null;
                }
                else
                    throw new ArgumentOutOfRangeException(errStr);
            }

            ReceivedEncryptionKey = key;
            PCKActions.progress?.LogProgress(operation, "已取得加密金鑰（32 位元組）。");
            return key;
        }

        /// <summary>
        /// Open a PCK file
        /// </summary>
        /// <param name="path">File path</param>
        /// <param name="show_NotPCKError">Show or hide errors that the selected file is not a PCK</param>
        /// <param name="readOnlyHeaderGodot4">In the PCK file for Godot 4, it is possible to read only index (list of contents).</param>
        /// <param name="logFileNamesProgress">Output a list of all the contents of the PCK file.</param>
        /// <param name="disableExceptions">Disable throwing exceptions, useful mainly for debugging.</param>
        /// <param name="getEncryptionKey">Function for obtaining the encryption key. It will be called only if the file has an encrypted index (list of contents).</param>
        /// <param name="cancellationToken">Cancellation token to interrupt the extraction process.</param>
        /// <returns></returns>
        public bool OpenFile(string path, bool show_NotPCKError = true, bool readOnlyHeaderGodot4 = false, bool logFileNamesProgress = true, bool disableExceptions = false, Func<PCKReaderEncryptionKeyResult>? getEncryptionKey = null, CancellationToken? cancellationToken = null)
        {
            BinaryReader? reader = null;
            PCKBundleSource? source = null;

            try
            {
                path = Path.GetFullPath(path);
                string extension = Path.GetExtension(path);
                bool isAndroidArchive = extension.Equals(".apk", StringComparison.OrdinalIgnoreCase) ||
                    extension.Equals(".aab", StringComparison.OrdinalIgnoreCase);
                if (isAndroidArchive && PCKBundleSource.TryOpenAndroidArchive(path, out source, out Stream? sparsePackStream))
                {
                    reader = new BinaryReader(sparsePackStream!, Encoding.UTF8, leaveOpen: false);
                }
                else
                {
                    // Preserve the original behavior for non-sparse APK/AAB files:
                    // after a valid ZIP archive is found without assets.sparsepck,
                    // try reading the whole file as a regular or embedded PCK.
                    reader = new BinaryReader(File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read));
                }
            }
            catch (Exception ex)
            {
                reader?.Dispose();
                source?.Dispose();
                PCKActions.progress?.ShowMessage(ex, MessageType.Error);
                return false;
            }

            BinaryReader openedReader = reader ?? throw new InvalidOperationException("無法建立 PCK 讀取器。");
            bool res = OpenFile(openedReader, show_NotPCKError, readOnlyHeaderGodot4, logFileNamesProgress,
                disableExceptions, getEncryptionKey, cancellationToken, source);
            if (!res)
            {
                openedReader.Dispose();
                source?.Dispose();
                return false;
            }

            PackPath = path;
            ownsReader = true;
            return true;
        }

        /// <summary>
        /// Open a PCK file
        /// </summary>
        /// <param name="fileReader">Any Binary Stream that contains a PCK file. The reading will occur from the current position of the stream. The caller retains ownership and is responsible for disposing it.</param>
        /// <param name="show_NotPCKError">Show or hide errors that the selected file is not a PCK</param>
        /// <param name="readOnlyHeaderGodot4">In the PCK file for Godot 4, it is possible to read only index (list of contents).</param>
        /// <param name="logFileNamesProgress">Output a list of all the contents of the PCK file.</param>
        /// <param name="disableExceptions">Disable throwing exceptions, useful mainly for debugging.</param>
        /// <param name="getEncryptionKey">Function for obtaining the encryption key. It will be called only if the file has an encrypted index (list of contents).</param>
        /// <param name="cancellationToken">Cancellation token to interrupt the extraction process.</param>
        /// <param name="sparseBundleSource">Optional external asset source for a Sparse Bundle. Ownership transfers to this reader after a successful open.</param>
        /// <returns></returns>
        public bool OpenFile(BinaryReader fileReader, bool show_NotPCKError = true, bool readOnlyHeaderGodot4 = false, bool logFileNamesProgress = true, bool disableExceptions = false, Func<PCKReaderEncryptionKeyResult>? getEncryptionKey = null, CancellationToken? cancellationToken = null, PCKBundleSource? sparseBundleSource = null)
        {
            var op = "開啟 PCK";

            Close();

            string file_path = "資料串流";

            if (fileReader == null)
            {
                PCKActions.progress?.ShowMessage("檔案串流為 null。", "錯誤", MessageType.Error);
                return false;
            }

            PCKBundleSource? resolvedBundleSource = sparseBundleSource;
            bool ownsResolvedBundleSource = false;
            string? looseBundlePath = null;
            if (fileReader.BaseStream is FileStream fs)
            {
                file_path = fs.Name;
                if (!string.IsNullOrWhiteSpace(fs.Name))
                    looseBundlePath = fs.Name;
            }

            bool openSucceeded = false;
            MemoryStream? encryptedIndexMemory = null;
            try
            {
                PCKActions.progress?.LogProgress(op, $"正在開啟：{file_path}");
                PCKActions.progress?.LogProgress(op, PCKUtils.UnknownProgressStatus);
                if (!fileReader.BaseStream.CanSeek || !fileReader.BaseStream.CanRead)
                    throw new ArgumentException("PCK 串流必須支援讀取及定位。");
                if (fileReader.BaseStream.Length < sizeof(int))
                    throw new InvalidDataException("輸入串流太短，無法包含完整的 PCK 標頭。");

                int magic = fileReader.ReadInt32();

                if (magic != PCKUtils.PCK_MAGIC)
                {
                    // Check the standard Godot embedded-PCK footer before seeking to the package.
                    long streamLength = fileReader.BaseStream.Length;
                    if (streamLength < 12)
                        throw new InvalidDataException("輸入串流太短，無法包含嵌入式 PCK 尾端資訊。");

                    fileReader.BaseStream.Seek(-4, SeekOrigin.End);
                    magic = fileReader.ReadInt32();
                    if (magic != PCKUtils.PCK_MAGIC)
                    {
                        if (show_NotPCKError)
                            PCKActions.progress?.ShowMessage("不是有效的 Godot PCK 檔案！", "錯誤", MessageType.Error);
                        return false;
                    }

                    fileReader.BaseStream.Seek(-12, SeekOrigin.Current);
                    long embeddedSize = fileReader.ReadInt64();
                    if (embeddedSize <= 0 || embeddedSize > streamLength - 12)
                        throw new InvalidDataException("嵌入式 PCK 尾端資訊包含無效的封裝大小。");

                    long embeddedStart = checked(streamLength - 12 - embeddedSize);
                    if (embeddedStart < 0 || embeddedStart > streamLength - 12 - 4)
                        throw new InvalidDataException("嵌入式 PCK 的起始位址超出輸入檔案範圍。");

                    fileReader.BaseStream.Seek(embeddedStart, SeekOrigin.Begin);
                    magic = fileReader.ReadInt32();
                    if (magic != PCKUtils.PCK_MAGIC)
                    {
                        if (show_NotPCKError)
                            PCKActions.progress?.ShowMessage("不是有效的 Godot PCK 檔案！", "錯誤", MessageType.Error);
                        return false;
                    }

                    PCK_Embedded = true;
                    PCK_StartPosition = embeddedStart;
                    PCK_EndPosition = streamLength - 12;
                }
                else
                {
                    // If regular PCK
                    PCK_StartPosition = 0;
                    PCK_EndPosition = fileReader.BaseStream.Length;
                }

                {
                    int ver_pack = fileReader.ReadInt32();
                    int ver_major = fileReader.ReadInt32();
                    int ver_minor = fileReader.ReadInt32();
                    int ver_revision = fileReader.ReadInt32();

                    PCK_Version = new PCKVersion(ver_pack, ver_major, ver_minor, ver_revision);
                    if (!PCKUtils.IsPCKVersionStructurallySupported(PCK_Version))
                        throw new InvalidDataException($"不支援或不正確的 PCK 版本：{PCK_Version}。");
                }

                PCK_Flags = 0;
                PCK_FileBase = 0;
                PCK_FileBaseAddressOffset = 0;
                PCK_IndexBase = 0;
                PCK_IndexBaseAddressOffset = 0;

                if (PCK_Version.Pack >= (int)PCKUtils.PACK_VERSION.Godot_4)
                {
                    PCK_Flags = fileReader.ReadInt32();
                    const int knownPackFlags = (int)PCKUtils.PCK_FLAG.DIR_ENCRYPTED |
                        (int)PCKUtils.PCK_FLAG.REL_FILEBASE |
                        (int)PCKUtils.PCK_FLAG.SPARSE_BUNDLE;
                    if ((PCK_Flags & ~knownPackFlags) != 0)
                        throw new InvalidDataException($"PCK 標頭包含不支援的旗標：{PCK_Flags}。");
                    PCK_IsSparseBundle = (PCK_Flags & (int)PCKUtils.PCK_FLAG.SPARSE_BUNDLE) != 0;
                    if (PCK_IsSparseBundle &&
                        (PCK_Version.Pack != (int)PCKUtils.PACK_VERSION.Godot_4_7 ||
                         !PCKUtils.IsVersionInAllowedLimits(PCK_Version)))
                        throw new InvalidDataException("Sparse Bundle 需要 Godot 4.7 以上支援的 PCK 格式版本 4。");

                    if (PCK_IsSparseBundle && resolvedBundleSource == null && looseBundlePath != null)
                    {
                        resolvedBundleSource = new PCKBundleSource(looseBundlePath);
                        ownsResolvedBundleSource = true;
                    }

                    PCK_FileBaseAddressOffset = fileReader.BaseStream.Position;
                    PCK_FileBase = fileReader.ReadInt64();

                    // Sparse Bundle entries are external assets and do not use file_base.
                    // Keep the raw header value for inspection, but do not apply embedded-PCK
                    // address adjustment to a value that is deliberately unused.
                    // Must always be true after 4.5 for regular PCK files.
                    // https://github.com/godotengine/godot/pull/105757#issuecomment-2832209137
                    // e8a02152c46ba3ddb8a2520ae6b4fa61059581de
                    if (!PCK_IsSparseBundle &&
                        (IsRelativeFileBase || PCK_Version.Pack >= (int)PCKUtils.PACK_VERSION.Godot_4_5))
                    {
                        PCK_FileBase = checked(PCK_FileBase + PCK_StartPosition);
                    }

                    if (PCK_Version.Pack >= (int)PCKUtils.PACK_VERSION.Godot_4_5)
                    {
                        PCK_IndexBaseAddressOffset = fileReader.BaseStream.Position;
                        PCK_IndexBase = checked(fileReader.ReadInt64() + PCK_StartPosition);
                    }
                }

                if (!PCK_IsSparseBundle && PCK_Version.Pack >= (int)PCKUtils.PACK_VERSION.Godot_4 &&
                    (PCK_FileBase < PCK_StartPosition || PCK_FileBase > PCK_EndPosition))
                    throw new InvalidDataException("PCK 資料基底位址超出封裝範圍。");

                PCKActions.progress?.LogProgress(op, $"版本：{PCK_Version.Pack}.{PCK_Version.Major}.{PCK_Version.Minor}.{PCK_Version.Revision}，旗標：{PCK_Flags}");

                PCK_SaltData = Array.Empty<byte>();
                PCK_Salt = string.Empty;
                if (PCK_IsSparseBundle && IsEncryptedIndex &&
                    PCK_Version.Pack == (int)PCKUtils.PACK_VERSION.Godot_4_7)
                {
                    // Godot 4.7 stores the 32-byte sparse asset salt in the first
                    // half of the 64-byte reserved header, immediately after dir_offset.
                    PCK_SaltData = fileReader.ReadBytes(32);
                    if (PCK_SaltData.Length != 32)
                        throw new EndOfStreamException("Sparse Bundle 的 salt 標頭資料不完整。");
                    PCK_Salt = Encoding.Latin1.GetString(PCK_SaltData);

                    byte[] reservedTail = fileReader.ReadBytes(32);
                    if (reservedTail.Length != 32)
                        throw new EndOfStreamException("PCK 標頭資料不完整。");
                }
                else
                {
                    byte[] reservedHeader = fileReader.ReadBytes(16 * sizeof(int));
                    if (reservedHeader.Length != 16 * sizeof(int))
                        throw new EndOfStreamException("PCK 標頭資料不完整。");
                }

                if (PCK_Version.Pack < (int)PCKUtils.PACK_VERSION.Godot_4_5)
                {
                    PCK_IndexBaseAddressOffset = -1;
                    PCK_IndexBase = fileReader.BaseStream.Position;
                }

                // Starting with PackV3 (Godot 4.5) Index (Directory) has been moved to the bottom of the PCK.
                if (PCK_IndexBase < PCK_StartPosition || PCK_IndexBase > PCK_EndPosition - sizeof(int))
                    throw new InvalidDataException("PCK 索引位址超出封裝範圍。");
                fileReader.BaseStream.Seek(PCK_IndexBase, SeekOrigin.Begin);

                PCK_FileCount = fileReader.ReadInt32();
                if (PCK_FileCount < 0)
                    throw new InvalidDataException("PCK 檔案數量不可為負數。");
                PCKActions.progress?.LogProgress(op, $"檔案數量：{PCK_FileCount}");

                if (readOnlyHeaderGodot4 && PCK_Version.Pack >= (int)PCKUtils.PACK_VERSION.Godot_4)
                {
                    PCKActions.progress?.LogProgress(op, 100);
                    PCKActions.progress?.LogProgress(op, "未讀取檔案索引，作業已完成！");
                    PackPath = file_path;
                    binReader = fileReader;
                    bundleSource = resolvedBundleSource;
                    openSucceeded = true;
                    return true;
                }

                // Every index entry needs at least a path length, path terminator area, offset, size, MD5 and optional flags.
                long remainingIndexBytes = PCK_EndPosition - fileReader.BaseStream.Position;
                if (remainingIndexBytes < 0 || PCK_FileCount > remainingIndexBytes / (4 + 8 + 8 + 16 + (PCK_Version.Pack >= (int)PCKUtils.PACK_VERSION.Godot_4 ? 4 : 0)))
                    throw new InvalidDataException("宣告的 PCK 檔案數量超出剩餘索引資料可容納的範圍。");

                byte[]? encryption_key = null;
                if (PCK_Version.Pack >= (int)PCKUtils.PACK_VERSION.Godot_4)
                {
                    if (IsEncrypted)
                    {
                        // Throw Exception on error or return null
                        encryption_key = TryGetEncryptionKey(op, getEncryptionKey, disableExceptions);

                        if (encryption_key == null)
                        {
                            PCKActions.progress?.LogProgress(op, "未取得加密金鑰，無法繼續處理此 PCK。");
                            return false;
                        }
                    }
                }

                BinaryReader tmp_reader = fileReader;

                if (IsEncryptedIndex)
                {
                    // Index should be read as a single buffer here
                    var mem = encryptedIndexMemory = new MemoryStream();
                    using (var reader = new PCKEncryptedFileReader(fileReader, encryption_key ?? throw new NullReferenceException(nameof(encryption_key))))
                    {
                        if (reader.TotalFileSize > PCK_EndPosition - reader.StartPosition)
                            throw new InvalidDataException("加密的 PCK 索引超出封裝範圍。");
                        if (reader.DataSize > int.MaxValue)
                            throw new InvalidDataException("解密後的 PCK 索引過大，無法載入記憶體。");

                        long decodedIndexBytes = 0;
                        long decodedIndexProgressInterval = Math.Max(1L, reader.DataSize / 100L);
                        foreach (var chunk in reader.ReadDencryptedBlocks())
                        {
                            mem.Write(chunk.Span);
                            decodedIndexBytes += chunk.Length;
                            if (decodedIndexBytes >= reader.DataSize || decodedIndexBytes % decodedIndexProgressInterval < chunk.Length)
                            {
                                int progressPercent = 10 + (int)Math.Min(10L, decodedIndexBytes * 10L / Math.Max(1L, reader.DataSize));
                                PCKActions.progress?.LogProgress(op, progressPercent);
                            }

                            if (cancellationToken?.IsCancellationRequested ?? false)
                                throw new OperationCanceledException();
                        }

                        // Verify the decoded index incrementally so a very large encrypted
                        // directory remains cancellable while its MD5 is calculated.
                        mem.Position = 0;
                        byte[] dec_md5;
                        using (var md5_crypto = MD5.Create())
                        {
                            byte[] hashBuffer = new byte[PCKUtils.BUFFER_MAX_SIZE];
                            long hashedBytes = 0;
                            long hashProgressInterval = Math.Max(1L, reader.DataSize / 20L);
                            int read;
                            while ((read = mem.Read(hashBuffer, 0, hashBuffer.Length)) > 0)
                            {
                                md5_crypto.TransformBlock(hashBuffer, 0, read, null, 0);
                                hashedBytes += read;
                                if (hashedBytes >= reader.DataSize || hashedBytes % hashProgressInterval < read)
                                {
                                    int progressPercent = 20 + (int)Math.Min(5L, hashedBytes * 5L / Math.Max(1L, reader.DataSize));
                                    PCKActions.progress?.LogProgress(op, progressPercent);
                                }
                                if (cancellationToken?.IsCancellationRequested ?? false)
                                    throw new OperationCanceledException();
                            }
                            md5_crypto.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                            dec_md5 = md5_crypto.Hash ?? throw new CryptographicException("無法計算解密索引的 MD5。");
                        }

                        if (!reader.MD5.SequenceEqual(dec_md5))
                        {
                            if (disableExceptions)
                            {
                                PCKActions.progress?.LogProgress(op, "作業已取消：解密後的索引資料 MD5 雜湊值不正確。");
                                return false;
                            }
                            else
                            {
                                throw new CryptographicException("解密後的索引資料 MD5 雜湊值不正確。");
                            }
                        }
                    }
                    mem.Position = 0;
                    tmp_reader = new BinaryReader(mem);
                }

                // Pre-size the temporary index list once. This avoids repeated backing-array
                // growth for packs containing very large file counts.
                List<PCKReaderFile> tmp_files = new List<PCKReaderFile>(PCK_FileCount);
                bool containsEncryptedFiles = false;
                bool containsRemovalFiles = false;
                int progressInterval = Math.Max(1, PCK_FileCount / 100);
                int parseProgressStart = IsEncryptedIndex ? 25 : 0;
                int parseProgressRange = IsEncryptedIndex ? 65 : 85;
                for (int i = 0; i < PCK_FileCount; i++)
                {
                    int path_size = tmp_reader.ReadInt32();
                    const int fixedEntryBytes = 8 + 8 + 16 + 4;
                    int requiredTrailingBytes = PCK_Version.Pack >= (int)PCKUtils.PACK_VERSION.Godot_4 ? fixedEntryBytes : fixedEntryBytes - 4;
                    long remaining = tmp_reader.BaseStream.Length - tmp_reader.BaseStream.Position;
                    if (path_size <= 0 || path_size > 1024 * 1024 || path_size > remaining - requiredTrailingBytes)
                        throw new InvalidDataException($"PCK 索引第 {i} 筆項目的路徑長度無效。");
                    byte[] pathBytes = tmp_reader.ReadBytes(path_size);
                    if (pathBytes.Length != path_size)
                        throw new EndOfStreamException("讀取檔案路徑時，PCK 索引資料已提前結束。");
                    string path;
                    try
                    {
                        path = StrictUtf8Encoding.GetString(pathBytes);
                        // PCK indices from legacy Godot 2/3 and newer Godot 4 builds
                        // can contain trailing NUL terminator/alignment bytes. They are
                        // outside the virtual path; embedded NUL characters remain invalid.
                        path = path.TrimEnd('\0');
                    }
                    catch (DecoderFallbackException ex)
                    {
                        throw new InvalidDataException($"PCK 索引第 {i} 筆項目的路徑不是有效的 UTF-8。", ex);
                    }
                    if (path.IndexOf('\0') >= 0)
                        throw new InvalidDataException($"PCK 索引第 {i} 筆項目的路徑包含 Null 字元。");
                    if (string.IsNullOrWhiteSpace(path))
                        throw new InvalidDataException($"PCK 索引第 {i} 筆項目的路徑為空。");
                    PCKUtils.ValidatePCKVirtualPath(path);
                    long pos_of_ofs = tmp_reader.BaseStream.Position;
                    long storedOffset = tmp_reader.ReadInt64();
                    long ofs = PCK_IsSparseBundle ? 0 : checked(storedOffset + PCK_FileBase);
                    long size = tmp_reader.ReadInt64();
                    byte[] md5 = tmp_reader.ReadBytes(16);
                    if (md5.Length != 16)
                        throw new EndOfStreamException("讀取 MD5 值時，PCK 索引資料已提前結束。");
                    if (size < 0)
                        throw new InvalidDataException($"PCK 項目「{path}」的大小為負數。");

                    int flags = 0;
                    if (PCK_Version.Pack >= (int)PCKUtils.PACK_VERSION.Godot_4)
                    {
                        flags = tmp_reader.ReadInt32();
                    }

                    if (PCK_Version.Pack >= (int)PCKUtils.PACK_VERSION.Godot_4 && (flags & ~((int)PCKUtils.PCK_FILE.FLAG_ENCRYPTED | (int)PCKUtils.PCK_FILE.FLAG_REMOVAL)) != 0)
                        throw new InvalidDataException($"PCK 項目「{path}」包含不支援的檔案旗標。");

                    if (!PCK_IsSparseBundle)
                    {
                        if (size > 0)
                        {
                            if (ofs < PCK_StartPosition || ofs > PCK_EndPosition || size > PCK_EndPosition - ofs)
                                throw new InvalidDataException($"PCK 項目「{path}」的資料位址超出封裝範圍。");
                        }
                        else if (ofs < 0 || ofs > PCK_EndPosition)
                        {
                            throw new InvalidDataException($"空白 PCK 項目「{path}」的偏移位址無效。");
                        }
                    }

                    if (logFileNamesProgress)
                        PCKActions.progress?.LogProgress(op, $"{path}\n大小：{size}，旗標：{flags}");

                    if (PCK_IsSparseBundle && resolvedBundleSource == null)
                        throw new InvalidDataException("此 Sparse Bundle 需要外部資產來源；請從原始資料夾、APK 或 AAB 開啟。");

                    var pckFile = new PCKReaderFile(
                        fileReader, path, ofs, pos_of_ofs, size, md5, flags, PCK_Version,
                        PCK_IsSparseBundle ? resolvedBundleSource : null, PCK_Salt);
                    containsEncryptedFiles |= pckFile.IsEncrypted;
                    containsRemovalFiles |= pckFile.IsRemoval;
                    if (PCK_IsSparseBundle ? !pckFile.IsRemoval : size > 0)
                    {
                        // Sparse bundles store every live file externally, including
                        // zero-length files. Removal records intentionally have no asset.
                        long actualSize = pckFile.ActualSize;
                        if (PCK_IsSparseBundle)
                        {
                            // ActualSize validates the external asset's exact encoded length.
                            if (actualSize < size)
                                throw new InvalidDataException($"Sparse Bundle 項目「{path}」的資產長度無效。");
                        }
                        else if (actualSize < size || actualSize > PCK_EndPosition - ofs)
                        {
                            throw new InvalidDataException($"PCK 項目「{path}」的編碼資料長度無效。");
                        }
                    }
                    tmp_files.Add(pckFile);

                    // Report progress after the current entry and its referenced data
                    // have passed validation. This remains enabled when verbose path
                    // logging is disabled by the UI.
                    if ((i + 1) % progressInterval == 0 || i == PCK_FileCount - 1)
                    {
                        int progressPercent = parseProgressStart +
                            (int)(((long)(i + 1) * parseProgressRange) / Math.Max(1, PCK_FileCount));
                        PCKActions.progress?.LogProgress(op, progressPercent);
                    }

                    if (cancellationToken?.IsCancellationRequested ?? false)
                    {
                        if (disableExceptions)
                        {
                            PCKActions.progress?.LogProgress(op, "作業已取消");
                            return false;
                        }
                        else
                            throw new OperationCanceledException();
                    }
                }

                // Most PCKs contain no duplicate paths. Build only one set for the
                // common case and allocate the per-path counter dictionary only when
                // a duplicate actually exists. Keep cancellation active during these
                // potentially large post-parse passes as well.
                var reservedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                reservedPaths.EnsureCapacity(tmp_files.Count);
                int maintenanceInterval = Math.Max(1, tmp_files.Count / 100);
                for (int i = 0; i < tmp_files.Count; i++)
                {
                    reservedPaths.Add(tmp_files[i].FilePath);
                    if ((i + 1) % maintenanceInterval == 0 || i == tmp_files.Count - 1)
                    {
                        int progressPercent = 85 + (int)(((long)(i + 1) * 5) / Math.Max(1, tmp_files.Count));
                        PCKActions.progress?.LogProgress(op, progressPercent);
                    }
                    if (cancellationToken?.IsCancellationRequested ?? false)
                        throw new OperationCanceledException();
                }

                if (reservedPaths.Count != tmp_files.Count)
                {
                    // Keep every resulting key unique, including collisions with files
                    // already named "duplicate_N" in the package. Preserve the existing
                    // reverse-order naming behavior for duplicate entries.
                    var duplicateCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    for (int i = tmp_files.Count - 1; i >= 0; i--)
                    {
                        string originalPath = tmp_files[i].FilePath;
                        if (!duplicateCounts.TryGetValue(originalPath, out int count))
                        {
                            duplicateCounts.Add(originalPath, 1);
                        }
                        else
                        {
                            string extension = Path.GetExtension(originalPath);
                            string stem = originalPath.Substring(0, originalPath.Length - extension.Length);
                            string candidate;
                            do
                            {
                                candidate = $"{stem}.duplicate_{count++}{extension}";
                            }
                            while (reservedPaths.Contains(candidate));

                            duplicateCounts[originalPath] = count;
                            reservedPaths.Add(candidate);
                            tmp_files[i].FilePath = candidate;
                            if (logFileNamesProgress)
                                PCKActions.progress?.LogProgress(op, $"發現重複檔案，將重新命名：「{originalPath}」→「{candidate}」");
                        }

                        if ((tmp_files.Count - i) % maintenanceInterval == 0 || i == 0)
                        {
                            int progressPercent = 90 + (int)(((long)(tmp_files.Count - i) * 5) / Math.Max(1, tmp_files.Count));
                            PCKActions.progress?.LogProgress(op, progressPercent);
                        }
                        if (cancellationToken?.IsCancellationRequested ?? false)
                            throw new OperationCanceledException();
                    }
                }

                // The path set is no longer needed after duplicate resolution. Release
                // its large backing arrays before allocating the final dictionary so
                // peak memory stays lower for packs with hundreds of thousands of files.
                reservedPaths.Clear();
                reservedPaths.TrimExcess();

                Files.EnsureCapacity(tmp_files.Count);
                for (int i = 0; i < tmp_files.Count; i++)
                {
                    PCKReaderFile file = tmp_files[i];
                    if (!Files.TryAdd(file.FilePath, file))
                        throw new InvalidDataException($"無法為重複的 PCK 路徑指派唯一檔名：{file.FilePath}");

                    if ((i + 1) % maintenanceInterval == 0 || i == tmp_files.Count - 1)
                    {
                        int progressPercent = 95 + (int)(((long)(i + 1) * 5) / Math.Max(1, tmp_files.Count));
                        PCKActions.progress?.LogProgress(op, progressPercent);
                    }
                    if (cancellationToken?.IsCancellationRequested ?? false)
                        throw new OperationCanceledException();
                }

                if (IsEncryptedIndex)
                {
                    tmp_reader.Close();
                    tmp_reader.Dispose();
                }

                PCKActions.progress?.LogProgress(op, "已完成！");
                PCKActions.progress?.LogProgress(op, 100);
                PackPath = file_path;
                binReader = fileReader;
                bundleSource = resolvedBundleSource;
                PCK_ContainsEncryptedFiles = containsEncryptedFiles;
                PCK_ContainsRemovalFiles = containsRemovalFiles;
                openSucceeded = true;
                return true;
            }
            catch (OperationCanceledException)
            {
                // Cancellation is an expected user action, not a malformed PCK error.
                binReader = null;
                ownsReader = false;
                Close();
                PCKActions.progress?.LogProgress(op, "作業已取消。");
                return false;
            }
            catch (Exception ex)
            {
                // Do not dispose caller-owned streams here. OpenFile(path) owns and
                // disposes its own reader when this method returns false.
                binReader = null;
                ownsReader = false;
                Close();

                PCKActions.progress?.ShowMessage($"無法讀取 PCK 檔案：「{file_path}」\n" + ex.Message, "錯誤", MessageType.Error);
                PCKActions.progress?.Log(ex);
                return false;
            }
            finally
            {
                encryptedIndexMemory?.Dispose();
                if (!openSucceeded && ownsResolvedBundleSource)
                    resolvedBundleSource?.Dispose();
            }
        }

        /// <summary>
        /// Extract files from an open PCK
        /// </summary>
        /// <param name="folder">Extraction Folder</param>
        /// <param name="overwriteExisting">Overwrite existing files</param>
        /// <param name="checkMD5">Whether to check the MD5 of exported files</param>
        /// <param name="getEncryptionKey">If the Encryption Key has not been received after opening the PCK, this function will be called. This function will also be called if the previous attempt to decrypt the file failed.</param>
        /// <param name="cancellationToken">Cancellation token to interrupt the extraction process.</param>
        /// <returns><c>true</c> if successful</returns>
        public bool ExtractAllFiles(out List<string> extractedFiles, out List<string> failedFiles, string folder, bool overwriteExisting = true, bool checkMD5 = true, Func<PCKReaderEncryptionKeyResult>? getEncryptionKey = null, PCKExtractNoEncryptionKeyMode noKeyMode = PCKExtractNoEncryptionKeyMode.Cancel, CancellationToken? cancellationToken = null)
        {
            return ExtractFiles(Files.Keys.ToList(), out extractedFiles, out failedFiles, folder, overwriteExisting, checkMD5, getEncryptionKey, noKeyMode, cancellationToken);
        }

        /// <summary>
        /// Extract files from an open PCK
        /// </summary>
        /// <param name="names">File names inside PCK</param>
        /// <param name="folder">Extraction Folder</param>
        /// <param name="overwriteExisting">Overwrite existing files</param>
        /// <param name="checkMD5">Whether to check the MD5 of exported files</param>
        /// <param name="getEncryptionKey">If the Encryption Key has not been received after opening the PCK, this function will be called. This function will also be called if the previous attempt to decrypt the file failed.</param>
        /// <param name="cancellationToken">Cancellation token to interrupt the extraction process.</param>
        /// <returns><c>true</c> if successful</returns>
        public bool ExtractFiles(IEnumerable<string> names, out List<string> extractedFiles, out List<string> failedFiles, string folder, bool overwriteExisting = true, bool checkMD5 = true, Func<PCKReaderEncryptionKeyResult>? getEncryptionKey = null, PCKExtractNoEncryptionKeyMode noKeyMode = PCKExtractNoEncryptionKeyMode.Cancel, CancellationToken? cancellationToken = null)
        {
            if (names == null)
                throw new ArgumentNullException(nameof(names));
            var nameList = names.ToList();
            names = nameList;

            var start_time = DateTime.UtcNow;

            var op = "解壓檔案";
            extractedFiles = new List<string>();
            failedFiles = new List<string>();

            int files_count = nameList.Count;

            if (files_count == 0)
            {
                PCKActions.progress?.ShowMessage("要解壓的檔案清單是空的。", "錯誤", MessageType.Error);
                return false;
            }

            try
            {
                PCKActions.progress?.LogProgress(op, "已開始");
                PCKActions.progress?.LogProgress(op, $"輸出資料夾：{folder}");

                string basePath = folder;
                byte[]? encryption_key = null;

                int count = 0;
                double one_file_in_progress_line = 1.0 / files_count;

                if (IsEncryptedFiles && names.Any(name => Files.TryGetValue(name, out var file) && file.IsEncrypted))
                {
                    if (encryption_key == null)
                    {
                        if (ReceivedEncryptionKey == null)
                        {
                            // Throw Exception on error or return null
                            encryption_key = TryGetEncryptionKey(op, getEncryptionKey);

                            if (encryption_key == null)
                            {
                                ReceivedEncryptionKey = null;

                                switch (noKeyMode)
                                {
                                    case PCKExtractNoEncryptionKeyMode.Cancel:
                                        // Add all of the following files as failed
                                        failedFiles.AddRange(names.Skip(count));
                                        PCKActions.progress?.ShowMessage("未取得加密金鑰。\n無法繼續處理此 PCK。", "錯誤", MessageType.Error, PCKMessageBoxButtons.OK);
                                        return false;
                                    case PCKExtractNoEncryptionKeyMode.Skip:
                                        PCKActions.progress?.LogProgress(op, "未取得加密金鑰，將略過所有加密檔案。");
                                        break;
                                    case PCKExtractNoEncryptionKeyMode.AsIs:
                                        PCKActions.progress?.LogProgress(op, "未取得加密金鑰，將直接擷取所有加密檔案，不進行解密。");
                                        break;
                                    default:
                                        throw new NotImplementedException("不支援的無金鑰處理模式。");
                                }
                            }
                        }
                        else
                        {
                            PCKActions.progress?.LogProgress(op, "正在使用已暫存的加密金鑰（32 位元組）。");
                            encryption_key = ReceivedEncryptionKey;
                        }
                    }
                }

                // TODO Multithreading would greatly speed up extraction.
                foreach (var path in names)
                {
                    if (cancellationToken?.IsCancellationRequested ?? false)
                        return false;

                    if (path != null)
                    {
                        if (!Files.ContainsKey(path))
                        {
                            var res = PCKActions.progress?.ShowMessage($"PCK 中找不到檔案：{path}", "錯誤", MessageType.Error, PCKMessageBoxButtons.OKCancel);
                            if (res == PCKDialogResult.Cancel)
                                return false;

                            continue;
                        }

                        PCKReaderFile file = Files[path];
                        PCKActions.progress?.LogProgress(op, file.FilePath);

                        void upd(int p)
                        {
                            PCKActions.progress?.LogProgress(op, (int)(((double)count / files_count * 100) + (p * one_file_in_progress_line)));
                        }
                        file.OnProgress += upd;

                        if (file.ExtractFile(basePath, out string extractedPath, out bool skippedExisted, overwriteExisting, encryption_key, noKeyMode, cancellationToken, checkMD5))
                        {
                            extractedFiles.Add(extractedPath);
                        }
                        else
                        {
                            if (file.lastExtractionIsFailedWithException)
                            {
                                // A failed decrypt/MD5 check can mean that the cached key is wrong.
                                // Do not keep reusing it for a subsequent extraction attempt.
                                if (file.IsEncrypted)
                                    ReceivedEncryptionKey = null;
                                failedFiles.AddRange(names.Skip(count));
                                file.OnProgress -= upd;
                                return false;
                            }
                            else if (!file.IsEncrypted || (file.IsEncrypted && noKeyMode == PCKExtractNoEncryptionKeyMode.Cancel))
                            {
                                failedFiles.AddRange(names.Skip(count));
                                ReceivedEncryptionKey = null;
                                file.OnProgress -= upd;
                                return false;
                            }
                            else
                            {
                                failedFiles.Add(path);
                            }
                        }

                        file.OnProgress -= upd;
                    }

                    count++;
                    PCKActions.progress?.LogProgress(op, (int)((double)count / files_count * 100));

                    if (cancellationToken?.IsCancellationRequested ?? false)
                        return false;
                }

                PCKActions.progress?.LogProgress(op, 100);
                PCKActions.progress?.LogProgress(op, $"已完成！耗時： {(DateTime.UtcNow - start_time).TotalSeconds:F2}s.");
                return true;
            }
            catch (Exception ex)
            {
                PCKActions.progress?.ShowMessage(ex, MessageType.Error);
                return false;
            }
            finally
            {
            }
        }

        /// <summary>
        /// Create a copy of the currently opened PCK file as a separate file.
        /// </summary>
        /// <param name="outPath">Output file name</param>
        /// <param name="cancellationToken">Cancellation token to interrupt the extraction process.</param>
        /// <returns><c>true</c> if successful</returns>
        public bool RipPCKFileFromExe(string outPath, CancellationToken? cancellationToken = null)
        {
            if (PCK_IsSparseBundle)
            {
                PCKActions.progress?.ShowMessage("Sparse Bundle 的檔案內容位於外部資產，不能只擷取索引並當成一般 PCK 使用。", "錯誤", MessageType.Error);
                return false;
            }
            if (!PCK_Embedded)
            {
                PCKActions.progress?.ShowMessage("此檔案不含嵌入式 PCK。", "錯誤", MessageType.Error);
                return false;
            }
            if (binReader == null)
            {
                PCKActions.progress?.ShowMessage("PCK 檔案尚未開啟或已關閉。", "錯誤", MessageType.Error);
                return false;
            }

            var op = "從 EXE 擷取 PCK";
            string finalPath = Path.GetFullPath(outPath);
            if (binReader.BaseStream is FileStream sourceFile &&
                string.Equals(Path.GetFullPath(sourceFile.Name), finalPath,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            {
                PCKActions.progress?.ShowMessage("擷取出的 PCK 不可覆寫來源執行檔。", "錯誤", MessageType.Error);
                return false;
            }
            string? workingPath = null;
            BinaryWriter? file = null;
            try
            {
                PCKActions.progress?.LogProgress(op, "已開始");
                string dir = Path.GetDirectoryName(finalPath) ?? throw new ArgumentException("輸出檔案路徑沒有上層資料夾。", nameof(outPath));
                Directory.CreateDirectory(dir);
                workingPath = Path.Combine(dir, ".godotpck-" + Guid.NewGuid().ToString("N") + ".tmp");
                file = new BinaryWriter(File.Open(workingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None));

                long size = PCK_EndPosition - PCK_StartPosition;
                if (size < 0)
                    throw new InvalidDataException("嵌入式 PCK 的資料範圍無效。");

                long written = 0;
                foreach (var block in PCKUtils.ReadStreamAsMemoryBlocks(binReader.BaseStream, PCK_StartPosition, PCK_EndPosition))
                {
                    file.Write(block.Span);
                    written += block.Length;
                    if (size > 0)
                        PCKActions.progress?.LogProgress(op, (int)((double)written / size * 100));

                    if (cancellationToken?.IsCancellationRequested ?? false)
                        return false;
                }

                // Fix the offsets to reflect the standalone PCK starting at address zero.
                if (PCK_Version.Pack <= (int)PCKUtils.PACK_VERSION.Godot_3)
                {
                    foreach (var entry in Files.Values)
                    {
                        file.BaseStream.Seek(entry.PositionOfOffsetValue - PCK_StartPosition, SeekOrigin.Begin);
                        file.Write(entry.Offset - PCK_StartPosition);
                    }
                }
                else if (!IsRelativeFileBase)
                {
                    file.BaseStream.Seek(PCK_FileBaseAddressOffset - PCK_StartPosition, SeekOrigin.Begin);
                    file.Write(PCK_FileBase - PCK_StartPosition);
                }

                if (cancellationToken?.IsCancellationRequested ?? false)
                    return false;

                file.Flush();
                file.Dispose();
                file = null;
                if (File.Exists(finalPath))
                    File.Replace(workingPath, finalPath, null, true);
                else
                    File.Move(workingPath, finalPath);
                workingPath = null;

                PCKActions.progress?.LogProgress(op, 100);
                PCKActions.progress?.LogProgress(op, "已完成！");
                return true;
            }
            catch (Exception ex)
            {
                PCKActions.progress?.ShowMessage(ex, MessageType.Error);
                PCKActions.progress?.Log(ex);
                return false;
            }
            finally
            {
                file?.Dispose();
                if (workingPath != null)
                {
                    try { File.Delete(workingPath); }
                    catch (Exception cleanupException) { PCKActions.progress?.Log(cleanupException); }
                }
            }
        }

        /// <summary>
        /// Merge the currently open PCK file into any other file.
        /// </summary>
        /// <param name="exePath">The path to any file. Usually <c>.exe</c> or unix binary file.</param>
        /// <param name="cancellationToken">Cancellation token to interrupt the extraction process.</param>
        /// <returns><c>true</c> if successful</returns>
        public bool MergePCKFileIntoExe(string exePath, CancellationToken? cancellationToken = null)
        {
            if (PCK_IsSparseBundle)
            {
                PCKActions.progress?.ShowMessage("Sparse Bundle 的檔案內容位於外部資產；目前不支援將索引單獨合併至 EXE。", "錯誤", MessageType.Error);
                return false;
            }
            if (binReader == null)
            {
                PCKActions.progress?.ShowMessage("PCK 檔案尚未開啟或已關閉。", "錯誤", MessageType.Error);
                return false;
            }

            var op = "將 PCK 合併至 EXE";
            string finalPath = Path.GetFullPath(exePath);
            string? workingPath = null;
            BinaryWriter? file = null;
            try
            {
                PCKActions.progress?.LogProgress(op, "已開始");

                using (var p = new PCKReader())
                {
                    if (p.OpenFile(finalPath, false, logFileNamesProgress: false))
                    {
                        PCKActions.progress?.ShowMessage("此檔案已包含嵌入式 PCK。", "錯誤", MessageType.Error);
                        return false;
                    }
                }

                string dir = Path.GetDirectoryName(finalPath) ?? throw new ArgumentException("執行檔路徑沒有上層資料夾。", nameof(exePath));
                workingPath = Path.Combine(dir, ".godotpck-" + Guid.NewGuid().ToString("N") + ".tmp");
                File.Copy(finalPath, workingPath, false);
                file = new BinaryWriter(File.Open(workingPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None));
                file.BaseStream.Seek(0, SeekOrigin.End);

                var embed_start = file.BaseStream.Position;
                PCKUtils.AddPadding(file, PCKUtils.GetPaddingToAlignment(file.BaseStream.Position, 8));

                long pck_start = file.BaseStream.Position;
                long size = PCK_EndPosition - PCK_StartPosition;
                if (size < 0)
                    throw new InvalidDataException("來源 PCK 的資料範圍無效。");
                long offset_delta = pck_start - PCK_StartPosition;

                long written = 0;
                foreach (var block in PCKUtils.ReadStreamAsMemoryBlocks(binReader.BaseStream, PCK_StartPosition, PCK_EndPosition))
                {
                    file.Write(block.Span);
                    written += block.Length;
                    if (size > 0)
                        PCKActions.progress?.LogProgress(op, (int)((double)written / size * 100));

                    if (cancellationToken?.IsCancellationRequested ?? false)
                        return false;
                }

                long embed_end = file.BaseStream.Position - embed_start + 12;
                PCKUtils.AddPadding(file, PCKUtils.GetPaddingToAlignment(embed_end, 8));
                long pck_size = file.BaseStream.Position - pck_start;
                file.Write((long)pck_size);
                file.Write((int)PCKUtils.PCK_MAGIC);

                // Fix addresses in the copied executable, never in the original file.
                if (PCK_Version.Pack <= (int)PCKUtils.PACK_VERSION.Godot_3)
                {
                    foreach (var entry in Files.Values)
                    {
                        file.BaseStream.Seek(entry.PositionOfOffsetValue + offset_delta, SeekOrigin.Begin);
                        file.Write(entry.Offset + offset_delta);
                    }
                }
                else if (!IsRelativeFileBase)
                {
                    // The PCK bytes start at pck_start, which may differ from embed_start
                    // because the host executable is aligned before the PCK is appended.
                    // Translate both the copied header-field location and absolute FileBase
                    // by the same source-to-destination offset delta. This also handles an
                    // input PCK that was already embedded in another executable.
                    file.BaseStream.Seek(checked(PCK_FileBaseAddressOffset + offset_delta), SeekOrigin.Begin);
                    file.Write(checked(PCK_FileBase + offset_delta));
                }

                if (cancellationToken?.IsCancellationRequested ?? false)
                    return false;

                file.Flush();
                file.Dispose();
                file = null;
                File.Replace(workingPath, finalPath, null, true);
                workingPath = null;

                PCKActions.progress?.LogProgress(op, 100);
                PCKActions.progress?.LogProgress(op, "已完成！");
                return true;
            }
            catch (Exception ex)
            {
                PCKActions.progress?.Log(ex);
                PCKActions.progress?.ShowMessage(ex, MessageType.Error);
                return false;
            }
            finally
            {
                file?.Dispose();
                if (workingPath != null)
                {
                    try { File.Delete(workingPath); }
                    catch (Exception cleanupException) { PCKActions.progress?.Log(cleanupException); }
                }
            }
        }
    }

    public sealed class PCKReaderFile
    {
        internal readonly BinaryReader StreamReader;
        /// <summary>
        /// The name of the file in the package hierarchy.
        /// </summary>
        public string FilePath;
        /// <summary>
        /// File offset inside the package.
        /// </summary>
        public long Offset;
        /// <summary>
        /// Required for manipulating addresses.
        /// </summary>
        public long PositionOfOffsetValue;
        /// <summary>
        /// Original file size.
        /// </summary>
        public long Size;
        /// <summary>
        /// Actual file size inside the package. Including encrypted header.
        /// This size is calculated at the first request.
        /// </summary>

        public bool lastExtractionIsFailedWithException = false;
        public bool lastExtractionWasRawEncrypted = false;

        public long ActualSize
        {
            get
            {
                if (_actualSize == -2)
                {
                    if (IsSparseBundle)
                    {
                        PCKBundleSource source = bundleSource
                            ?? throw new InvalidOperationException("此檔案沒有 Sparse Bundle 外部資產來源。");
                        long assetLength = source.GetAssetLength(sparseAssetVirtualPath, bundleSalt);
                        if (IsEncrypted)
                        {
                            // Only the fixed-size header is needed to validate the encrypted
                            // frame. In APK/AAB ZIPs, do not copy every large asset to a temp
                            // file merely to inspect its length and declared plaintext size.
                            byte[] header = source.ReadAssetPrefix(
                                sparseAssetVirtualPath, bundleSalt, PCKPacker.ENCRYPTED_HEADER_SIZE);
                            using var headerReader = new BinaryReader(new MemoryStream(header), Encoding.UTF8);
                            headerReader.ReadBytes(16); // MD5
                            long dataSize = headerReader.ReadInt64();
                            if (dataSize < 0 || dataSize != Size)
                                throw new InvalidDataException("Sparse Bundle 加密檔案標頭中的大小與 PCK 索引不一致。");
                            headerReader.ReadBytes(mbedTLS.CHUNK_SIZE); // IV

                            long encodedSize = checked(PCKPacker.ENCRYPTED_HEADER_SIZE +
                                PCKUtils.AlignAddress(dataSize, (uint)mbedTLS.CHUNK_SIZE));
                            if (encodedSize != assetLength)
                                throw new InvalidDataException("Sparse Bundle 加密資產的編碼長度與標頭不一致。");
                            _actualSize = encodedSize;
                        }
                        else
                        {
                            if (assetLength != Size)
                                throw new InvalidDataException("Sparse Bundle 外部資產的大小與 PCK 索引不一致。");
                            _actualSize = assetLength;
                        }
                    }
                    else if (IsEncrypted)
                    {   // PCKEncryptedFileReader moves the position of the stream, so it needs to be moved back.
                        long pos = StreamReader.BaseStream.Position;
                        try
                        {
                            using var er = new PCKEncryptedFileReader(this, Array.Empty<byte>());
                            if (er.DataSize != Size)
                                throw new InvalidDataException("加密檔案標頭中的大小與 PCK 索引不一致。");
                            _actualSize = er.TotalFileSize;
                        }
                        finally
                        {
                            StreamReader.BaseStream.Seek(pos, SeekOrigin.Begin);
                        }
                    }
                    else
                    {
                        _actualSize = Size;
                    }
                }

                return _actualSize;
            }
        }
        long _actualSize = -2;
        /// <summary>
        /// Hash to check the correctness of the file.
        /// </summary>
        public byte[] MD5;
        /// <summary>
        /// Individual file flags.
        /// Now only: 0 or 1 (Encrypted).
        /// </summary>
        public int Flags;
        /// <summary>
        /// Pack Version
        /// </summary>
        public PCKVersion Version;
        readonly PCKBundleSource? bundleSource;
        readonly string bundleSalt;
        // Keep the original index path. FilePath may be renamed in the UI when
        // duplicate index entries are found, but sidecar lookup must use the path
        // that Godot used when generating the sparse asset name.
        readonly string sparseAssetVirtualPath;

        public bool IsSparseBundle => bundleSource != null;

        public PCKReaderFile(BinaryReader reader, string path, long contentOffset, long positionOfOffsetValue, long size, byte[] MD5, int flags, PCKVersion pack_version, PCKBundleSource? sparseBundleSource = null, string sparseBundleSalt = "")
        {
            this.StreamReader = reader;
            bundleSource = sparseBundleSource;
            bundleSalt = sparseBundleSalt ?? string.Empty;
            sparseAssetVirtualPath = path;
            FilePath = path;
            Offset = contentOffset;
            PositionOfOffsetValue = positionOfOffsetValue;
            Size = size;
            this.MD5 = MD5;
            Flags = flags;

            Version = pack_version;
        }

        public delegate void VoidInt(int progress);
        public event VoidInt? OnProgress;

        public bool IsEncrypted
        {
            get => (Flags & (int)PCKUtils.PCK_FILE.FLAG_ENCRYPTED) != 0;
        }

        public bool IsRemoval
        {
            get
            {
                if (Version.Major > 4 || (Version.Major == 4 && Version.Minor >= 4))
                {
                    return (Flags & (int)PCKUtils.PCK_FILE.FLAG_REMOVAL) != 0;
                }

                return false;
            }
        }

        public bool ExtractFile(string basePath, out string extractPath, out bool skippedExisted, bool overwriteExisting = true, byte[]? encKey = null, PCKExtractNoEncryptionKeyMode noKeyMode = PCKExtractNoEncryptionKeyMode.Cancel, CancellationToken? cancellationToken = null, bool checkMD5 = true)
        {
            lastExtractionIsFailedWithException = false;
            lastExtractionWasRawEncrypted = false;

            string file_name = FilePath;
            if (file_name.StartsWith(PCKUtils.PathPrefixRes, StringComparison.Ordinal))
                file_name = file_name.Substring(PCKUtils.PathPrefixRes.Length);
            else if (file_name.StartsWith(PCKUtils.PathPrefixUser, StringComparison.Ordinal))
                file_name = PCKUtils.PathExtractPrefixUser + file_name.Substring(PCKUtils.PathPrefixUser.Length);

            if (IsRemoval)
                file_name += PCKUtils.PathExtractTagRemoval;

            // PCK paths are virtual paths. Reject absolute paths and traversal before touching the destination.
            string path;
            try
            {
                path = PCKUtils.GetSafeExtractionPath(basePath, file_name);
            }
            catch (Exception ex)
            {
                lastExtractionIsFailedWithException = true;
                extractPath = string.Empty;
                skippedExisted = false;
                PCKActions.progress?.ShowMessage(ex, MessageType.Error);
                return false;
            }
            extractPath = path;
            string op = "正在解壓檔案";

            skippedExisted = false;
            string dir = Path.GetDirectoryName(path) ?? throw new InvalidDataException("解壓目標沒有上層資料夾。");

            if (File.Exists(path) && !overwriteExisting)
            {
                skippedExisted = true;
                return true;
            }

            if (IsEncrypted && encKey == null)
            {
                switch (noKeyMode)
                {
                    case PCKExtractNoEncryptionKeyMode.Cancel:
                        PCKActions.progress?.ShowMessage("無法解壓封裝檔案。\n檔案已加密，但尚未指定解密金鑰。", "錯誤", MessageType.Error);
                        return false;
                    case PCKExtractNoEncryptionKeyMode.Skip:
                        PCKActions.progress?.LogProgress(op, "檔案已加密，依照設定略過此檔案。");
                        return false;
                    case PCKExtractNoEncryptionKeyMode.AsIs:
                        path = extractPath = Path.ChangeExtension(path, Path.GetExtension(path) + ".encrypted");
                        PCKUtils.ValidateSafeExtractionTarget(basePath, path);
                        if (File.Exists(path) && !overwriteExisting)
                        {
                            skippedExisted = true;
                            return true;
                        }
                        dir = Path.GetDirectoryName(path) ?? throw new InvalidDataException("解壓目標沒有上層資料夾。");
                        break;
                }
            }

            string workingPath = Path.Combine(dir, ".godotpck-" + Guid.NewGuid().ToString("N") + ".tmp");
            BinaryWriter? file = null;
            try
            {
                PCKUtils.EnsureSafeExtractionDirectory(basePath, dir);
                PCKUtils.ValidateSafeExtractionTarget(basePath, path);
                file = new BinaryWriter(File.Open(workingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None));

                if (Size > 0 && !IsRemoval)
                {
                    if (!IsSparseBundle)
                        StreamReader.BaseStream.Seek(Offset, SeekOrigin.Begin);

                    bool write_raw_file()
                    {
                        long written = 0;
                        foreach (var block in ReadMemoryBlocks())
                        {
                            file.Write(block.Span);
                            written += block.Length;
                            OnProgress?.Invoke((int)((double)written / ActualSize * 100));

                            if (cancellationToken?.IsCancellationRequested ?? false)
                                return false;
                        }
                        return true;
                    }

                    if (IsEncrypted)
                    {
                        if (encKey == null)
                        {
                            if (noKeyMode == PCKExtractNoEncryptionKeyMode.AsIs)
                            {
                                PCKActions.progress?.LogProgress(op, "檔案已加密，依照設定直接擷取，不進行解密。");
                                if (!write_raw_file())
                                    return false;
                                lastExtractionWasRawEncrypted = true;
                                OnProgress?.Invoke(100);
                            }
                        }
                        else
                        {
                            using Stream? sidecarStream = IsSparseBundle ? OpenSparseAsset() : null;
                            using BinaryReader? sidecarReader = sidecarStream == null
                                ? null
                                : new BinaryReader(sidecarStream, Encoding.UTF8, leaveOpen: true);
                            using var r = sidecarReader == null
                                ? new PCKEncryptedFileReader(StreamReader, encKey)
                                : new PCKEncryptedFileReader(sidecarReader, encKey, 0);

                            long written = 0;
                            foreach (var block in r.ReadDencryptedBlocks())
                            {
                                file.Write(block.Span);
                                written += block.Length;
                                OnProgress?.Invoke((int)((double)written / Size * 100));

                                if (cancellationToken?.IsCancellationRequested ?? false)
                                    return false;
                            }
                            OnProgress?.Invoke(100);
                        }
                    }
                    else
                    {
                        if (!write_raw_file())
                            return false;
                        OnProgress?.Invoke(100);
                    }
                }

                file.Flush();
                file.Dispose();
                file = null;

                // Validate the temporary file before replacing an existing extraction target.
                // Raw encrypted exports intentionally skip this plaintext MD5 comparison.
                if (checkMD5 && Version.Pack >= 2 && !IsRemoval && !lastExtractionWasRawEncrypted)
                {
                    byte[] actualMD5 = PCKUtils.GetFileMD5(workingPath);
                    if (!actualMD5.SequenceEqual(MD5))
                        throw new CryptographicException($"解壓檔案的 MD5 與 PCK 索引不符：預期 {PCKUtils.ByteArrayToHexString(MD5, " ")}，實際 {PCKUtils.ByteArrayToHexString(actualMD5, " ")}。");
                }
                File.Move(workingPath, path, overwriteExisting);
                OnProgress?.Invoke(100);
                return true;
            }
            catch (Exception ex)
            {
                lastExtractionIsFailedWithException = true;
                PCKActions.progress?.ShowMessage(ex, MessageType.Error, PCKMessageBoxButtons.OKCancel);
                return false;
            }
            finally
            {
                file?.Dispose();
                try
                {
                    if (File.Exists(workingPath))
                        File.Delete(workingPath);
                }
                catch (Exception cleanupException)
                {
                    PCKActions.progress?.Log(cleanupException);
                }
            }
        }

                public bool CheckMD5(string path)
        {
            // Do not check the MD5 for the Removal file.
            if (IsRemoval)
                return true;

            if (Version.Pack >= 2)
            {
                var exp_md5 = PCKUtils.GetFileMD5(path);
                if (!exp_md5.SequenceEqual(MD5))
                {
                    PCKActions.progress?.ShowMessage($"匯出檔案的 MD5 與 PCK 中記錄的 MD5 不一致。\n{PCKUtils.ByteArrayToHexString(MD5, " ")} != {PCKUtils.ByteArrayToHexString(exp_md5, " ")}", "錯誤", MessageType.Error);
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Read file's memory as is
        /// </summary>
        /// <returns></returns>
        Stream OpenSparseAsset()
        {
            if (bundleSource == null)
                throw new InvalidOperationException("此檔案沒有 Sparse Bundle 外部資產來源。");
            return bundleSource.OpenRead(sparseAssetVirtualPath, bundleSalt);
        }

        /// <summary>
        /// Reads only the requested prefix of an unencrypted entry. Sparse Bundle
        /// ZIP assets are streamed directly so a Hex preview does not copy the
        /// entire external asset to a temporary file.
        /// </summary>
        public byte[] ReadPrefix(int maxBytes)
        {
            if (maxBytes < 0)
                throw new ArgumentOutOfRangeException(nameof(maxBytes));
            if (IsEncrypted)
                throw new InvalidOperationException("加密檔案必須先解密才能讀取內容前綴。");
            if (IsRemoval || maxBytes == 0 || Size <= 0)
                return Array.Empty<byte>();

            int count = (int)Math.Min((long)maxBytes, ActualSize);
            if (count <= 0)
                return Array.Empty<byte>();

            if (IsSparseBundle)
                return (bundleSource ?? throw new InvalidOperationException("此檔案沒有 Sparse Bundle 外部資產來源。"))
                    .ReadAssetPrefix(sparseAssetVirtualPath, bundleSalt, count);

            Stream stream = StreamReader.BaseStream;
            long originalPosition = stream.Position;
            try
            {
                stream.Seek(Offset, SeekOrigin.Begin);
                byte[] buffer = new byte[count];
                PCKUtils.ReadExactly(stream, buffer, 0, count);
                return buffer;
            }
            finally
            {
                stream.Seek(originalPosition, SeekOrigin.Begin);
            }
        }

        public IEnumerable<ReadOnlyMemory<byte>> ReadMemoryBlocks()
        {
            if (IsSparseBundle)
            {
                using Stream assetStream = OpenSparseAsset();
                foreach (var block in PCKUtils.ReadStreamAsMemoryBlocks(assetStream, 0, assetStream.Length))
                    yield return block;
            }
            else
            {
                foreach (var block in PCKUtils.ReadStreamAsMemoryBlocks(StreamReader.BaseStream, Offset, Offset + ActualSize))
                    yield return block;
            }
        }
    }

    public sealed class PCKEncryptedFileReader : IDisposable
    {
        [ThreadStatic]
        static byte[]? temp_encryption_buffer;

        public BinaryReader? Stream;
        public byte[] Key = Array.Empty<byte>();

        readonly long start_position = -1;
        readonly long data_start_position = -1;
        public long StartPosition => start_position;
        public byte[] MD5 = new byte[16];
        public long HeaderSize = -1;
        public long DataSize = -1;
        public long DataSizeEncoded = -1;
        public long TotalFileSize = -1;
        int DataSizeDelta = -1;
        public byte[] StartIV = new byte[16];

        public PCKEncryptedFileReader(PCKReaderFile file, byte[] key) : this(file.StreamReader, key, file.Offset)
        {

        }

        public PCKEncryptedFileReader(BinaryReader binReader, byte[] key, long startOffset = -1)
        {
            if (binReader == null)
                throw new ArgumentNullException(nameof(binReader));
            if (!binReader.BaseStream.CanSeek || !binReader.BaseStream.CanRead)
                throw new ArgumentException("加密的 PCK 串流必須支援讀取及定位。", nameof(binReader));
            if (startOffset >= 0)
                binReader.BaseStream.Seek(startOffset, SeekOrigin.Begin);
            if (binReader.BaseStream.Position < 0 || binReader.BaseStream.Position > binReader.BaseStream.Length - PCKPacker.ENCRYPTED_HEADER_SIZE)
                throw new InvalidDataException("加密的 PCK 標頭資料不完整。");

            Stream = binReader;
            Key = key ?? Array.Empty<byte>();
            start_position = Stream.BaseStream.Position;

            // Read the fixed encrypted-file header exactly.
            MD5 = binReader.ReadBytes(16);
            if (MD5.Length != 16)
                throw new EndOfStreamException("加密的 PCK 標頭未包含完整的 MD5 值。");
            DataSize = binReader.ReadInt64();
            if (DataSize < 0)
                throw new InvalidDataException("加密的 PCK 檔案宣告了負數資料大小。");
            StartIV = binReader.ReadBytes(mbedTLS.CHUNK_SIZE);
            if (StartIV.Length != mbedTLS.CHUNK_SIZE)
                throw new EndOfStreamException("加密的 PCK 標頭未包含完整的 IV。");

            data_start_position = Stream.BaseStream.Position;
            HeaderSize = data_start_position - start_position;
            DataSizeEncoded = checked(PCKUtils.AlignAddress(DataSize, mbedTLS.CHUNK_SIZE));
            DataSizeDelta = checked((int)(DataSizeEncoded - DataSize));
            TotalFileSize = checked(HeaderSize + DataSizeEncoded);

            if (DataSizeEncoded > binReader.BaseStream.Length - data_start_position)
                throw new InvalidDataException("加密檔案資料超出可用串流範圍。");
        }

        public IEnumerable<ReadOnlyMemory<byte>> ReadDencryptedBlocks()
        {
            if (Stream == null)
            {
                yield break;
            }
            if (Key == null || Key.Length != 32)
                throw new ArgumentOutOfRangeException(nameof(Key), "AES-256 金鑰必須為 32 位元組。");

            if (PCKUtils.BUFFER_MAX_SIZE % mbedTLS.CHUNK_SIZE != 0)
                throw new ArgumentException($"{nameof(PCKUtils.BUFFER_MAX_SIZE)} 必須是 {mbedTLS.CHUNK_SIZE} 的倍數。");

            temp_encryption_buffer ??= new byte[PCKUtils.BUFFER_MAX_SIZE];
            var output_buffer = new Memory<byte>(temp_encryption_buffer, 0, PCKUtils.BUFFER_MAX_SIZE);

            byte[] iv = StartIV.ToArray();

            using var mtls = new mbedTLS();
            mtls.set_key(Key);
            long outputRemaining = DataSize;

            foreach (var block in PCKUtils.ReadStreamAsMemoryBlocks(Stream.BaseStream, data_start_position, data_start_position + DataSizeEncoded))
            {
                if (block.Length > output_buffer.Length)
                    throw new InvalidDataException("加密資料區塊超出解密緩衝區容量。");
                if (!mtls.decrypt_cfb(iv, block, output_buffer))
                    throw new CryptographicException("原生 AES 解密失敗。");

                int outputLength = (int)Math.Min(block.Length, outputRemaining);
                if (outputLength > 0)
                    yield return new ReadOnlyMemory<byte>(temp_encryption_buffer, 0, outputLength);
                outputRemaining -= outputLength;
            }

            if (outputRemaining != 0)
                throw new EndOfStreamException("加密串流在所有宣告的明文資料解碼完成前已結束。");
        }

        public void Dispose()
        {
            Stream = null;
        }
    }
}
