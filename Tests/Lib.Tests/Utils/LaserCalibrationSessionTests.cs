using System;
using System.Collections.Generic;
using System.Numerics;
using Lib.Utils;
using T3.Core.DataTypes;
using T3.Core.Output;
using Xunit;

namespace Lib.Tests.Utils;

/// <summary>
/// The camera-side calibration pipeline against a synthetic projector + camera: renders the
/// session's own pattern frames through a known ground-truth map (affine + gentle galvo bow)
/// into fake camera frames, drives a full capture, and grades the fit. No hardware needed —
/// this is the plan's "steps 1-3 run without the laser" verification.
/// </summary>
public class LaserCalibrationSessionTests
{
    private const int Width = 640;
    private const int Height = 480;

    [Fact]
    public void FullCapture_FitRecoversGroundTruth()
    {
        var session = new LaserCalibrationSession();

        // Ground truth: dots land at a fixed affine map plus a gentle bow the homography cannot
        // fully express - the raw fit should land within a couple of pixels, the residual-corrected
        // commands closer still.
        Vector2 GroundTruth(Vector2 laser)
        {
            var nx = (laser.X + 30000f) / 60000f;
            var ny = (laser.Y + 30000f) / 60000f;
            var px = 40f + nx * 560f + 4f * MathF.Sin(nx * MathF.Tau);
            var py = 40f + ny * 400f;
            return new Vector2(px, py);
        }

        session.StartCapture(gridSize: 7, halfExtent: 30000, dwell: 30, intensity: 20000,
                             modelName: "SyntheticProjector", cameraWidth: Width, cameraHeight: Height);

        var grid = LaserCalibrationPatternBuilder.BuildGrid(7, 30000);
        var random = new Random(7);
        var now = 0.5;

        // Drive one step at a time: flip the step, then show it a synthetic frame
        var steps = 40;
        for (var step = 0; step < steps; step++)
        {
            now += 0.5;
            if (!session.AdvanceTime(now, 0.5))
                break;

            var phase = session.CurrentPhase;
            if (phase == LaserCalibrationSession.Phase.Done || phase == LaserCalibrationSession.Phase.Failed)
                break;

            // Three camera frames per step, mirroring the lead-blank gap: dark during the flush,
            // then the lit pattern once the projector has caught up
            foreach (var offset in new[] { 0.0, 0.2, 0.4 })
            {
                session.AdvanceTime(now + offset, 0.5);
                var framePoints = session.BuildCurrentFrame();
                var image = RenderFrame(framePoints, GroundTruth, random, phase);
                session.TryProcessCameraFrame(image, Width * 4, Width, Height,
                                              threshold: 40, areaRange: new Vector2(4, 4000),
                                              subtractBackground: true);
            }
        }

        Assert.Equal(LaserCalibrationSession.Phase.Done, session.CurrentPhase);
        Assert.True(session.Calibration != null, "no calibration fitted");
        Assert.True(session.MatchedCount >= 49, $"only {session.MatchedCount} dots matched");

        var calibration = session.Calibration!;
        Assert.True(calibration.IsValid);

        // Raw homography: the bow costs a little, the rest must be near-exact
        Assert.True(calibration.MeanErrorPx < 2.5f, $"raw mean error {calibration.MeanErrorPx:0.##} px");

        // The corrected command must land the beam on the dot's observed spot
        var probe = new Vector2(15000f, -10000f);
        var corrected = calibration.CorrectPoint(probe);
        var landed = ApplyMatrix(calibration.Matrix, corrected);
        var expected = GroundTruth(probe);
        Assert.True(Vector2.Distance(landed, expected) < 2.5f,
                    $"corrected aim off by {Vector2.Distance(landed, expected):0.##} px");
    }

