using System;
using System.Collections.Generic;

namespace T3.Core.DataTypes;

/// <summary>The trapezoidal velocity-profile resampler, split out of the optimizer so the stage
/// can be rewritten without touching the tour and blanking code. It is a partial of the same
/// type for now, so the move is behaviour-identical and every call site stays valid.</summary>
public static partial class LaserOptimizerTransforms
{
    /// <summary>
    /// Resamples every lit run with a trapezoidal velocity profile, split at the run's corners:
    /// accelerate from rest, cruise, decelerate back to rest. This is the ofxLaser
    /// <c>getPointsAlongDistance</c> model, and it is what makes a corner sharp without parking
    /// the beam: the last samples before a corner are a millimetre apart, so the scanners are
    /// already stopped when the direction changes. Sample spacing is dense at both ends of a
    /// segment and sparse along the cruise, so the point budget follows the physics instead of
    /// a fixed step. Blank samples pass through untouched.
    /// </summary>
    private static void ResampleWithVelocityProfile(LaserPoint[] output, ref int outputCount,
                                                    float speed, float acceleration, Scratch scratch)
    {
        if (outputCount < 4 || speed <= 0f || acceleration <= 0f)
            return;

        var accelSamples = MathF.Max(1f, speed / acceleration);
        var capacity = EstimateVelocityCapacity(output, outputCount, speed, accelSamples);
        if (scratch.Temp.Length < capacity)
            scratch.Temp = new LaserPoint[Math.Max(capacity, 4096)];

        var temp = scratch.Temp;
        var write = 0;
        var corners = scratch.CornerIndices;
        var i = 0;
        while (i < outputCount && write < temp.Length)
        {
            if (output[i].I <= 0)
            {
                temp[write++] = output[i++];
                continue;
            }

            var runStart = i;
            while (i < outputCount && output[i].I > 0)
                i++;

            var runEnd = i; // exclusive
            if (runEnd - runStart < 4)
            {
                for (var k = runStart; k < runEnd && write < temp.Length; k++)
                    temp[write++] = output[k];
                continue;
            }

            CollectVelocityCorners(output, runStart, runEnd, corners);

            for (var c = 0; c + 1 < corners.Count && write < temp.Length; c++)
            {
                write = AppendVelocitySegment(output, corners[c], corners[c + 1], speed, acceleration,
                                              temp, write, scratch);
            }
        }

        if (scratch.Output.Length < write)
            scratch.Output = new LaserPoint[Math.Max(write, 4096)];
        Array.Copy(temp, scratch.Output, write);
        outputCount = write;
    }

    /// <summary>Upper bound for the resampled frame: the cruise samples plus one acceleration and
    /// one deceleration ramp per run, so a tight speed cannot overrun the scratch buffer.</summary>
    private static int EstimateVelocityCapacity(LaserPoint[] output, int count, float speed, float accelSamples)
    {
        double litLength = 0;
        var runs = 0;
        var inRun = false;
        for (var i = 0; i < count; i++)
        {
            if (output[i].I <= 0)
            {
                inRun = false;
                continue;
            }

            if (!inRun)
            {
                inRun = true;
                runs++;
            }

            if (i + 1 < count && output[i + 1].I > 0)
            {
                var dx = (float)(output[i + 1].X - output[i].X);
                var dy = (float)(output[i + 1].Y - output[i].Y);
                litLength += MathF.Sqrt(dx * dx + dy * dy);
            }
        }

        var estimate = count + (long)(litLength / speed) + (long)runs * (long)(2 * accelSamples + 4);
        return (int)Math.Min(MaxOutputPoints, Math.Max(count, estimate));
    }

    /// <summary>Corner indices of one lit run for the velocity profile: a turn sharper than
    /// 20 degrees measured over a small window (so sampling jitter does not split a straight
    /// edge), plus the run's first and last samples - the profile starts and ends at rest there.</summary>
    private static void CollectVelocityCorners(LaserPoint[] output, int runStart, int runEnd, List<int> corners)
    {
        const int window = 3;
        corners.Clear();
        corners.Add(runStart);

        var minTurnCos = MathF.Cos(VelocityMinTurnDegrees * MathF.PI / 180f);
        // Half of int.MinValue, not int.MinValue: `c - int.MinValue` overflows and wraps
        // negative, which made the "too close to the last mark" guard swallow every corner.
        var lastMark = int.MinValue / 2;
        for (var c = runStart + window; c < runEnd - window; c++)
        {
            var v1X = (float)output[c].X - output[c - window].X;
            var v1Y = (float)output[c].Y - output[c - window].Y;
            var v2X = (float)output[c + window].X - output[c].X;
            var v2Y = (float)output[c + window].Y - output[c].Y;
            var l1 = MathF.Sqrt(v1X * v1X + v1Y * v1Y);
            var l2 = MathF.Sqrt(v2X * v2X + v2Y * v2Y);
            if (l1 < 1f || l2 < 1f)
                continue;

            var cos = (v1X * v2X + v1Y * v2Y) / (l1 * l2);
            if (cos > minTurnCos)
                continue;

            if (c - lastMark <= window * 2)
                continue;

            // Snap to the true vertex: the window centre can sit a sample either side of it, and
            // the profile forces the segment's last sample to be the segment's end point - a
            // boundary one sample off would round the corner by that step.
            var vertex = RefineVelocityCorner(output, c, runStart, runEnd, window);
            if (vertex <= runStart || vertex >= runEnd - 1)
                continue;

            corners.Add(vertex);
            lastMark = vertex;
        }

        if (corners[^1] != runEnd - 1)
            corners.Add(runEnd - 1);
    }

