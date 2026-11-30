#nullable enable
using System;

namespace T3.Core.DataTypes;

/// <summary>
/// Path shaping for laser content, ported from the ofxIlda polyline processor: smoothing,
/// simplification, a frame-wide target point count that derives the drawing speed, and the
/// ofxIlda endCount/blankCount repeats at a path's ends.
///
/// These passes run on the captured point stream before the optimizer, except the endpoint
/// repeats, which run after it (the velocity profile would otherwise resample the repeats back
/// into the path). All defaults are neutral, so disabled settings leave the stream untouched.
/// </summary>
public static class LaserPathTransforms
{
    [ThreadStatic] private static int[]? _smoothX;
    [ThreadStatic] private static int[]? _smoothY;
    [ThreadStatic] private static bool[]? _keep;
    [ThreadStatic] private static int[]? _stack;
    [ThreadStatic] private static int[]? _runStarts;
    [ThreadStatic] private static int[]? _runLengths;
    [ThreadStatic] private static float[]? _runDistances;
    [ThreadStatic] private static bool[]? _runKeep;
    [ThreadStatic] private static float[]? _rankKeys;
    [ThreadStatic] private static int[]? _rankIndices;

    /// <summary>
    /// Smooths each lit run (endpoints stay put) and then drops samples within
    /// <paramref name="simplifyTolerance"/> of the line through their neighbours, the ofxIlda
    /// smooth/simplify order. Empty settings return the input array unchanged.
    /// </summary>
    public static LaserPoint[] ApplySmoothAndSimplify(LaserPoint[] source, int count, int smoothIterations,
                                                      float simplifyTolerance, LaserPoint[] buffer, out int outCount)
    {
        if (count <= 0)
        {
            outCount = 0;
            return source;
        }

        if (smoothIterations <= 0 && !(simplifyTolerance > 0f))
        {
            outCount = count;
            return source;
        }

        if (buffer.Length < count)
            buffer = new LaserPoint[Math.Max(count, 4096)];

        Array.Copy(source, buffer, count);
        var i = 0;
        while (i < count)
        {
            if (buffer[i].I <= 0)
            {
                i++;
                continue;
            }

            var runStart = i;
            while (i < count && buffer[i].I > 0)
                i++;
            var runEnd = i;

            if (smoothIterations > 0)
                SmoothRun(buffer, runStart, runEnd, smoothIterations);

            if (simplifyTolerance > 0f && runEnd - runStart > 2)
            {
                var newEnd = SimplifyRun(buffer, runStart, runEnd, simplifyTolerance);
                var removed = runEnd - newEnd;
                if (removed > 0)
                {
                    // Close the gap so the next pass never reads the dropped samples as a second
                    // stroke, and keep the frame length equal to the compacted content.
                    Array.Copy(buffer, runEnd, buffer, newEnd, count - runEnd);
                    count -= removed;
                    i = newEnd;
                }
            }
        }

        outCount = i;
        return buffer;
    }

    private static void SmoothRun(LaserPoint[] points, int start, int end, int iterations)
    {
        var n = end - start;
        if (n < 3)
            return;

        if (_smoothX == null || _smoothX.Length < n)
        {
            _smoothX = new int[n];
            _smoothY = new int[n];
        }

        var sx = _smoothX;
        var sy = _smoothY!;
        for (var iteration = 0; iteration < iterations; iteration++)
        {
            for (var k = 0; k < n; k++)
            {
                sx[k] = points[start + k].X;
                sy[k] = points[start + k].Y;
            }

            for (var k = 1; k < n - 1; k++)
            {
                // 0.25 / 0.5 / 0.25 kernel: endpoints fixed so a path cannot shrink away from
                // the corner the content put it on.
                points[start + k].X = (sx[k - 1] + 2 * sx[k] + sx[k + 1] + 2) >> 2;
                points[start + k].Y = (sy[k - 1] + 2 * sy[k] + sy[k + 1] + 2) >> 2;
            }
        }
    }

