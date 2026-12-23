using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AiCodingHub.Infrastructure.System;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace AiCodingHub.Tests;

/// <summary>Session RAM arithmetic on hand-written process lists (never the real ones).</summary>
public class ProcessTreeMemoryTests
{
    private static ProcessMemory Claude(int pid, int parent, long created, long bytes) => new(pid, parent, created, bytes, true);
    private static ProcessMemory Other(int pid, int parent, long created, long bytes) => new(pid, parent, created, bytes, false);

    [Fact]
    public void Tree_Sums_Every_Descendant_But_Not_The_Shell_Above()
    {
        var r = ProcessTreeMemory.Compute(new[]
        {
            Other(1, 0, 1, 5000),      // the terminal's shell
            Claude(10, 1, 2, 100),
            Other(11, 10, 3, 20),      // cmd
            Other(12, 11, 3, 7),       // node, created in the same tick as its parent
            Other(13, 1, 4, 900),      // sibling of claude.exe
        }, new[] { 10 });

        Assert.Equal(127, r.BySession[10]);
        Assert.Equal(127, r.TotalBytes);
    }

    [Fact]
    public void A_Child_Older_Than_Its_Parent_Belongs_To_A_Reused_Pid()
    {
        var r = ProcessTreeMemory.Compute(new[]
        {
            Claude(10, 1, 50, 100),
            Other(11, 10, 40, 1000),   // its real parent had pid 10 before claude.exe did
            Other(12, 11, 60, 1000),   // and so its child is not ours either
            Other(13, 10, 60, 3),
        }, new[] { 10 });

        Assert.Equal(103, r.BySession[10]);
        Assert.Equal(103, r.TotalBytes);
    }

    [Fact]
    public void A_Nested_Tracked_Session_Counts_Once_In_Its_Own_Row()
    {
        var r = ProcessTreeMemory.Compute(new[]
        {
            Claude(10, 1, 1, 100),
            Other(11, 10, 2, 10),
            Claude(20, 11, 3, 200),
            Other(21, 20, 4, 5),
        }, new[] { 10, 20 });

        Assert.Equal(110, r.BySession[10]);
        Assert.Equal(205, r.BySession[20]);
        Assert.Equal(315, r.TotalBytes);
    }

    [Fact]
    public void A_Nested_Untracked_Claude_Stays_In_The_Outer_Row()
    {
        var r = ProcessTreeMemory.Compute(new[] { Claude(10, 1, 1, 100), Claude(20, 10, 3, 200) }, new[] { 10 });

        Assert.Equal(300, r.BySession[10]);
        Assert.Equal(300, r.TotalBytes);
    }

    [Fact]
    public void A_Pid_That_Is_Not_Running_Has_No_Figure()
    {
        var r = ProcessTreeMemory.Compute(new[] { Claude(10, 1, 1, 100), Other(11, 99, 2, 50) }, new[] { 10, 99 });

        Assert.Equal(new[] { 10 }, r.BySession.Keys);
        Assert.Equal(100, r.TotalBytes);
    }

    [Fact]
    public void Total_Includes_Untracked_Claude_Trees_And_Sessions_Hosted_By_Node()
    {
        var r = ProcessTreeMemory.Compute(new[]
        {
            Claude(10, 1, 1, 100),
            Claude(20, 1, 1, 200),
            Other(21, 20, 2, 30),
            Other(30, 1, 1, 400),      // an npm install runs as node.exe
            Other(40, 1, 1, 9000),
        }, new[] { 10, 30 });

        Assert.Equal(730, r.TotalBytes);
        Assert.Equal(new[] { 10, 30 }, r.BySession.Keys.Order());
        Assert.True(r.TotalBytes >= r.BySession.Values.Sum());
    }

    [Fact]
    public async Task A_Parent_Cycle_Does_Not_Loop()
    {
        var work = Task.Run(() => ProcessTreeMemory.Compute(new[]
        {
            Claude(10, 12, 5, 100),
            Other(11, 10, 5, 10),
            Other(12, 11, 5, 1),
            Other(50, 51, 5, 1000),    // a cycle with no claude.exe in it
            Other(51, 50, 5, 1000),
            Other(60, 60, 5, 1000),    // its own parent
        }, new[] { 10 }));

        Assert.Same(work, await Task.WhenAny(work, Task.Delay(TimeSpan.FromSeconds(3))));
        var r = await work;
        Assert.Equal(111, r.BySession[10]);
        Assert.Equal(111, r.TotalBytes);
    }

