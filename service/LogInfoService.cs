using dy.net.model.dto;
using System.Buffers;
using System.Globalization;
using System.Text;

namespace dy.net.service
{
    public class LogInfoService
    {
        public const int DefaultPageLimit = 500;
        public const int MaxPageLimit = 1000;
        private const int ReadChunkSize = 16 * 1024;
        private const int MaxPageBytes = 512 * 1024;
        private const int MaxSingleLineBytes = 64 * 1024;
        private const int MaxContinuationLinesPerEntry = 128;

        public string ResolveLogDirectory(bool isDevelopment, string currentDirectory = null, string baseDirectory = null)
        {
            var cwdLogs = Path.Combine(
                string.IsNullOrWhiteSpace(currentDirectory) ? Directory.GetCurrentDirectory() : currentDirectory,
                "logs");
            var baseLogs = Path.Combine(
                string.IsNullOrWhiteSpace(baseDirectory) ? AppDomain.CurrentDomain.BaseDirectory : baseDirectory,
                "logs");

            if (isDevelopment)
            {
                return Directory.Exists(cwdLogs) || !Directory.Exists(baseLogs) ? cwdLogs : baseLogs;
            }

            // Serilog 默认写入相对工作目录 logs/；生产环境下优先返回实际存在的目录，避免列表与详情路径不一致
            if (Directory.Exists(cwdLogs))
            {
                return cwdLogs;
            }

            return Directory.Exists(baseLogs) ? baseLogs : cwdLogs;
        }

        public List<LogFileInfoDto> GetLogFiles(string logDirectory)
        {
            var logFiles = new List<LogFileInfoDto>();

            if (!Directory.Exists(logDirectory))
            {
                return logFiles;
            }

            var endDate = DateTime.Today;
            var startDate = endDate.AddDays(-9);
            string[] types = { "info", "debug", "error" };

            for (var date = startDate; date <= endDate; date = date.AddDays(1))
            {
                var dateStr = date.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

                foreach (var type in types)
                {
                    var filePath = Path.Combine(logDirectory, $"log-{type}-{dateStr}.txt");
                    if (File.Exists(filePath))
                    {
                        var fileInfo = new FileInfo(filePath);
                        logFiles.Add(new LogFileInfoDto
                        {
                            Type = type,
                            Date = dateStr,
                            FileName = fileInfo.Name,
                            FileSize = fileInfo.Length
                        });
                    }
                }
            }

            return logFiles.OrderByDescending(x => x.Date).ToList();
        }

        public Stream GetLogFileStream(string logDirectory, string type, string date)
        {
            ValidateLogQuery(type, date);

            var filePath = Path.Combine(logDirectory, $"log-{type}-{date}.txt");
            if (!File.Exists(filePath))
            {
                throw new FileNotFoundException("日志文件不存在", filePath);
            }

            return new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        }

        /// <summary>
        /// 从文件尾部（或指定字节游标之前）逆序流式按条读取日志，避免大日志文件一次性分配 LOH 大字符串。
        /// </summary>
        public async Task<LogPageDto> ReadLogPageAsync(
            string logDirectory,
            string type,
            string date,
            int limit = DefaultPageLimit,
            long? beforeOffset = null,
            CancellationToken cancellationToken = default)
        {
            ValidateLogQuery(type, date);
            limit = Math.Clamp(limit <= 0 ? DefaultPageLimit : limit, 1, MaxPageLimit);

            var filePath = Path.Combine(logDirectory, $"log-{type}-{date}.txt");
            if (!File.Exists(filePath))
            {
                return new LogPageDto
                {
                    FileExists = false,
                    HasMore = false,
                    NextCursor = null,
                    TotalBytes = 0
                };
            }

            await using var stream = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite,
                bufferSize: 4096,
                FileOptions.Asynchronous);

            var totalBytes = stream.Length;
            var endOffset = beforeOffset.HasValue
                ? Math.Clamp(beforeOffset.Value, 0L, totalBytes)
                : totalBytes;

            if (totalBytes == 0 || endOffset <= 0)
            {
                return new LogPageDto
                {
                    FileExists = true,
                    HasMore = false,
                    NextCursor = null,
                    TotalBytes = totalBytes
                };
            }

            var items = new List<string>(Math.Min(limit, 512));
            var pendingContinuations = new List<string>();
            var pendingBytes = 0;
            var committedBytes = 0;
            var committedCursor = endOffset;

