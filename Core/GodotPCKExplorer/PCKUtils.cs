using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace GodotPCKExplorer
{
    public enum MessageType
    {
        None,
        Info,
        Error,
        Warning
    }

    public static class PCKUtils
    {
        [ThreadStatic]
        static byte[]? temp_buffer;

        [ThreadStatic]
        static byte[]? md5_buffer;

        public enum PACK_VERSION
        {
            Godot_2 = 0,
            Godot_3 = 1,
            Godot_4 = 2,
            Godot_4_5 = 3,
            Godot_4_7 = 4,
        }

        public const int PCK_MAGIC = 0x43504447;

        public const int BUFFER_MAX_SIZE = 1024 * 1024;
        public const int UnknownProgressStatus = -1234;

        public const string PathPrefixRes = "res://";
        public const string PathPrefixUser = "user://";
        public const string PathExtractPrefixUser = "@@user@@/";
        public const string PathExtractTagRemoval = ".@@removal@@";

        [Flags]
        public enum PCK_FLAG
        {
            DIR_ENCRYPTED = 1 << 0,
            REL_FILEBASE = 1 << 1, // Added in 4.3 https://github.com/godotengine/godot/commit/7e65fd87253fecb630151bbc4c6ac31d5cfa01a0
            SPARSE_BUNDLE = 1 << 2, // Godot 4.7: file contents are stored outside the PCK index.
        }
        [Flags]
        public enum PCK_FILE
        {
            FLAG_ENCRYPTED = 1 << 0,
            // before 4.4 set offset to 0 instead of flag. file_access_pack.h:199
            FLAG_REMOVAL = 1 << 1, // Added in 4.4 https://github.com/godotengine/godot/commit/d76fbb7a40c56fa4b10edc017dc33a2d668c5c0d
        }

        public static readonly Dictionary<int, VersionLimitRanges> VersionLimits = new Dictionary<int, VersionLimitRanges>()
        {
            {(int)PACK_VERSION.Godot_2, new VersionLimitRanges(2,0,0, 2,ushort.MaxValue,ushort.MaxValue)},
            {(int)PACK_VERSION.Godot_3, new VersionLimitRanges(3,0,0, 3,ushort.MaxValue,ushort.MaxValue)},
            {(int)PACK_VERSION.Godot_4, new VersionLimitRanges(4,0,0, 4,4,ushort.MaxValue)},
            {(int)PACK_VERSION.Godot_4_5, new VersionLimitRanges(4,5,0, ushort.MaxValue,ushort.MaxValue,ushort.MaxValue)},
            {(int)PACK_VERSION.Godot_4_7, new VersionLimitRanges(4,7,0, ushort.MaxValue,ushort.MaxValue,ushort.MaxValue)},
        };


        public static string ByteArrayToHexString(byte[]? data, string sepChar = "")
        {
            if (data != null)
                return BitConverter.ToString(data).Replace("-", sepChar);

            return "";
        }

        // https://stackoverflow.com/a/321404/8980874
        // does the same thing as here https://github.com/godotengine/godot/blob/cfab3d2f57976913a03a891b30eaa0a5da4ff64f/core/io/pck_packer.cpp#L61
        public static byte[]? HexStringToByteArray(string? hex)
        {
            if (string.IsNullOrWhiteSpace(hex))
                return null;

            hex = hex.Replace("-", "").Replace(" ", "").Replace("\r", "").Replace("\n", "");

            if ((hex.Length & 1) != 0 || !Regex.IsMatch(hex, "\\A[0-9A-Fa-f]+\\z"))
                throw new FormatException("十六進位字串必須由偶數個有效的十六進位字元組成。");

            byte[] result = new byte[hex.Length / 2];
            for (int i = 0; i < result.Length; i++)
                result[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);

            return result;
        }

        public static bool HexStringValidate(string hex, uint expected_size_in_bytes = 0)
        {
            if (string.IsNullOrWhiteSpace(hex))
                return false;

            hex = hex.Replace("-", "").Replace(" ", "").Replace("\r", "").Replace("\n", "");

            if ((hex.Length & 1) != 0 || !Regex.IsMatch(hex, "\\A[0-9A-Fa-f]+\\z"))
                return false;

            return expected_size_in_bytes == 0 || expected_size_in_bytes == (uint)(hex.Length / 2);
        }

        public static byte[] GetFileMD5(string path)
        {
            using var md5 = MD5.Create();
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);

            var bytes = md5.ComputeHash(stream);
            if (bytes.Length > 16)
                throw new FormatException("MD5 雜湊值長度不正確。");
            return bytes;
        }

        static void ValidateStreamRange(Stream stream, ref long from, ref long to)
        {
            if (stream == null)
                throw new ArgumentNullException(nameof(stream));
            if (!stream.CanRead || !stream.CanSeek)
                throw new ArgumentException("串流必須支援讀取及定位。", nameof(stream));
            if (to == 0)
                to = stream.Length;
            if (from < 0)
                throw new ArgumentOutOfRangeException(nameof(from), "起始位址不可小於零。");
            if (to < from)
                throw new ArgumentOutOfRangeException(nameof(to), "串流範圍長度不可小於零。");
            if (to > stream.Length)
                throw new ArgumentOutOfRangeException(nameof(to), "結束位址超出串流長度。");
        }

        internal static void ReadExactly(Stream stream, byte[] buffer, int offset, int count)
        {
            if (count < 0)
                throw new ArgumentOutOfRangeException(nameof(count));
            int totalRead = 0;
            while (totalRead < count)
            {
                int read = stream.Read(buffer, offset + totalRead, count - totalRead);
                if (read == 0)
                    throw new EndOfStreamException("串流在讀取完所需資料前已結束。");
                totalRead += read;
            }
        }

        public static byte[] GetStreamMD5(Stream stream, long from = 0, long to = 0)
        {
            ValidateStreamRange(stream, ref from, ref to);

            md5_buffer ??= new byte[BUFFER_MAX_SIZE];
            using var md5 = MD5.Create();
            stream.Position = from;

            while (stream.Position < to)
            {
                int range = (int)Math.Min(BUFFER_MAX_SIZE, to - stream.Position);
                ReadExactly(stream, md5_buffer, 0, range);
                md5.TransformBlock(md5_buffer, 0, range, null, 0);
            }

            md5.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return md5.Hash ?? throw new CryptographicException("無法計算 MD5 雜湊值。");
        }

        internal static IEnumerable<ReadOnlyMemory<byte>> ReadStreamAsMemoryBlocks(Stream stream, long from = 0, long to = 0)
        {
            ValidateStreamRange(stream, ref from, ref to);
            temp_buffer ??= new byte[BUFFER_MAX_SIZE];
            stream.Position = from;

            while (stream.Position < to)
            {
                int range = (int)Math.Min(BUFFER_MAX_SIZE, to - stream.Position);
                ReadExactly(stream, temp_buffer, 0, range);
                yield return new ReadOnlyMemory<byte>(temp_buffer, 0, range);
            }
        }

        public static long AlignAddress(long p_n, uint p_alignment)
        {
            if (p_alignment == 0)
                return p_n;

            long rest = p_n % p_alignment;
            if (rest == 0)
                return p_n;
            else
                return checked(p_n + (p_alignment - rest));
        }

        public static long GetPaddingToAlignment(long address, uint alignment)
        {
            if (address < 0)
                throw new ArgumentOutOfRangeException(nameof(address));
            if (alignment == 0)
                return 0;
            return (alignment - (address % alignment)) % alignment;
        }

        public static void AddPadding(BinaryWriter p_file, long p_bytes, bool randomFill = false)
        {
            if (p_file == null)
                throw new ArgumentNullException(nameof(p_file));
            if (p_bytes < 0)
                throw new ArgumentOutOfRangeException(nameof(p_bytes));

            byte[] buffer = new byte[Math.Min(BUFFER_MAX_SIZE, (int)Math.Min(p_bytes, BUFFER_MAX_SIZE))];
            if (buffer.Length == 0)
                return;

            while (p_bytes > 0)
            {
                int count = (int)Math.Min(buffer.Length, p_bytes);
                if (randomFill)
                    RandomNumberGenerator.Fill(buffer.AsSpan(0, count));
                else
                    Array.Clear(buffer, 0, count);
                p_file.Write(buffer, 0, count);
                p_bytes -= count;
            }
        }

        public static void AddPaddingAlignedByAddress(BinaryWriter p_file, long p_address, uint p_alignment, bool randomFill = false)
        {
            AddPadding(p_file, AlignAddress(p_address, p_alignment) - p_address, randomFill);
        }

        public static string GetResFilePathInPCK(string path, PCKVersion version)
        {
            // removed res:// prefix in 4.4. editor_export_platform.cpp:227 https://github.com/godotengine/godot/commit/d76fbb7a40c56fa4b10edc017dc33a2d668c5c0d

            if (version.Major > 4 || (version.Major == 4 && version.Minor >= 4))
            {
                return path;
            }
            else
            {
                // res:// + prefix/ + path.file
                return PathPrefixRes + path;
            }
        }

        public static List<PCKPackerRegularFile> GetListOfFilesToPack(string folder, PCKVersion version, string packPathPrefix = "", CancellationToken? cancellationToken = null)
        {
            if (!Directory.Exists(folder))
                return new List<PCKPackerRegularFile>();

            folder = Path.GetFullPath(folder);
            var files = new List<PCKPackerRegularFile>();
            var cancel = false;

            const string op = "掃描資料夾";
            PCKActions.progress?.LogProgress(op, $"開始掃描資料夾：「{folder}」");
            PCKActions.progress?.LogProgress(op, PCKUtils.UnknownProgressStatus);

            GetListOfFilesToPackRecursive(folder, files, ref folder, ref version, ref packPathPrefix, ref cancel, cancellationToken);
            if (cancel || (cancellationToken?.IsCancellationRequested ?? false))
                files.Clear();

            PCKActions.progress?.LogProgress(op, "掃描完成！");

            return files;
        }

        static void GetListOfFilesToPackRecursive(string folder, List<PCKPackerRegularFile> files, ref string basePath, ref PCKVersion version, ref string packPathPrefix, ref bool cancel, CancellationToken? cancellationToken = null)
        {
            const string op = "掃描資料夾";

            // Keep directory enumeration lazy. Materializing GetDirectories/GetFiles creates
            // temporary arrays proportional to the number of entries in each directory.
            try
            {
                foreach (string directory in Directory.EnumerateDirectories(folder))
                {
                    if (cancel || (cancellationToken?.IsCancellationRequested ?? false))
                        return;

                    try
                    {
                        // Do not follow junctions/symbolic links: they can escape the selected root or create recursion loops.
                        if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0)
                            continue;
                    }
                    catch (Exception ex)
                    {
                        cancel = PCKActions.progress?.ShowMessage($"{ex.Message}\n將略過此資料夾！", "警告", MessageType.Warning, PCKMessageBoxButtons.OKCancel) == PCKDialogResult.Cancel;
                        if (cancel)
                            return;
                        continue;
                    }

                    GetListOfFilesToPackRecursive(directory, files, ref basePath, ref version, ref packPathPrefix, ref cancel, cancellationToken);
                }
            }
            catch (Exception ex)
            {
                cancel = PCKActions.progress?.ShowMessage($"{ex.Message}\n將略過此資料夾剩餘的子資料夾！", "警告", MessageType.Warning, PCKMessageBoxButtons.OKCancel) == PCKDialogResult.Cancel;
                if (cancel)
                    return;
            }

            if (cancel || (cancellationToken?.IsCancellationRequested ?? false))
                return;

            try
            {
                foreach (string filePath in Directory.EnumerateFiles(folder))
                {
                    if (cancel || (cancellationToken?.IsCancellationRequested ?? false))
                        return;

                    try
                    {
                        if ((File.GetAttributes(filePath) & FileAttributes.ReparsePoint) != 0)
                            continue;

                        var file = new PCKPackerRegularFile(filePath, basePath);
                        file.UpdateFileInfo(version, packPathPrefix);
                        files.Add(file);
                        PCKActions.progress?.LogProgress(op, filePath);
                        PCKActions.progress?.LogProgress(op, files.Count, "找到檔案數：");
                    }
                    catch (Exception ex)
                    {
                        cancel = PCKActions.progress?.ShowMessage($"{ex.Message}\n將略過此檔案！", "警告", MessageType.Warning, PCKMessageBoxButtons.OKCancel) == PCKDialogResult.Cancel;
                        if (cancel)
                            return;
                    }
                }
            }
            catch (Exception ex)
            {
                cancel = PCKActions.progress?.ShowMessage($"{ex.Message}\n將略過此資料夾剩餘的檔案！", "警告", MessageType.Warning, PCKMessageBoxButtons.OKCancel) == PCKDialogResult.Cancel;
            }
        }

        public readonly struct VersionLimitRanges
        {
            public readonly ushort MinMajor, MinMinor, MinRevision;
            public readonly ushort MaxMajor, MaxMinor, MaxRevision;

            public VersionLimitRanges(ushort minMajor, ushort minMinor, ushort minRevision, ushort maxMajor, ushort maxMinor, ushort maxRevision)
            {
                MinMajor = minMajor; MinMinor = minMinor; MinRevision = minRevision;
                MaxMajor = maxMajor; MaxMinor = maxMinor; MaxRevision = maxRevision;
            }
        }

        /// <summary>
        /// Validates the structural fields stored in a PCK header.
        /// The PCK format version selects the binary layout; the Godot engine
        /// version fields are metadata and are not restricted to the UI's
        /// recommended format/version combinations.
        /// </summary>
        public static bool IsPCKVersionStructurallySupported(PCKVersion ver)
        {
            return ver.IsValid() && VersionLimits.ContainsKey(ver.Pack);
        }

        public static bool IsVersionInAllowedLimits(PCKVersion ver)
        {
            if (!ver.IsValid())
                return false;

            if (VersionLimits.TryGetValue(ver.Pack, out VersionLimitRanges ranges))
            {
                static ulong get_num(int major, int minor, int rev) { return ((ulong)major << 16 * 2) + ((ulong)minor << 16 * 1) + (ulong)rev; }

                ulong ver_num = get_num(ver.Major, ver.Minor, ver.Revision);
                ulong ver_min = get_num(ranges.MinMajor, ranges.MinMinor, ranges.MinRevision);
                ulong ver_max = get_num(ranges.MaxMajor, ranges.MaxMinor, ranges.MaxRevision);

                if (ver_num >= ver_min && ver_num <= ver_max)
                {
                    return true;
                }
            }

            return false;
        }

        static Exception FindAccessibleFolderAndAddHint(string dir, Exception ex)
        {
            if (!(ex is UnauthorizedAccessException))
                return ex;

            var accessible_dir = Path.GetDirectoryName(dir);
            while (!string.IsNullOrEmpty(accessible_dir))
            {
                try
                {
                    if (!Directory.Exists(accessible_dir))
                    {
                        Directory.CreateDirectory(accessible_dir);
                        break;
                    }
                    else
                    {
                        try
                        {
                            var fp = Path.Combine(accessible_dir, "godot_pck_explorer_access_test.delete_after_testing");
                            using (var f = File.OpenWrite(fp)) { }
                            File.Delete(fp);
                            break;
                        }
                        catch (Exception) { }
                    }
                }
                catch (Exception) { }

                accessible_dir = Path.GetDirectoryName(accessible_dir);
            }

            if (string.IsNullOrEmpty(accessible_dir))
            {
                return ex;
            }
            else
            {
                return new Exception(ex.Message + $"\n\n目前權限無法寫入目標資料夾。請改選具有寫入權限的上層資料夾： '{accessible_dir}'.", ex);
            }
        }

        /// <summary>
        /// The usual File.Open, but if there is an UnauthorizedAccessException, a hint will be displayed with the folder available for writing.
        /// </summary>
        /// <param name="path"></param>
        /// <param name="mode"></param>
        /// <param name="access"></param>
        /// <param name="share"></param>
        /// <returns></returns>
        static bool IsReservedWindowsDeviceName(ReadOnlySpan<char> segment)
        {
            // Avoid allocating a string for every segment in a large PCK index.
            int dotIndex = segment.IndexOf('.');
            int deviceNameLength = dotIndex >= 0 ? dotIndex : segment.Length;
            while (deviceNameLength > 0 && segment[deviceNameLength - 1] == ' ')
                deviceNameLength--;
            ReadOnlySpan<char> deviceName = segment[..deviceNameLength];

            if (deviceName.Equals("CON".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                deviceName.Equals("PRN".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                deviceName.Equals("AUX".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                deviceName.Equals("NUL".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                deviceName.Equals("CONIN$".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                deviceName.Equals("CONOUT$".AsSpan(), StringComparison.OrdinalIgnoreCase))
                return true;

            if (deviceName.Length != 4)
                return false;

            bool hasReservedPrefix = deviceName[..3].Equals("COM".AsSpan(), StringComparison.OrdinalIgnoreCase) ||
                deviceName[..3].Equals("LPT".AsSpan(), StringComparison.OrdinalIgnoreCase);
            char suffix = deviceName[3];
            return hasReservedPrefix && (suffix is >= '1' and <= '9' or '¹' or '²' or '³');
        }

        static readonly char[] InvalidVirtualPathSegmentCharacters = ['<', '>', ':', '"', '|', '?', '*', '\0'];

        internal static void ValidatePCKVirtualPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || path.IndexOf('\0') >= 0)
                throw new InvalidDataException("PCK 項目包含空白或無效的虛擬路徑。");

            // The previous implementation normalized slashes and then removed an
            // optional res:// or user:// prefix. Perform the same checks over spans
            // to avoid creating a normalized copy and a split array per index entry.
            ReadOnlySpan<char> normalized = path.AsSpan();
            int prefixLength = 0;
            if (StartsWithVirtualPathPrefix(normalized, "res://"))
                prefixLength = PCK_PREFIX_RES_LENGTH;
            else if (StartsWithVirtualPathPrefix(normalized, "user://"))
                prefixLength = PCK_PREFIX_USER_LENGTH;
            normalized = normalized[prefixLength..];

            if ((normalized.Length > 0 && IsPathSeparator(normalized[0])) || normalized.Contains(':'))
                throw new InvalidDataException($"PCK 項目必須使用相對虛擬路徑：「{path}」。");

            bool foundSegment = false;
            int position = 0;
            while (position < normalized.Length)
            {
                while (position < normalized.Length && IsPathSeparator(normalized[position]))
                    position++;
                if (position >= normalized.Length)
                    break;

                int segmentStart = position;
                while (position < normalized.Length && !IsPathSeparator(normalized[position]))
                    position++;
                ReadOnlySpan<char> segment = normalized[segmentStart..position];
                foundSegment = true;

                if (segment.SequenceEqual(".".AsSpan()) || segment.SequenceEqual("..".AsSpan()) ||
                    segment.IndexOfAny(InvalidVirtualPathSegmentCharacters) >= 0 ||
                    segment[^1] is ' ' or '.' || IsReservedWindowsDeviceName(segment))
                    throw new InvalidDataException($"PCK 項目包含無效的路徑區段：「{path}」。");
            }

            if (!foundSegment)
                throw new InvalidDataException($"PCK 項目包含無效的路徑區段：「{path}」。");
        }

        const int PCK_PREFIX_RES_LENGTH = 6;
        const int PCK_PREFIX_USER_LENGTH = 7;

        static bool IsPathSeparator(char value) => value is '/' or '\\';

        static bool StartsWithVirtualPathPrefix(ReadOnlySpan<char> path, string prefix)
        {
            if (path.Length < prefix.Length)
                return false;

            for (int i = 0; i < prefix.Length; i++)
            {
                char actual = path[i];
                char expected = prefix[i];
                if (expected == '/')
                {
                    if (!IsPathSeparator(actual))
                        return false;
                }
                else if (actual != expected)
                {
                    return false;
                }
            }

            return true;
        }

        internal static string GetSafeExtractionPath(string basePath, string relativePath)
        {
            if (string.IsNullOrWhiteSpace(basePath))
                throw new ArgumentException("解壓目的資料夾不可為空。", nameof(basePath));
            if (string.IsNullOrWhiteSpace(relativePath))
                throw new InvalidDataException("PCK 包含空白檔案路徑。");

            string normalized = relativePath.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            // Windows drive-relative paths (for example C:temp\file) are not considered rooted
            // by every path API, but must never be accepted from an untrusted PCK index.
            if (Path.IsPathRooted(normalized) || normalized.StartsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal) ||
                Regex.IsMatch(normalized, @"^[A-Za-z]:") || normalized.Contains(':'))
                throw new InvalidDataException($"PCK 不允許絕對路徑或裝置路徑：「{relativePath}」。");

            string[] segments = normalized.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries);
            static bool InvalidSegment(string segment)
            {
                if (segment.Length == 0 || segment == "." || segment == ".." ||
                    segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                    segment.IndexOfAny(new[] { '<', '>', ':', '"', '|', '?', '*' }) >= 0 ||
                    segment.EndsWith(' ') || segment.EndsWith('.'))
                    return true;

                return IsReservedWindowsDeviceName(segment);
            }

            if (segments.Length == 0 || segments.Any(InvalidSegment))
                throw new InvalidDataException($"PCK 路徑包含無效的路徑區段：「{relativePath}」。");

            string root = Path.GetFullPath(basePath);
            string target = Path.GetFullPath(Path.Combine(root, normalized));
            string relative = Path.GetRelativePath(root, target);
            if (relative == ".")
                throw new InvalidDataException("PCK 檔案路徑不可直接指向解壓根目錄。");
            if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidDataException($"PCK 路徑超出解壓目的資料夾：「{relativePath}」。");

            return target;
        }

        static void RejectIfReparsePoint(string path)
        {
            try
            {
                if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException($"已阻止透過符號連結或 junction 寫入：「{path}」。");
            }
            catch (FileNotFoundException)
            {
                // A missing segment is safe to inspect; later segments cannot exist beneath it.
            }
            catch (DirectoryNotFoundException)
            {
                // A missing segment is safe to inspect; later segments cannot exist beneath it.
            }
        }

        static void RejectReparsePointAncestors(string path)
        {
            string fullPath = Path.GetFullPath(path);
            string volumeRoot = Path.GetPathRoot(fullPath)
                ?? throw new InvalidDataException("解壓路徑缺少檔案系統根目錄。");
            string current = volumeRoot;

            RejectIfReparsePoint(current);

            string relative = Path.GetRelativePath(volumeRoot, fullPath);
            foreach (string segment in relative.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (segment == "." || segment == "..")
                    throw new InvalidDataException("解壓路徑包含無效的資料夾名稱。");

                current = Path.Combine(current, segment);
                RejectIfReparsePoint(current);
            }
        }

        internal static void ValidateSafeExtractionTarget(string basePath, string targetPath)
        {
            string root = Path.GetFullPath(basePath);
            string target = Path.GetFullPath(targetPath);
            string relative = Path.GetRelativePath(root, target);
            if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) || relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidDataException("解壓目標位於目的資料夾之外。");

            // Check the root's parent chain too: a normal-looking destination can itself be
            // located underneath a symlink/junction outside the destination tree.
            RejectReparsePointAncestors(root);
            RejectReparsePointAncestors(target);
        }

        internal static void EnsureSafeExtractionDirectory(string basePath, string directoryPath)
        {
            string root = Path.GetFullPath(basePath);
            string target = Path.GetFullPath(directoryPath);
            ValidateSafeExtractionTarget(root, Path.Combine(target, "__pck_safety_probe__"));

            if (!Directory.Exists(root))
                Directory.CreateDirectory(root);
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("解壓目的資料夾不可為符號連結或 junction。");

            string relative = Path.GetRelativePath(root, target);
            string current = root;
            if (relative != ".")
            {
                foreach (string segment in relative.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (segment == "." || segment == "..")
                        throw new InvalidDataException("解壓路徑包含無效的資料夾名稱。");
                    current = Path.Combine(current, segment);
                    if (!Directory.Exists(current))
                        Directory.CreateDirectory(current);
                    if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException($"已阻止透過符號連結或 junction 寫入：「{current}」。");
                }
            }
            RejectReparsePointAncestors(target);
        }

        public static FileStream CreateDirOpenFileAndCheckAccess(string path, FileMode mode, FileAccess access, FileShare share)
        {
            if (string.IsNullOrWhiteSpace(path))
                throw new ArgumentException("必須指定檔案路徑。", nameof(path));
            string fullPath = Path.GetFullPath(path);
            string dir = Path.GetDirectoryName(fullPath) ?? Path.GetPathRoot(fullPath)
                ?? throw new ArgumentException("檔案路徑沒有上層資料夾。", nameof(path));

            try
            {
                Directory.CreateDirectory(dir);
                return File.Open(fullPath, mode, access, share);
            }
            catch (Exception e)
            {
                throw FindAccessibleFolderAndAddHint(dir, e);
            }
        }

        /// <summary>
        /// The usual Directory.CreateDirectory, but if there is an UnauthorizedAccessException, a hint will be displayed with the folder available for writing.
        /// </summary>
        /// <param name="dir"></param>
        /// <returns></returns>
        /// <exception cref="Exception"></exception>
        public static bool CreateDirectoryAndCheckAccess(string dir)
        {
            try
            {
                Directory.CreateDirectory(dir);
                var fp = Path.Combine(dir, "godot_pck_explorer_access_test.delete_after_testing");
                using (var f = File.OpenWrite(fp)) { }
                File.Delete(fp);

                return true;
            }
            catch (Exception e)
            {
                throw FindAccessibleFolderAndAddHint(dir, e);
            }
        }
    }
}
