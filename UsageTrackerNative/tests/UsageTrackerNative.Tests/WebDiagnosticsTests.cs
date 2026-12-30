using UsageTrackerWeb;
using Xunit;

namespace UsageTrackerNative.Tests;

public sealed class WebDiagnosticsTests
{
    [Fact]
    public void SnapshotIsBoundedAndIncludesVersion()
    {
        WebDiagnostics.Initialize(Path.Combine(Path.GetTempPath(), "shiji-web-diagnostics-tests"));
        for (var index = 0; index < 140; index++)
            WebDiagnostics.Write("test", "overview", new string('x', 1500), new string('s', 9000));

        var snapshot = Assert.IsType<WebDiagnostics.SnapshotPayload>(WebDiagnostics.Snapshot());
        Assert.NotNull(snapshot.Version);
        Assert.Equal(100, snapshot.Entries.Length);
        Assert.All(snapshot.Entries, entry =>
        {
            Assert.True(entry.Message.Length <= 1000);
            Assert.True(entry.Stack.Length <= 6000);
        });
    }
}
