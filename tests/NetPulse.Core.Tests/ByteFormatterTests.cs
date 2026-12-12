using NetPulse.Core.Models;
using NetPulse.Core.Services;

namespace NetPulse.Core.Tests;

public sealed class ByteFormatterTests
{
    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(512, "512 B")]
    [InlineData(1024, "1 KB")]
    [InlineData(1_572_864, "1.5 MB")]
    [InlineData(2_147_483_648, "2 GB")]
    public void FormatBytes_FormatsExpectedUnits(long bytes, string expected)
    {
        Assert.Equal(expected, ByteFormatter.FormatBytes(bytes));
    }

    [Fact]
    public void FormatSpeed_RespectsBytesVsBitsPreference()
    {
        Assert.Equal("1 MB/s", ByteFormatter.FormatSpeed(1_048_576, SpeedDisplayUnit.BytesPerSecond));
        Assert.Equal("8 Mbps", ByteFormatter.FormatSpeed(1_000_000, SpeedDisplayUnit.BitsPerSecond));
        Assert.Equal("0 B/s", ByteFormatter.FormatSpeed(0, SpeedDisplayUnit.BytesPerSecond));
        Assert.Equal("0 bps", ByteFormatter.FormatSpeed(0, SpeedDisplayUnit.BitsPerSecond));
    }
}
