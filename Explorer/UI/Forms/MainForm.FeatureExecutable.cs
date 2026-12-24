using System;
using System.Collections.Generic;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Windows.Forms;
using GodotPCKExplorer.GlobalShared;

namespace GodotPCKExplorer.UI
{
    /// <summary>
    /// Handles Windows PE embedded PCK sections without copying the executable to disk.
    /// The reader owns the bounded stream only for the lifetime of the currently opened EXE.
    /// </summary>
    public partial class ExplorerMainForm
    {
        private BinaryReader? _featureExternalPckReader;

        private void FeatureOpenFileDialog_Click(object? sender, EventArgs e)
        {
            if (ofd_open_pack.ShowDialog(this) == DialogResult.OK)
                OpenFeaturePath(ofd_open_pack.FileName);
        }

        private void FeatureExplorerMainForm_Shown(object? sender, EventArgs e)
        {
            if (string.IsNullOrWhiteSpace(onLoadOpenPCKFile))
                return;

            string path = onLoadOpenPCKFile;
            string? key = onLoadOpenPCKFileEncKey;
            onLoadOpenPCKFile = string.Empty;
            onLoadOpenPCKFileEncKey = null;

            // Preserve the existing command-line encryption-key behavior for regular PCKs.
            OpenFeaturePath(path, key);
        }

        private static bool IsWindowsExecutableCandidate(string path)
        {
            string extension = Path.GetExtension(path);
            return extension.Equals(".exe", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".dll", StringComparison.OrdinalIgnoreCase) ||
                extension.Equals(".bin", StringComparison.OrdinalIgnoreCase);
        }

        private void OpenFeaturePath(string path, string? encryptionKey = null)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                Program.ShowMessage("找不到指定的檔案。", "開啟失敗", MessageType.Warning);
                return;
            }

            if (IsWindowsExecutableCandidate(path))
            {
                if (TryLocateWindowsPckSection(path, out long sectionOffset, out long sectionLength, out string probeMessage))
                {
                    Program.Log($"已找到 Windows PE PCK 區段：offset=0x{sectionOffset:X}, length={sectionLength:N0} bytes。");
                    OpenExecutablePckSection(path, sectionOffset, sectionLength, encryptionKey);
                    return;
                }

                Program.Log($"未找到可用的 PE pck 區段：{probeMessage}；改由原始 PCKReader 嘗試標準尾端封裝格式。");
            }

