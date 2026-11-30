using System;
using System.Numerics;
using T3.Core.DataTypes;
using T3.Core.Output;
using Xunit;

namespace Core.Tests;

/// <summary>
/// Tests for the laser frame-warp keystone (LaserPipeline.WarpFrameIntoQuad +
/// BuildSetupQuad): the corner mapping that replaces the setup rectangle when a laser
/// output's safety has FrameWarp on — the "trapeze the basic screen" feature.
/// </summary>
public class LaserFrameWarpTests
{
    private static LaserProcessingSettings.SafetySettings SafetyWithCorners(
        (float X, float Y) tl, (float X, float Y) tr, (float X, float Y) br, (float X, float Y) bl)
    {
        return new LaserProcessingSettings.SafetySettings
               {
                   WarpCorner1X = tl.X, WarpCorner1Y = tl.Y,
                   WarpCorner2X = tr.X, WarpCorner2Y = tr.Y,
                   WarpCorner3X = br.X, WarpCorner3Y = br.Y,
                   WarpCorner4X = bl.X, WarpCorner4Y = bl.Y,
               };
    }

    [Fact]
    public void WarpFrameIntoQuad_WithRectCorners_MapsFieldEdgesOntoCorners()
    {
        var safety = SafetyWithCorners((-0.5f, 0.5f), (0.5f, 0.5f), (0.5f, -0.5f), (-0.5f, -0.5f));

        var input = new[]
                        {
                            new LaserPoint(-32767, 32767, 65535, 0, 0),   // field top-left
                            new LaserPoint(32767, -32767, 0, 65535, 0),   // field bottom-right
                            new LaserPoint(0, 0, 0, 0, 65535),            // center stays center
                        };

        var mapped = LaserPipeline.WarpFrameIntoQuad(input, input.Length, safety);

        Assert.NotNull(mapped);
        // The corners of the frame land on the quad's corners: ±0.5 field = ±16383.5, so ±16384/±16383.
        Assert.InRange(Math.Abs(mapped![0].X), 16380, 16388);
        Assert.InRange(Math.Abs(mapped[0].Y), 16380, 16388);
        Assert.InRange(Math.Abs(mapped[1].X), 16380, 16388);
        Assert.InRange(Math.Abs(mapped[1].Y), 16380, 16388);
        Assert.Equal(0, mapped[2].X);
        Assert.Equal(0, mapped[2].Y);
        // Colors survive the warp
        Assert.Equal(65535, mapped[0].R);
        Assert.Equal(65535, mapped[1].G);
        Assert.Equal(65535, mapped[2].B);
    }

    [Fact]
    public void WarpFrameIntoQuad_WithTrapezoid_KeepsTopEdgeShorter()
    {
        // Keystone: the top edge pulled in on both sides - the classic trapezoid.
        var safety = SafetyWithCorners((-0.25f, 0.5f), (0.25f, 0.5f), (0.5f, -0.5f), (-0.5f, -0.5f));

        var input = new[]
                        {
                            new LaserPoint(-32767, 32767, 65535, 0, 0),
                            new LaserPoint(32767, 32767, 65535, 0, 0),
                        };

        var mapped = LaserPipeline.WarpFrameIntoQuad(input, input.Length, safety);

        Assert.NotNull(mapped);
        // The frame's top edge maps to the short top edge: half the width of the bottom edge.
        var topWidth = mapped![1].X - mapped[0].X;
        Assert.InRange(topWidth, 16300, 16500);
    }

    [Fact]
    public void WarpFrameIntoQuad_DefaultOffAndStretch_AllFillTheQuad()
    {
        var safety = SafetyWithCorners((-0.5f, 0.5f), (0.5f, 0.5f), (0.5f, -0.5f), (-0.5f, -0.5f));
        var input = new[] { new LaserPoint(-32767, 32767, 65535, 0, 0) };

        var defaultMode = LaserPipeline.WarpFrameIntoQuad(input, input.Length, safety)!;
        var stretch = LaserPipeline.WarpFrameIntoQuad(input, input.Length, safety, LaserFrameMappingMode.Stretch)!;
        var off = LaserPipeline.WarpFrameIntoQuad(input, input.Length, safety, LaserFrameMappingMode.Off)!;

        Assert.Equal(defaultMode[0].X, stretch[0].X);
        Assert.Equal(defaultMode[0].Y, stretch[0].Y);
        Assert.Equal(defaultMode[0].X, off[0].X);
        Assert.Equal(defaultMode[0].Y, off[0].Y);
    }

    [Fact]
    public void WarpFrameIntoQuad_Fit_OnWideRect_LetterboxesASquare()
    {
        // A quad twice as wide as tall: Fit shows the frame as the largest square inside the
        // bounds, so the frame's corners land on that square's corners.
        var safety = SafetyWithCorners((-0.5f, 0.25f), (0.5f, 0.25f), (0.5f, -0.25f), (-0.5f, -0.25f));
        var input = new[] { new LaserPoint(-32767, 32767, 65535, 0, 0) };

        var mapped = LaserPipeline.WarpFrameIntoQuad(input, input.Length, safety, LaserFrameMappingMode.Fit)!;

        // Inscribed square half = 0.25 field => ±8191.75, no keystone offset on a plain rect.
        Assert.InRange(mapped![0].X, -8196, -8188);
        Assert.InRange(mapped[0].Y, 8188, 8196);
    }