            var chunkBuffer = ArrayPool<byte>.Shared.Rent(ReadChunkSize);
            var lineCarry = ArrayPool<byte>.Shared.Rent(MaxSingleLineBytes);
            var carryLength = 0;
            var carryTruncated = false;

            try
            {
                var cursor = endOffset;
                var skipTrailingNewline = true;
                var stopScanning = false;

                while (cursor > 0 && !stopScanning)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var toRead = (int)Math.Min(ReadChunkSize, cursor);
                    var chunkStart = cursor - toRead;
                    stream.Seek(chunkStart, SeekOrigin.Begin);
                    var bytesRead = await ReadExactBufferAsync(stream, chunkBuffer, toRead, cancellationToken).ConfigureAwait(false);
                    if (bytesRead <= 0)
                    {
                        break;
                    }

                    var segmentEnd = bytesRead;
                    if (skipTrailingNewline)
                    {
                        skipTrailingNewline = false;
                        if (segmentEnd > 0 && chunkBuffer[segmentEnd - 1] == (byte)'\n')
                        {
                            segmentEnd--;
                        }
                    }

                    for (var i = segmentEnd - 1; i >= 0; i--)
                    {
                        if (chunkBuffer[i] != (byte)'\n')
                        {
                            continue;
                        }

                        var sliceOffset = i + 1;
                        var sliceLength = segmentEnd - sliceOffset;
                        var lineStartOffset = chunkStart + sliceOffset;
                        var line = DecodeLineWithCarry(
                            chunkBuffer.AsSpan(sliceOffset, sliceLength),
                            lineCarry.AsSpan(0, carryLength),
                            carryTruncated,
                            isStartOfFile: false);

                        carryLength = 0;
                        carryTruncated = false;
                        segmentEnd = i;

                        if (!ConsumeScannedLine(
                            line,
                            lineStartOffset,
                            limit,
                            items,
                            pendingContinuations,
                            ref pendingBytes,
                            ref committedBytes,
                            ref committedCursor))
                        {
                            stopScanning = true;
                            break;
                        }
                    }

                    if (stopScanning)
                    {
                        break;
                    }

                    if (segmentEnd > 0)
                    {
                        PrependToCarry(chunkBuffer.AsSpan(0, segmentEnd), lineCarry, ref carryLength, ref carryTruncated);
                    }

                    cursor = chunkStart;

                    if (cursor == 0 && (carryLength > 0 || carryTruncated))
                    {
                        var firstLine = DecodeLineWithCarry(
                            ReadOnlySpan<byte>.Empty,
                            lineCarry.AsSpan(0, carryLength),
                            carryTruncated,
                            isStartOfFile: true);
                        carryLength = 0;
                        carryTruncated = false;

                        if (!ConsumeScannedLine(
                            firstLine,
                            0L,
                            limit,
                            items,
                            pendingContinuations,
                            ref pendingBytes,
                            ref committedBytes,
                            ref committedCursor))
                        {
                            stopScanning = true;
                        }
                    }
                    else if (cursor == 0 && pendingContinuations.Count > 0)
                    {
                        FlushPendingContinuationsAsStandaloneEntries(
                            0L,
                            items,
                            pendingContinuations,
                            ref pendingBytes,
                            ref committedBytes,
                            ref committedCursor);
                    }
                }

                // 到达文件开头仍存在未归属时间戳头部的续行（例如无时间戳的自由文本行），按原顺序输出且不丢失
                if (cursor == 0 && pendingContinuations.Count > 0)
                {
                    FlushPendingContinuationsAsStandaloneEntries(
                        0L,
                        items,
                        pendingContinuations,
                        ref pendingBytes,
                        ref committedBytes,
                        ref committedCursor);
                }

                // 已完整扫描到文件起始位置且未因分页上限提前中止时，游标必须归零，防止首字节为空行时重复返回非零游标
                if (!stopScanning && cursor == 0)
                {
                    committedCursor = 0;
                }