    private const long Ms = TimeSpan.TicksPerMillisecond;
    private static readonly DateTimeOffset T0 = new(2026, 12, 23, 10, 0, 0, TimeSpan.Zero);

    private static ProcessMemory Cpu(int pid, long created, long ms, bool claude = true) => new(pid, 1, created, 0, claude, ms * Ms);

    [Fact]
    public void Cpu_Is_Zero_On_The_First_Sample_Then_The_Delta_Over_All_Cores()
    {
        var meter = new ClaudeCpuMeter();

        Assert.Equal(0, meter.Sample(new[] { Cpu(10, 1, 5000), Cpu(20, 1, 100) }, T0, 4));
        // 400 + 200 ms of CPU in 1 s on 4 cores; node.exe under claude.exe does not count.
        Assert.Equal(15, meter.Sample(new[] { Cpu(10, 1, 5400), Cpu(20, 1, 300), Cpu(30, 1, 9000, claude: false) }, T0.AddSeconds(1), 4), 6);
        // A claude.exe seen for the first time adds nothing yet.
        Assert.Equal(5, meter.Sample(new[] { Cpu(10, 1, 5800), Cpu(20, 1, 300), Cpu(40, 1, 700) }, T0.AddSeconds(3), 4), 6);
    }

    [Fact]
    public void Cpu_Never_Leaves_0_To_100()
    {
        var meter = new ClaudeCpuMeter();
        meter.Sample(new[] { Cpu(10, 1, 0), Cpu(20, 1, 0) }, T0, 1);

        Assert.Equal(100, meter.Sample(new[] { Cpu(10, 1, 900), Cpu(20, 1, 900) }, T0.AddSeconds(1), 1));
        Assert.Equal(0, meter.Sample(new[] { Cpu(10, 1, 950), Cpu(20, 1, 950) }, T0.AddSeconds(1), 1)); // no time passed
    }

    [Fact]
    public void Cpu_Of_A_Reused_Pid_Starts_Again_At_Zero()
    {
        var meter = new ClaudeCpuMeter();
        meter.Sample(new[] { Cpu(10, 1, 100) }, T0, 1);

        Assert.Equal(0, meter.Sample(new[] { Cpu(10, 2, 600) }, T0.AddSeconds(1), 1));
        Assert.Equal(20, meter.Sample(new[] { Cpu(10, 2, 800) }, T0.AddSeconds(2), 1), 6);
    }

    [Fact]
    public void Cpu_Forgets_An_Exited_Process()
    {
        var meter = new ClaudeCpuMeter();
        meter.Sample(new[] { Cpu(10, 1, 100) }, T0, 1);
        meter.Sample(Array.Empty<ProcessMemory>(), T0.AddSeconds(1), 1);

        Assert.Equal(0, meter.Sample(new[] { Cpu(10, 1, 600) }, T0.AddSeconds(2), 1));
    }

    [Fact]
    public void A_Failed_Read_Keeps_The_Last_Cpu_And_Ram()
    {
        const long mb = 1024 * 1024;
        var time = new FakeTimeProvider(T0);
        Func<IReadOnlyList<ProcessMemory>> read = () => new[] { new ProcessMemory(10, 1, 1, 100 * mb, true, 0) };
        var provider = new MetricsProvider(time, NullLogger<MetricsProvider>.Instance, () => read());
        provider.Sample(new[] { 10 });

        time.Advance(TimeSpan.FromSeconds(1));
        read = () => new[] { new ProcessMemory(10, 1, 1, 150 * mb, true, 500 * Ms) };
        var good = provider.Sample(new[] { 10 });
        Assert.Equal(50.0 / Environment.ProcessorCount, good.CpuPercent, 6);
        Assert.Equal(150, good.RamMb);
        Assert.Equal(150, good.SessionRamMb[10]);

        time.Advance(TimeSpan.FromSeconds(1));
        read = () => throw new InvalidOperationException("query failed");
        Assert.Equal(good, provider.Sample(new[] { 10 }));
    }
}