    [Fact]
    public void WarpFrameIntoQuad_Fit_OnWideTrapezoid_KeepsTheSkew()
    {
        // Fit on a keystone quad: the picture takes the quad's skew while staying inside it.
        var safety = SafetyWithCorners((-0.4f, 0.3f), (0.4f, 0.3f), (0.5f, -0.3f), (-0.5f, -0.3f));
        var input = new[]
                        {
                            new LaserPoint(-32767, 32767, 65535, 0, 0),
                            new LaserPoint(32767, 32767, 65535, 0, 0),
                        };

        var mapped = LaserPipeline.WarpFrameIntoQuad(input, input.Length, safety, LaserFrameMappingMode.Fit)!;

        // Inscribed square half = 0.3 plus the corners' keystone offsets: top edge = ±0.2 field.
        Assert.InRange(mapped![0].X, -6557, -6549);   // -0.2 field
        Assert.InRange(mapped[0].Y, 9826, 9834);      // +0.3 field
        Assert.InRange(mapped[1].X, 6549, 6557);      // +0.2 field
        var topWidth = mapped[1].X - mapped[0].X;
        Assert.InRange(topWidth, 13090, 13120);
    }

    [Fact]
    public void WarpFrameIntoQuad_Crop_FillsTheQuadAndBlanksOverflow()
    {
        // Wide quad: Crop fills the width, so the vertical overflow beyond the matching frame
        // slice is blanked while the slice itself stays lit.
        var safety = SafetyWithCorners((-0.5f, 0.25f), (0.5f, 0.25f), (0.5f, -0.25f), (-0.5f, -0.25f));
        var input = new[]
                        {
                            new LaserPoint(0, 0, 65535, 65535, 65535),      // center: lit, lands center
                            new LaserPoint(0, 16000, 65535, 65535, 65535),  // inside the 0.5-field slice
                            new LaserPoint(0, 30000, 65535, 65535, 65535),  // outside the slice: cut
                        };

        var mapped = LaserPipeline.WarpFrameIntoQuad(input, input.Length, safety, LaserFrameMappingMode.Crop)!;

        Assert.True(mapped![0].I > 0, "the frame slice stays lit");
        Assert.True(mapped[1].I > 0, "a point inside the slice stays lit");
        Assert.Equal(0, mapped[2].I);
        Assert.True(mapped[2].R == 0 && mapped[2].G == 0 && mapped[2].B == 0, "cut points are fully blanked");
    }

    [Fact]
    public void WarpFrameIntoQuad_WithDegenerateQuad_FailsClosed()
    {
        // Three collinear corners: no homography exists. The frame goes dark (null) rather than
        // falling back to the unwarped full field the user did not aim at.
        var safety = SafetyWithCorners((-0.5f, 0f), (0.5f, 0f), (0.5f, 0f), (-0.5f, -0.5f));

        var input = new[] { new LaserPoint(-32767, 32767, 65535, 0, 0) };
        var mapped = LaserPipeline.WarpFrameIntoQuad(input, input.Length, safety);

        Assert.Null(mapped);
    }

    [Fact]
    public void WarpFrameIntoQuad_WithEmptyInput_ReturnsInput()
    {
        var safety = SafetyWithCorners((-0.5f, 0.5f), (0.5f, 0.5f), (0.5f, -0.5f), (-0.5f, -0.5f));
        var input = new[] { new LaserPoint(0, 0, 0, 0, 0) };

        Assert.Null(LaserPipeline.WarpFrameIntoQuad(null, 0, safety));
        Assert.Same(input, LaserPipeline.WarpFrameIntoQuad(input, 0, safety));
    }

    [Fact]
    public void BuildSetupQuad_TracesAllFourSidesGreen()
    {
        var quad = new[]
                       {
                           new Vector2(-16384, 16384), new Vector2(16384, 16384),
                           new Vector2(16384, -16384), new Vector2(-16384, -16384),
                       };

        var points = LaserPipeline.BuildSetupQuad(quad);

        Assert.True(points.Length > 8);
        // Every point is green or a blanked jump point
        foreach (var p in points)
        {
            Assert.True(p.R == 0);
            Assert.True(p.G is 0 or 65535);
            Assert.True(p.B == 0);
        }

        // The first corner lands on the quad's first corner
        Assert.Equal(-16384, points[1].X);
        Assert.Equal(16384, points[1].Y);
    }

    [Fact]
    public void BuildSetupQuad_ClosesTheLoopAtItsStartCorner()
    {
        var quad = new[]
                       {
                           new Vector2(-16384, 16384), new Vector2(16384, 16384),
                           new Vector2(16384, -16384), new Vector2(-16384, -16384),
                       };

        var points = LaserPipeline.BuildSetupQuad(quad);

        Assert.True(points.Length > 8);
        // The DAC wraps the frame from its last sample back to its first; an open corner there
        // shows as a gap in the preview and as a lit seam on the wall.
        Assert.Equal(points[0].X, points[^1].X);
        Assert.Equal(points[0].Y, points[^1].Y);
        Assert.Equal(65535, points[^1].G);
    }

    [Fact]
    public void BuildSetupRectangle_ClosesTheLoopAtItsStartCorner()
    {
        var points = LaserPipeline.BuildSetupRectangle(0, 0, 16000, 12000);

        Assert.True(points.Length > 8);
        Assert.Equal(points[0].X, points[^1].X);
        Assert.Equal(points[0].Y, points[^1].Y);
        // The closing sample is the last side's final step, one 1/40 of the side long - not a
        // duplicate parked dot at the corner.
        Assert.NotEqual(points[^2], points[^1]);
    }
}
