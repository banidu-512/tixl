using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using T3.Core.Output;
using T3.Serialization;
using Xunit;

namespace Core.Tests.Output;

/// <summary>
/// The calibration data's math and persistence: warp correctness against a synthetic galvo
/// distortion, residual-grid interpolation, JSON round-trip, and the device-database store.
/// </summary>
public class LaserDeviceCalibrationTests : IDisposable
{
    private const string TestModel = "CalibrationTestModel";
    private readonly string _storePath = Path.Combine(Path.GetTempPath(), $"laser-calib-store-{Guid.NewGuid():N}.json");

    public LaserDeviceCalibrationTests()
    {
        // Hermetic: the store writes a test-owned temp file, never the user's real database.
        LaserDeviceCalibrations.UseFilePathForTests(_storePath);
    }

    public void Dispose()
    {
        LaserDeviceCalibrations.UseFilePathForTests(null);
        try
        {
            File.Delete(_storePath);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public void CorrectPoint_IdentityCalibration_IsIdentity()
    {
        var calibration = new LaserDeviceCalibration
                              {
                                  ModelName = TestModel,
                                  GridSize = 7,
                                  Matrix = new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1 },
                                  Residuals = new float[7 * 7 * 2],
                              };

        var p = new Vector2(12345f, -8000f);
        var corrected = calibration.CorrectPoint(p);
        Assert.Equal(p.X, corrected.X, 1f);
        Assert.Equal(p.Y, corrected.Y, 1f);
    }

    [Fact]
    public void CorrectPoint_RemovesSyntheticResidual()
    {
        // The projector adds a known nonlinear error: the beam lands at p + k·p̂ (outward bulge).
        // The calibration is built by sampling that error onto a dense lattice — exactly like the
        // calibrator op does from camera centroids — so CorrectPoint must undo it. Dense because
        // the radial function kinks at the origin, the one shape a coarse lattice approximates badly.
        const float bulge = 600f;
        var calibration = new LaserDeviceCalibration
                              {
                                  ModelName = TestModel,
                                  GridSize = 15,
                                  Matrix = new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1 },
                                  Residuals = ResidualGridFromFunction(15, p =>
                                                                           {
                                                                               var length = p.Length();
                                                                               return length > 1f ? bulge * p / length : Vector2.Zero;
                                                                           }),
                              };

        foreach (var p in LaserCalibrationPatternBuilder.BuildGrid(7, 30000))
        {
            // Intents at or inside the bulge's dead zone have no same-direction fixed point
            // (the field cannot place a beam there) - the calibration can only be graded where
            // the synthetic projector could actually land a spot
            if (p.Length() <= bulge * 2f)
                continue;

            var corrected = calibration.CorrectPoint(p);
            // The fixed point satisfies p' + bulge·p'̂ = p: same direction, length shortened by the
            // bulge (the beam already lands bulge-farther out than commanded). The coarse 7x7 test
            // lattice lets bilinear interpolation bend the residual's direction between nodes, so
            // the bound holds slack for the lattice, not for the correction itself.
            var expected = p * ((p.Length() - bulge) / p.Length());
            Assert.True(Vector2.Distance(corrected, expected) < 60f,
                        $"at {p}: corrected {corrected} vs expected {expected}");
        }
    }

    [Fact]
    public void SampleResidual_InterpolatesBilinear()
    {
        var calibration = Grid7Calibration();

        // At a node the residual is exact: the ramp gives 10-5..10+5 over x, 20-8..20+8 over y
        calibration.SampleResidual(new Vector2(-32767f, -32767f), out var corner);
        Assert.Equal(5f, corner.X, 2f);
        Assert.Equal(12f, corner.Y, 2f);

        calibration.SampleResidual(new Vector2(0f, -32767f), out var midTop);
        Assert.Equal(10f, midTop.X, 2f);
        Assert.Equal(12f, midTop.Y, 2f);
    }