    /// <summary>Douglas-Peucker on one lit run, written forward in place. Returns the run's new
    /// exclusive end so the caller continues at the next blank.</summary>
    private static int SimplifyRun(LaserPoint[] points, int start, int end, float tolerance)
    {
        var n = end - start;
        if (_keep == null || _keep.Length < n)
            _keep = new bool[n];

        if (_stack == null || _stack.Length < n * 2)
            _stack = new int[Math.Max(64, n * 2)];

        var keep = _keep;
        Array.Clear(keep, 0, n);
        keep[0] = true;
        keep[n - 1] = true;

        var stack = _stack;
        var sp = 0;
        stack[sp++] = 0;
        stack[sp++] = n - 1;
        while (sp > 0)
        {
            var b = stack[--sp];
            var a = stack[--sp];
            if (b - a < 2)
                continue;

            var maxDistance = -1f;
            var maxIndex = -1;
            var pa = points[start + a];
            var pb = points[start + b];
            for (var k = a + 1; k < b; k++)
            {
                var distance = DistanceToSegment(points[start + k], pa, pb);
                if (distance <= maxDistance)
                    continue;

                maxDistance = distance;
                maxIndex = k;
            }

            if (maxDistance <= tolerance || maxIndex < 0)
                continue;

            keep[maxIndex] = true;
            stack[sp++] = a;
            stack[sp++] = maxIndex;
            stack[sp++] = maxIndex;
            stack[sp++] = b;
        }

        var write = start;
        for (var k = 0; k < n; k++)
        {
            if (keep[k])
                points[write++] = points[start + k];
        }

        return write;
    }

