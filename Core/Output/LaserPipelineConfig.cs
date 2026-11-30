#nullable enable
using System;
using T3.Core.DataTypes;

namespace T3.Core.Output;

/// <summary>
/// The one place a laser output's user settings become pipeline configuration. Every stage reads
/// from here, and every µs -> point conversion happens through <see cref="UsToPoints"/>, so the
/// scan rate is applied exactly once and a stage cannot silently use a different rate.
///
/// This is the first step of the laser revamp: the old entry points (Apply, Condition) still do the
/// work, but they now share one assembled config instead of building it separately.
/// </summary>
public sealed class LaserPipelineConfig
{
    /// <summary>The scan rate the µs budgets were converted at (0 = unknown rate, µs passes off).</summary>
    public int ScanRatePps;

    /// <summary>True when the velocity profile shapes the samples, so the uniform resampler stands down.</summary>
    public bool UseVelocityProfile;

    public LaserOptimizerTransforms.Config Optimizer;

    public LaserMotionTransforms.Config Motion;

    public LaserSafetyTransforms.Config Safety;

    public static LaserPipelineConfig FromSettings(LaserProcessingSettings settings, int scanRatePps)
    {
        var motion = settings.Motion;
        var configured = scanRatePps > 0;
        return new LaserPipelineConfig
                   {
                       ScanRatePps = scanRatePps,
                       UseVelocityProfile = configured && motion.DrawingSpeedUs > 0f && motion.DrawingAccelerationUs > 0f,
                       Optimizer = settings.Optimizer.ToConfig(motion, scanRatePps),
                       // The uniform resampler predates the "unknown rate disables the µs passes"
                       // rule and has always fallen back to the classic 30 kpps.
                       Motion = new LaserMotionTransforms.Config
                                    {
                                        DrawingSpeedUs = motion.DrawingSpeedUs,
                                        PointsPerSecond = configured ? scanRatePps : 30000,
                                    },
                       Safety = settings.Safety.ToConfig(scanRatePps),
                   };
    }

    /// <summary>
    /// Microseconds converted to whole samples at a scan rate. One sample is 1e6/pps µs, so the
    /// control is quantised to that step: at 20 kpps a 10 µs change does nothing until it crosses
    /// 50 µs. Rounding is banker's rounding to match the rest of the pipeline.
    /// </summary>
    public static int UsToPoints(float us, int scanRatePps)
    {
        if (!(us > 0f) && !(us < 0f))
            return 0;
        if (scanRatePps <= 0)
            return 0;

        return (int)MathF.Round(us * scanRatePps / 1_000_000f);
    }
}