    [Fact]
    public void FailedSweep_TooFewDots_FailsWithReason()
    {
        var session = new LaserCalibrationSession();
        session.StartCapture(gridSize: 7, halfExtent: 30000, dwell: 30, intensity: 20000,
                             modelName: "SyntheticProjector", cameraWidth: Width, cameraHeight: Height);

        // Drive the whole sequence but show only the background: nothing matches, the fit fails
        var now = 0.5;
        for (var step = 0; step < 40; step++)
        {
            now += 0.5;
            if (!session.AdvanceTime(now, 0.3))
                break;

            if (session.CurrentPhase is LaserCalibrationSession.Phase.Done or LaserCalibrationSession.Phase.Failed)
                break;

            var image = new byte[Width * Height * 4];
            session.TryProcessCameraFrame(image, Width * 4, Width, Height,
                                          threshold: 40, areaRange: new Vector2(4, 4000),
                                          subtractBackground: true);
        }

        Assert.Equal(LaserCalibrationSession.Phase.Failed, session.CurrentPhase);
        Assert.True(session.LastIssue != null);
        Assert.True(session.Calibration == null);
    }

    /// <summary>Renders the session's current pattern frame as the camera would see it: every lit
    /// point drawn through the ground-truth map as a small blob, with a bright ambient rectangle
    /// so the background subtraction has something to remove.</summary>
    private static byte[] RenderFrame(LaserPoint[] framePoints, Func<Vector2, Vector2> groundTruth, Random random,
                                      LaserCalibrationSession.Phase phase)
    {
        var image = new byte[Width * Height * 4];
        if (phase != LaserCalibrationSession.Phase.Background)
        {
            // Ambient light: a soft gray wash everywhere
            for (var i = 0; i < Width * Height; i++)
            {
                image[i * 4] = 30;
                image[i * 4 + 1] = 30;
                image[i * 4 + 2] = 30;
                image[i * 4 + 3] = 255;
            }
        }

        // The lit dots: unique laser positions only - the dwell points repeat, the blobs don't care
        var seen = new HashSet<(int, int)>();
        foreach (var p in framePoints)
        {
            if (p.R == 0 && p.G == 0 && p.B == 0)
                continue;

            var key = (p.X, p.Y);
            if (!seen.Add(key))
                continue;

            var spot = groundTruth(new Vector2(p.X, p.Y));
            DrawBlob(image, (int)spot.X, (int)spot.Y, radius: 3, random);
        }

        return image;
    }

    /// <summary>Draws one antialiased-enough blob (a filled disc, brighter than the ambient wash).</summary>
    private static void DrawBlob(byte[] image, int cx, int cy, int radius, Random random)
    {
        for (var y = cy - radius; y <= cy + radius; y++)
        {
            if (y < 0 || y >= Height)
                continue;

            for (var x = cx - radius; x <= cx + radius; x++)
            {
                if (x < 0 || x >= Width)
                    continue;

                var dx = x - cx;
                var dy = y - cy;
                if (dx * dx + dy * dy > radius * radius)
                    continue;

                var o = (y * Width + x) * 4;
                image[o] = 255;
                image[o + 1] = 255;
                image[o + 2] = 255;
                image[o + 3] = 255;
            }
        }

        // Sub-pixel wobble: the centroid of a perfect disc is its center, so a small asymmetric
        // bite keeps the test honest about the ±few-pixel bounds
        if (random.NextDouble() < 0.5 && cx + radius + 1 < Width)
        {
            var o = (cy * Width + cx + radius + 1) * 4;
            image[o] = 255;
            image[o + 1] = 255;
            image[o + 2] = 255;
            image[o + 3] = 255;
        }
    }

    private static Vector2 ApplyMatrix(double[] m, Vector2 p)
    {
        var w = m[6] * p.X + m[7] * p.Y + m[8];
        return new Vector2((float)((m[0] * p.X + m[1] * p.Y + m[2]) / w),
                           (float)((m[3] * p.X + m[4] * p.Y + m[5]) / w));
    }
}