    /// <summary>Sharpest sample within the detection window: the corner sample itself when the
    /// source has one there, otherwise the nearest sample to it.</summary>
    private static int RefineVelocityCorner(LaserPoint[] output, int centre, int runStart, int runEnd, int window)
    {
        var best = centre;
        var bestCos = 2f;
        var from = Math.Max(runStart + 1, centre - window);
        var to = Math.Min(runEnd - 2, centre + window);
        for (var k = from; k <= to; k++)
        {
            var ax = (float)output[k].X - output[k - 1].X;
            var ay = (float)output[k].Y - output[k - 1].Y;
            var bx = (float)output[k + 1].X - output[k].X;
            var by = (float)output[k + 1].Y - output[k].Y;
            var la = MathF.Sqrt(ax * ax + ay * ay);
            var lb = MathF.Sqrt(bx * bx + by * by);
            if (la < 1f || lb < 1f)
                continue;

            var cos = (ax * bx + ay * by) / (la * lb);
            if (cos < bestCos)
            {
                bestCos = cos;
                best = k;
            }
        }

        return best;
    }

    /// <summary>Appends one straight segment shaped by the trapezoid: the sample times are
    /// uniform, the distances follow the acceleration, so spacing is small at both ends and
    /// large in the middle. The final sample is the segment's exact end point (never an
    /// interpolated approximation), so the corner stays where the content put it.</summary>
    private static int AppendVelocitySegment(LaserPoint[] source, int start, int end, float speed, float acceleration,
                                             LaserPoint[] dest, int write, Scratch scratch)
    {
        var pointCount = end - start + 1;
        if (pointCount < 2)
            return write;

        if (scratch.Lengths.Length < pointCount)
            scratch.Lengths = new float[Math.Max(pointCount, 256)];

        var lengths = scratch.Lengths;
        lengths[0] = 0f;
        var total = 0f;
        for (var i = 1; i < pointCount; i++)
        {
            var dx = (float)(source[start + i].X - source[start + i - 1].X);
            var dy = (float)(source[start + i].Y - source[start + i - 1].Y);
            total += MathF.Sqrt(dx * dx + dy * dy);
            lengths[i] = total;
        }

        if (total < 0.5f)
        {
            if (write < dest.Length)
                dest[write++] = source[start];
            return write;
        }

        var accelDistance = speed * speed / (2f * acceleration);
        var timeToSpeed = speed / acceleration;
        float cruiseDistance, cruiseTime, peakSpeed;
        if (total < accelDistance * 2f)
        {
            // A segment too short to reach the cruise speed: triangular profile.
            accelDistance = total * 0.5f;
            peakSpeed = MathF.Sqrt(accelDistance * 2f * acceleration);
            timeToSpeed = peakSpeed / acceleration;
            cruiseDistance = 0f;
            cruiseTime = 0f;
        }
        else
        {
            peakSpeed = speed;
            cruiseDistance = total - accelDistance * 2f;
            cruiseTime = cruiseDistance / speed;
        }

        var totalTime = timeToSpeed * 2f + cruiseTime;
        if (!(totalTime > 0f))
            return write;

        var intervals = Math.Max(1, (int)MathF.Floor(totalTime));
        if (intervals > MaxVelocitySamplesPerSegment)
            intervals = MaxVelocitySamplesPerSegment;
        var dt = totalTime / intervals;

        var p = 0;
        for (var k = 0; k <= intervals && write < dest.Length; k++)
        {
            if (k == intervals)
            {
                var last = source[end];
                dest[write++] = new LaserPoint(last.X, last.Y, last.R, last.G, last.B, last.I);
                break;
            }

            var t = k * dt;
            float distance;
            if (t <= timeToSpeed)
            {
                distance = 0.5f * acceleration * t * t;
            }
            else if (t <= timeToSpeed + cruiseTime)
            {
                distance = accelDistance + (t - timeToSpeed) * peakSpeed;
            }
            else
            {
                var t3 = t - (timeToSpeed + cruiseTime);
                distance = accelDistance + cruiseDistance + peakSpeed * t3 - 0.5f * acceleration * t3 * t3;
            }

            if (distance < 0f)
            {
                distance = 0f;
            }
            else if (distance > total)
            {
                distance = total;
            }

            while (p < pointCount - 2 && lengths[p + 1] < distance)
                p++;

            var span = lengths[p + 1] - lengths[p];
            var f = span > 0f ? (distance - lengths[p]) / span : 0f;
            if (f < 0f)
            {
                f = 0f;
            }
            else if (f > 1f)
            {
                f = 1f;
            }

            var a = source[start + p];
            var b = source[start + p + 1];
            dest[write++] = new LaserPoint(
                a.X + (int)MathF.Round((b.X - a.X) * f),
                a.Y + (int)MathF.Round((b.Y - a.Y) * f),
                a.R + (int)MathF.Round((b.R - a.R) * f),
                a.G + (int)MathF.Round((b.G - a.G) * f),
                a.B + (int)MathF.Round((b.B - a.B) * f),
                a.I + (int)MathF.Round((b.I - a.I) * f));
        }

        return write;
    }
}

