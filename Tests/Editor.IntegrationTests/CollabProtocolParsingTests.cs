using Newtonsoft.Json.Linq;
using T3.Editor.Collab;
using Xunit;

namespace Editor.IntegrationTests;

/// <summary>
/// The Try helpers parse unauthenticated wire values: an oversized integer used to raise
/// OverflowException straight out of the frame loop. They must miss, never throw.
/// </summary>
public sealed class CollabProtocolParsingTests
{
    private static JObject Json(string json) => JObject.Parse(json);

    [Theory]
    [InlineData("2147483648")]           // int.MaxValue + 1
    [InlineData("5000000000")]           // beyond int range
    [InlineData("9223372036854775807")]  // long.MaxValue — valid for TryGetLong
    [InlineData("9223372036854775808")]  // beyond long range: Json.NET stores BigInteger
    [InlineData("-9223372036854775809")] // beyond negative long range
    public void TryGet_MissesOnOutOfRangeInsteadOfThrowing(string raw)
    {
        var json = Json($"{{\"v\":{raw}}}");

        Assert.False(CollabProtocol.TryGetInt(json, "v", out _));
        var fitsLong = long.TryParse(raw, out _);
        Assert.Equal(fitsLong, CollabProtocol.TryGetLong(json, "v", out _));
        CollabProtocol.TryGetDouble(json, "v", out _);
    }

    [Theory]
    [InlineData("0", false, true)]
    [InlineData("1", true, true)]
    [InlineData("2", false, false)]
    [InlineData("-1", false, false)]
    [InlineData("5000000000", false, false)]
    public void TryGetBool_IntegerWindow(string raw, bool expected, bool shouldParse)
    {
        var json = Json($"{{\"v\":{raw}}}");
        Assert.Equal(shouldParse, CollabProtocol.TryGetBool(json, "v", out var value));
        Assert.Equal(expected, value);
    }

    [Fact]
    public void TryGet_ParsesInrangeValues()
    {
        var json = Json("""{"port": 44700, "stamp": 5000000000, "ratio": 0.5, "flag": 1}""");

        Assert.True(CollabProtocol.TryGetInt(json, "port", out var port));
        Assert.Equal(44700, port);

        Assert.True(CollabProtocol.TryGetLong(json, "stamp", out var stamp));
        Assert.Equal(5000000000L, stamp);

        Assert.True(CollabProtocol.TryGetDouble(json, "ratio", out var ratio));
        Assert.Equal(0.5, ratio);

        Assert.True(CollabProtocol.TryGetBool(json, "flag", out var flag));
        Assert.True(flag);
    }
}