    private static float DistanceToSegment(LaserPoint p, LaserPoint a, LaserPoint b)
    {
        var bx = (float)b.X - a.X;
        var by = (float)b.Y - a.Y;
        var lengthSquared = bx * bx + by * by;
        var px = (float)p.X - a.X;
        var py = (float)p.Y - a.Y;
        if (lengthSquared <= 0.001f)
            return MathF.Sqrt(px * px + py * py);

        var t = (px * bx + py * by) / lengthSquared;
        t = Math.Clamp(t, 0f, 1f);
        var dx = px - bx * t;
        var dy = py - by * t;
        return MathF.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>
    /// Derives the cruise speed that makes the frame land closest to
    /// <paramref name="targetPoints"/>: the ofxIlda spacing = litLength / targetPointCount, but
    /// expressed as the velocity profile's speed so the existing corner ramps keep working.
    /// Returns 0 when the frame cannot be measured (no lit length or no target).
    /// </summary>
    public static float DeriveTargetSpeed(LaserPoint[] points, int count, int targetPoints, float rampSamples)
    {
        if (count <= 0 || targetPoints <= 0)
            return 0f;

        var litLength = 0f;
        var runs = 0;
        var inRun = false;
        for (var i = 0; i < count; i++)
        {
            if (points[i].I <= 0)
            {
                inRun = false;
                continue;
            }

            if (!inRun)
            {
                inRun = true;
                runs++;
            }

            if (i + 1 < count && points[i + 1].I > 0)
            {
                var dx = (float)points[i + 1].X - points[i].X;
                var dy = (float)points[i + 1].Y - points[i].Y;
                litLength += MathF.Sqrt(dx * dx + dy * dy);
            }
        }

        if (runs <= 0 || litLength <= 0f)
            return 0f;

        // Each run pays two ramps plus the endpoint samples; reserve them from the target before
        // dividing the remaining budget over the lit length.
        var overhead = runs * (2f * MathF.Max(0.5f, rampSamples) + 2f);
        var cruiseSamples = MathF.Max(8f, targetPoints - overhead);
        return Math.Clamp(litLength / cruiseSamples, 20f, 20000f);
    }

    /// <summary>
    /// ofxIlda's endCount/blankCount at the path ends: lit repeats of the first and last sample,
    /// then blank samples after the path. Runs after the optimizer, so the repeats survive the
    /// velocity profile; the safety static-dwell cap still bounds them. Neutral settings return
    /// the input array unchanged.
    /// </summary>
    public static LaserPoint[] ApplyEndpointRepeat(LaserPoint[] source, int count, int repeats, int blanks,
                                                   LaserPoint[] buffer, out int outCount)
    {
        if (count <= 0 || (repeats <= 0 && blanks <= 0))
        {
            outCount = count;
            return source;
        }

        repeats = Math.Clamp(repeats, 0, 64);
        blanks = Math.Clamp(blanks, 0, 64);

        var runs = 0;
        var inRun = false;
        for (var i = 0; i < count; i++)
        {
            if (source[i].I <= 0)
            {
                inRun = false;
                continue;
            }

            if (!inRun)
            {
                inRun = true;
                runs++;
            }
        }

        var capacity = count + runs * (2 * repeats + blanks);
        if (buffer.Length < capacity)
            buffer = new LaserPoint[Math.Max(capacity, 4096)];

        var write = 0;
        var read = 0;
        while (read < count && write < buffer.Length)
        {
            if (source[read].I <= 0)
            {
                buffer[write++] = source[read++];
                continue;
            }

            var runStart = read;
            while (read < count && source[read].I > 0)
                read++;
            var runEnd = read; // exclusive
            var first = source[runStart];
            var last = source[runEnd - 1];

            // A closed path already ends where it started: repeating that shared sample would
            // park the beam on the seam and burn a bright dot into the edge, so leave it alone.
            // Closure is measured against the path's own sample spacing: the optimizer's seam
            // rotation cuts a loop between two adjacent samples, so the endpoints can be one
            // resample step apart without the path being open.
            if (IsClosedPath(source, runStart, runEnd))
            {
                for (var k = runStart; k < runEnd && write < buffer.Length; k++)
                    buffer[write++] = source[k];

                continue;
            }

            for (var r = 0; r < repeats && write < buffer.Length; r++)
                buffer[write++] = first;

            for (var k = runStart; k < runEnd && write < buffer.Length; k++)
                buffer[write++] = source[k];

            for (var r = 0; r < repeats && write < buffer.Length; r++)
                buffer[write++] = last;

            for (var b = 0; b < blanks && write < buffer.Length; b++)
                buffer[write++] = LaserPoint.CreateBlanked(last.X, last.Y);
        }

        outCount = write;
        return buffer;
    }

    /// <summary>
    /// Keeps the paths a frame should draw: drops paths shorter than a floor or longer than a
    /// ceiling (ILDA units), caps how many paths survive (longest or shortest), resamples short
    /// paths up to a minimum sample count, and fades intensity in and out at the ends. Every
    /// setting is opt-in; with all of them neutral the source is returned unchanged.
    /// </summary>
    public static LaserPoint[] ApplyPathFilter(LaserPoint[] source, int count,
                                               float minLength, float maxLength,
                                               int maxPaths, int limitMode,
                                               int minPoints, int fadeIn, int fadeOut,
                                               LaserPoint[] buffer, out int outCount)
    {
        if (count <= 0)
        {
            outCount = 0;
            return source;
        }

        minPoints = Math.Clamp(minPoints, 0, 64);
        fadeIn = Math.Clamp(fadeIn, 0, 32);
        fadeOut = Math.Clamp(fadeOut, 0, 32);

        var active = minLength > 0f || maxLength > 0f || maxPaths > 0
                     || minPoints > 1 || fadeIn > 0 || fadeOut > 0;
        if (!active)
        {
            outCount = count;
            return source;
        }

        // Pass 1: how many lit runs the frame carries.
        var runs = 0;
        for (var i = 0; i < count; i++)
        {
            if (source[i].I > 0 && (i == 0 || source[i - 1].I <= 0))
                runs++;
        }

        if (runs == 0)
        {
            outCount = count;
            return source;
        }

        if (_runStarts == null || _runStarts.Length < runs)
        {
            var capacity = Math.Max(runs, 64);
            _runStarts = new int[capacity];
            _runLengths = new int[capacity];
            _runDistances = new float[capacity];
            _runKeep = new bool[capacity];
        }

        var starts = _runStarts!;
        var lengths = _runLengths!;
        var distances = _runDistances!;
        var keep = _runKeep!;

        // Pass 2: measure each run and apply the length gates.
        var run = -1;
        var read = 0;
        while (read < count)
        {
            if (source[read].I <= 0)
            {
                read++;
                continue;
            }

            run++;
            var start = read;
            var length = 0f;
            while (read < count && source[read].I > 0)
            {
                if (read > start)
                    length += Distance(source[read - 1].X, source[read - 1].Y, source[read].X, source[read].Y);
                read++;
            }

            starts[run] = start;
            lengths[run] = read - start;
            distances[run] = length;
            keep[run] = (minLength <= 0f || length >= minLength)
                        && (maxLength <= 0f || length <= maxLength);
        }

        // The frame budget: keep the longest or the shortest of the surviving runs.
        if (maxPaths > 0)
        {
            var kept = 0;
            for (var r = 0; r < runs; r++)
            {
                if (keep[r])
                    kept++;
            }

            if (kept > maxPaths)
            {
                if (_rankKeys == null || _rankKeys.Length < kept)
                {
                    _rankKeys = new float[Math.Max(kept, 64)];
                    _rankIndices = new int[Math.Max(kept, 64)];
                }

                var keys = _rankKeys!;
                var indices = _rankIndices!;
                var k = 0;
                for (var r = 0; r < runs; r++)
                {
                    if (!keep[r])
                        continue;
                    keys[k] = distances[r];
                    indices[k] = r;
                    k++;
                }

                Array.Sort(keys, indices, 0, k);
                for (var r = 0; r < runs; r++)
                    keep[r] = false;

                if (limitMode == 1)
                {
                    for (var j = 0; j < maxPaths; j++)
                        keep[indices[j]] = true;
                }
                else
                {
                    for (var j = k - maxPaths; j < k; j++)
                        keep[indices[j]] = true;
                }
            }
        }

        // A filter that removes everything yields a dark frame; keep the longest path instead so
        // a stray noise frame never blanks the show.
        var anyKept = false;
        for (var r = 0; r < runs; r++)
        {
            if (keep[r])
            {
                anyKept = true;
                break;
            }
        }

        if (!anyKept)
        {
            var longest = 0;
            for (var r = 1; r < runs; r++)
            {
                if (distances[r] > distances[longest])
                    longest = r;
            }

            keep[longest] = true;
        }

        var capacityNeeded = count;
        if (minPoints > 1)
        {
            for (var r = 0; r < runs; r++)
            {
                if (keep[r] && lengths[r] < minPoints)
                    capacityNeeded += minPoints - lengths[r];
            }
        }

        if (buffer.Length < capacityNeeded)
            buffer = new LaserPoint[Math.Max(capacityNeeded, 4096)];

        // Pass 3: emit the kept runs. Blanks are copied as they come, so the beam stays dark
        // between paths and the run indexes line up with the measured table.
        var write = 0;
        run = -1;
        read = 0;
        while (read < count && write < buffer.Length)
        {
            if (source[read].I <= 0)
            {
                buffer[write++] = source[read++];
                continue;
            }

            run++;
            var start = read;
            while (read < count && source[read].I > 0)
                read++;
            var samples = read - start;

            if (!keep[run])
                continue;

            var target = Math.Max(samples, minPoints);
            for (var k = 0; k < target && write < buffer.Length; k++)
            {
                // Nearest-neighbour upsampling: repeats samples evenly instead of cycling back to
                // the run start, so a topped-up open path never draws a line home.
                var src = start + (int)((long)k * samples / target);
                var p = source[src];
                p.I = FadeIntensity(p.I, k, target, fadeIn, fadeOut);
                buffer[write++] = p;
            }
        }

        outCount = write;
        return buffer;
    }

    private static int FadeIntensity(int intensity, int index, int total, int fadeIn, int fadeOut)
    {
        if (intensity <= 0)
            return intensity;

        var factor = 1f;
        if (fadeIn > 0 && index < fadeIn)
            factor = MathF.Min(factor, (index + 1f) / (fadeIn + 1f));
        if (fadeOut > 0 && index >= total - fadeOut)
            factor = MathF.Min(factor, (total - index) / (fadeOut + 1f));

        return factor >= 1f ? intensity : (int)(intensity * factor);
    }

    /// <summary>True when a lit run starts and ends at the same place within its own sample
    /// spacing. The seam is deliberately cut between two adjacent samples, so exact equality is
    /// not required; an open stroke whose ends happen to be within two samples is treated as
    /// closed and simply keeps its endpoints (no extra dwell).</summary>
    private static bool IsClosedPath(LaserPoint[] points, int start, int endExclusive)
    {
        var first = points[start];
        var last = points[endExclusive - 1];
        var seam = Distance(first.X, first.Y, last.X, last.Y);
        if (seam <= 16f)
            return true;

        var samples = endExclusive - start;
        if (samples < 3)
            return false;

        var length = 0f;
        for (var i = start + 1; i < endExclusive; i++)
            length += Distance(points[i - 1].X, points[i - 1].Y, points[i].X, points[i].Y);

        var averageStep = length / (samples - 1);
        return seam <= MathF.Max(16f, averageStep * 1.5f);
    }

    private static float Distance(int x0, int y0, int x1, int y1)
    {
        var dx = (float)(x1 - x0);
        var dy = (float)(y1 - y0);
        return MathF.Sqrt(dx * dx + dy * dy);
    }
}
