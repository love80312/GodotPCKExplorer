using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace GodotPCKExplorer
{
    public static class PCKActions
    {
        public static bool IsInited { get; private set; } = false;

        /// <summary>
        /// Indicates whether the encryption library is loaded.
        /// </summary>
        public static bool IsMbedTLSLibLoaded
        {
            get => mbedTLSLib != null;
        }

        static NativeLibraryLoader.NativeLibrary? mbedTLSLib = null;

        internal static IPCKProgressReporter progress;

        static bool PathsEqual(string first, string second)
        {
            string a = Path.GetFullPath(first);
            string b = Path.GetFullPath(second);
            return string.Equals(a, b, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }

        static PCKActions()
        {
            progress = new BasicPCKProgressReporter();
            LoadNativeLibs();
        }

        /// <summary>
        /// Initialize the library to work with PCK.
        /// </summary>
        public static void Init()
        {
            LoadNativeLibs();
            IsInited = true;
        }

        /// <summary>
        /// Initialize the library to work with PCK.
        /// </summary>
        /// <param name="progressReporter">Custom class for processing logs.</param>
        public static void Init(IPCKProgressReporter progressReporter)
        {
            progress = progressReporter;
            LoadNativeLibs();
            IsInited = true;
        }

        /// <summary>
        /// Initialize the library to work with PCK.
        /// </summary>
        /// <param name="logPrinter">Custom action for printing log texts.</param>
        public static void Init(Action<string> logPrinter)
        {
            var rep = new BasicPCKProgressReporter
            {
                PrintLogText = logPrinter
            };
            progress = rep;
            LoadNativeLibs();
            IsInited = true;
        }

        static void LoadNativeLibs()
        {
            // AppContext.BaseDirectory already points at the application output directory.
            var myFolder = Path.GetFullPath(AppContext.BaseDirectory);
            var platform = "NotImplemented";
            var lib = "mbedTLS_AES";
            var arch = "ARCH";
            var extension = "EXT";

            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                platform = "win";
                extension = ".dll";
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            {
                platform = "linux";
                extension = ".so";
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                platform = "mac";
                extension = ".dylib";
            }

            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                arch = "universal";
            }
            else
            {
                if (Environment.Is64BitProcess)
                    arch = "x64";
                else
                    arch = "x86";
            }

            var lib_path = Path.Combine(myFolder, "mbedTLS", $"{platform}_{arch}", $"{lib}{extension}");

            if (!IsMbedTLSLibLoaded)
            {
                try
                {
                    mbedTLSLib = new NativeLibraryLoader.NativeLibrary(lib_path);
                    mbedTLS.LoadMethods(mbedTLSLib);
                }
                catch (Exception ex)
                {
                    progress.Log(ex);
                }
            }
        }

        /// <summary>
        /// Clear the runtime before closing.
        /// </summary>
        public static void Cleanup()
        {
            mbedTLS.UnloadMethods();
            mbedTLSLib?.Dispose();
            mbedTLSLib = null;
            IsInited = false;
        }

        /// <summary>
        /// Check if the mbedTLS library is loaded correctly.
        /// </summary>
        /// <returns>Whether you can use the library.</returns>
        public static bool ValidateMbedTLS()
        {
            if (mbedTLSLib == null)
            {
                return false;
            }

            try
            {
                using var mbedtls = new mbedTLS();
            }
            catch
            {
                return false;
            }

            return true;
        }

        /// <summary>
        /// Show a message about the PCK and output the information to the logs.
        /// </summary>
        /// <param name="filePath">Path to the PCK file.</param>
        /// <param name="listFiles">Output a list of contents.</param>
        /// <param name="encKey">The encryption key, if the PCK is encrypted.</param>
        /// <param name="cancellationToken">Cancellation token to interrupt the extraction process.</param>
        /// <returns><c>true</c> if successful</returns>
        public static bool PrintInfo(string filePath, bool listFiles = false, string? encKey = null, CancellationToken? cancellationToken = null)
        {
            progress?.Log("PCK 資訊查詢開始");
            progress?.Log($"輸入檔案：{filePath}");

            if (File.Exists(filePath))
            {
                using var pckReader = new PCKReader();
                if (pckReader.OpenFile(
                    path: filePath,
                    logFileNamesProgress: listFiles,
                    getEncryptionKey: () => new PCKReaderEncryptionKeyResult() { Key = encKey ?? "" },
                    cancellationToken: cancellationToken))
                {
                    progress?.ShowMessage(
                        $"PCK 格式版本：{pckReader.PCK_Version.Pack}\nGodot 版本：{pckReader.PCK_Version.Major}.{pckReader.PCK_Version.Minor}.{pckReader.PCK_Version.Revision}\n" +
                        $"本程式使用的版本字串：{pckReader.PCK_Version.Pack}.{pckReader.PCK_Version.Major}.{pckReader.PCK_Version.Minor}.{pckReader.PCK_Version.Revision}\n" +
                        $"檔案數量：{pckReader.PCK_FileCount}" +
                        (pckReader.IsEncryptedIndex ? "\n檔案索引已加密" : "") +
                        (pckReader.IsEncryptedFiles ? "\n檔案內容已加密" : ""), "PCK 資訊", MessageType.Info);

                    return true;
                }
                else
                {
                    return false;
                }
            }
            else
            {
                progress?.ShowMessage($"指定的檔案不存在：「{filePath}」", "錯誤", MessageType.Error);
            }
            return false;
        }

        /// <summary>
        /// Change only the Godot-version metadata of an unencrypted PCK.
        /// The binary Pack format cannot be converted by editing the header fields.
        /// </summary>
        /// <param name="filePath">Path to the PCK file.</param>
        /// <param name="strVersion">A new version of the file. Format: [pack version].[godot major].[godot minor].[godot patch].</param>
        /// <param name="cancellationToken">Cancellation token to stop before replacing the original file.</param>
        /// <returns><c>true</c> if successful</returns>
        public static bool ChangeVersion(string filePath, string strVersion, CancellationToken? cancellationToken = null)
        {
            progress?.Log("變更 PCK 版本開始");
            progress?.Log($"輸入檔案：{filePath}");

            if (!File.Exists(filePath))
            {
                progress?.ShowMessage($"指定的檔案不存在：「{filePath}」", "錯誤", MessageType.Error);
                return false;
            }

            PCKVersion newVersion;
            try
            {
                newVersion = new PCKVersion(strVersion);
                if (!PCKUtils.IsPCKVersionStructurallySupported(newVersion))
                    throw new InvalidDataException($"不支援或不正確的 PCK 版本：「{newVersion}」。");
            }
            catch (Exception ex)
            {
                progress?.ShowMessage(ex, MessageType.Error);
                return false;
            }

            string fullPath;
            string? temporaryPath = null;
            long pckStartPosition;
            long originalLength;
            PCKVersion originalVersion;
            int originalFileCount;
            bool originalEmbedded;

            try
            {
                cancellationToken?.ThrowIfCancellationRequested();
                fullPath = Path.GetFullPath(filePath);
                originalLength = new FileInfo(fullPath).Length;

                using (var sourceReader = new PCKReader())
                {
                    // A complete open is intentional: it detects encrypted indexes and encrypted
                    // file entries before any byte of the original file can be changed.
                    if (!sourceReader.OpenFile(fullPath, logFileNamesProgress: false, cancellationToken: cancellationToken))
                    {
                        if (!(cancellationToken?.IsCancellationRequested ?? false))
                            progress?.ShowMessage("無法完整讀取 PCK。檔案未修改。", "錯誤", MessageType.Error);
                        return false;
                    }

                    if (sourceReader.IsEncrypted)
                    {
                        progress?.ShowMessage("不支援變更加密 PCK 的版本資訊。檔案未修改。", "錯誤", MessageType.Error);
                        return false;
                    }

                    originalVersion = sourceReader.PCK_Version;
                    if (newVersion.Pack != originalVersion.Pack)
                    {
                        progress?.ShowMessage(
                            $"不允許變更 PCK 格式版本（Pack）。原始格式為 {originalVersion.Pack}，指定格式為 {newVersion.Pack}。\n此功能只修改 Godot 版本資訊，不會轉換 PCK 二進位格式。檔案未修改。",
                            "錯誤", MessageType.Error);
                        return false;
                    }

                    pckStartPosition = sourceReader.PCK_StartPosition;
                    originalFileCount = sourceReader.PCK_FileCount;
                    originalEmbedded = sourceReader.PCK_Embedded;
                }

                string directory = Path.GetDirectoryName(fullPath)
                    ?? throw new ArgumentException("PCK 路徑沒有有效的上層資料夾。", nameof(filePath));
                temporaryPath = Path.Combine(directory, ".godotpck-version-" + Guid.NewGuid().ToString("N") + ".tmp");

                using (var source = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var target = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
                {
                    byte[] copyBuffer = new byte[PCKUtils.BUFFER_MAX_SIZE];
                    long copiedBytes = 0;
                    while (true)
                    {
                        cancellationToken?.ThrowIfCancellationRequested();
                        int read = source.Read(copyBuffer, 0, copyBuffer.Length);
                        if (read <= 0)
                            break;
                        target.Write(copyBuffer, 0, read);
                        copiedBytes += read;
                        int copyProgress = (int)Math.Min(100L, copiedBytes * 100L / Math.Max(1L, originalLength));
                        progress?.LogProgress("變更 PCK 版本", copyProgress);
                    }
                    if (target.Length != originalLength)
                        throw new IOException("暫存檔案大小與原始 PCK 不一致。");

                    long versionPosition = checked(pckStartPosition + sizeof(int));
                    if (versionPosition < 0 || versionPosition > target.Length - (4L * sizeof(int)))
                        throw new InvalidDataException("PCK 版本欄位超出檔案範圍。");

                    target.Position = versionPosition;
                    using (var writer = new BinaryWriter(target, System.Text.Encoding.UTF8, leaveOpen: true))
                    {
                        writer.Write(newVersion.Pack);
                        writer.Write(newVersion.Major);
                        writer.Write(newVersion.Minor);
                        writer.Write(newVersion.Revision);
                        writer.Flush();
                    }
                    target.Flush(flushToDisk: true);
                }

                cancellationToken?.ThrowIfCancellationRequested();

                // Validate the complete temporary file before replacing the original.
                using (var verificationReader = new PCKReader())
                {
                    if (!verificationReader.OpenFile(temporaryPath, logFileNamesProgress: false, cancellationToken: cancellationToken))
                    {
                        if (cancellationToken?.IsCancellationRequested ?? false)
                            throw new OperationCanceledException();
                        throw new InvalidDataException("修改後的暫存 PCK 無法重新開啟，已保留原始檔案。 ");
                    }
                    if (verificationReader.IsEncrypted || verificationReader.PCK_Version != newVersion ||
                        verificationReader.PCK_FileCount != originalFileCount ||
                        verificationReader.PCK_Embedded != originalEmbedded ||
                        verificationReader.PCK_StartPosition != pckStartPosition)
                        throw new InvalidDataException("修改後的 PCK 驗證結果不一致，已保留原始檔案。");
                }

                cancellationToken?.ThrowIfCancellationRequested();
                File.Replace(temporaryPath, fullPath, null, ignoreMetadataErrors: true);
                temporaryPath = null;

                progress?.ShowMessage($"版本資訊已安全變更。新版本：{newVersion}", "進度", MessageType.Info);
                progress?.Log("PCK 版本資訊變更完成；原始檔案已在驗證成功後才替換。");
                return true;
            }
            catch (OperationCanceledException)
            {
                progress?.Log("PCK 版本資訊變更已取消；原始檔案未修改。");
                return false;
            }
            catch (Exception ex)
            {
                progress?.ShowMessage(ex, MessageType.Error);
                progress?.Log(ex);
                return false;
            }
            finally
            {
                if (temporaryPath != null)
                {
                    try { File.Delete(temporaryPath); }
                    catch (Exception cleanupException) { progress?.Log(cleanupException); }
                }
            }
        }

        /// <summary>
        /// Extract files from PCK file.
        /// </summary>
        /// <param name="filePath">Path to the PCK file.</param>
        /// <param name="dirPath">The directory where the files will be extracted.</param>
        /// <param name="overwriteExisting">Whether to overwrite existing files.</param>
        /// <param name="files">List of files to extract. Format: res://[path to file]</param>
        /// <param name="check_md5">Whether to check MD5 after extraction.</param>
        /// <param name="encKey">The encryption key, if the PCK is encrypted.</param>
        /// <param name="cancellationToken">Cancellation token to interrupt the extraction process.</param>
        /// <returns><c>true</c> if successful</returns>
        public static bool Extract(string filePath, string dirPath, bool overwriteExisting = true, IEnumerable<string>? files = null, bool check_md5 = true, string? encKey = null, PCKExtractNoEncryptionKeyMode noKeyMode = PCKExtractNoEncryptionKeyMode.Cancel, CancellationToken? cancellationToken = null)
        {
            progress?.Log("PCK 解壓開始");
            progress?.Log($"輸入檔案：{filePath}");
            progress?.Log($"輸出資料夾：{dirPath}");

            if (File.Exists(filePath))
            {
                using var pckReader = new PCKReader();
                PCKReaderEncryptionKeyResult getEncKey()
                {
                    return new PCKReaderEncryptionKeyResult() { Key = encKey ?? "" };
                }

                if (pckReader.OpenFile(filePath, getEncryptionKey: getEncKey))
                {
                    List<string> extractedFiles;
                    List<string> failedFiles;
                    if (files != null)
                        return pckReader.ExtractFiles(
                            names: files,
                            extractedFiles: out extractedFiles,
                            failedFiles: out failedFiles,
                            folder: dirPath,
                            overwriteExisting: overwriteExisting,
                            checkMD5: check_md5,
                            getEncryptionKey: getEncKey,
                            noKeyMode: noKeyMode,
                            cancellationToken: cancellationToken);
                    else
                        return pckReader.ExtractAllFiles(
                            extractedFiles: out extractedFiles,
                            failedFiles: out failedFiles,
                            folder: dirPath,
                            overwriteExisting: overwriteExisting,
                            checkMD5: check_md5,
                            getEncryptionKey: getEncKey,
                            noKeyMode: noKeyMode,
                            cancellationToken: cancellationToken);
                }
                else
                {
                    return false;
                }
            }
            else
            {
                progress?.ShowMessage($"指定的檔案不存在：「{filePath}」", "錯誤", MessageType.Error);
            }
            return false;
        }

        /// <summary>
        /// Pack the files into a new PCK file.
        /// </summary>
        /// <param name="dirPath">The directory from which the files will be recursively packed.</param>
        /// <param name="outFilePath">The path to the new PCK file.</param>
        /// <param name="strVer">A version of the file. Format: [pack version].[godot major].[godot minor].[godot patch] e.g. <c>2.4.1.1</c></param>
        /// <param name="pckToPatch">The path to the PCK file that will be used to create the patched PCK.</param>
        /// <param name="packPathPrefix">The path prefix in the pack. For example, if the prefix is <c>test_folder/</c>, then the path <c>res://icon.png</c> is converted to <c>res://test_folder/icon.png</c>. Not applied to files from <see cref="pckToPatch"/></param>
        /// <param name="alignment">The address of each file will be aligned to this value.</param>
        /// <param name="embed">If enabled and an existing <see cref="filePath"/> is specified, then the PCK will be embedded into this file.</param>
        /// <param name="encKey">The encryption key if you want to encrypt a new PCK file.</param>
        /// <param name="encIndex">Whether to encrypt the index (list of contents).</param>
        /// <param name="encFiles">Whether to encrypt the contents of files.</param>
        /// <param name="cancellationToken">Cancellation token to interrupt the extraction process.</param>
        /// <returns><c>true</c> if successful</returns>
        public static bool Pack(string dirPath, string outFilePath, string strVer, string pckToPatch = "", string packPathPrefix = "", uint alignment = 16, bool embed = false, string? encKey = null, bool encIndex = false, bool encFiles = false, CancellationToken? cancellationToken = null)
        {
            if (Directory.Exists(dirPath))
            {
                var ver = new PCKVersion(strVer);
                if (!PCKUtils.IsPCKVersionStructurallySupported(ver))
                {
                    progress?.ShowMessage($"不支援或不正確的 PCK 版本：「{ver}」。", "錯誤", MessageType.Error);
                    return false;
                }

                if (!string.IsNullOrWhiteSpace(pckToPatch) && PathsEqual(outFilePath, pckToPatch))
                {
                    progress?.ShowMessage($"新檔案的路徑不可與修補檔相同。", "錯誤", MessageType.Error);
                    return false;
                }

                using var pckReader = new PCKReader();
                PCKReaderEncryptionKeyResult getEncKey()
                {
                    return new PCKReaderEncryptionKeyResult() { Key = encKey ?? "" };
                }

                Dictionary<string, PCKPackerFile> files = new Dictionary<string, PCKPackerFile>();
                if (!string.IsNullOrWhiteSpace(pckToPatch))
                {
                    if (pckReader.OpenFile(pckToPatch, getEncryptionKey: getEncKey, cancellationToken: cancellationToken))
                    {
                        // fill with original pck files
                        foreach (var f in pckReader.Files)
                            files[f.Key] = new PCKPackerPCKFile(f.Value);
                    }
                    else
                    {
                        progress?.ShowMessage($"無法開啟需要修補的檔案。", "錯誤", MessageType.Error);
                        return false;
                    }
                }

                var scanFiles = PCKUtils.GetListOfFilesToPack(dirPath, ver, packPathPrefix, cancellationToken);
                // Do not pack the destination executable/PCK into itself when the output is
                // placed inside the selected source directory.
                string fullOutputPath = Path.GetFullPath(outFilePath);
                scanFiles.RemoveAll(file => PathsEqual(file.OriginalPath, fullOutputPath));
                if (encFiles)
                    scanFiles.ForEach(f => f.IsEncrypted = true);

                // add new files or replace the originals from pck
                foreach (var f in scanFiles)
                    files[f.Path] = f;

                return Pack(files.Values, outFilePath, strVer, alignment, embed, encKey, encIndex, cancellationToken);
            }
            else
            {
                progress?.ShowMessage($"指定的資料夾不存在：「{dirPath}」", "錯誤", MessageType.Error);
            }
            return false;
        }

        /// <summary>
        /// Pack the files into a new PCK file.
        /// </summary>
        /// <param name="files">A list of files to be packed. Must be in a valid "res://" or "user://" format. See <see cref="PCKPackerPCKFile"/> to copy files from another PCK file.</param>
        /// <param name="outFilePath">The path to the new PCK file.</param>
        /// <param name="strVer">A version of the file. Format: [pack version].[godot major].[godot minor].[godot patch] e.g. <c>2.4.1.1</c></param>
        /// <param name="alignment">The address of each file will be aligned to this value.</param>
        /// <param name="embed">If enabled and an existing <see cref="filePath"/> is specified, then the PCK will be embedded into this file.</param>
        /// <param name="encKey">The encryption key if you want to encrypt a new PCK file.</param>
        /// <param name="encIndex">Whether to encrypt the index (list of contents).</param>
        /// <param name="cancellationToken">Cancellation token to interrupt the extraction process.</param>
        /// <returns><c>true</c> if successful</returns>
        public static bool Pack(IEnumerable<PCKPackerFile> files, string outFilePath, string strVer, uint alignment = 16, bool embed = false, string? encKey = null, bool encIndex = false, CancellationToken? cancellationToken = null)
        {
            if (files == null)
                throw new ArgumentNullException(nameof(files));
            var fileList = files.ToList();
            if (fileList.Any(file => file is PCKPackerRegularFile regular && PathsEqual(regular.OriginalPath, outFilePath)))
            {
                progress?.ShowMessage("輸出檔案不可同時是來源檔案。", "錯誤", MessageType.Error);
                return false;
            }
            foreach (var pckFile in fileList.OfType<PCKPackerPCKFile>())
            {
                if (pckFile.OriginalFile.StreamReader.BaseStream is FileStream sourceStream && PathsEqual(sourceStream.Name, outFilePath))
                {
                    progress?.ShowMessage("輸出檔案不可與來源 PCK 或執行檔相同。", "錯誤", MessageType.Error);
                    return false;
                }
            }
            files = fileList;
            if (!files.Any())
            {
                progress?.ShowMessage("沒有可封裝的檔案。", "錯誤", MessageType.Error);
                return false;
            }

            progress?.Log("PCK 封裝開始");
            progress?.Log($"輸出檔案：{outFilePath}");

            var ver = new PCKVersion(strVer);

            if (!PCKUtils.IsPCKVersionStructurallySupported(ver))
            {
                progress?.ShowMessage($"不支援或不正確的 PCK 版本：「{ver}」。", "錯誤", MessageType.Error);
                return false;
            }

            // Validate encryption options before creating a backup or touching the output.
            byte[]? encryptionKey;
            try
            {
                encryptionKey = PCKUtils.HexStringToByteArray(encKey);
                if (encryptionKey != null && encryptionKey.Length != 32)
                    throw new FormatException("AES-256 加密金鑰必須剛好為 32 位元組（64 個十六進位字元）。");
                if ((encIndex || fileList.Any(file => file is PCKPackerRegularFile regular && regular.IsEncrypted)) && encryptionKey == null)
                    throw new FormatException("已啟用加密，但尚未指定 AES-256 加密金鑰。");
                if (ver.Pack <= (int)PCKUtils.PACK_VERSION.Godot_3 &&
                    (encryptionKey != null || encIndex || fileList.Any(file => file is PCKPackerRegularFile regular && regular.IsEncrypted)))
                    throw new FormatException("Godot 2 與 Godot 3（PCK 格式版本 0、1）不支援 PCK 加密。");
            }
            catch (FormatException ex)
            {
                progress?.ShowMessage(ex.Message, "錯誤", MessageType.Error);
                return false;
            }

            // Create the embedded-executable backup only after all input validation succeeds.
            var oldPCKFile = Path.ChangeExtension(outFilePath, "old" + Path.GetExtension(outFilePath));
            if (embed)
            {
                try
                {
                    if (File.Exists(oldPCKFile))
                        File.Delete(oldPCKFile);
                    File.Copy(outFilePath, oldPCKFile);
                }
                catch (Exception ex)
                {
                    progress?.ShowMessage("無法建立檔案備份：\n" + ex.Message, "錯誤", MessageType.Error);
                    progress?.Log(ex.StackTrace);
                    return false;
                }
            }

            if (PCKPacker.PackFiles(outFilePath, embed, files, ver, alignment, encryptionKey, encIndex, cancellationToken))
            {
                return true;
            }
            else
            {
                if (embed)
                {
                    // restore backup
                    try
                    {
                        if (File.Exists(outFilePath))
                            File.Delete(outFilePath);
                        File.Move(oldPCKFile, outFilePath);
                    }
                    catch (Exception ex)
                    {
                        progress?.Log("[錯誤] 無法還原備份檔案。\n" + ex.Message);
                        progress?.Log(ex.StackTrace);
                    }
                }
            }
            return false;
        }

        /// <summary>
        /// Make a copy of the PCK file as a separate file.
        /// </summary>
        /// <param name="exeFile">EXE or any other file that contains PCK inside.</param>
        /// <param name="outFile">The path to the new PCK file.</param>
        /// <param name="removeBackup">Whether to delete the backup if the operation completes successfully.</param>
        /// <param name="showMessage">Whether to show messages when operations are completed successfully.</param>
        /// <param name="cancellationToken">Cancellation token to interrupt the extraction process.</param>
        /// <returns><c>true</c> if successful</returns>
        public static bool Rip(string exeFile, string? outFile = null, bool removeBackup = false, bool showMessage = true, CancellationToken? cancellationToken = null)
        {
            progress?.Log("擷取 PCK 開始");
            progress?.Log($"輸入檔案：{exeFile}");
            progress?.Log($"輸出檔案：{outFile}");

            if (File.Exists(exeFile))
            {
                bool res = false;
                long to_write = 0;

                using (var pckReader = new PCKReader())
                {
                    res = pckReader.OpenFile(exeFile, false, readOnlyHeaderGodot4: true, logFileNamesProgress: false, cancellationToken: cancellationToken);
                    if (!res)
                    {
                        progress?.ShowMessage($"此檔案不包含嵌入式 PCK。", "錯誤", MessageType.Error);
                        return false;
                    }
                    to_write = pckReader.PCK_StartPosition;

                    if (!pckReader.PCK_Embedded)
                    {
                        progress?.ShowMessage($"選取的檔案是一般 .pck 檔案，無須執行此操作。", "錯誤", MessageType.Error);
                        return false;
                    }

                    if (outFile != null && PathsEqual(outFile, exeFile))
                    {
                        progress?.ShowMessage("輸出 PCK 路徑不可與來源執行檔相同。", "錯誤", MessageType.Error);
                        return false;
                    }

                    // rip pck
                    if (outFile != null)
                    {
                        if (pckReader.RipPCKFileFromExe(outFile, cancellationToken))
                        {
                            if (showMessage)
                                progress?.ShowMessage($"已完成從其他檔案擷取 PCK。", "進度", MessageType.Info);
                        }
                        else
                        {
                            return false;
                        }
                    }
                }

                if (res && outFile == null)
                {
                    // Keep a backup, but build the shortened executable in a sibling temporary
                    // file and atomically replace the original only after the copy completes.
                    string oldExeFile = Path.ChangeExtension(exeFile, "old" + Path.GetExtension(exeFile));
                    string? tempExeFile = null;
                    try
                    {
                        if (File.Exists(oldExeFile))
                            File.Delete(oldExeFile);
                        File.Copy(exeFile, oldExeFile, false);

                        string directory = Path.GetDirectoryName(Path.GetFullPath(exeFile))
                            ?? throw new ArgumentException("執行檔路徑沒有上層資料夾。", nameof(exeFile));
                        tempExeFile = Path.Combine(directory, ".godotpck-" + Guid.NewGuid().ToString("N") + ".tmp");

                        using (var source = new BinaryReader(File.Open(exeFile, FileMode.Open, FileAccess.Read, FileShare.Read)))
                        using (var target = new BinaryWriter(File.Open(tempExeFile, FileMode.CreateNew, FileAccess.Write, FileShare.None)))
                        {
                            long remaining = to_write;
                            byte[] buffer = new byte[PCKUtils.BUFFER_MAX_SIZE];
                            while (remaining > 0)
                            {
                                if (cancellationToken?.IsCancellationRequested ?? false)
                                    return false;

                                int count = (int)Math.Min(buffer.Length, remaining);
                                PCKUtils.ReadExactly(source.BaseStream, buffer, 0, count);
                                target.Write(buffer, 0, count);
                                remaining -= count;
                            }
                            target.Flush();
                        }

                        if (cancellationToken?.IsCancellationRequested ?? false)
                            return false;

                        File.Replace(tempExeFile, exeFile, null, true);
                        tempExeFile = null;

                        if (showMessage)
                            progress?.ShowMessage($"已移除嵌入式 PCK。原始檔案備份為「{oldExeFile}」。", "進度", MessageType.Info);

                        if (removeBackup)
                            File.Delete(oldExeFile);
                    }
                    catch (Exception ex)
                    {
                        progress?.ShowMessage(ex, MessageType.Error);
                        progress?.Log(ex);
                        return false;
                    }
                    finally
                    {
                        if (tempExeFile != null)
                        {
                            try { File.Delete(tempExeFile); }
                            catch (Exception cleanupException) { progress?.Log(cleanupException); }
                        }
                    }
                }

                return res;
            }
            else
            {
                progress?.ShowMessage($"指定的檔案不存在：「{exeFile}」", "錯誤", MessageType.Error);
            }
            return false;
        }

        /// <summary>
        /// Remove the PCK part from the file.
        /// </summary>
        /// <param name="exeFile">EXE or any other file that contains PCK inside.</param>
        /// <param name="removeBackup">Whether to delete the backup if the operation completes successfully.</param>
        /// <param name="showMessage">Whether to show messages when operations are completed successfully.</param>
        /// <param name="cancellationToken">Cancellation token to interrupt the extraction process.</param>
        /// <returns><c>true</c> if successful</returns>
        public static bool Remove(string exeFile, bool removeBackup = false, bool showMessage = true, CancellationToken? cancellationToken = null)
        {
            return Rip(exeFile, null, removeBackup, showMessage, cancellationToken);
        }

        /// <summary>
        /// Merge an existing PCK with an EXE or any other file.
        /// </summary>
        /// <param name="pckFile">Path to the PCK file.</param>
        /// <param name="exeFile">EXE or any other file without PCK inside.</param>
        /// <param name="removeBackup">Whether to delete the backup if the operation completes successfully.</param>
        /// <param name="cancellationToken">Cancellation token to interrupt the extraction process.</param>
        /// <returns><c>true</c> if successful</returns>
        public static bool Merge(string pckFile, string exeFile, bool removeBackup = false, CancellationToken? cancellationToken = null)
        {
            progress?.Log("合併 PCK 開始");
            progress?.Log($"輸入檔案：{pckFile}");
            progress?.Log($"輸出檔案：{exeFile}");

            if (File.Exists(pckFile) && File.Exists(exeFile))
            {
                using var pckReader = new PCKReader();

                bool res = pckReader.OpenFile(pckFile, readOnlyHeaderGodot4: true, logFileNamesProgress: false, cancellationToken: cancellationToken);
                if (!res)
                {
                    pckReader.Close();
                    progress?.ShowMessage($"無法開啟 PCK 檔案。", "錯誤", MessageType.Error);
                    return false;
                }

                if (PathsEqual(exeFile, pckFile))
                {
                    pckReader.Close();
                    progress?.ShowMessage("輸出檔案不可與來源 PCK 相同。", "錯誤", MessageType.Error);
                    return false;
                }

                // create backup
                var oldExeFile = Path.ChangeExtension(exeFile, "old" + Path.GetExtension(exeFile));
                try
                {
                    if (File.Exists(oldExeFile))
                        File.Delete(oldExeFile);
                    File.Copy(exeFile, oldExeFile);
                }
                catch (Exception ex)
                {
                    pckReader.Close();
                    progress?.ShowMessage("無法建立檔案備份：\n" + ex.Message, "錯誤", MessageType.Error);
                    progress?.Log(ex.StackTrace);
                    return false;
                }

                // merge
                if (exeFile != null)
                    if (pckReader.MergePCKFileIntoExe(exeFile, cancellationToken))
                        progress?.ShowMessage($"已完成將 PCK 合併至其他檔案。", "進度", MessageType.Info);
                    else
                    {
                        pckReader.Close();

                        // restore backup
                        try
                        {
                            if (File.Exists(exeFile))
                                File.Delete(exeFile);
                            File.Move(oldExeFile, exeFile);
                        }
                        catch (Exception ex)
                        {
                            progress?.Log("[錯誤] 無法還原備份檔案。\n" + ex.Message);
                            progress?.Log(ex.StackTrace);
                        }

                        return false;
                    }

                // remove backup
                try
                {
                    if (removeBackup)
                        File.Delete(oldExeFile);
                }
                catch (Exception ex)
                {
                    progress?.ShowMessage(ex, MessageType.Error);
                }

                return res;
            }
            else
            {
                string missing = !File.Exists(pckFile) ? pckFile : exeFile;
                progress?.ShowMessage($"指定的檔案不存在：「{missing}」。", "錯誤", MessageType.Error);
            }
            return false;
        }

        /// <summary>
        /// Split the EXE and PCK into 2 separate files.
        /// </summary>
        /// <param name="exeFile">EXE or any other file that contains PCK inside.</param>
        /// <param name="newExeName">The path to the new EXE file. PCK will have the same name.</param>
        /// <param name="removeBackup">Whether to delete the backup if the operation completes successfully.</param>
        /// <param name="cancellationToken">Cancellation token to interrupt the extraction process.</param>
        /// <returns><c>true</c> if successful</returns>
        public static bool Split(string exeFile, string? newExeName = null, bool removeBackup = true, CancellationToken? cancellationToken = null)
        {
            progress?.Log("分割 PCK 開始");
            progress?.Log($"輸入檔案：{exeFile}");

            if (File.Exists(exeFile))
            {
                var name = exeFile;
                if (newExeName != null)
                {
                    name = Path.GetFullPath(newExeName);

                    if (PathsEqual(name, exeFile))
                    {
                        progress?.ShowMessage($"新產生的檔案組不可與原始檔案同名：{newExeName}", "錯誤", MessageType.Error);
                        return false;
                    }
                    if (File.Exists(name))
                    {
                        progress?.ShowMessage($"目的檔案已存在：「{name}」。", "錯誤", MessageType.Error);
                        return false;
                    }

                    try
                    {
                        string destinationDirectory = Path.GetDirectoryName(name)
                            ?? throw new ArgumentException("目的檔案沒有有效的上層資料夾。", nameof(newExeName));
                        PCKUtils.CreateDirectoryAndCheckAccess(destinationDirectory);

                        progress?.Log($"[資訊] 進度：正在將原始檔案複製至 {name}");
                        File.Copy(exeFile, name, false);
                    }
                    catch (Exception ex)
                    {
                        progress?.ShowMessage(ex, MessageType.Error);
                        return false;
                    }
                }

                var pckName = Path.ChangeExtension(name, ".pck");
                if (PathsEqual(pckName, exeFile) || PathsEqual(pckName, name))
                {
                    progress?.ShowMessage("產生的 PCK 路徑與執行檔路徑衝突。", "錯誤", MessageType.Error);
                    if (newExeName != null && File.Exists(name))
                        File.Delete(name);
                    return false;
                }
                if (File.Exists(pckName))
                {
                    progress?.ShowMessage($"目的 PCK 檔案已存在：「{pckName}」。", "錯誤", MessageType.Error);
                    if (newExeName != null && File.Exists(name))
                        File.Delete(name);
                    return false;
                }
                if (Rip(name, pckName, false, false, cancellationToken))
                {
                    if (Remove(name, removeBackup, false, cancellationToken))
                    {
                        progress?.ShowMessage($"分割完成。原始檔案：「{exeFile}」。\n新檔案：「{name}」及「{pckName}」", "進度", MessageType.Info);
                        return true;
                    }
                }

                // remove new broken files
                if (newExeName != null)
                {
                    progress?.Log($"嘗試刪除損毀的新檔案組：「{name}」及「{pckName}」");
                    try
                    {
                        if (File.Exists(name))
                            File.Delete(name);
                    }
                    catch (Exception ex)
                    {
                        progress?.ShowMessage(ex, MessageType.Error);
                    }

                    try
                    {
                        if (File.Exists(pckName))
                            File.Delete(pckName);

                    }
                    catch (Exception ex)
                    {
                        progress?.ShowMessage(ex, MessageType.Error);
                    }
                }

                return false;
            }
            else
            {
                progress?.ShowMessage($"指定的檔案不存在：「{exeFile}」", "錯誤", MessageType.Error);
            }
            return false;
        }

    }
}
