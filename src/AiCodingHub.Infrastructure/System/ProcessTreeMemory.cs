using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace AiCodingHub.Infrastructure.System;

/// <summary>
/// One running process: parent link, creation time (FILETIME), private working set and the CPU time
/// used so far (user + kernel, 100 ns ticks).
/// </summary>
public readonly record struct ProcessMemory(
    int Pid, int ParentPid, long Created, long PrivateBytes, bool IsClaude, long CpuTicks = 0);

/// <summary>
/// Private working set of all Claude trees together, and of each running session by its pid
/// (a session whose process is not in the list has no entry).
/// </summary>
public sealed record TreeMemory(long TotalBytes, IReadOnlyDictionary<int, long> BySession);

/// <summary>
/// Attributes process memory to sessions. Pure: the process list comes in as data.
/// </summary>
public static class ProcessTreeMemory
{
    /// <summary>
    /// Each process counts once: for the nearest tracked session at or above it, and in the total
    /// when any claude.exe or tracked session is at or above it. A parent link holds only if the
    /// child was created at or after the parent (else the parent's pid was reused).
    /// </summary>
    public static TreeMemory Compute(IReadOnlyList<ProcessMemory> processes, IReadOnlyCollection<int> sessionPids)
    {
        var sessions = new HashSet<int>(sessionPids);
        var index = new Dictionary<int, int>(processes.Count);
        for (var i = 0; i < processes.Count; i++)
        {
            index[processes[i].Pid] = i;
        }

        long total = 0;
        var bySession = new Dictionary<int, long>(sessions.Count);
        for (var i = 0; i < processes.Count; i++)
        {
            var current = processes[i];
            var isClaudeTree = false;

            // At most one step per process, so a parent cycle ends too.
            for (var step = 0; step < processes.Count; step++)
            {
                isClaudeTree |= current.IsClaude;
                if (sessions.Contains(current.Pid))
                {
                    isClaudeTree = true;
                    bySession[current.Pid] = bySession.GetValueOrDefault(current.Pid) + processes[i].PrivateBytes;
                    break;
                }

                if (!index.TryGetValue(current.ParentPid, out var parent) || processes[parent].Created > current.Created)
                {
                    break;
                }
                current = processes[parent];
            }

            if (isClaudeTree)
            {
                total += processes[i].PrivateBytes;
            }
        }

        return new TreeMemory(total, bySession);
    }
}

/// <summary>
/// CPU % of the claude.exe processes (not their trees) from the CPU-time deltas between two samples.
/// Stateful but pure: the process list and the time come in as data. Not thread-safe.
/// </summary>
public sealed class ClaudeCpuMeter
{
    // Keyed by pid + creation time, so a reused pid starts again at zero.
    private Dictionary<(int Pid, long Created), long> _last = new();
    private DateTimeOffset _lastAt;

    public double Sample(IReadOnlyList<ProcessMemory> processes, DateTimeOffset now, int cpuCount)
    {
        var wall = (double)(now - _lastAt).Ticks;
        var current = new Dictionary<(int Pid, long Created), long>();
        double percent = 0;
        foreach (var p in processes)
        {
            if (!p.IsClaude)
            {
                continue;
            }

            var key = (p.Pid, p.Created);
            if (wall > 0 && _last.TryGetValue(key, out var before))
            {
                percent += Math.Clamp((p.CpuTicks - before) / (wall * cpuCount) * 100.0, 0, 100);
            }
            current[key] = p.CpuTicks;
        }

        _last = current; // exited processes are forgotten
        _lastAt = now;
        return Math.Clamp(percent, 0, 100);
    }
}

/// <summary>
/// Reads every process with one <c>NtQuerySystemInformation</c> call (no handle per process). The
/// buffer and the list are reused between calls: not thread-safe. x64 only.
/// </summary>
internal sealed class ProcessMemoryReader
{
    private const int SystemProcessInformation = 5;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);

    // SYSTEM_PROCESS_INFORMATION (x64) field offsets.
    private const int NextEntryOffset = 0;
    private const int WorkingSetPrivateSize = 8;
    private const int CreateTime = 32;
    private const int UserTime = 40;
    private const int KernelTime = 48;
    private const int ImageNameLength = 56;
    private const int ImageNameBuffer = 64;
    private const int UniqueProcessId = 80;
    private const int InheritedFromUniqueProcessId = 88;

    private readonly List<ProcessMemory> _processes = new();

    // Pinned: the entries hold absolute pointers (image names) into this buffer.
    private byte[] _buffer = GC.AllocateUninitializedArray<byte>(512 * 1024, pinned: true);

    /// <summary>The running processes; the list is overwritten by the next call. Throws when the query fails.</summary>
    public IReadOnlyList<ProcessMemory> Read()
    {
        if (!Environment.Is64BitProcess)
        {
            throw new PlatformNotSupportedException("The process list layout is x64 only.");
        }

        for (var attempt = 0; ; attempt++)
        {
            var status = NtQuerySystemInformation(SystemProcessInformation, Address(), _buffer.Length, out var needed);
            if (status == 0)
            {
                break;
            }
            if (status != StatusInfoLengthMismatch || attempt == 4)
            {
                throw new InvalidOperationException($"NtQuerySystemInformation failed: 0x{status:X8}");
            }

            // Head room: processes and threads may start before the next call.
            _buffer = GC.AllocateUninitializedArray<byte>(Math.Max(needed, _buffer.Length) + 128 * 1024, pinned: true);
        }

        Parse();
        return _processes;
    }

    private void Parse()
    {
        _processes.Clear();
        ReadOnlySpan<byte> buffer = _buffer;
        var start = Address().ToInt64();
        for (var at = 0; ;)
        {
            var entry = buffer[at..];
            var nameLength = MemoryMarshal.Read<ushort>(entry[ImageNameLength..]);
            var nameAddress = MemoryMarshal.Read<long>(entry[ImageNameBuffer..]);
            var name = nameLength == 0 || nameAddress == 0
                ? default
                : MemoryMarshal.Cast<byte, char>(buffer.Slice((int)(nameAddress - start), nameLength));

            _processes.Add(new ProcessMemory(
                Pid: (int)MemoryMarshal.Read<long>(entry[UniqueProcessId..]),
                ParentPid: (int)MemoryMarshal.Read<long>(entry[InheritedFromUniqueProcessId..]),
                Created: MemoryMarshal.Read<long>(entry[CreateTime..]),
                PrivateBytes: MemoryMarshal.Read<long>(entry[WorkingSetPrivateSize..]),
                IsClaude: name.Equals("claude.exe", StringComparison.OrdinalIgnoreCase),
                CpuTicks: MemoryMarshal.Read<long>(entry[UserTime..]) + MemoryMarshal.Read<long>(entry[KernelTime..])));

            var next = MemoryMarshal.Read<int>(entry[NextEntryOffset..]);
            if (next <= 0)
            {
                return;
            }
            at += next;
        }
    }

    private IntPtr Address() => Marshal.UnsafeAddrOfPinnedArrayElement(_buffer, 0);

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int infoClass, IntPtr buffer, int length, out int returnLength);
}
