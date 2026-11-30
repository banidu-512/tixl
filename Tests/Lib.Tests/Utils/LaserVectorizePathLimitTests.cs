using Lib.Utils;
using Xunit;

namespace Lib.Tests.Utils;

/// <summary>
/// The path-limit mode: when more shapes were traced than MaxPaths allows, FirstCome keeps the
/// trace order while KeepLongest/KeepShortest rank the shapes by traced pixel length. A short
/// stroke placed early in scan order and a long one placed late make the mode observable.
/// </summary>
public class LaserVectorizePathLimitTests
{
    private const int Size = 64;

    /// <summary>Two horizontal strokes: a short one at the top (traced first) and a long one at
    /// the bottom (traced last). RGBA, white on black.</summary>
    private static byte[] MakeFrame()
    {
        var px = new byte[Size * Size * 4];
        void Stroke(int y, int x0, int x1)
        {
            for (var x = x0; x <= x1; x++)
            {
                var i = (y * Size + x) * 4;
                px[i] = 255;
                px[i + 1] = 255;
                px[i + 2] = 255;
                px[i + 3] = 255;
            }
        }

        Stroke(8, 4, 16);   // short, traced first
        Stroke(56, 4, 60);  // long, traced last
        return px;
    }

    private static (int Points, int MaxX, int MinX) Run(LaserVectorizeSession.PathLimitModes mode)
    {
        var session = new LaserVectorizeSession();
        Assert.True(session.BeginCopy(Size, Size, 64));
        session.CopyFrame(MakeFrame(), Size * 4, Size, Size, LaserVectorizeSession.FmtRgba8);
        session.Run(new LaserVectorizeSession.Params
                        {
                            Mode = LaserVectorizeSession.DetectMode.FindPaths,
                            Threshold = 0.4f,
                            Thickness = 1,
                            Denoise = 0,
                            MaxPaths = 1,
                            PointSpacing = 1f,
                            PointCap = 4096,
                            PathLimitMode = mode,
                            WorkingMaxDimension = Size,
                        });

        var lit = 0;
        var minX = int.MaxValue;
        var maxX = int.MinValue;
        var buffer = session.Buffer;
        for (var i = 0; i < session.Count; i++)
        {
            if (buffer[i].I <= 0)
                continue;

            lit++;
            minX = Math.Min(minX, buffer[i].X);
            maxX = Math.Max(maxX, buffer[i].X);
        }

        return (lit, minX, maxX);
    }

    [Fact]
    public void KeepLongest_KeepsTheLateLongStroke()
    {
        var (points, _, _) = Run(LaserVectorizeSession.PathLimitModes.KeepLongest);
        // The long stroke resamples to roughly its pixel length; the short one to a fraction.
        Assert.True(points >= 40, $"expected the long stroke's ~56 samples, got {points}");
    }

    [Fact]
    public void KeepShortest_KeepsTheEarlyShortStroke()
    {
        var (points, _, _) = Run(LaserVectorizeSession.PathLimitModes.KeepShortest);
        Assert.True(points <= 20, $"expected the short stroke's ~12 samples, got {points}");
    }

    [Fact]
    public void FirstCome_KeepsTheEarlyShortStroke()
    {
        var (points, _, _) = Run(LaserVectorizeSession.PathLimitModes.FirstCome);
        Assert.True(points <= 20, $"expected the first-traced short stroke, got {points}");
    }
}
