using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace GodotPCKExplorer
{
    /// <summary>
    /// Resolves the external files referenced by a Godot Sparse Bundle.
    /// A bundle can be stored as a loose .sparsepck beside its assets, or inside
    /// an Android APK/AAB ZIP archive.
    /// </summary>
    public sealed class PCKBundleSource : IDisposable
    {
        const int CopyBufferSize = 128 * 1024;

        readonly string? directoryRoot;
        readonly ZipArchive? archive;
        readonly string archiveDirectory;
        bool disposed;

        /// <summary>
        /// Creates a loose-file source. Assets are resolved relative to the
        /// directory containing <paramref name="sparsePackPath"/>.
        /// </summary>
        public PCKBundleSource(string sparsePackPath)
        {
            if (string.IsNullOrWhiteSpace(sparsePackPath))
                throw new ArgumentException("Sparse PCK 路徑不可為空。", nameof(sparsePackPath));

            string fullPath = Path.GetFullPath(sparsePackPath);
            directoryRoot = Path.GetDirectoryName(fullPath)
                ?? throw new InvalidDataException("無法取得 Sparse PCK 的所在資料夾。");
            archiveDirectory = string.Empty;
        }

        PCKBundleSource(ZipArchive archive, string archiveDirectory)
        {
            this.archive = archive ?? throw new ArgumentNullException(nameof(archive));
            this.archiveDirectory = NormalizeArchiveDirectory(archiveDirectory);
        }

        /// <summary>
        /// Tries to open an Android APK/AAB Sparse Bundle. If the archive is valid
        /// but does not contain an assets.sparsepck entry, returns false so the
        /// caller can retain its normal PCK/embedded-PCK fallback behavior.
        /// The returned source owns the ZIP archive and must remain alive while
        /// the PCK is open.
        /// </summary>
        public static bool TryOpenAndroidArchive(string archivePath, out PCKBundleSource? source, out Stream? sparsePackStream)
        {
            if (string.IsNullOrWhiteSpace(archivePath))
                throw new ArgumentException("Android 封裝檔路徑不可為空。", nameof(archivePath));

            source = null;
            sparsePackStream = null;
            string fullPath = Path.GetFullPath(archivePath);
            FileStream? archiveStream = null;
            ZipArchive? zip = null;
            try
            {
                archiveStream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                zip = new ZipArchive(archiveStream, ZipArchiveMode.Read, leaveOpen: false);

                string[] preferredEntries = Path.GetExtension(fullPath).Equals(".aab", StringComparison.OrdinalIgnoreCase)
                    ? new[] { "base/assets/assets.sparsepck", "assets/assets.sparsepck", "assets.sparsepck" }
                    : new[] { "assets/assets.sparsepck", "base/assets/assets.sparsepck", "assets.sparsepck" };

                ZipArchiveEntry? indexEntry = null;
                foreach (string candidate in preferredEntries)
                {
                    indexEntry = zip.GetEntry(candidate);
                    if (indexEntry != null)
                        break;
                }

                // Some repackaged Android archives place the asset directory below
                // an additional module folder. Accept a unique conventional entry.
                if (indexEntry == null)
                {
                    ZipArchiveEntry[] matches = zip.Entries
                        .Where(entry => !entry.FullName.EndsWith("/", StringComparison.Ordinal) &&
                            (entry.FullName.Equals("assets.sparsepck", StringComparison.Ordinal) ||
                             entry.FullName.EndsWith("/assets/assets.sparsepck", StringComparison.Ordinal)))
                        .ToArray();

                    if (matches.Length == 1)
                        indexEntry = matches[0];
                }

                if (indexEntry == null)
                {
                    // Dispose the ZIP (and its underlying FileStream) before the
                    // caller re-opens the same file as a conventional PCK source.
                    zip.Dispose();
                    zip = null;
                    archiveStream = null;
                    return false;
                }

                int separator = indexEntry.FullName.LastIndexOf('/');
                string assetDirectory = separator >= 0 ? indexEntry.FullName.Substring(0, separator + 1) : string.Empty;
                var openedSource = new PCKBundleSource(zip, assetDirectory);
                zip = null; // Ownership transferred to PCKBundleSource.
                archiveStream = null;

                try
                {
                    Stream openedPackStream = CopyEntryToTemporaryStream(indexEntry, "Sparse PCK 索引");
                    source = openedSource;
                    sparsePackStream = openedPackStream;
                    return true;
                }
                catch
                {
                    openedSource.Dispose();
                    throw;
                }
            }
            catch
            {
                zip?.Dispose();
                if (zip == null)
                    archiveStream?.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Opens one sidecar asset. The returned stream is seekable and must be
        /// disposed by the caller.
        /// </summary>
        public Stream OpenRead(string virtualPath, string salt)
        {
            ThrowIfDisposed();
            string simplifiedPath = SimplifyVirtualPath(virtualPath);
            string normalizedSalt = salt ?? string.Empty;

            foreach (string relativeAssetPath in GetAssetPathCandidates(simplifiedPath, normalizedSalt))
            {
                if (!TryResolveAsset(relativeAssetPath, out string? filePath, out ZipArchiveEntry? entry))
                    continue;

                if (filePath != null)
                    return new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (entry != null)
                    return CopyEntryToTemporaryStream(entry, $"Sparse Bundle 資產「{virtualPath}」");
            }

            throw CreateAssetNotFoundException(virtualPath);
        }

        /// <summary>
        /// Gets the uncompressed asset length without copying ZIP assets to disk.
        /// </summary>
        internal long GetAssetLength(string virtualPath, string salt)
        {
            ThrowIfDisposed();
            string simplifiedPath = SimplifyVirtualPath(virtualPath);
            string normalizedSalt = salt ?? string.Empty;

            foreach (string relativeAssetPath in GetAssetPathCandidates(simplifiedPath, normalizedSalt))
            {
                if (!TryResolveAsset(relativeAssetPath, out string? filePath, out ZipArchiveEntry? entry))
                    continue;

                return filePath != null ? new FileInfo(filePath).Length : entry!.Length;
            }

            throw CreateAssetNotFoundException(virtualPath);
        }

        /// <summary>
        /// Reads only a small prefix of an external asset. ZIP entries are streamed
        /// directly, avoiding a full temporary-file copy when validating encryption headers.
        /// </summary>
        internal byte[] ReadAssetPrefix(string virtualPath, string salt, int count)
        {
            ThrowIfDisposed();
            if (count < 0)
                throw new ArgumentOutOfRangeException(nameof(count));

            string simplifiedPath = SimplifyVirtualPath(virtualPath);
            string normalizedSalt = salt ?? string.Empty;

            foreach (string relativeAssetPath in GetAssetPathCandidates(simplifiedPath, normalizedSalt))
            {
                if (!TryResolveAsset(relativeAssetPath, out string? filePath, out ZipArchiveEntry? entry))
                    continue;

                using Stream input = filePath != null
                    ? new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read)
                    : entry!.Open();

                byte[] prefix = new byte[count];
                int totalRead = 0;
                while (totalRead < prefix.Length)
                {
                    int read = input.Read(prefix, totalRead, prefix.Length - totalRead);
                    if (read <= 0)
                        throw new EndOfStreamException($"Sparse Bundle 資產「{virtualPath}」的標頭資料不完整。");
                    totalRead += read;
                }
                return prefix;
            }

            throw CreateAssetNotFoundException(virtualPath);
        }

        bool TryResolveAsset(string relativeAssetPath, out string? filePath, out ZipArchiveEntry? entry)
        {
            filePath = null;
            entry = null;

            if (directoryRoot != null)
            {
                string candidatePath = GetSafeAssetPath(directoryRoot, relativeAssetPath);
                if (File.Exists(candidatePath))
                {
                    filePath = candidatePath;
                    return true;
                }
            }
            else if (archive != null)
            {
                string entryName = archiveDirectory + relativeAssetPath;
                ZipArchiveEntry? candidateEntry = archive.GetEntry(entryName);
                if (candidateEntry != null && !candidateEntry.FullName.EndsWith("/", StringComparison.Ordinal))
                {
                    entry = candidateEntry;
                    return true;
                }
            }

            return false;
        }

        FileNotFoundException CreateAssetNotFoundException(string virtualPath)
        {
            string sourceDescription = directoryRoot ?? "Android APK/AAB";
            return new FileNotFoundException($"找不到 Sparse Bundle 外部資產：「{virtualPath}」（來源：{sourceDescription}）。");
        }

        /// <summary>
        /// Computes the SHA-256 filename used by Godot for salted sparse assets.
        /// The salt is the Latin-1 string read from the 32-byte PCK header field.
        /// </summary>
        public static string ComputeHashedAssetName(string virtualPath, string salt)
        {
            string simplifiedPath = SimplifyVirtualPath(virtualPath);
            if (string.IsNullOrEmpty(salt))
                throw new ArgumentException("計算雜湊資產名稱時必須提供 salt。", nameof(salt));

            // Godot's FileAccessPack and Android exporter hash the simplified
            // requested path. The runtime path normally includes the res:// prefix.
            byte[] input = Encoding.UTF8.GetBytes(simplifiedPath + salt);
            return Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant();
        }

        static IEnumerable<string> GetAssetPathCandidates(string simplifiedPath, string salt)
        {
            if (!string.IsNullOrEmpty(salt))
            {
                // Godot hashes the simplified runtime path. The Android exporter
                // receives the canonical res:// path even when the PCK index itself
                // stores a prefix-free path (Godot 4.4+), so prefer that candidate.
                string canonicalPath = simplifiedPath.StartsWith(PCKUtils.PathPrefixRes, StringComparison.Ordinal) ||
                    simplifiedPath.StartsWith(PCKUtils.PathPrefixUser, StringComparison.Ordinal)
                    ? simplifiedPath
                    : PCKUtils.PathPrefixRes + simplifiedPath;
                yield return ComputeHashedAssetName(canonicalPath, salt);

                // Keep a prefix-free fallback for older/custom bundle producers.
                if (!string.Equals(canonicalPath, simplifiedPath, StringComparison.Ordinal))
                    yield return ComputeHashedAssetName(simplifiedPath, salt);
            }
            else
            {
                string relativePath = simplifiedPath.StartsWith(PCKUtils.PathPrefixRes, StringComparison.Ordinal)
                    ? simplifiedPath.Substring(PCKUtils.PathPrefixRes.Length)
                    : simplifiedPath;
                yield return relativePath;
            }
        }

        static string SimplifyVirtualPath(string virtualPath)
        {
            if (string.IsNullOrWhiteSpace(virtualPath))
                throw new InvalidDataException("Sparse Bundle 項目包含空白路徑。");

            PCKUtils.ValidatePCKVirtualPath(virtualPath);

            string normalized = virtualPath.Replace('\\', '/');
            string prefix = string.Empty;
            if (normalized.StartsWith(PCKUtils.PathPrefixRes, StringComparison.Ordinal))
            {
                prefix = PCKUtils.PathPrefixRes;
                normalized = normalized.Substring(prefix.Length);
            }
            else if (normalized.StartsWith(PCKUtils.PathPrefixUser, StringComparison.Ordinal))
            {
                prefix = PCKUtils.PathPrefixUser;
                normalized = normalized.Substring(prefix.Length);
            }

            string[] segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0)
                throw new InvalidDataException("Sparse Bundle 項目路徑不可指向根目錄。");

            return prefix + string.Join("/", segments);
        }

        static string GetSafeAssetPath(string root, string relativeAssetPath)
        {
            if (string.IsNullOrWhiteSpace(relativeAssetPath) || Path.IsPathRooted(relativeAssetPath) ||
                relativeAssetPath.Contains(':') || relativeAssetPath.IndexOf('\0') >= 0)
                throw new InvalidDataException("Sparse Bundle 資產路徑無效。");

            string normalized = relativeAssetPath.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            string[] segments = normalized.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0 || segments.Any(segment => segment is "." or ".."))
                throw new InvalidDataException("Sparse Bundle 資產路徑包含不允許的路徑區段。");

            string fullRoot = Path.GetFullPath(root);
            string fullPath = Path.GetFullPath(Path.Combine(fullRoot, normalized));
            string relative = Path.GetRelativePath(fullRoot, fullPath);
            if (Path.IsPathRooted(relative) || relative == ".." ||
                relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
                relative.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidDataException("Sparse Bundle 資產路徑超出來源資料夾。");

            // Lexical containment alone does not stop a sidecar path from escaping
            // through a symlink or Windows junction inside the source directory.
            string currentPath = fullRoot;
            foreach (string segment in segments)
            {
                currentPath = Path.Combine(currentPath, segment);
                if (File.Exists(currentPath) || Directory.Exists(currentPath))
                {
                    if ((File.GetAttributes(currentPath) & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException("Sparse Bundle 外部資產路徑不可經由符號連結或 junction 存取。");
                }
            }

            return fullPath;
        }

        static string NormalizeArchiveDirectory(string directory)
        {
            if (string.IsNullOrEmpty(directory))
                return string.Empty;
            string normalized = directory.Replace('\\', '/').TrimStart('/');
            if (!normalized.EndsWith("/", StringComparison.Ordinal))
                normalized += "/";
            if (normalized.Split('/').Any(segment => segment is "." or ".."))
                throw new InvalidDataException("APK/AAB Sparse Bundle 路徑無效。");
            return normalized;
        }

        static FileStream CopyEntryToTemporaryStream(ZipArchiveEntry entry, string description)
        {
            if (entry.Length < 0)
                throw new InvalidDataException($"{description} 的長度無效。");

            string temporaryPath = Path.Combine(Path.GetTempPath(), "GodotPCKExplorer-" + Guid.NewGuid().ToString("N") + ".tmp");
            FileStream? temporary = null;
            try
            {
                temporary = new FileStream(
                    temporaryPath,
                    FileMode.CreateNew,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    CopyBufferSize,
                    FileOptions.DeleteOnClose);

                using Stream input = entry.Open();
                byte[] buffer = new byte[CopyBufferSize];
                long remaining = entry.Length;
                while (remaining > 0)
                {
                    int requested = (int)Math.Min(buffer.Length, remaining);
                    int read = input.Read(buffer, 0, requested);
                    if (read <= 0)
                        throw new EndOfStreamException($"{description} 提前結束。");

                    temporary.Write(buffer, 0, read);
                    remaining -= read;
                }

                if (input.ReadByte() != -1)
                    throw new InvalidDataException($"{description} 的解壓縮長度與 ZIP 索引不一致。");

                temporary.Flush();
                temporary.Position = 0;
                FileStream result = temporary;
                temporary = null;
                return result;
            }
            finally
            {
                temporary?.Dispose();
            }
        }

        void ThrowIfDisposed()
        {
            if (disposed)
                throw new ObjectDisposedException(nameof(PCKBundleSource));
        }

        public void Dispose()
        {
            if (disposed)
                return;

            disposed = true;
            archive?.Dispose();
        }
    }
}
