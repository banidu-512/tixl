using Lib.Utils;
using T3.Core.DataTypes;
using Xunit;

namespace Lib.Tests.Utils;

/// <summary>
/// The field-coordinate color sampler the LaserCamera wireframe color lift reads: it must invert
/// the working→field mapping, including the Y flip (texture rows go down, the scanner field goes
/// up), so an edge samples the scene color where it actually sits.
/// </summary>
public class LaserVectorizeColorSampleTests
{
    private const int Size = 64;

    private static byte[] MakeFrame(byte top, byte bottom, byte left, byte right)
    {
        var px = new byte[Size * Size * 4];
        for (var y = 0; y < Size; y++)
        {
            for (var x = 0; x < Size; x++)
            {
                var i = (y * Size + x) * 4;
                px[i] = left < 255 && x < Size / 2 ? left : right;
                px[i + 1] = top < 255 && y < Size / 2 ? top : bottom;
                px[i + 2] = 0;
                px[i + 3] = 255;
            }
        }

        return px;
    }

    private static LaserVectorizeSession MakeSession(byte[] frame)
    {
        var session = new LaserVectorizeSession();
        Assert.True(session.BeginCopy(Size, Size, Size));
        session.CopyFrame(frame, Size * 4, Size, Size, LaserVectorizeSession.FmtRgba8);
        return session;
    }

    [Fact]
    public void FreshSessionHasNoSamples()
    {
        var session = new LaserVectorizeSession();
        Assert.False(session.TrySampleColorAtField(0f, 0f, out _));
    }

    [Fact]
    public void FieldCenterSamplesTheMiddlePixel()
    {
        // all-red frame: the center of the field must land on a red working pixel
        var session = MakeSession(MakeFrame(255, 255, 255, 255));
        Assert.True(session.TrySampleColorAtField(0f, 0f, out var packed));
        Assert.Equal(255u, packed >> 16 & 0xFF);
        Assert.Equal(0u, packed & 0xFF);
    }

    [Fact]
    public void HorizontalFieldDirectionMatchesTheImage()
    {
        // left half green (G=200), right half dim red (R=60): sampling right of center finds the
        // red, left of center the green - the x axis is not mirrored.
        var session = MakeSession(MakeFrame(255, 255, 200, 60));
        var scale = 2f * LaserSafetyTransforms.FieldMax / Size;
        Assert.True(session.TrySampleColorAtField(16 * scale, 0f, out var right));
        Assert.Equal(60u, right >> 16 & 0xFF);
        Assert.True(session.TrySampleColorAtField(-16 * scale, 0f, out var left));
        Assert.Equal(200u, left >> 16 & 0xFF);
    }

    [Fact]
    public void VerticalFieldDirectionIsFlippedLikeTheScan()
    {
        // top half bright green (G=220), bottom half dim green (G=40): the field's +Y is the
        // image TOP (scanner up), so +Y samples the bright half.
        var session = MakeSession(MakeFrame(220, 40, 255, 255));
        var scale = 2f * LaserSafetyTransforms.FieldMax / Size;
        Assert.True(session.TrySampleColorAtField(0f, 16 * scale, out var up));
        Assert.Equal(220u, up >> 8 & 0xFF);
        Assert.True(session.TrySampleColorAtField(0f, -16 * scale, out var down));
        Assert.Equal(40u, down >> 8 & 0xFF);
    }
}
