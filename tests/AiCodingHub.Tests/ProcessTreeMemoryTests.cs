using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using AiCodingHub.Infrastructure.System;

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
}
