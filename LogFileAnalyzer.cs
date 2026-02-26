using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Text;

namespace LogAnalyzer;

/// <summary>
/// High-performance log file analyzer that uses memory-mapped files and parallel processing
/// to efficiently count IP address occurrences in large log files (10GB+).
/// 
/// Strategy:
/// 1. Memory-mapped I/O — avoids loading the entire file into RAM; the OS pages data on demand.
/// 2. Parallel chunk processing — divides the file into N chunks (one per CPU core),
///    adjusting boundaries to align on newlines so no line is split.
/// 3. Per-thread local dictionaries — zero lock contention during the hot counting loop.
/// 4. Span-based parsing — extracts the IP field directly from mapped memory without
///    allocating strings for the full line; only the IP substring is allocated.
/// </summary>
public static class LogFileAnalyzer
{
    // The IP field marker in the log format: "...;ip=192.168.1.5;..."
    private static readonly byte[] IpPrefix = Encoding.UTF8.GetBytes(";ip=");
    private static readonly byte Semicolon = (byte)';';
    private static readonly byte Newline = (byte)'\n';

    /// <summary>
    /// Analyzes the log file and returns the top N IP addresses by occurrence count.
    /// </summary>
    public static Dictionary<string, long> Analyze(string filePath, int topN = 5)
    {
        var fileInfo = new FileInfo(filePath);
        long fileSize = fileInfo.Length;

        Console.WriteLine($"Analyzing file: {filePath}");
        Console.WriteLine($"File size: {fileSize / (1024.0 * 1024.0):F2} MB");

        var stopwatch = Stopwatch.StartNew();

        // Determine number of chunks based on available CPU cores
        int processorCount = Environment.ProcessorCount;
        int chunkCount = Math.Max(1, processorCount);

        Console.WriteLine($"Using {chunkCount} parallel chunks ({processorCount} logical processors)");

        // Each thread will have its own dictionary — no locking needed
        var localDictionaries = new Dictionary<string, long>[chunkCount];

        // Calculate chunk boundaries (aligned to newlines)
        var chunkBoundaries = CalculateChunkBoundaries(filePath, fileSize, chunkCount);

        // Process all chunks in parallel using memory-mapped file
        using var mmf = MemoryMappedFile.CreateFromFile(filePath, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);

        Parallel.For(0, chunkCount, new ParallelOptions { MaxDegreeOfParallelism = chunkCount }, chunkIndex =>
        {
            long start = chunkBoundaries[chunkIndex];
            long end = chunkBoundaries[chunkIndex + 1];
            long length = end - start;

            if (length <= 0)
            {
                localDictionaries[chunkIndex] = new Dictionary<string, long>();
                return;
            }

            var localDict = new Dictionary<string, long>(128);

            // Process this chunk using a memory-mapped view
            using var accessor = mmf.CreateViewAccessor(start, length, MemoryMappedFileAccess.Read);

            // Read into a buffer for span-based processing
            // Process in sub-blocks to keep memory usage bounded
            const int SubBlockSize = 4 * 1024 * 1024; // 4MB sub-blocks
            byte[] buffer = new byte[SubBlockSize];
            long offset = 0;
            int leftover = 0; // bytes from previous sub-block that didn't form a complete line

            while (offset < length)
            {
                int toRead = (int)Math.Min(SubBlockSize - leftover, length - offset);
                accessor.ReadArray(offset, buffer, leftover, toRead);
                int totalBytes = leftover + toRead;
                offset += toRead;

                // Find the last newline in the buffer to avoid splitting a line
                int processEnd = totalBytes;
                if (offset < length) // not the last sub-block
                {
                    processEnd = FindLastNewline(buffer, totalBytes);
                    if (processEnd < 0) processEnd = totalBytes; // no newline found, process all
                }

                // Parse lines and count IPs
                ProcessBuffer(buffer.AsSpan(0, processEnd), localDict);

                // Move leftover bytes to the beginning of the buffer
                leftover = totalBytes - processEnd;
                if (leftover > 0)
                {
                    Buffer.BlockCopy(buffer, processEnd, buffer, 0, leftover);
                }
            }

            // Process any remaining leftover
            if (leftover > 0)
            {
                ProcessBuffer(buffer.AsSpan(0, leftover), localDict);
            }

            localDictionaries[chunkIndex] = localDict;
        });

        // Merge all local dictionaries into one
        var globalDict = new Dictionary<string, long>(128);
        foreach (var localDict in localDictionaries)
        {
            if (localDict == null) continue;
            foreach (var kvp in localDict)
            {
                if (globalDict.TryGetValue(kvp.Key, out long existing))
                    globalDict[kvp.Key] = existing + kvp.Value;
                else
                    globalDict[kvp.Key] = kvp.Value;
            }
        }

        stopwatch.Stop();
        Console.WriteLine($"\nAnalysis completed in {stopwatch.Elapsed.TotalSeconds:F2} seconds");
        Console.WriteLine($"Total unique IPs found: {globalDict.Count}");

        // Return top N
        var topIps = globalDict
            .OrderByDescending(kvp => kvp.Value)
            .Take(topN)
            .ToDictionary(kvp => kvp.Key, kvp => kvp.Value);

        return topIps;
    }

