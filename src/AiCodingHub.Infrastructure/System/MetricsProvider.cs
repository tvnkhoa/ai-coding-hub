using System;
using System.Collections.Generic;
using AiCodingHub.Core.Abstractions;
using AiCodingHub.Core.Models;
using Microsoft.Extensions.Logging;

namespace AiCodingHub.Infrastructure.System;

/// <summary>
/// Samples CPU/RAM of Claude Code from one read of the process list. CPU% covers the claude.exe
/// processes only (see <see cref="ClaudeCpuMeter"/>). RAM is the private working set (Task Manager's
/// "Memory") of whole process trees, so a session's MCP servers count too (see <see cref="ProcessTreeMemory"/>).
/// </summary>
public sealed class MetricsProvider : IMetricsProvider
{
    private const double BytesPerMb = 1024.0 * 1024.0;

    private readonly TimeProvider _time;
    private readonly ILogger<MetricsProvider> _log;
    private readonly Func<IReadOnlyList<ProcessMemory>> _read;
    private readonly ClaudeCpuMeter _cpu = new();
    private ClaudeLoad _last = new(0, 0, new Dictionary<int, double>());

    /// <param name="read">The process list; null reads the running processes (tests pass their own).</param>
    public MetricsProvider(TimeProvider time, ILogger<MetricsProvider> log, Func<IReadOnlyList<ProcessMemory>>? read = null)
    {
        _time = time;
        _log = log;
        _read = read ?? new ProcessMemoryReader().Read;
    }

    public ClaudeLoad Sample(IReadOnlyCollection<int> sessionPids)
    {
        try
        {
            var now = _time.GetUtcNow();
            var processes = _read();
            var cpuPercent = _cpu.Sample(processes, now, Math.Max(1, Environment.ProcessorCount));
            var memory = ProcessTreeMemory.Compute(processes, sessionPids);

            var sessions = new Dictionary<int, double>(memory.BySession.Count);
            foreach (var (pid, bytes) in memory.BySession)
            {
                sessions[pid] = bytes / BytesPerMb;
            }
            _last = new ClaudeLoad(cpuPercent, memory.TotalBytes / BytesPerMb, sessions);
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Reading the process list failed; keeping the last figures");
        }

        return _last;
    }
}