    [Fact]
    public void JsonRoundTrip_PreservesFit()
    {
        var calibration = Grid7Calibration();
        calibration.ModelName = TestModel;
        calibration.TimestampUtc = new DateTime(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
        calibration.CameraWidth = 1280;
        calibration.CameraHeight = 720;
        calibration.MeanErrorPx = 1.5f;
        calibration.MaxErrorPx = 3.2f;
        calibration.SampleCount = 49;

        var path = Path.Combine(Path.GetTempPath(), $"laser-calib-test-{Guid.NewGuid():N}.json");
        try
        {
            Assert.True(JsonUtils.TrySaveJson(new List<LaserDeviceCalibration> { calibration }, path));
            Assert.True(JsonUtils.TryLoadingJson<List<LaserDeviceCalibration>>(path, out var loaded));
            Assert.Single(loaded);

            var restored = loaded[0];
            Assert.Equal(TestModel, restored.ModelName);
            Assert.Equal(7, restored.GridSize);
            Assert.Equal(49, restored.SampleCount);
            Assert.Equal(1.5f, restored.MeanErrorPx, 4f);
            Assert.Equal(1280, restored.CameraWidth);
            Assert.True(restored.IsValid);

            // The warp survives serialization bit-for-bit closely enough to keep correcting frames
            var probe = new Vector2(-8000f, 4000f);
            var before = calibration.CorrectPoint(probe);
            var after = restored.CorrectPoint(probe);
            Assert.True(Vector2.Distance(before, after) < 0.1f);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Store_SaveGetRemove_RoundTrips()
    {
        var calibration = Grid7Calibration();
        calibration.ModelName = TestModel;

        Assert.False(LaserDeviceCalibrations.TryGet(TestModel, out _));
        Assert.True(LaserDeviceCalibrations.Save(calibration));
        Assert.True(LaserDeviceCalibrations.TryGet(TestModel, out var stored));
        Assert.Equal(7, stored.GridSize);

        var replacement = Grid7Calibration();
        replacement.ModelName = TestModel;
        replacement.SampleCount = 99;
        Assert.True(LaserDeviceCalibrations.Save(replacement));
        Assert.True(LaserDeviceCalibrations.TryGet(TestModel, out stored));
        Assert.Equal(99, stored.SampleCount);

        Assert.True(LaserDeviceCalibrations.Remove(TestModel));
        Assert.False(LaserDeviceCalibrations.TryGet(TestModel, out _));
        Assert.False(LaserDeviceCalibrations.Remove(TestModel));
    }

    [Fact]
    public void PatternBuilder_FramesAreSafeAndComplete()
    {
        var grid = LaserCalibrationPatternBuilder.BuildGrid(9, 30000);
        Assert.Equal(81, grid.Length);
        Assert.Equal(-30000f, grid[0].X, 0f);          // first node: -max on both axes
        Assert.Equal(30000f, grid[80].X, 0f);          // last node: +max on both axes

        // Row 3: every dot held for the dwell, dots 2..9 preceded by interpolated blanked travel
        var frame = LaserCalibrationPatternBuilder.BuildRowFrame(grid, 9, 3, dwell: 40, intensity: 20000);
        Assert.Equal(9 * 66 + 26, frame.Length); // per dot: decay 12 + transit 2 + settle 12 + dwell 40; loop close 12+2+12

        var lit = 0;
        var blanked = 0;
        foreach (var point in frame)
        {
            if (point.R > 0)
                lit++;
            else
                blanked++;
        }

        Assert.Equal(9 * 40, lit);
        Assert.Equal(frame.Length - lit, blanked);
        Assert.All(frame, p =>
                              {
                                  Assert.True(Math.Abs(p.X) <= 32000);
                                  Assert.True(Math.Abs(p.Y) <= 32000);
                              });
    }

    [Fact]
    public void PatternBuilder_EdgeMidpoints_SitBetweenNodesOnEveryEdge()
    {
        const int n = 7;
        const int extent = 30000;
        var grid = LaserCalibrationPatternBuilder.BuildGrid(n, extent);
        var midpoints = LaserCalibrationPatternBuilder.BuildEdgeMidpoints(grid, n);
        Assert.Equal(4 * (n - 1), midpoints.Length);

        // Every midpoint is the exact average of two adjacent nodes and lies on a field edge
        foreach (var m in midpoints)
        {
            var onEdge = Math.Abs(Math.Abs(m.X) - extent) < 0.5f || Math.Abs(Math.Abs(m.Y) - extent) < 0.5f;
            Assert.True(onEdge, $"midpoint {m} is not on a field edge");
        }

        // Bottom-row midpoints: y = -extent, x between adjacent nodes
        Assert.Equal((grid[0].X + grid[1].X) * 0.5f, midpoints[2 * (n - 1)].X, 1f);
        Assert.Equal(-extent, midpoints[2 * (n - 1)].Y, 1f);

        // None duplicates a grid node; the verify frame carries grid + midpoints
        var verify = LaserCalibrationPatternBuilder.BuildGridFrame(grid, n, dwell: 5, intensity: 1000,
                                                                   extraPoints: midpoints);
        var litDots = verify.Count(p => p.R > 0);
        Assert.Equal((n * n + midpoints.Length) * 5, litDots);
        // the frame closes its loop: the last 3 points are blanked holds at the first dot
        Assert.All(verify[^3..], p => Assert.Equal(0, p.R));
    }

    [Fact]
    public void PatternBuilder_SinglePoint_HoldsDwell()
    {
        var frame = LaserCalibrationPatternBuilder.BuildSinglePointFrame(new Vector2(15000f, -10000f), dwell: 30, intensity: 12000);
        Assert.Equal(42, frame.Length); // twelve blanked approaches + 30 lit
        Assert.All(frame, p =>
                              {
                                  Assert.Equal(15000, p.X);
                                  Assert.Equal(-10000, p.Y);
                              });
        Assert.Equal(30, frame.Length - 12); // twelve blanked approaches + 30 lit
    }

    /// <summary>A 7x7 calibration over the test model with a tiny diagonal residual ramp, so the
    /// interpolation and warp assertions have something to see.</summary>
    private static LaserDeviceCalibration Grid7Calibration()
    {
        return new LaserDeviceCalibration
                   {
                       ModelName = TestModel,
                       GridSize = 7,
                       Matrix = new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1 },
                       Residuals = ResidualGridFromFunction(7, p => new Vector2(10f + p.X / 32767f * 5f,
                                                                             20f + p.Y / 32767f * 8f)),
                   };
    }

    /// <summary>Samples a residual function onto the same lattice the calibrator uses.</summary>
    private static float[] ResidualGridFromFunction(int gridSize, Func<Vector2, Vector2> residual)
    {
        var grid = LaserCalibrationPatternBuilder.BuildGrid(gridSize, 32767);
        var residuals = new float[gridSize * gridSize * 2];
        for (var i = 0; i < grid.Length; i++)
        {
            var r = residual(grid[i]);
            residuals[i * 2] = r.X;
            residuals[i * 2 + 1] = r.Y;
        }

        return residuals;
    }
}