using System.IO;
using LocalAdmin.V2.Core;
using Xunit;
using Host = LocalAdmin.V2.Core.LocalAdmin;

namespace LocalAdmin.V2.Tests;

public sealed class HealthFeedTests
{
    [Fact]
    public void DisabledOrUnwritableFeedCannotBlockLaunchAndRetainsRecentExits()
    {
        Assert.Null(Host.HealthFeed.Create(null));
        Assert.Null(Host.HealthFeed.Create("relative"));
        var feed = new Host.HealthFeed();
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(dir.FullName, "state");
            feed.Observe(() => "v1 7777 2 100 110 normal 112");
            for (int i = 1; i <= 64; i++) feed.Record(new(i, i, "planned"));
            feed.Flush(Path.Combine(dir.FullName, "missing", "state"));
            feed.Record(new(65, 65, "crash"));
            feed.Flush(file);
            var lines = File.ReadAllLines(file);
            Assert.Equal(17, lines.Length);
            Assert.Equal("65 65 crash", lines[^1]);
            feed.Observe(() => throw new IOException());
            feed.Flush(file);
            Assert.Equal(lines, File.ReadAllLines(file));
        }
        finally { dir.Delete(true); }
    }

    [Fact]
    public void FinalExitIsPublishedWithoutWaitingForTheTimer()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var file = Path.Combine(dir.FullName, "state");
            var feed = Host.HealthFeed.Create(file)!;
            feed.Observe(() => "v1 7777 2 100 110 exited 112");
            feed.Record(new(111, 2, "planned"));
            feed.FlushBeforeExit(5000);
            Assert.Equal("111 2 planned", File.ReadAllLines(file)[^1]);
            feed.Observe(() => { System.Threading.Thread.Sleep(1500); return ""; });
            var clock = System.Diagnostics.Stopwatch.StartNew();
            feed.FlushBeforeExit(50);
            Assert.True(clock.ElapsedMilliseconds < 1200);
            feed.Observe(() => throw new IOException());
            feed.Flush(file);
        }
        finally { dir.Delete(true); }
    }
}