    /// <summary>
    /// Calculates chunk boundaries aligned to newline characters.
    /// Returns an array of (chunkCount + 1) offsets.
    /// </summary>
    private static long[] CalculateChunkBoundaries(string filePath, long fileSize, int chunkCount)
    {
        var boundaries = new long[chunkCount + 1];
        boundaries[0] = 0;
        boundaries[chunkCount] = fileSize;

        if (chunkCount == 1) return boundaries;

        long chunkSize = fileSize / chunkCount;

        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);

        for (int i = 1; i < chunkCount; i++)
        {
            long approxBoundary = chunkSize * i;

            // Seek to approximate boundary and find the next newline
            fs.Seek(approxBoundary, SeekOrigin.Begin);

            int b;
            long pos = approxBoundary;
            while ((b = fs.ReadByte()) != -1)
            {
                pos++;
                if (b == '\n')
                    break;
            }

            boundaries[i] = pos;
        }

        return boundaries;
    }

    /// <summary>
    /// Finds the position just after the last newline character in the buffer.
    /// Returns -1 if no newline is found.
    /// </summary>
    private static int FindLastNewline(byte[] buffer, int length)
    {
        for (int i = length - 1; i >= 0; i--)
        {
            if (buffer[i] == Newline)
                return i + 1;
        }
        return -1;
    }

    /// <summary>
    /// Parses lines from a byte buffer and counts IP occurrences.
    /// Uses span-based parsing to minimize allocations.
    /// </summary>
    private static void ProcessBuffer(ReadOnlySpan<byte> buffer, Dictionary<string, long> dict)
    {
        while (buffer.Length > 0)
        {
            // Find the end of the current line
            int newlineIdx = buffer.IndexOf(Newline);
            ReadOnlySpan<byte> line;

            if (newlineIdx >= 0)
            {
                line = buffer.Slice(0, newlineIdx);
                buffer = buffer.Slice(newlineIdx + 1);
            }
            else
            {
                line = buffer;
                buffer = ReadOnlySpan<byte>.Empty;
            }

            if (line.Length == 0) continue;

            // Handle \r\n line endings
            if (line.Length > 0 && line[line.Length - 1] == (byte)'\r')
                line = line.Slice(0, line.Length - 1);

            // Extract IP using span search for ";ip="
            var ip = ExtractIp(line);
            if (ip.Length == 0) continue;

            // Convert IP span to string (this is the only allocation per line)
            string ipStr = Encoding.UTF8.GetString(ip);

            if (dict.TryGetValue(ipStr, out long count))
                dict[ipStr] = count + 1;
            else
                dict[ipStr] = 1;
        }
    }

    /// <summary>
    /// Extracts the IP address value from a log line using span-based parsing.
    /// Looks for ";ip=" and reads until the next ";" character.
    /// </summary>
    private static ReadOnlySpan<byte> ExtractIp(ReadOnlySpan<byte> line)
    {
        // Search for ";ip=" in the line
        int prefixIdx = line.IndexOf(IpPrefix);
        if (prefixIdx < 0) return ReadOnlySpan<byte>.Empty;

        // Skip past ";ip="
        int ipStart = prefixIdx + IpPrefix.Length;
        var remaining = line.Slice(ipStart);

        // Find the next ";" to delimit the IP value
        int semicolonIdx = remaining.IndexOf(Semicolon);
        if (semicolonIdx < 0)
        {
            // IP extends to end of line
            return remaining;
        }

        return remaining.Slice(0, semicolonIdx);
    }
}