            // Standalone PCKs and executable files using the legacy end-of-file footer
            // continue through the original parser without any UI-side data copying.
            OpenFile(path, encryptionKey);
        }

        private static bool TryLocateWindowsPckSection(string path, out long pckOffset, out long pckLength, out string diagnostic)
        {
            pckOffset = 0;
            pckLength = 0;
            diagnostic = "未提供診斷資訊。";

            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length < 0x40)
                {
                    diagnostic = "檔案太短，不可能包含完整的 DOS 標頭。";
                    return false;
                }

                Span<byte> buffer = stackalloc byte[8];
                stream.Position = 0;
                if (!ReadExactly(stream, buffer[..2]) || buffer[0] != (byte)'M' || buffer[1] != (byte)'Z')
                {
                    diagnostic = "檔案不含有效的 DOS MZ 標頭。";
                    return false;
                }

                stream.Position = 0x3C;
                if (!ReadExactly(stream, buffer[..4]))
                {
                    diagnostic = "無法讀取 DOS e_lfanew 欄位。";
                    return false;
                }
                uint peOffset = BinaryPrimitives.ReadUInt32LittleEndian(buffer[..4]);
                if (peOffset > stream.Length - 24)
                {
                    diagnostic = "PE 標頭偏移超出檔案範圍。";
                    return false;
                }

                stream.Position = peOffset;
                if (!ReadExactly(stream, buffer[..4]) || BinaryPrimitives.ReadUInt32LittleEndian(buffer[..4]) != 0x00004550)
                {
                    diagnostic = "DOS 標頭指向的位置沒有 PE\0\0 簽章。";
                    return false;
                }

                long coffHeader = peOffset + 4L;
                stream.Position = coffHeader + 2;
                if (!ReadExactly(stream, buffer[..2]))
                {
                    diagnostic = "無法讀取 PE 區段數量。";
                    return false;
                }
                ushort sectionCount = BinaryPrimitives.ReadUInt16LittleEndian(buffer[..2]);

                stream.Position = coffHeader + 16;
                if (!ReadExactly(stream, buffer[..2]))
                {
                    diagnostic = "無法讀取 PE Optional Header 大小。";
                    return false;
                }
                ushort optionalHeaderSize = BinaryPrimitives.ReadUInt16LittleEndian(buffer[..2]);

                long sectionTable = checked(coffHeader + 20L + optionalHeaderSize);
                if (sectionCount == 0 || sectionCount > 4096 || sectionTable > stream.Length ||
                    (long)sectionCount * 40L > stream.Length - sectionTable)
                {
                    diagnostic = "PE 區段表格的數量或範圍不合理。";
                    return false;
                }

                for (int i = 0; i < sectionCount; i++)
                {
                    long header = sectionTable + i * 40L;
                    stream.Position = header;
                    if (!ReadExactly(stream, buffer))
                    {
                        diagnostic = $"無法完整讀取第 {i + 1} 個 PE 區段標頭。";
                        return false;
                    }

                    // Match the exact PE section name used by Godot's Windows loader:
                    // "pck" followed by a NUL terminator, not "pck_data" or similar.
                    if (buffer[0] != (byte)'p' || buffer[1] != (byte)'c' ||
                        buffer[2] != (byte)'k' || buffer[3] != 0)
                        continue;

                    stream.Position = header + 16;
                    if (!ReadExactly(stream, buffer))
                    {
                        diagnostic = "無法讀取 pck 區段的 raw size／raw pointer。";
                        return false;
                    }
                    uint rawSize = BinaryPrimitives.ReadUInt32LittleEndian(buffer[..4]);
                    uint rawPointer = BinaryPrimitives.ReadUInt32LittleEndian(buffer[4..8]);
                    long sectionStart = rawPointer;
                    long sectionEnd = checked(sectionStart + rawSize);
                    if (rawSize < 4 || sectionEnd > stream.Length)
                    {
                        diagnostic = "pck 區段的原始資料範圍超出 EXE 檔案。";
                        return false;
                    }

                    // Godot permits up to seven bytes of alignment before PACK_HEADER_MAGIC.
                    for (int alignment = 0; alignment < 8 && sectionStart + alignment + 4 <= sectionEnd; alignment++)
                    {
                        stream.Position = sectionStart + alignment;
                        if (!ReadExactly(stream, buffer[..4]))
                        {
                            diagnostic = "讀取 pck 區段中的 GDPC 標頭時發生截斷。";
                            return false;
                        }
                        if (BinaryPrimitives.ReadUInt32LittleEndian(buffer[..4]) != 0x43504447)
                            continue;

                        pckOffset = sectionStart + alignment;
                        long availableLength = sectionEnd - pckOffset;
                        pckLength = availableLength;

                        // GDRE checks the section footer at raw-section-end - 12:
                        // [uint64 actual PCK byte count][GDPC]. When present, use
                        // that exact count so PE alignment padding is not exposed as PCK data.
                        if (availableLength >= 12)
                        {
                            stream.Position = sectionEnd - 4;
                            if (!ReadExactly(stream, buffer[..4]))
                            {
                                diagnostic = "無法讀取 pck 區段尾端的 GDPC 簽章。";
                                return false;
                            }

                            if (BinaryPrimitives.ReadUInt32LittleEndian(buffer[..4]) == 0x43504447)
                            {
                                stream.Position = sectionEnd - 12;
                                if (!ReadExactly(stream, buffer))
                                {
                                    diagnostic = "無法讀取 pck 區段尾端的封裝長度。";
                                    return false;
                                }

                                ulong storedPackLength = BinaryPrimitives.ReadUInt64LittleEndian(buffer);
                                if (storedPackLength < 20 || storedPackLength > (ulong)(availableLength - 12) ||
                                    storedPackLength > long.MaxValue)
                                {
                                    diagnostic = "pck 區段尾端的封裝長度不合理或超出區段範圍。";
                                    return false;
                                }

                                pckLength = (long)storedPackLength;
                            }
                        }

                        diagnostic = "已找到並驗證 PE pck 區段。";
                        return true;
                    }

                    diagnostic = "找到 PE pck 區段，但前 8 個對齊位置均沒有 GDPC 標頭。";
                    return false;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                ArgumentOutOfRangeException or OverflowException)
            {
                diagnostic = $"讀取 PE pck 區段時發生錯誤：{ex.Message}";
                Program.Log(ex);
            }

            if (diagnostic == "未提供診斷資訊。")
                diagnostic = "PE 區段表格中沒有名稱為 pck 的區段。";
            return false;
        }

        private static bool ReadExactly(Stream stream, Span<byte> buffer)
        {
            int totalRead = 0;
            while (totalRead < buffer.Length)
            {
                int read = stream.Read(buffer[totalRead..]);
                if (read <= 0)
                    return false;
                totalRead += read;
            }
            return true;
        }

        private static byte[]? GetFeatureFileBasePatch(Stream source, long sectionOffset, long sectionLength)
        {
            // PCK format v2 (Godot 4.0–4.4) may store an absolute file_base when
            // REL_FILEBASE is not set. The original full-file reader adds the PE
            // section offset implicitly by parsing the EXE as one stream. Because
            // this UI reader uses a bounded section stream, translate only that
            // 8-byte header field back to a section-relative value while reading.
            if (sectionLength < 32)
                return null;

            Span<byte> header = stackalloc byte[32];
            source.Position = sectionOffset;
            if (!ReadExactly(source, header))
                return null;

            int packVersion = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(4, 4));
            if (packVersion != (int)PCKUtils.PACK_VERSION.Godot_4)
                return null;

            int flags = BinaryPrimitives.ReadInt32LittleEndian(header.Slice(20, 4));
            if ((flags & (int)PCKUtils.PCK_FLAG.REL_FILEBASE) != 0)
                return null;

            long absoluteFileBase = BinaryPrimitives.ReadInt64LittleEndian(header.Slice(24, 8));
            if (absoluteFileBase == 0)
                return null;
            if (absoluteFileBase < sectionOffset)
                throw new InvalidDataException("嵌入式 PCK 的絕對檔案基底位址早於 PE pck 區段。");

            long relativeFileBase = absoluteFileBase - sectionOffset;
            if (relativeFileBase > sectionLength)
                throw new InvalidDataException("嵌入式 PCK 的檔案基底位址超出 PE pck 區段。");

            byte[] patch = new byte[sizeof(long)];
            BinaryPrimitives.WriteInt64LittleEndian(patch, relativeFileBase);
            return patch;
        }

        private sealed class FeaturePckSectionStream : Stream
        {
            private readonly Stream _source;
            private readonly long _start;
            private readonly long _length;
            private readonly byte[]? _fileBasePatch;
            private long _position;
            private bool _disposed;

            public FeaturePckSectionStream(Stream source, long start, long length, byte[]? fileBasePatch = null)
            {
                if (source == null)
                    throw new ArgumentNullException(nameof(source));
                if (!source.CanRead || !source.CanSeek)
                    throw new ArgumentException("PCK 區段來源必須支援讀取及定位。", nameof(source));
                if (start < 0 || length < 4 || start > source.Length || length > source.Length - start)
                    throw new ArgumentOutOfRangeException(nameof(start), "PE PCK 區段超出檔案範圍。");

                _source = source;
                _start = start;
                _length = length;
                _fileBasePatch = fileBasePatch;
            }

            public override bool CanRead => !_disposed && _source.CanRead;
            public override bool CanSeek => !_disposed && _source.CanSeek;
            public override bool CanWrite => false;
            public override long Length => _length;
            public override long Position
            {
                get => _position;
                set => Seek(value, SeekOrigin.Begin);
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                ArgumentNullException.ThrowIfNull(buffer);
                ArgumentOutOfRangeException.ThrowIfNegative(offset);
                ArgumentOutOfRangeException.ThrowIfNegative(count);
                if (offset > buffer.Length - count)
                    throw new ArgumentException("讀取範圍超出緩衝區。");
                return Read(buffer.AsSpan(offset, count));
            }

            public override int Read(Span<byte> buffer)
            {
                ThrowIfDisposed();
                long remaining = _length - _position;
                if (remaining <= 0 || buffer.Length == 0)
                    return 0;

                int requested = (int)Math.Min(buffer.Length, remaining);
                long readStart = _position;
                _source.Position = checked(_start + readStart);
                int read = _source.Read(buffer[..requested]);

                if (read > 0 && _fileBasePatch != null)
                {
                    const long fileBaseStart = 24;
                    const long fileBaseEnd = fileBaseStart + sizeof(long);
                    long overlapStart = Math.Max(readStart, fileBaseStart);
                    long overlapEnd = Math.Min(readStart + read, fileBaseEnd);
                    if (overlapStart < overlapEnd)
                    {
                        int destinationOffset = checked((int)(overlapStart - readStart));
                        int patchOffset = checked((int)(overlapStart - fileBaseStart));
                        int patchLength = checked((int)(overlapEnd - overlapStart));
                        _fileBasePatch.AsSpan(patchOffset, patchLength)
                            .CopyTo(buffer.Slice(destinationOffset, patchLength));
                    }
                }

                _position += read;
                return read;
            }

            public override int ReadByte()
            {
                Span<byte> value = stackalloc byte[1];
                return Read(value) == 1 ? value[0] : -1;
            }

            public override long Seek(long offset, SeekOrigin origin)
            {
                ThrowIfDisposed();
                long target = origin switch
                {
                    SeekOrigin.Begin => offset,
                    SeekOrigin.Current => checked(_position + offset),
                    SeekOrigin.End => checked(_length + offset),
                    _ => throw new ArgumentOutOfRangeException(nameof(origin))
                };
                if (target < 0 || target > _length)
                    throw new IOException("嘗試定位至 PE PCK 區段範圍之外。");
                _position = target;
                return _position;
            }

            public override void Flush() { }
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            protected override void Dispose(bool disposing)
            {
                if (!_disposed)
                {
                    _disposed = true;
                    if (disposing)
                        _source.Dispose();
                }
                base.Dispose(disposing);
            }

            private void ThrowIfDisposed()
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
            }
        }

        private void OpenExecutablePckSection(string path, long sectionOffset, long sectionLength, string? encryptionKey = null)
        {
            if (isOpeningFile || IsDisposed)
                return;

            isOpeningFile = true;
            ReleaseFeatureExternalPckReader();

            BinaryReader? candidateReader = null;
            PCKBundleSource? bundleSource = null;
            bool bundleTransferred = false;
            bool opened = false;
            bool loadCancelled = false;
            bool encryptionDialogCancelled = false;
            bool workerThrew = false;
            List<PCKReaderFile>? preparedFiles = null;
            long preparedTotalSize = 0;

            PCKReaderEncryptionKeyResult GetKey()
            {
                if (!string.IsNullOrWhiteSpace(encryptionKey))
                    return new PCKReaderEncryptionKeyResult { Key = encryptionKey };

                var result = GetEncryptionKey();
                encryptionDialogCancelled = result.IsCancelled;
                return result;
            }

            try
            {
                path = Path.GetFullPath(path);
                PrepareExplorerViewForLoading();

                Program.DoTaskWithProgressBar(token =>
                {
                    try
                    {
                        var fileStream = new FileStream(path, FileMode.Open, FileAccess.Read,
                            FileShare.ReadWrite | FileShare.Delete);
                        FeaturePckSectionStream sectionStream;
                        try
                        {
                            byte[]? fileBasePatch = GetFeatureFileBasePatch(fileStream, sectionOffset, sectionLength);
                            sectionStream = new FeaturePckSectionStream(fileStream, sectionOffset, sectionLength, fileBasePatch);
                        }
                        catch
                        {
                            fileStream.Dispose();
                            throw;
                        }
                        candidateReader = new BinaryReader(sectionStream, Encoding.UTF8, leaveOpen: false);
                        bundleSource = new PCKBundleSource(path);

                        opened = pckReader.OpenFile(
                            candidateReader,
                            logFileNamesProgress: false,
                            getEncryptionKey: () => InvokeRequired
                                ? (PCKReaderEncryptionKeyResult)Invoke(new Func<PCKReaderEncryptionKeyResult>(GetKey))
                                : GetKey(),
                            cancellationToken: token,
                            sparseBundleSource: bundleSource);

                        if (opened)
                            bundleTransferred = true;

                        if (!opened || token.IsCancellationRequested)
                            return;

                        // Ownership of the sparse asset resolver transfers to PCKReader only
                        // after a successful open. The BinaryReader remains caller-owned.
                        pckReader.PackPath = path;

                        var files = pckReader.Files;
                        preparedFiles = new List<PCKReaderFile>(files.Count);
                        int processed = 0;
                        int progressInterval = Math.Max(4096, files.Count / 100);
                        foreach (var entry in files)
                        {
                            preparedFiles.Add(entry.Value);
                            preparedTotalSize += entry.Value.Size;
                            processed++;

                            if (processed % progressInterval == 0 || processed == files.Count)
                                Program.LogProgress("整理 EXE 內的 PCK 檔案清單", processed, "已整理：");

                            if ((processed & 4095) == 0 && token.IsCancellationRequested)
                                break;
                        }

                        if (token.IsCancellationRequested || preparedFiles.Count != files.Count)
                        {
                            preparedFiles = null;
                            pckReader.Close();
                            opened = false;
                        }
                    }
                    catch
                    {
                        workerThrew = true;
                        opened = false;
                        preparedFiles = null;
                        pckReader.Close();
                        throw;
                    }
                    finally
                    {
                        loadCancelled = token.IsCancellationRequested;
                    }
                }, this);

                if (opened && !loadCancelled && preparedFiles != null && !IsDisposed)
                {
                    _featureExternalPckReader = candidateReader;
                    candidateReader = null;

                    visibleFiles = preparedFiles;
                    TotalOpenedSize = preparedTotalSize;
                    virtualSortColumn = -1;
                    virtualSortAscending = true;

                    string encText = GetEncryptionStatusString();
                    _featureSuppressPackEvents = true;
                    try
                    {
                        Text = $"\"{Utils.GetShortPath(pckReader.PackPath, 50)}\" 封裝版本：{pckReader.PCK_Version.Pack}. Godot 版本：{pckReader.PCK_Version.Major}.{pckReader.PCK_Version.Minor}.{pckReader.PCK_Version.Revision}{encText}";
                        searchText.Text = string.Empty;
                        extractToolStripMenuItem.Enabled = true;
                        ApplyVisibleFilesToGrid();
                        UpdateStatuStrip();
                    }
                    finally
                    {
                        _featureSuppressPackEvents = false;
                    }

                    GUIConfig.Instance.Save();
                    UpdateRecentList(path, false, pckReader.IsEncrypted);
                    _featureReloadPending = false;
                    _featureReloadRequest++;
                    ReloadFeatureBrowserForCurrentPack();
                }
                else
                {
                    if (pckReader.IsOpened)
                        pckReader.Close();
                    candidateReader?.Dispose();
                    candidateReader = null;
                    if (!bundleTransferred)
                        bundleSource?.Dispose();

                    _featureSuppressPackEvents = true;
                    try
                    {
                        Text = FormBaseTitle;
                        extractToolStripMenuItem.Enabled = false;
                    }
                    finally
                    {
                        _featureSuppressPackEvents = false;
                    }

                    visibleFiles = new List<PCKReaderFile>();
                    TotalOpenedSize = 0;
                    ApplyVisibleFilesToGrid();
                    UpdateStatuStrip();
                    if (!loadCancelled && !encryptionDialogCancelled)
                        UpdateRecentList(path, true);
                    _featureReloadPending = false;
                    _featureReloadRequest++;
                    ReloadFeatureBrowserForCurrentPack();

                    if (!loadCancelled && !encryptionDialogCancelled && !workerThrew && !IsDisposed)
                        Program.ShowMessage(
                            $"已找到 PE pck 區段，但 PCKReader 無法解析其內容。\r\n區段偏移：0x{sectionOffset:X}\r\n可讀長度：{sectionLength:N0} bytes\r\n請保留主控台記錄以判斷標頭、索引或版本問題。",
                            "EXE PCK 讀取失敗",
                            MessageType.Error);
                }
            }
            catch (Exception ex)
            {
                Program.Log(ex);
                if (pckReader.IsOpened)
                    pckReader.Close();
                ReleaseFeatureExternalPckReader();
                candidateReader?.Dispose();
                candidateReader = null;
                if (!bundleTransferred)
                    bundleSource?.Dispose();
                if (!IsDisposed)
                    Program.ShowMessage(ex, MessageType.Error);
            }
            finally
            {
                isOpeningFile = false;
            }
        }

        private void ReleaseFeatureExternalPckReader()
        {
            BinaryReader? reader = _featureExternalPckReader;
            _featureExternalPckReader = null;
            try
            {
                reader?.Dispose();
            }
            catch (Exception ex)
            {
                Program.Log(ex);
            }
        }

        private void FeatureReleaseExternalReaderAfterClose(object? sender, EventArgs e) =>
            ReleaseFeatureExternalPckReader();

        private void FeatureRefreshRecentMenu(object? sender, EventArgs e)
        {
            recentToolStripMenuItem.DropDownItems.Clear();
            foreach (RecentFiles recent in GUIConfig.Instance.MainFormRecentOpenedFiles)
            {
                string path = recent.Path;
                var item = new ToolStripMenuItem(recent.IsEncrypted ? path + " 🔑" : path);
                item.Click += (_, _) => OpenFeaturePath(path);
                item.TextAlign = ContentAlignment.MiddleLeft;
                recentToolStripMenuItem.DropDownItems.Add(item);
            }
            recentToolStripMenuItem.Enabled = recentToolStripMenuItem.DropDownItems.Count > 0;
        }

    }
}