                var hasMore = committedCursor > 0;
                return new LogPageDto
                {
                    Items = items,
                    NextCursor = hasMore ? committedCursor : null,
                    HasMore = hasMore,
                    TotalBytes = totalBytes,
                    FileExists = true
                };
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(chunkBuffer);
                ArrayPool<byte>.Shared.Return(lineCarry);
            }
        }

        private static void ValidateLogQuery(string type, string date)
        {
            if (!DateTime.TryParseExact(
                date,
                "yyyyMMdd",
                CultureInfo.InvariantCulture,
                DateTimeStyles.None,
                out _))
            {
                throw new ArgumentException("日期格式错误，应为yyyyMMdd");
            }

            if (type != "info" && type != "debug" && type != "error")
            {
                throw new ArgumentException("日志类型只能是info、debug或error");
            }
        }

        private static async Task<int> ReadExactBufferAsync(
            Stream stream,
            byte[] buffer,
            int count,
            CancellationToken cancellationToken)
        {
            var totalRead = 0;
            while (totalRead < count)
            {
                var read = await stream.ReadAsync(
                    buffer.AsMemory(totalRead, count - totalRead),
                    cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }
                totalRead += read;
            }
            return totalRead;
        }

        private static void PrependToCarry(
            ReadOnlySpan<byte> prefix,
            byte[] carryBuffer,
            ref int carryLength,
            ref bool carryTruncated)
        {
            if (prefix.IsEmpty)
            {
                return;
            }

            if (prefix.Length >= carryBuffer.Length)
            {
                // 单行超过 64 KiB：保留该行最前面的 64 KiB（包含时间戳与消息头），标记行尾已截断
                prefix.Slice(0, carryBuffer.Length).CopyTo(carryBuffer);
                carryLength = carryBuffer.Length;
                carryTruncated = true;
                return;
            }

            var availableForExisting = carryBuffer.Length - prefix.Length;
            if (carryLength > availableForExisting)
            {
                carryLength = availableForExisting;
                carryTruncated = true;
            }

            if (carryLength > 0)
            {
                carryBuffer.AsSpan(0, carryLength).CopyTo(carryBuffer.AsSpan(prefix.Length, carryLength));
            }

            prefix.CopyTo(carryBuffer);
            carryLength += prefix.Length;
        }

        private static string DecodeLineWithCarry(
            ReadOnlySpan<byte> headSlice,
            ReadOnlySpan<byte> tailCarry,
            bool truncated,
            bool isStartOfFile)
        {
            int totalLen = headSlice.Length + tailCarry.Length;
            if (totalLen == 0)
            {
                return truncated ? "... [单行日志过长已截断]" : string.Empty;
            }

            byte[] rented = null;
            Span<byte> combined = totalLen <= 1024
                ? stackalloc byte[totalLen]
                : (rented = ArrayPool<byte>.Shared.Rent(totalLen)).AsSpan(0, totalLen);

            try
            {
                headSlice.CopyTo(combined);
                if (!tailCarry.IsEmpty)
                {
                    tailCarry.CopyTo(combined.Slice(headSlice.Length));
                }

                ReadOnlySpan<byte> span = combined;
                if (isStartOfFile && span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
                {
                    span = span.Slice(3);
                }

                if (span.Length > 0 && span[span.Length - 1] == (byte)'\r')
                {
                    span = span.Slice(0, span.Length - 1);
                }

                if (truncated)
                {
                    span = TrimIncompleteTrailingUtf8Sequence(span);
                    return Encoding.UTF8.GetString(span) + " ... [单行日志过长已截断]";
                }

                return span.IsEmpty ? string.Empty : Encoding.UTF8.GetString(span);
            }
            finally
            {
                if (rented != null)
                {
                    ArrayPool<byte>.Shared.Return(rented);
                }
            }
        }

        private static ReadOnlySpan<byte> TrimIncompleteTrailingUtf8Sequence(ReadOnlySpan<byte> bytes)
        {
            if (bytes.IsEmpty)
            {
                return bytes;
            }

            var i = bytes.Length - 1;
            var continuationCount = 0;
            while (i >= 0 && (bytes[i] & 0b1100_0000) == 0b1000_0000 && continuationCount < 3)
            {
                i--;
                continuationCount++;
            }

            if (i < 0)
            {
                return ReadOnlySpan<byte>.Empty;
            }

            var lead = bytes[i];
            var expectedLen = lead < 0x80 ? 1
                : (lead & 0b1110_0000) == 0b1100_0000 ? 2
                : (lead & 0b1111_0000) == 0b1110_0000 ? 3
                : (lead & 0b1111_1000) == 0b1111_0000 ? 4
                : 1;

            var actualLen = bytes.Length - i;
            return actualLen < expectedLen ? bytes.Slice(0, i) : bytes;
        }

        /// <summary>
        /// 处理逆序扫描出的一行；返回 false 表示当前页已满，应停止继续往前扫描。
        /// </summary>
        private static bool ConsumeScannedLine(
            string line,
            long lineStartOffset,
            int limit,
            List<string> items,
            List<string> pendingContinuations,
            ref int pendingBytes,
            ref int committedBytes,
            ref long committedCursor)
        {
            var estimatedLineBytes = Encoding.UTF8.GetByteCount(line) + 2;

            if (IsTimestampedLogHeader(line))
            {
                var entryBytes = estimatedLineBytes + pendingBytes;
                if (items.Count > 0 && committedBytes + entryBytes > MaxPageBytes)
                {
                    // 当前完整条目会超出单页字节预算：保留上一个已提交游标留待下一页读取，不丢失该条目及其堆栈续行
                    pendingContinuations.Clear();
                    pendingBytes = 0;
                    return false;
                }

                string entry;
                if (pendingContinuations.Count == 0)
                {
                    entry = line;
                }
                else
                {
                    var sb = new StringBuilder(line.Length + pendingBytes + 2);
                    sb.Append(line);
                    for (var idx = pendingContinuations.Count - 1; idx >= 0; idx--)
                    {
                        sb.Append('\n').Append(pendingContinuations[idx]);
                    }
                    entry = sb.ToString();
                    pendingContinuations.Clear();
                    pendingBytes = 0;
                }

                items.Add(entry);
                committedBytes += entryBytes;
                committedCursor = lineStartOffset;

                return items.Count < limit && committedBytes < MaxPageBytes;
            }

            // 非时间戳开头的续行（如异常堆栈）：暂存等待其归属的时间戳首行
            pendingContinuations.Add(line);
            pendingBytes += estimatedLineBytes;

            if (items.Count > 0 && committedBytes + pendingBytes > MaxPageBytes)
            {
                pendingContinuations.Clear();
                pendingBytes = 0;
                return false;
            }

            if (pendingContinuations.Count >= MaxContinuationLinesPerEntry)
            {
                FlushPendingContinuationsAsStandaloneEntries(
                    lineStartOffset,
                    items,
                    pendingContinuations,
                    ref pendingBytes,
                    ref committedBytes,
                    ref committedCursor);

                return items.Count < limit && committedBytes < MaxPageBytes;
            }

            return true;
        }

        private static void FlushPendingContinuationsAsStandaloneEntries(
            long lineStartOffset,
            List<string> items,
            List<string> pendingContinuations,
            ref int pendingBytes,
            ref int committedBytes,
            ref long committedCursor)
        {
            if (pendingContinuations.Count == 0)
            {
                return;
            }

            var sb = new StringBuilder(pendingBytes + 2);
            for (var idx = pendingContinuations.Count - 1; idx >= 0; idx--)
            {
                if (sb.Length > 0)
                {
                    sb.Append('\n');
                }
                sb.Append(pendingContinuations[idx]);
            }

            items.Add(sb.ToString());
            committedBytes += pendingBytes;
            committedCursor = lineStartOffset;
            pendingContinuations.Clear();
            pendingBytes = 0;
        }

        private static bool IsTimestampedLogHeader(string line)
        {
            if (string.IsNullOrEmpty(line) || line.Length < 19)
            {
                return false;
            }

            return IsAsciiDigit(line[0]) && IsAsciiDigit(line[1])
                && IsAsciiDigit(line[2]) && IsAsciiDigit(line[3])
                && line[4] == '-'
                && IsAsciiDigit(line[5]) && IsAsciiDigit(line[6])
                && line[7] == '-'
                && IsAsciiDigit(line[8]) && IsAsciiDigit(line[9])
                && line[10] == ' '
                && IsAsciiDigit(line[11]) && IsAsciiDigit(line[12])
                && line[13] == ':'
                && IsAsciiDigit(line[14]) && IsAsciiDigit(line[15])
                && line[16] == ':'
                && IsAsciiDigit(line[17]) && IsAsciiDigit(line[18]);
        }

        private static bool IsAsciiDigit(char c) => (uint)(c - '0') <= 9;
    }
}
