using GodotPCKExplorer;
using System.Drawing;
using System.Text;

namespace PCKBruteforcer
{
    public class Bruteforcer
    {
        public static readonly int ProgressMaximum = 10000;

        public static readonly Color ProgressDefaultColor = Color.LimeGreen;
        public static readonly Color ProgressFoundColor = Color.Gold;
        public static readonly Color ProgressErrorColor = Color.IndianRed;

        public double ReportUpdateInterval = 0.25;

        struct StartData(string exe, string pck, bool encIndex, long startPos, long endPos, CancellationTokenSource ct, int threadIdx, string? testFileName, PCKReaderFile? testFile, MemoryStream? memStr)
        {
            public string exe = exe;
            public string pck = pck;
            public bool encIndex = encIndex;
            public long startPos = startPos;
            public long endPos = endPos;
            public CancellationTokenSource ct = ct;
            public Action<int, long>? reportProgress = null;
            public int threadIdx = threadIdx;
            public string? testFileName = testFileName;
            public PCKReaderFile? testFile = testFile;
            public MemoryStream? memStr = memStr;
        }

        public struct ResultData(bool result, string key, long address)
        {
            public bool found = result;
            public string key = key;
            public long address = address;
        }

        public struct ReportData(TimeSpan elapsedTime, TimeSpan remainingTime, double progressPercent, ThreadProgressData[] threadsData)
        {
            public TimeSpan ElapsedTime = elapsedTime;
            public TimeSpan RemainingTime = remainingTime;
            public double ProgressPercent = progressPercent;
            public ThreadProgressData[] ThreadsData = threadsData;
        }

        public struct ThreadProgressData(int progress, string text, Color color)
        {
            public int progress = progress;
            public string text = text;
            public Color color = color;
        }

        readonly Action? disablePCKLogs_cb;
        readonly Action? enablePCKLogs_cb;
        readonly Action<string>? setOutputText_cb;
        readonly Action<string>? log_cb;
        readonly Action<Exception>? logException_cb;
        readonly Action<ReportData>? reportProgress_cb;
        readonly Action<ResultData>? foundAlert_cb;
        readonly Action? finished_cb;

        void DisablePCKLogs()
        {
            disablePCKLogs_cb?.Invoke();
        }

        void EnablePCKLogs()
        {
            enablePCKLogs_cb?.Invoke();
        }

        void SetOutputText(string text)
        {
            setOutputText_cb?.Invoke(text);
        }

        void Log(string text)
        {
            log_cb?.Invoke(text);
        }

        void Log(Exception ex)
        {
            logException_cb?.Invoke(ex);
        }

        void ReportProgress(ReportData data)
        {
            reportProgress_cb?.Invoke(data);
        }

        void FoundAlert(ResultData res)
        {
            foundAlert_cb?.Invoke(res);
        }

        void Finished()
        {
            finished_cb?.Invoke();
        }

        public Bruteforcer(Action? disablePCKLogs_cb = null, Action? enablePCKLogs_cb = null, Action<string>? setOutputText_cb = null, Action<string>? log_cb = null, Action<Exception>? logException_cb = null, Action<ReportData>? reportProgress_cb = null, Action<ResultData>? foundAlert_cb = null, Action? finished_cb = null)
        {
            this.disablePCKLogs_cb = disablePCKLogs_cb;
            this.enablePCKLogs_cb = enablePCKLogs_cb;
            this.setOutputText_cb = setOutputText_cb;
            this.log_cb = log_cb;
            this.logException_cb = logException_cb;
            this.reportProgress_cb = reportProgress_cb;
            this.foundAlert_cb = foundAlert_cb;
            this.finished_cb = finished_cb;
        }

