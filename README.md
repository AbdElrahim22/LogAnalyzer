# LogAnalyzer — High-Performance Log File Analyzer

A C# console application that reads large server log files (10GB+) and prints the **Top 5 IP addresses** by occurrence count. Built for maximum performance, memory efficiency, and thread safety.

## Results (500MB test file)

```
╔══════════════════════════════════════════════╗
║        Log File Analyzer — Top IPs          ║
╚══════════════════════════════════════════════╝

Analyzing file: ../server_logs.txt
File size: 500.00 MB
Using 4 parallel chunks (4 logical processors)

Analysis completed in 2.55 seconds
Total unique IPs found: 100

═══════ Top 5 IP Addresses ═══════

  #1: 192.168.1.0          → 1,456,132 occurrences
  #2: 192.168.1.1          → 377,379 occurrences
  #3: 192.168.1.2          → 265,769 occurrences
  #4: 192.168.1.3          → 210,803 occurrences
  #5: 192.168.1.4          → 178,886 occurrences
```

## How to Run

```bash
# 1. Generate the log file (from the root LogGenerator directory)
dotnet run

# 2. Run the analyzer
cd LogAnalyzer
dotnet run -c Release
```

## Log Format

Each line follows this format:
```
timestamp=1678886400;ip=192.168.1.5;duration=120ms;path=/api/v1/user
```

---

## Design Rationale

### Approach: Concurrency & Memory

The solution uses three key techniques to handle 10GB+ files efficiently:

1. **Memory-Mapped File I/O** (`MemoryMappedFile`)  
   The file is mapped into virtual address space without loading it all into RAM. The OS transparently pages in only the data being actively processed. A 10GB file uses only a few MB of physical memory at any time.

2. **Parallel Chunk Processing**  
   The file is divided into N chunks (one per CPU core). Chunk boundaries are aligned to newline characters so no log line is split across chunks. Each chunk processes independently via `Parallel.For`.

3. **4MB Sub-block Buffering**  
   Within each chunk, data is read in 4MB sub-blocks to keep the working memory footprint constant regardless of file size.

### Selection: Data Structures & Threading Model

| Choice | Why |
|--------|-----|
| **Per-thread `Dictionary<string, long>`** | Each thread has its own dictionary — **zero lock contention** during the hot loop. Dramatically faster than `ConcurrentDictionary`. |
| **`Parallel.For`** | Simple, well-tested work distribution. The .NET thread pool manages thread creation and scheduling automatically. |
| **`ReadOnlySpan<byte>` parsing** | Used to find `;ip=` and extract the IP value directly from the mapped buffer. Only the IP string itself is heap-allocated — no full-line string allocations. |
| **Post-merge Top-5** | After all threads finish, per-thread dictionaries merge into one global dictionary. With ~100 unique IPs, this is O(100) — negligible. |

### Trade-offs

| ✅ Upside | ⚠️ Downside |
|-----------|-------------|
| Near-linear scalability with CPU cores | Chunk boundary alignment adds a small amount of code complexity |
| Constant memory (~4MB × cores) regardless of file size | Requires 64-bit OS for files > 2GB (standard for modern systems) |
| Zero lock contention in the hot counting loop | Sequential merge phase (negligible with ~100 unique IPs) |
| Span-based parsing minimizes GC pressure | Slightly more code than a naive `StreamReader` approach |

### Alternatives Considered

| Alternative | Why Not |
|-------------|---------|
| **`StreamReader` + single thread** | Simple but uses only 1 core — wastes CPU on multi-core machines |
| **`ConcurrentDictionary`** | Every `.AddOrUpdate()` acquires a lock — creates contention when all threads hammer the same dictionary. Per-thread dictionaries are ~3-5x faster |
| **Producer-consumer with `Channel<T>`** | Over-engineered for this workload. Enqueuing strings creates GC pressure and adds latency |
| **`File.ReadLines()` + PLINQ** | `File.ReadLines()` is sequential I/O — only one thread reads from disk. Memory-mapped files allow truly parallel I/O |

---

## Tech Stack

- C# / .NET 10
- `System.IO.MemoryMappedFiles`
- `System.Threading.Tasks.Parallel`
