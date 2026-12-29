using UsageTrackerNative;
using Xunit;

namespace UsageTrackerNative.Tests;

public sealed class CoreAudioInterfaceIdsTests
{
    [Fact]
    public void DeviceCollectionUsesTheWindowsCoreAudioInterfaceId()
    {
        Assert.Equal("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E", CoreAudioInterfaceIds.DeviceCollection);
    }
}