        public void Start(string exe, string pck, long startAdr, long endAdr, int threadsCount, bool inMemory, CancellationTokenSource ct)
        {
            bool use_custom_output = false;
            DateTime start_time = DateTime.UtcNow;
            double max_time = TimeSpan.FromHours(999).TotalSeconds;
            string ex_text = string.Empty;
            try
            {
                if (Thread.CurrentThread.Name == null)
                    Thread.CurrentThread.Name = $"{nameof(Bruteforcer)} main";

                if (threadsCount <= 0)
                    throw new ArgumentOutOfRangeException(nameof(threadsCount), "執行緒數量必須大於零。");
                if (ct == null)
                    throw new ArgumentNullException(nameof(ct));
                if (!PCKActions.ValidateMbedTLS())
                {
                    use_custom_output = true;
                    SetOutputText("加密程式庫未載入或載入異常，無法繼續。");
                    return;
                }

                if (startAdr < 0 || endAdr < 0 || startAdr > endAdr)
                {
                    use_custom_output = true;
                    SetOutputText("選取的搜尋位址範圍無效。");
                    return;
                }

                long exeLength = new FileInfo(exe).Length;
                if (startAdr > exeLength || endAdr > exeLength)
                {
                    use_custom_output = true;
                    SetOutputText("選取的搜尋範圍超出執行檔大小。");
                    return;
                }

                string? pck_in_memory_file_name = null;
                PCKReaderFile? pck_in_memory_file = null;
                PCKVersion pck_version;
                long pck_StartPosition;
                long pck_EndPosition;
                bool pck_encIndex;
                bool pck_embeded;
                long pck_FileBase;
                long pck_FileBaseAddress;
                long pck_IndexBase;
                long pck_IndexBaseAddress;

                using (PCKReader pck_reader = new())
                {
                    // Read the header first. An encrypted index cannot be parsed until its key
                    // is known, but the Bruteforcer is specifically searching for that key.
                    if (!pck_reader.OpenFile(pck,
                                     show_NotPCKError: true,
                                     readOnlyHeaderGodot4: true,
                                     logFileNamesProgress: false,
                                     cancellationToken: ct.Token))
                    {
                        use_custom_output = true;
                        SetOutputText("無法開啟指定的 PCK 檔案。");
                        return;
                    }

                    if (!pck_reader.IsEncryptedIndex)
                    {
                        // The index is readable, so reopen it fully to obtain encrypted file entries.
                        pck_reader.Close();
                        if (!pck_reader.OpenFile(pck,
                                         show_NotPCKError: true,
                                         readOnlyHeaderGodot4: false,
                                         logFileNamesProgress: false,
                                         cancellationToken: ct.Token))
                        {
                            use_custom_output = true;
                            SetOutputText("無法讀取 PCK 檔案索引。");
                            return;
                        }
                    }

                    if (pck_reader.PCK_Version.Pack < (int)PCKUtils.PACK_VERSION.Godot_4)
                    {
                        use_custom_output = true;
                        SetOutputText("不支援此 PCK 版本。");
                        return;
                    }

                    if (!pck_reader.IsEncrypted)
                    {
                        use_custom_output = true;
                        SetOutputText("檔案未加密。");
                        return;
                    }

                    pck_version = pck_reader.PCK_Version;
                    pck_StartPosition = pck_reader.PCK_StartPosition;
                    pck_EndPosition = pck_reader.PCK_EndPosition;
                    pck_encIndex = pck_reader.IsEncryptedIndex;
                    pck_embeded = pck_reader.PCK_Embedded;
                    pck_FileBase = pck_reader.PCK_FileBase;
                    pck_FileBaseAddress = pck_reader.PCK_FileBaseAddressOffset;
                    pck_IndexBase = pck_reader.PCK_IndexBase;
                    pck_IndexBaseAddress = pck_reader.PCK_IndexBaseAddressOffset;

                    if (pck_reader.Files.Count > 0)
                    {
                        // Find only encrypted files
                        // Empty encrypted files cannot validate a candidate key: their plaintext MD5
                        // is constant regardless of the decrypted bytes. Require a non-empty sample.
                        var enc_files = pck_reader.Files.Where((f) => f.Value.IsEncrypted && f.Value.Size > 0).ToList();

                        // First, find small files between 5KB and 1MB in size to have enough info for validation.
                        var files = enc_files.Where((f) => f.Value.Size >= 1024 * 5 && f.Value.Size < 1024 * 1024).OrderBy((f) => f.Value.Size).ToList();
                        if (files.Any())
                        {
                            pck_in_memory_file_name = files.First().Key;
                            pck_in_memory_file = files.First().Value;
                        }
                        else
                        {
                            // Then smaller files
                            files = enc_files.Where((f) => f.Value.Size > 512 && f.Value.Size < 1024 * 5).OrderByDescending((f) => f.Value.Size).ToList();
                            if (files.Any())
                            {
                                pck_in_memory_file_name = files.First().Key;
                                pck_in_memory_file = files.First().Value;
                            }
                            else
                            {
                                // Then first larger files but not too big
                                files = enc_files.Where((f) => f.Value.Size > 512 && f.Value.Size < 1024 * 1024 * 256).OrderBy((f) => f.Value.Size).ToList();
                                if (files.Any())
                                {
                                    pck_in_memory_file_name = files.First().Key;
                                    pck_in_memory_file = files.First().Value;
                                }
                                else
                                {
                                    // Fall back to the smallest encrypted file of any size, if one exists.
                                    var fallbackFile = enc_files.OrderBy(f => f.Value.Size).FirstOrDefault();
                                    if (fallbackFile.Value == null)
                                    {
                                        use_custom_output = true;
                                        SetOutputText("PCK 中沒有可用於驗證金鑰的加密檔案。");
                                        return;
                                    }
                                    pck_in_memory_file_name = fallbackFile.Key;
                                    pck_in_memory_file = fallbackFile.Value;
                                }
                            }
                        }

                        if (pck_in_memory_file.Size > 1024 * 1024 * 100)
                        {
                            SetOutputText($"用來測試加密金鑰的檔案大於 100 MB：\r\n{pck_in_memory_file.Size / (1024 * 1024):F2} MB\r\n這會大幅降低搜尋速度，但此檔案仍是目前最小的加密檔案。");
                        }
                    }
                    else if (!pck_reader.IsEncryptedIndex)
                    {
                        SetOutputText("PCK 不包含任何加密檔案，無法解密。");
                        return;
                    }
                }

                byte[]? encMemChunk = null;
                if (pck_encIndex)
                {
                    if (inMemory)
                    {
                        using var fileReader = new BinaryReader(File.Open(pck, FileMode.Open, FileAccess.Read, FileShare.Read));
                        fileReader.BaseStream.Position = pck_StartPosition;

                        if (pck_version.Pack < (int)PCKUtils.PACK_VERSION.Godot_4_5)
                        {
                            long chunkLength = pck_FileBase - pck_StartPosition;
                            if (chunkLength < 0 || chunkLength > int.MaxValue)
                                throw new InvalidDataException("加密的 PCK 索引標頭過大，無法載入記憶體搜尋。");
                            encMemChunk = new byte[(int)chunkLength];
                            fileReader.BaseStream.ReadExactly(encMemChunk);
                        }
                        else
                        {
                            // this requires part of the header and the full index section
                            long headerLength = pck_FileBase - pck_StartPosition;
                            long indexLength = pck_EndPosition - pck_IndexBase;
                            if (headerLength < 0 || indexLength < 0 || headerLength > int.MaxValue || indexLength > int.MaxValue || headerLength + indexLength > int.MaxValue)
                                throw new InvalidDataException("加密的 PCK 索引過大，無法載入記憶體搜尋。");
                            int header_size = (int)headerLength;
                            int index_size = (int)indexLength;

                            encMemChunk = new byte[checked(header_size + index_size)];
                            fileReader.BaseStream.ReadExactly(encMemChunk, 0, header_size);
                            fileReader.BaseStream.Position = pck_IndexBase;
                            fileReader.BaseStream.ReadExactly(encMemChunk, header_size, index_size);

                            using MemoryStream mem_stream = new(encMemChunk);
                            using BinaryWriter w = new(mem_stream);

                            // patch offsets
                            w.BaseStream.Position = pck_FileBaseAddress - pck_StartPosition;
                            w.Write((long)-1);

                            w.BaseStream.Position = pck_IndexBaseAddress - pck_StartPosition;
                            w.Write((long)header_size);
                        }
                    }
                }

                else if (pck_in_memory_file != null)
                {
                    if (inMemory)
                    {
                        using var fileReader = new BinaryReader(File.Open(pck, FileMode.Open, FileAccess.Read, FileShare.Read));
                        // Read encrypted header
                        using var encReader = new PCKEncryptedFileReader(fileReader, [], pck_in_memory_file.Offset);
                        // Restore position to header start
                        fileReader.BaseStream.Position = pck_in_memory_file.Offset;

                        if (encReader.TotalFileSize < 0 || encReader.TotalFileSize > int.MaxValue)
                            throw new InvalidDataException("加密樣本檔案過大，無法載入記憶體。");
                        encMemChunk = new byte[(int)encReader.TotalFileSize];
                        fileReader.BaseStream.Position = pck_in_memory_file.Offset;
                        fileReader.BaseStream.ReadExactly(encMemChunk);
                    }
                }
                else
                {
                    use_custom_output = true;
                    SetOutputText("沒有可解密的資料。");
                    return;
                }

                List<Thread> threads = [];
                ResultData[] thread_results = Array.Empty<ResultData>();
                ThreadProgressData[] thread_progress = Array.Empty<ThreadProgressData>();
                object task_progress_mutex = new();
                bool workerFailed = false;

                using (var exeReader = new BinaryReader(File.Open(exe, FileMode.Open, FileAccess.Read, FileShare.Read)))
                {
                    if (endAdr == startAdr)
                    {
                        endAdr = Math.Min(endAdr + 1, exeReader.BaseStream.Length);
                    }

                    long endPos = endAdr;

                    if (pck_embeded && endPos > pck_StartPosition)
                    {
                        if (startAdr > pck_StartPosition)
                        {
                            use_custom_output = true;
                            SetOutputText("起始位址大於嵌入式 PCK 的起始位置，已取消。");
                            return;
                        }
                        else
                        {
                            SetOutputText($"結束位址超過嵌入式 PCK 的起始位置。\r\n搜尋範圍已限制在 PCK 起始位址：{pck_StartPosition}");
                            endPos = pck_StartPosition;
                        }
                    }

                    long searchLength = endPos - startAdr;
                    if (searchLength <= 0)
                    {
                        use_custom_output = true;
                        SetOutputText("選取的搜尋範圍是空的。");
                        return;
                    }
                    if (threadsCount > searchLength)
                        threadsCount = checked((int)Math.Min(searchLength, int.MaxValue));

                    // The worker count can be reduced to the search range. Allocate
                    // per-thread state only after the final count is known.
                    thread_results = new ResultData[threadsCount];
                    thread_progress = new ThreadProgressData[threadsCount];
                    long baseChunkSize = searchLength / threadsCount;
                    long extraBytes = searchLength % threadsCount;
                    long nextStart = startAdr;
                    for (int i = 0; i < threadsCount; i++)
                    {
                        // Distribute the remainder one byte at a time across the first
                        // workers. This creates contiguous, non-overlapping ranges whose
                        // union is exactly [startAdr, endPos), including the 2-thread case.
                        long chunkSize = baseChunkSize + (i < extraBytes ? 1 : 0);
                        long start = nextStart;
                        long end = checked(start + chunkSize);
                        nextStart = end;

                        Log($"執行緒 {i}：起始位址 {start}，結束位址 {end}");

                        thread_progress[i] = new ThreadProgressData(0, "準備中", ProgressDefaultColor);

                        var args = new StartData(
                            exe,
                            pck,
                            pck_encIndex,
                            start,
                            end,
                            ct,
                            i,
                            pck_in_memory_file_name,
                            pck_in_memory_file,
                            encMemChunk != null ? new MemoryStream(encMemChunk) : null);

                        args.reportProgress = (percent, address) =>
                        {
                            lock (task_progress_mutex)
                            {
                                var data = thread_progress[args.threadIdx];
                                data.text = address.ToString();
                                data.progress = percent;
                                thread_progress[args.threadIdx] = data;
                            }
                        };

                        var th = new Thread(() =>
                        {
                            try
                            {
                                thread_results[args.threadIdx] = BruteforcePartial(args);
                            }
                            catch (Exception ex)
                            {
                                lock (task_progress_mutex)
                                {
                                    thread_results[args.threadIdx] = new ResultData();
                                    thread_progress[args.threadIdx] = new ThreadProgressData(ProgressMaximum, "錯誤", ProgressErrorColor);
                                    workerFailed = true;
                                }

                                // A failed worker means the search coverage is incomplete.
                                // Stop all other workers rather than reporting a false "not found".
                                try { args.ct.Cancel(); } catch (ObjectDisposedException) { }
                                Log(ex);
                            }
                        });

                        threads.Add(th);
                        th.Start();
                    }

                    if (nextStart != endPos)
                        throw new InvalidOperationException("金鑰搜尋位址區段未完整涵蓋指定範圍。");
                }

                using var pb_update_token = new CancellationTokenSource();
                var ui_update_time = DateTime.UtcNow;
                var pb_update = Task.Run(() =>
                {
                    TimeSpan remaining_time = TimeSpan.Zero;
                    double previousPercent = 0;
                    DateTime previousTime = DateTime.UtcNow;
                    var deltaBuffer = new CircularBuffer(48);

                    while (true)
                    {
                        if (!pb_update_token.IsCancellationRequested &&
                            (DateTime.UtcNow - ui_update_time).TotalSeconds < ReportUpdateInterval)
                        {
                            pb_update_token.Token.WaitHandle.WaitOne(50);
                            continue;
                        }

                        ThreadProgressData[] snapshot;
                        lock (task_progress_mutex)
                            snapshot = (ThreadProgressData[])thread_progress.Clone();

                        double percent = snapshot.Length == 0 ? 0 :
                            (snapshot.Sum(p => p.progress) / (double)snapshot.Length) / ProgressMaximum * 100;
                        var elapsed = DateTime.UtcNow - start_time;

                        if (!pb_update_token.IsCancellationRequested)
                        {
                            double elapsedSincePrevious = Math.Max((DateTime.UtcNow - previousTime).TotalSeconds, 0.000001);
                            double rate = Math.Max(deltaBuffer.Avg(), 0.00000001);
                            double remainingSeconds = Math.Min(elapsedSincePrevious * ((100 - percent) / rate), max_time);
                            remaining_time = TimeSpan.FromSeconds(Math.Max(0, remainingSeconds));
                        }

                        deltaBuffer.Push(percent - previousPercent);
                        previousPercent = percent;
                        previousTime = DateTime.UtcNow;
                        ReportProgress(new ReportData(elapsed, remaining_time, percent, snapshot));
                        ui_update_time = DateTime.UtcNow;

                        if (pb_update_token.IsCancellationRequested)
                            break;
                    }
                });

                try
                {
                var threads_res = new ResultData();
                for (int i = 0; i < threads.Count; i++)
                {
                    threads[i].Join();

                    ResultData res = thread_results[i];

                    if (res.found)
                    {
                        threads_res = res;

                        Log($"執行緒 {i} 在位址 {res.address} 找到金鑰 {res.key}");
                        lock (task_progress_mutex)
                        {
                            thread_progress[i] = new ThreadProgressData(ProgressMaximum, thread_progress[i].text, ProgressFoundColor);
                        }
                    }
                    else
                    {
                        Log($"執行緒 {i} 未找到金鑰");
                    }
                }

                if (threads_res.found)
                {
                    use_custom_output = true;
                    FoundAlert(threads_res);
                    SetOutputText($"{threads_res.key}\r\n位址：{threads_res.address}");
                }
                else if (workerFailed)
                {
                    use_custom_output = true;
                    SetOutputText("搜尋執行緒發生錯誤，未能完整檢查搜尋範圍；請查看記錄。");
                }
                else if (ct.IsCancellationRequested)
                {
                    use_custom_output = true;
                    var str = "已取消";
                    SetOutputText(str);
                    Log(str);
                }

                }
                finally
                {
                    pb_update_token.Cancel();
                    pb_update.Wait();
                }

            }
            catch (Exception ex)
            {
                ex_text = $"發生例外：\n{ex.Message}";
            }
            finally
            {
                EnablePCKLogs();
                if (!use_custom_output)
                {
                    if (string.IsNullOrWhiteSpace(ex_text))
                        SetOutputText("找不到符合的金鑰");
                    else
                        SetOutputText($"{ex_text}\n找不到符合的金鑰");
                }

                Finished();
            }
        }

