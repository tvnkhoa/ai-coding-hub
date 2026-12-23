using System;
using System.Collections.Generic;
using System.Diagnostics;
using AiCodingHub.Core.Abstractions;
using AiCodingHub.Core.Models;
using Microsoft.Extensions.Logging;

namespace AiCodingHub.Infrastructure.System;

/// <summary>
/// Samples CPU/RAM of Claude Code. CPU% covers the processes named "claude" (the CLI), from
/// processor-time deltas between samples. RAM is the private working set (Task Manager's "Memory")
/// of whole process trees, so a session's MCP servers count too (see <see cref="ProcessTreeMemory"/>).
/// </summary>
public sealed class MetricsProvider : IMetricsProvider
{
    private const double BytesPerMb = 1024.0 * 1024.0;
    private static readonly string[] ProcessNames = { "claude" };

    private readonly TimeProvider _time;
    private readonly ILogger<MetricsProvider> _log;
    private readonly Dictionary<int, (TimeSpan Cpu, DateTimeOffset At)> _last = new();
    private readonly ProcessMemoryReader _memory = new();
    private TreeMemory _lastMemory = new(0, new Dictionary<int, long>());

    public MetricsProvider(TimeProvider time, ILogger<MetricsProvider> log)
    {
        _time = time;
        _log = log;
    }

    public ClaudeLoad Sample(IReadOnlyCollection<int> sessionPids)
    {
        var cpuPercent = SampleCpu();
        try
        {
            _lastMemory = ProcessTreeMemory.Compute(_memory.Read(), sessionPids);
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "Reading process memory failed; keeping the last figures");
        }

        var sessions = new Dictionary<int, double>(_lastMemory.BySession.Count);
        foreach (var (pid, bytes) in _lastMemory.BySession)
        {
            sessions[pid] = bytes / BytesPerMb;
        }
        return new ClaudeLoad(cpuPercent, _lastMemory.TotalBytes / BytesPerMb, sessions);
    }

    private double SampleCpu()
    {
        double cpuPercent = 0;
        var now = _time.GetUtcNow();
        var seen = new HashSet<int>();
        var cpuCount = Math.Max(1, Environment.ProcessorCount);

        foreach (var name in ProcessNames)
        {
            Process[] procs;
            try
            {
                procs = Process.GetProcessesByName(name);
            }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "Enumerating processes '{Name}' failed", name);
                continue;
            }

            foreach (var p in procs)
            {
                try
                {
                    seen.Add(p.Id);

                    var cpuNow = p.TotalProcessorTime;
                    if (_last.TryGetValue(p.Id, out var prev))
                    {
                        var wall = (now - prev.At).TotalMilliseconds;
                        if (wall > 0)
                        {
                            var cpuDeltaMs = (cpuNow - prev.Cpu).TotalMilliseconds;
                            cpuPercent += Math.Clamp(cpuDeltaMs / (wall * cpuCount) * 100.0, 0, 100);
                        }
                    }

                    _last[p.Id] = (cpuNow, now);
                }
                catch (Exception ex)
                {
                    _log.LogDebug(ex, "Reading process {Pid} failed", p.Id);
                }
                finally
                {
                    p.Dispose();
                }
            }
        }

        // Forget processes that have exited.
        var stale = new List<int>();
        foreach (var pid in _last.Keys)
        {
            if (!seen.Contains(pid))
            {
                stale.Add(pid);
            }
        }
        foreach (var pid in stale)
        {
            _last.Remove(pid);
        }

        return Math.Clamp(cpuPercent, 0, 100);
    }
}