        ResultData BruteforcePartial(StartData args)
        {
            if (Thread.CurrentThread.Name == null)
                Thread.CurrentThread.Name = $"Bruteforce thread {args.threadIdx}";
            // Wait some time for the GUI update 
            Thread.Sleep(250);

            long hex_position = 0;
            int current_progress = 0;

            try
            {
                using var exeReader = new BinaryReader(File.Open(args.exe, FileMode.Open, FileAccess.Read, FileShare.Read));

                Log($"執行緒 {args.threadIdx} 已從位址 {args.startPos} 開始搜尋");
                var exeStream = exeReader.BaseStream;
                exeStream.Position = args.startPos;

                double data_length = args.endPos - args.startPos;

                if (args.encIndex)
                {
                    using PCKReader pckReader = new();
                    using BinaryReader br = new(
                        args.memStr != null ? args.memStr : File.Open(args.pck, FileMode.Open, FileAccess.Read, FileShare.Read),
                        Encoding.UTF8, args.memStr != null);

                    while ((args.endPos - exeStream.Position) > 0)
                    {
                        if (args.ct.IsCancellationRequested)
                        {
                            return new ResultData();
                        }

                        hex_position = exeStream.Position;
                        current_progress = (int)((exeStream.Position - args.startPos) / data_length * ProgressMaximum);
                        args.reportProgress?.Invoke(current_progress, hex_position);

                        var bytes = exeReader.ReadBytes(32);
                        if (bytes.Length < 32)
                        {
                            return new ResultData();
                        }

                        br.BaseStream.Position = 0;
                        DisablePCKLogs();
                        bool res = pckReader.OpenFile(
                            br,
                            getEncryptionKey: () => new PCKReaderEncryptionKeyResult() { KeyBytes = bytes },
                            disableExceptions: true,
                            cancellationToken: args.ct.Token);
                        pckReader.Close();
                        EnablePCKLogs();

                        if (res)
                        {
                            args.ct.Cancel();
                            return new ResultData(true, PCKUtils.ByteArrayToHexString(bytes), hex_position);
                        }

                        // Move to next byte
                        exeStream.Seek(-32 + 1, SeekOrigin.Current);
                    }
                }
                else
                {
                    if (args.testFile == null)
                    {
                        throw new NullReferenceException(nameof(args.testFile));
                    }

                    long sampleBufferSize = PCKUtils.AlignAddress(args.testFile.Size, mbedTLS.CHUNK_SIZE);
                    if (sampleBufferSize < 0 || sampleBufferSize > int.MaxValue)
                        throw new InvalidDataException("加密樣本檔案過大，無法載入記憶體驗證。");
                    using BinaryWriter memFile = new(new MemoryStream((int)sampleBufferSize));
                    using BinaryReader br = new(
                        args.memStr != null ? args.memStr : File.Open(args.pck, FileMode.Open, FileAccess.Read, FileShare.Read),
                        Encoding.UTF8, true);

                    while ((args.endPos - exeStream.Position) > 0)
                    {
                        if (args.ct.IsCancellationRequested)
                        {
                            return new ResultData();
                        }

                        hex_position = exeStream.Position;
                        current_progress = (int)((exeStream.Position - args.startPos) / data_length * ProgressMaximum);
                        args.reportProgress?.Invoke(current_progress, hex_position);

                        var bytes = exeReader.ReadBytes(32);
                        if (bytes.Length < 32)
                        {
                            return new ResultData();
                        }

                        DisablePCKLogs();
                        br.BaseStream.Position = args.memStr != null ? 0 : args.testFile.Offset;
                        long fileSize = 0;
                        using (var r = new PCKEncryptedFileReader(br, bytes))
                        {
                            memFile.BaseStream.Position = 0;
                            foreach (var chunk in r.ReadDencryptedBlocks())
                            {
                                fileSize += chunk.Length;
                                memFile.Write(chunk.Span);
                            }
                        }
                        EnablePCKLogs();

                        if (args.testFile.MD5.SequenceEqual(PCKUtils.GetStreamMD5(memFile.BaseStream, 0, fileSize)))
                        {
                            args.ct.Cancel();
                            return new ResultData(true, PCKUtils.ByteArrayToHexString(bytes), hex_position);
                        }

                        // Move to next byte
                        exeStream.Seek(-32 + 1, SeekOrigin.Current);
                    }
                }
            }
            finally
            {
                args.reportProgress?.Invoke(current_progress, hex_position);
                args.memStr?.Dispose();
            }

            return new ResultData();
        }
    }
}
