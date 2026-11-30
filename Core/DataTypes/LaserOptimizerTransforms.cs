using System;
using System.Collections.Generic;

namespace T3.Core.DataTypes;

/// <summary>
/// The laser optimizer as a static, stateless-per-frame transform — the exact algorithm of the
/// [LaserOptimizer] operator, lifted so the output-setup pipeline and the operator share one
/// implementation. Reorders lit segments into a greedy nearest-neighbour tour (reversing segments
/// when that is closer), inserts distance-scaled blanked jumps between shapes and dwells on sharp
/// corners. Callers own the scratch buffers; nothing carries semantic state across frames.
/// </summary>
public static partial class LaserOptimizerTransforms
{
    /// <summary>Hard cap on generated points (1M points = 24 MB scratch) - bounds damage from
    /// pathological input, mirroring LaserPointsToBuffer.MaxPoints.</summary>
    public const int MaxOutputPoints = 1 << 20;

    public struct Config
    {
        /// <summary>false = keep the original point order, applying only blanking and corner dwelling.</summary>
        public bool EnableOptimization;

        /// <summary>ILDA units per blanked-jump segment; the blank count scales with jump length.</summary>
        public float MaxJumpDistance;

        /// <summary>Maximum blanked points inserted before a shape start (0..100).</summary>
        public int BlankingDelayPoints;

        /// <summary>Corners sharper than this angle at which the beam lingers.</summary>
        public float CornerAngleThreshold;

        /// <summary>Repeated points at a corner (1..10).</summary>
        public int CornerAnchorCount;

        /// <summary>µs of lit dwell at every shape's first sample (the scanner's motion
        /// response after a jump - the beam pauses before drawing). 0 = off. Converted to
        /// points at <see cref="PointsPerSecond"/>, on top of the blanking's own settle.</summary>
        public float MotionResponseUs;

        /// <summary>µs of extra dwell at sharp corners (the scanner's settle time there),
        /// added on top of <see cref="CornerAnchorCount"/>. 0 = off.</summary>
        public float CornerSettleUs;

        /// <summary>µs of extra blanked settle at shape entries (the transition hold between
        /// shapes), appended to the blanking ramp's own settle. 0 = off.</summary>
        public float TransitionUs;

        /// <summary>Moves the frame's start/end (the DAC loop seam) to the flattest point of the
        /// drawing, so the loop transition never lands on a sharp corner. Off in the bare config
        /// so tests and callers that inspect point order stay predictable; the laser pipeline
        /// turns it on.</summary>
        public bool RotateSeamToFlatPoint;

        /// <summary>Scan rate (points per second) the µs budgets convert at; 0 skips the µs passes.
        /// Defaults to the classic 30 kpps when the caller doesn't resolve the rate.</summary>
        public int PointsPerSecond;

        /// <summary>Cruise speed of the trapezoidal velocity profile in ILDA units per sample
        /// (0 = off, the classic uniform resampling applies instead). Each lit run is split at
        /// its corners and every segment accelerates from rest, cruises, and decelerates back to
        /// rest, so the beam is already stopped at a corner - no static dwell is needed.</summary>
        public float VelocityProfileSpeed;

        /// <summary>Acceleration of that profile in ILDA units per sample squared (0 = off).</summary>
        public float VelocityProfileAcceleration;

        /// <summary>Extra lit samples fading the beam out at every shape's end (the "soft
        /// close"): the mirrors decelerate through the tail instead of hard-stopping, and the
        /// fading intensity keeps the parked beam from burning a bright dot. 0 = off.</summary>
        public int SoftClosePoints;

        public static Config Default => new()
                                           {
                                               EnableOptimization = true,
                                               MaxJumpDistance = 5000f,
                                               BlankingDelayPoints = 5,
                                               CornerAngleThreshold = 30f,
                                               CornerAnchorCount = 3,
                                               PointsPerSecond = 30000,
                                           };
    }

    /// <summary>Per-caller scratch buffers, reused across frames to avoid allocation. Not thread-safe:
    /// one instance per consumer (the operator, each output op).</summary>
    public sealed class Scratch
    {
        public LaserPoint[] Output = new LaserPoint[0];
        public readonly List<int> SegmentStartIndices = [];
        public readonly List<int> SegmentEndIndices = [];
        public readonly List<int> TourOrder = [];

        /// <summary>Indices of the simplified corner vertices that get dwell, reused per frame.</summary>
        public readonly List<int> CornerIndices = [];

        /// <summary>Last frame's loop seam position, so the seam rotation can stay on the same
        /// physical spot of the drawing while that spot is still flat. Without it the flattest
        /// point is recomputed every frame and the seam (and its DAC-turnaround dwell) crawls
        /// along the outline as the shape animates - the moving bright dot on the wall.</summary>
        public bool HasSeamAnchor;
        public int SeamAnchorX;
        public int SeamAnchorY;

        /// <summary>Borrowed buffer for the corner-dwell pass, so it does not allocate a frame copy.</summary>
        public LaserPoint[] Temp = new LaserPoint[0];

        /// <summary>Arc lengths of one lit run, reused by the velocity-profile resampler.</summary>
        public float[] Lengths = new float[0];

        /// <summary>The segments not yet toured, as a swap-remove array - the sequential query
        /// scans this compact list instead of chasing grid linked lists. RemainingPosition maps
        /// segment id to its index in Remaining, so removing one is O(1).</summary>
        public int[] Remaining = new int[0];
        public int[] RemainingPosition = new int[0];
        public int RemainingCount;

        // Uniform grid over the scan field for the greedy tour on dense frames: cell -> first entry,
        // entry -> next entry, entry -> segment index (entries are 2 per segment: start then end).
        // GridPrev/GridEntryCell let a consumed segment be unlinked from its cells, so later
        // queries stop re-traversing visited entries. The grid maps the CONTENT's bounding box
        // (not the whole scanner field), so a frame concentrated into a small area - a wireframe
        // seen small - still spreads thinly across the cells. GridCellLength tracks each cell's
        // list length; should a frame still pile up in a few cells, the tour goes sequential.
        public int[] GridHead = new int[0];
        public int[] GridNext = new int[0];
        public int[] GridPrev = new int[0];
        public int[] GridEntrySegment = new int[0];
        public int[] GridEntryCell = new int[0];
        public int[] GridCellLength = new int[0];
        public int MaxCellEntries;
        public float GridOriginX;
        public float GridOriginY;
        public float GridCellSizeCurrent = GridCellSize;
        public readonly List<int> GridUsedCells = [];
    }

    /// <summary>
    /// Runs the optimizer over <paramref name="input"/> into a freshly sized result array.
    /// Returns an empty array for empty input. A bad frame degrades (bounded writes), never throws.
    /// </summary>
    public static LaserPoint[] Apply(LaserPoint[] input, int count, in Config config, Scratch scratch)
    {
        var buffer = ApplyIntoBuffer(input, count, config, scratch, out var outputCount);
        return CopyExact(buffer, outputCount);
    }

    /// <summary>
    /// The same pipeline, but emitted into (and returned as) the scratch's own output buffer -
    /// zero allocation in steady state. The returned array is only valid until the next call on
    /// the same scratch, and its Length is capacity, not content: <paramref name="outputCount"/>
    /// is the frame length. A bad frame degrades (bounded writes), never throws.
    /// </summary>
    public static LaserPoint[] ApplyIntoBuffer(LaserPoint[] input, int count, in Config config, Scratch scratch, out int outputCount)
    {
        outputCount = 0;
        scratch ??= new Scratch();
        if (input == null || count <= 0)
            return scratch.Output;

        // Public entry point: a caller-supplied count must never index past the array it
        // describes. The transforms promise to degrade, not throw.
        count = Math.Min(count, input.Length);
        if (count <= 0)
            return scratch.Output;

        var blankingDelay = Math.Clamp(config.BlankingDelayPoints, 0, 100);
        var pps = config.PointsPerSecond;
        var motionResponsePoints = PointsFromUs(config.MotionResponseUs, pps, MaxMotionResponsePoints);
        var transitionPoints = PointsFromUs(config.TransitionUs, pps, MaxTransitionPoints);
        var settlePoints = PointsFromUs(config.CornerSettleUs, pps, MaxCornerSettlePoints);
        var cornerAnchors = Math.Clamp(config.CornerAnchorCount + settlePoints, 1, MaxCornerAnchors);
        var softClosePoints = Math.Clamp(config.SoftClosePoints, 0, MaxSoftClosePoints);
        var maxJumpDistance = float.IsFinite(config.MaxJumpDistance) && config.MaxJumpDistance > 0f
                                  ? config.MaxJumpDistance
                                  : Config.Default.MaxJumpDistance;
        var cornerAngleThreshold = float.IsFinite(config.CornerAngleThreshold)
                                       ? Math.Clamp(config.CornerAngleThreshold, 0f, 180f)
                                       : Config.Default.CornerAngleThreshold;
        // Trapezoidal velocity profiling: when it is on, the per-corner dwell is redundant -
        // every segment already decelerates to rest at its corner, so the beam arrives stopped
        // instead of parking after a hard stop. Anchors would only repeat what the ramp does.
        var velocityProfile = config.VelocityProfileSpeed > 0f && config.VelocityProfileAcceleration > 0f;
        if (velocityProfile)
            cornerAnchors = 1;

        // A soft-close tail can follow every lit run, not just four: lit/blank input can
        // alternate every point. Size for that worst case up to the hard output cap; the
        // post-pass truncates safely if a pathological frame still reaches the cap.
        var maxShapeExits = (count + 1L) / 2L;
        // Every real jump gets at least one dark sample even at delay 0.
        var blankingOrMinimumTravel = Math.Max(1, blankingDelay);
        var resultSize = (int)Math.Min(MaxOutputPoints,
                                       EstimateResultSize(count, blankingOrMinimumTravel + transitionPoints + motionResponsePoints, cornerAnchors)
                                       + (long)softClosePoints * maxShapeExits);
        if (scratch.Output.Length < resultSize)
            scratch.Output = new LaserPoint[resultSize];

        if (config.EnableOptimization)
        {
            OptimizePath(input, count, scratch.Output, maxJumpDistance, blankingDelay,
                         cornerAngleThreshold, cornerAnchors, motionResponsePoints, transitionPoints, scratch, out outputCount);
        }
        else
        {
            ApplyCornerDwellingAndBlanking(input, count, scratch.Output, maxJumpDistance, blankingDelay,
                                           cornerAngleThreshold, cornerAnchors, motionResponsePoints, transitionPoints, out outputCount);
        }

        // Soft close adds a stationary, fading tail at every shape exit; it must run after the
        // velocity profile, otherwise the profile collapses that tail (it has no arc length) and
        // the beam snaps off instead of fading.
        JoinNearSeams(scratch.Output, ref outputCount);

        // Reshape the drawn runs into the scanners' velocity envelope: accelerate out of every
        // corner, cruise along the segment, decelerate into the next one. This runs after the
        // joins (so a joined contour is one continuous profile) and before the shutter close.
        if (velocityProfile)
        {
            ResampleWithVelocityProfile(scratch.Output, ref outputCount,
                                        config.VelocityProfileSpeed, config.VelocityProfileAcceleration,
                                        scratch);
        }

        if (softClosePoints > 0)
            ApplySoftCloseToOutput(scratch.Output, ref outputCount, softClosePoints, scratch);

        EnsureShutterCloses(scratch.Output, ref outputCount, scratch);

        var cornerDwellPoints = Math.Clamp(config.CornerAnchorCount, 2, 8)
                                + PointsFromUs(config.CornerSettleUs, pps, MaxCornerSettlePoints);
        // The cap must leave a shape-entry dwell alone: motion response is its own budget, and
        // trimming it would undo the settle the beam needs right after a jump. Motion response
        // counts *extra* samples on top of the entry sample; the corner budget counts the run.
        var maxLitRepeat = Math.Max(cornerDwellPoints, motionResponsePoints + 1);
        if (velocityProfile)
        {
            CapRepeatedLitSamples(scratch.Output, ref outputCount, maxLitRepeat);
        }
        else
        {
            ApplySimplifiedCornerDwell(scratch.Output, ref outputCount, cornerDwellPoints, maxLitRepeat, scratch);
        }

        if (config.RotateSeamToFlatPoint)
            RotateFrameSeamToFlattestPoint(scratch.Output, outputCount, scratch);

        return scratch.Output;
    }

    /// <summary>
    /// Rotates the frame so it starts and ends on the flattest sample (a straight edge) instead of
    /// at the sharp corner where the optimizer's tour happened to close. The DAC loops the frame:
    /// the seam between the last and first sample is where the beam's dark transition lands, and on
    /// a 90° corner that transition is the visible rounded gap. On a flat edge the same seam is
    /// one sample step (~500 units), so the loop is continuous and the corner stays whole inside
    /// the frame. Only rotates to a genuinely flat point; curvy content keeps its seam.
    /// </summary>
    private static void RotateFrameSeamToFlattestPoint(LaserPoint[] output, int count, Scratch scratch)
    {
        const int window = 3;
        if (count < window * 2 + 2)
            return;

        var bestIndex = -1;
        var bestCos = -2f;
        // With a seam anchor from the previous frame, prefer the flat sample nearest it: the
        // seam stays on the same edge and its DAC turnaround dwell stops crawling along the
        // drawing. Without the anchor the flattest sample wins.
        const float flatCos = 0.98f;
        var anchorIndex = -1;
        var anchorDistanceSquared = float.MaxValue;
        var hasAnchor = scratch.HasSeamAnchor;
        for (var i = window; i < count - window; i++)
        {
            if (output[i].I <= 0 || output[i - window].I <= 0 || output[i + window].I <= 0)
                continue;

            var v1X = (float)output[i].X - output[i - window].X;
            var v1Y = (float)output[i].Y - output[i - window].Y;
            var v2X = (float)output[i + window].X - output[i].X;
            var v2Y = (float)output[i + window].Y - output[i].Y;
            var l1 = MathF.Sqrt(v1X * v1X + v1Y * v1Y);
            var l2 = MathF.Sqrt(v2X * v2X + v2Y * v2Y);
            if (l1 < 1f || l2 < 1f)
                continue;

            var cos = (v1X * v2X + v1Y * v2Y) / (l1 * l2);
            if (cos > bestCos)
            {
                bestCos = cos;
                bestIndex = i;
            }

            if (!hasAnchor || cos < flatCos)
                continue;

            var dx = (float)output[i].X - scratch.SeamAnchorX;
            var dy = (float)output[i].Y - scratch.SeamAnchorY;
            var distanceSquared = dx * dx + dy * dy;
            if (distanceSquared < anchorDistanceSquared)
            {
                anchorDistanceSquared = distanceSquared;
                anchorIndex = i;
            }
        }

        var chosen = anchorIndex >= 0 ? anchorIndex : bestIndex;
        if (chosen < 0 || (chosen == 0 && !hasAnchor))
            return;
        if (anchorIndex < 0 && bestCos < flatCos)
            return;

        if (chosen > 0)
        {
            if (scratch.Temp.Length < count)
                scratch.Temp = new LaserPoint[Math.Max(count, 4096)];

            var temp = scratch.Temp;
            for (var k = 0; k < count; k++)
                temp[k] = output[(chosen + k) % count];

            Array.Copy(temp, output, count);
        }

        scratch.HasSeamAnchor = true;
        scratch.SeamAnchorX = output[0].X;
        scratch.SeamAnchorY = output[0].Y;
    }


    /// <summary>
    /// Dwells the corners of a *simplified* stroke instead of every sample. The per-sample angle
    /// check cannot see a 120° polygon corner (interior 120 is "not sharp" at the default 30°),
    /// and widening it to catch those also catches sampling jitter - the 1741-point explosion.
    /// This pass measures the direction over a small window, so jitter averages out and only the
    /// real vertices remain: six dwells on a hexagon, none along its edges, none on a dot ring.
    /// </summary>
    private static void ApplySimplifiedCornerDwell(LaserPoint[] output, ref int outputCount, int dwellPerCorner,
                                                   int maxLitRepeat, Scratch scratch)
    {
        if (dwellPerCorner <= 0 || outputCount < 16)
            return;

        const int window = 3;
        const float minTurnDegrees = 20f;
        var minTurnCos = MathF.Cos(minTurnDegrees * MathF.PI / 180f);

        scratch.CornerIndices.Clear();

        var i = 0;
        while (i < outputCount)
        {
            if (output[i].I <= 0)
            {
                i++;
                continue;
            }

            var runStart = i;
            while (i < outputCount && output[i].I > 0)
                i++;
            var runEnd = i;

            if (runEnd - runStart < window * 2 + 1 || IsDotRun(output, runStart, runEnd))
                continue;

            var lastMark = int.MinValue;
            var lastScore = -1f;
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
                    continue; // a straight run, or sampling jitter inside the window

                var score = 1f - cos;
                if (scratch.CornerIndices.Count > 0 && c - lastMark <= window * 2)
                {
                    // Same corner seen by several window centres: keep the sharpest sample.
                    if (score > lastScore)
                    {
                        scratch.CornerIndices[^1] = c;
                        lastScore = score;
                        lastMark = c;
                    }
                }
                else
                {
                    scratch.CornerIndices.Add(c);
                    lastScore = score;
                    lastMark = c;
                }
            }

            // A closed run (a rectangle, a circle) starts and ends on the same sample, so the
            // windowed scan above skips that corner: its left neighbour lives at the run's end.
            // That was the one corner without dwell - the rounded, gapped corner on the wall.
            // Measure it across the seam and dwell it like any other vertex.
            var closeDx = (float)(output[runEnd - 1].X - output[runStart].X);
            var closeDy = (float)(output[runEnd - 1].Y - output[runStart].Y);
            if (MathF.Sqrt(closeDx * closeDx + closeDy * closeDy) <= NearSeamJoinDistance)
            {
                // The run's first and last samples may already be repeated: the optimizer's
                // tour and the earlier corner pass both dwell the corners they see. Measure the
                // turn on the nearest sample that actually moves - a zero-length window used to
                // make this branch skip the closed corner entirely, so the exit kept a single
                // lit sample and the wall rounded there.
                var before = runEnd - 2;
                while (before > runStart
                       && output[before].X == output[runEnd - 1].X
                       && output[before].Y == output[runEnd - 1].Y)
                    before--;

                var after = runStart + 1;
                while (after < runEnd - 1
                       && output[after].X == output[runStart].X
                       && output[after].Y == output[runStart].Y)
                    after++;

                var v1X = (float)output[runStart].X - output[before].X;
                var v1Y = (float)output[runStart].Y - output[before].Y;
                var v2X = (float)output[after].X - output[runStart].X;
                var v2Y = (float)output[after].Y - output[runStart].Y;
                var l1 = MathF.Sqrt(v1X * v1X + v1Y * v1Y);
                var l2 = MathF.Sqrt(v2X * v2X + v2Y * v2Y);
                if (l1 > 1f && l2 > 1f)
                {
                    var cos = (v1X * v2X + v1Y * v2Y) / (l1 * l2);
                    if (cos <= minTurnCos && (scratch.CornerIndices.Count == 0 || runStart != scratch.CornerIndices[^1]))
                    {
                        // Both ends of the closed run are this corner. Dwell the *exit* too: the
                        // start got the dwell before, the exit had a single lit sample before the
                        // transition blanks - which reads as the vertical edge stopping short,
                        // the rounded corner on the wall.
                        scratch.CornerIndices.Add(runStart);
                        if (runEnd - 1 != runStart)
                            scratch.CornerIndices.Add(runEnd - 1);
                    }
                }
            }
        }

        if (scratch.CornerIndices.Count == 0)
        {
            // Even without a detected corner, stacked repeats have to be capped: 20+ identical
            // samples make the beam park and burn a dot even when no pass called it a corner.
            CapRepeatedLitSamples(output, ref outputCount, maxLitRepeat);
            return;
        }

        scratch.CornerIndices.Sort();

        var needed = outputCount
                     + scratch.CornerIndices.Count * (dwellPerCorner + PreCornerSamples + PostCornerSamples);
        if (needed > MaxOutputPoints)
            needed = MaxOutputPoints;
        if (scratch.Temp.Length < needed)
            scratch.Temp = new LaserPoint[Math.Max(needed, 4096)];

        var temp = scratch.Temp;
        var write = 0;
        var corner = 0;
        for (var read = 0; read < outputCount && write < temp.Length; read++)
        {
            // Slow the approach into a corner: two interpolated samples on the last segment give
            // the mirrors time to decelerate instead of overshooting past the vertex (the rounded
            // corner / small gap on the wall).
            if (corner < scratch.CornerIndices.Count && scratch.CornerIndices[corner] == read && read > 0)
            {
                var from = output[read - 1];
                var to = output[read];
                for (var s = 1; s <= PreCornerSamples && write < temp.Length; s++)
                {
                    var t = s / (float)(PreCornerSamples + 1);
                    temp[write++] = new LaserPoint(
                        from.X + (int)MathF.Round((to.X - from.X) * t),
                        from.Y + (int)MathF.Round((to.Y - from.Y) * t),
                        from.R, from.G, from.B, from.I);
                }
            }

            temp[write++] = output[read];
            while (corner < scratch.CornerIndices.Count && scratch.CornerIndices[corner] == read)
            {
                // Top up to the dwell budget instead of adding a full one: the tour and the
                // mesh generator already repeat corner vertices, and every pass used to stack
                // its dwell on top of the last (23 identical samples at a cube corner = 1.2 ms
                // parked and a bright burn dot). The cap below enforces the budget regardless.
                var existing = 1;
                for (var b = read - 1;
                     b >= 0 && output[b].I > 0 && output[b].X == output[read].X && output[b].Y == output[read].Y;
                     b--)
                    existing++;

                for (var f = read + 1;
                     f < outputCount && output[f].I > 0 && output[f].X == output[read].X && output[f].Y == output[read].Y;
                     f++)
                    existing++;

                for (var d = existing; d < dwellPerCorner && write < temp.Length; d++)
                    temp[write++] = output[read];

                // Ease out of the corner as well: a hard departure snaps the mirrors away and
                // rounds the corner on the wall just like a hard arrival does.
                if (read + 1 < outputCount && output[read + 1].I > 0)
                {
                    var from = output[read];
                    var to = output[read + 1];
                    for (var s = 1; s <= PostCornerSamples && write < temp.Length; s++)
                    {
                        var t = s / (float)(PostCornerSamples + 1);
                        temp[write++] = new LaserPoint(
                            from.X + (int)MathF.Round((to.X - from.X) * t),
                            from.Y + (int)MathF.Round((to.Y - from.Y) * t),
                            from.R, from.G, from.B, from.I);
                    }
                }

                corner++;
            }
        }

        // Hard cap on repeated lit samples. Corner dwell, the optimizer's tour and mesh vertices
        // sharing an edge all repeat the same sample, and the sum used to dwarf any single pass
        // (23 samples at a cube corner: the beam visibly parks there and burns a bright dot).
        // Blank repeats are left alone - dark travel needs its settle time.
        if (scratch.Output.Length < write)
            scratch.Output = new LaserPoint[Math.Max(write, 4096)];
        Array.Copy(temp, scratch.Output, write);
        outputCount = write;
        CapRepeatedLitSamples(scratch.Output, ref outputCount, maxLitRepeat);
    }

    /// <summary>Compacts runs of identical lit samples down to <paramref name="maxRepeats"/>
    /// samples, in place. Blank repeats keep their length (dark travel uses them to settle).</summary>
    private static void CapRepeatedLitSamples(LaserPoint[] output, ref int outputCount, int maxRepeats)
    {
        if (outputCount < 2 || maxRepeats <= 0)
            return;

        var kept = 0;
        var identical = 0;
        for (var read = 0; read < outputCount; read++)
        {
            var p = output[read];
            if (p.I > 0 && kept > 0 && output[kept - 1].I > 0
                && p.X == output[kept - 1].X && p.Y == output[kept - 1].Y)
            {
                if (identical >= maxRepeats)
                    continue;
                identical++;
            }
            else
            {
                identical = 1;
            }

            output[kept++] = p;
        }

        outputCount = kept;
    }


    /// <summary>
    /// Drops the blanking between two lit runs whose endpoints already meet (a mesh edge pair
    /// sharing a vertex, adjacent contour pieces). The generator emits those as separate shapes,
    /// so the optimizer blanks between them; on the wall that blanking is the visible gap the
    /// preview does not show. Only gaps shorter than <see cref="NearSeamJoinDistance"/> are
    /// joined, and a dot/dwell (a run that stays inside <see cref="DotExtent"/> around its first
    /// sample) never joins: a dotted path must keep its dots.
    /// </summary>
    private static void JoinNearSeams(LaserPoint[] output, ref int outputCount)
    {
        if (outputCount < 2)
            return;

        var nearSq = NearSeamJoinDistance * NearSeamJoinDistance;
        var write = 0;
        var read = 0;
        var lastRunStart = -1;
        var lastRunEnd = -1;

        while (read < outputCount)
        {
            if (output[read].I <= 0)
            {
                var blankStart = read;
                while (read < outputCount && output[read].I <= 0)
                    read++;
                var blankEnd = read;

                if (blankEnd < outputCount)
                {
                    var nextEnd = blankEnd;
                    while (nextEnd < outputCount && output[nextEnd].I > 0)
                        nextEnd++;

                    var canJoin = lastRunStart >= 0
                                  && blankEnd - blankStart <= MaxJoinBlankPoints
                                  && CalculateDistanceSquared(output[lastRunEnd - 1].X, output[lastRunEnd - 1].Y,
                                                              output[blankEnd].X, output[blankEnd].Y) <= nearSq
                                  && !IsDotRun(output, lastRunStart, lastRunEnd)
                                  && !IsDotRun(output, blankEnd, nextEnd)
                                  && !IsReversal(output, lastRunStart, lastRunEnd, blankEnd, nextEnd);
                    if (canJoin)
                        continue; // the two strokes become one continuous line
                }

                for (var b = blankStart; b < blankEnd; b++)
                    output[write++] = output[b];
                continue;
            }

            var runStart = write;
            while (read < outputCount && output[read].I > 0)
                output[write++] = output[read++];
            lastRunStart = runStart;
            lastRunEnd = write;
        }

        outputCount = write;
    }

    /// <summary>True when a lit run stays inside a dot-sized area around its first sample (a dwell
    /// dot, or the small ring the laser camera emits for one). Such a run is content, not a seam.</summary>
    private static bool IsDotRun(LaserPoint[] points, int start, int end)
    {
        if (end - start < 2)
            return true; // a single lit sample is a dot by definition

        var x = points[start].X;
        var y = points[start].Y;
        var dotSq = DotExtent * DotExtent;
        for (var i = start + 1; i < end; i++)
        {
            if (CalculateDistanceSquared(x, y, points[i].X, points[i].Y) > dotSq)
                return false;
        }

        return true;
    }

    /// <summary>
    /// True when joining would make the beam double back on itself: the next stroke's first step
    /// points opposite to the previous stroke's last step. A shared mesh vertex turns by up to
    /// ~90 degrees (allowed); two unrelated strokes that happen to end near each other often
    /// reverse, and joining them draws a bright spike - the wall's "weird corner".
    /// </summary>
    private static bool IsReversal(LaserPoint[] points, int previousStart, int previousEnd, int nextStart, int nextEnd)
    {
        if (previousEnd - previousStart < 2 || nextEnd - nextStart < 2)
            return false;

        var ax = (double)points[previousEnd - 1].X - points[previousEnd - 2].X;
        var ay = (double)points[previousEnd - 1].Y - points[previousEnd - 2].Y;
        var bx = (double)points[nextStart + 1].X - points[nextStart].X;
        var by = (double)points[nextStart + 1].Y - points[nextStart].Y;

        var lengthA = Math.Sqrt(ax * ax + ay * ay);
        var lengthB = Math.Sqrt(bx * bx + by * by);
        if (lengthA < 1 || lengthB < 1)
            return false;

        return (ax * bx + ay * by) / (lengthA * lengthB) < -0.25;
    }

    /// <summary>Longest blank run that may be dropped by <see cref="JoinNearSeams"/>: a settle hold
    /// for a real jump is longer and must keep the beam off.</summary>
    private const int MaxJoinBlankPoints = 24;

    /// <summary>Endpoint distance under which two runs are the same stroke (about 1.5% of the
    /// scanner field), so a shared vertex or sub-pixel seam draws continuously.</summary>
    private const float NearSeamJoinDistance = 1024f;

    /// <summary>A lit run that never leaves this radius is a dot/dwell and is never joined.
    /// About 0.8% of the field - larger than a dot's ring, far smaller than an edge.</summary>
    private const float DotExtent = 512f;

    /// <summary>Interpolated samples inserted on the last segment before a corner, so the
    /// scanners decelerate into the turn instead of overshooting past it.</summary>
    private const int PreCornerSamples = 6;

    /// <summary>Interpolated samples inserted on the first segment after a corner, so the
    /// scanners accelerate out of the turn instead of snapping away from it.</summary>
    private const int PostCornerSamples = 4;

    /// <summary>Turn sharper than this (measured over the profile's window) starts a new
    /// velocity-profile segment.</summary>
    private const float VelocityMinTurnDegrees = 20f;

    /// <summary>Bounds one segment's resampling so a tiny speed cannot explode a single edge.</summary>
    private const int MaxVelocitySamplesPerSegment = 4096;

    /// <summary>Soft-close tail: at every shape exit (a lit sample followed by a blanked one)
    /// the beam parks while its intensity ramps to zero over <paramref name="softClosePoints"/>
    /// samples. The mirrors decelerate through the parked tail instead of hard-stopping, and the
    /// fading keeps the park from burning a bright dot. A post-pass so both optimizer branches
    /// and reordered tours get it uniformly.</summary>
    private static void ApplySoftCloseToOutput(LaserPoint[] output, ref int outputCount, int softClosePoints, Scratch scratch)
    {
        var shapes = 0;
        for (var i = 0; i < outputCount; i++)
        {
            if (output[i].I > 0 && (i == outputCount - 1 || output[i + 1].I <= 0))
                shapes++;
        }

        if (shapes == 0)
            return;

        var needed = Math.Min(output.Length, outputCount + (long)shapes * softClosePoints);
        if (scratch.Temp.Length < needed)
            scratch.Temp = new LaserPoint[(int)needed];

        var temp = scratch.Temp;
        var capacity = Math.Min(needed, temp.Length);
        var write = 0;
        for (var i = 0; i < outputCount && write < capacity; i++)
        {
            temp[write++] = output[i];

            var isShapeExit = output[i].I > 0 && (i == outputCount - 1 || output[i + 1].I <= 0);
            if (!isShapeExit || softClosePoints <= 0)
                continue;

            var last = output[i];
            for (var d = 1; d <= softClosePoints && write < capacity; d++)
            {
                // Linear fade to black over the tail - the parked beam dims away instead of
                // snapping off while the mirrors are still moving.
                var fade = 1f - d / (float)(softClosePoints + 1);
                temp[write++] = new LaserPoint(last.X, last.Y,
                                               (int)(last.R * fade),
                                               (int)(last.G * fade),
                                               (int)(last.B * fade),
                                               (int)(last.I * fade));
            }
        }

        Array.Copy(temp, output, write);
        outputCount = write;
    }

    /// <summary>µs converted to dwell points at the frame's scan rate: ceil(µs · PPS / 10⁶),
    /// clamped so one knob cannot explode the frame. 0 (or an unknown rate) stays off.</summary>
    private static int PointsFromUs(float us, int pointsPerSecond, int maxPoints)
    {
        if (us <= 0f || pointsPerSecond <= 0)
            return 0;

        var points = (int)MathF.Ceiling(us * pointsPerSecond / 1_000_000f);
        return Math.Clamp(points, 0, maxPoints);
    }

    private const int MaxMotionResponsePoints = 64;
    private const int MaxTransitionPoints = 128;
    private const int MaxCornerSettlePoints = 64;
    private const int MaxCornerAnchors = 40;
    private const int MaxSoftClosePoints = 64;

    private static LaserPoint[] CopyExact(LaserPoint[] buffer, int outputCount)
    {
        outputCount = Math.Min(outputCount, buffer.Length);
        var result = new LaserPoint[outputCount];
        Array.Copy(buffer, 0, result, 0, outputCount);
        return result;
    }

    /// <summary>
    /// Allocate the true worst case (every input point preceded by a full blank run and a full
    /// corner-dwell run) so jump-heavy frames cannot overrun the buffer; the bounded writes are
    /// the second line of defense. The hard cap bounds inserted travel/dwell; original content
    /// points are still appended so a pathological frame degrades by losing travel, not shapes.
    /// </summary>
    internal static int EstimateResultSize(int inputCount, int blankingDelay, int cornerAnchors)
    {
        // Long arithmetic: the product overflows int for a frame of ~20M points at a generous
        // blanking/anchor setting, and a negative estimate left the scratch buffer at its old size
        // so the whole frame was dropped by the bounded writes.
        var worstCase = (long)inputCount * (1 + blankingDelay + Math.Max(0, cornerAnchors - 1)) + 1;
        return (int)Math.Min(worstCase, MaxOutputPoints);
    }

    /// <summary>Bounded write into the output buffer. A full buffer drops the point rather than
    /// overrunning the array - a bad frame must degrade, never crash.</summary>
    private static bool TryAddPoint(LaserPoint[] output, ref int outputCount, in LaserPoint point)
    {
        if (outputCount >= output.Length)
            return false;

        output[outputCount++] = point;
        return true;
    }

    private static void OptimizePath(
        LaserPoint[] input, int inputCount,
        LaserPoint[] output,
        float maxJumpDistance, int blankingDelayPoints, float cornerAngleThreshold, int cornerAnchorCount,
        int motionResponsePoints, int transitionPoints,
        Scratch scratch, out int outputCount)
    {
        outputCount = 0;
        if (inputCount == 0)
            return;

        var starts = scratch.SegmentStartIndices;
        var ends = scratch.SegmentEndIndices;
        starts.Clear();
        ends.Clear();

        FindSegments(input, inputCount, starts, ends);

        if (starts.Count == 0)
        {
            if (inputCount > 0)
                TryAddPoint(output, ref outputCount, input[0]);
            return;
        }

        var currentX = 0;
        var currentY = 0;

        // The greedy tour is collected first and emitted after a rotation pass: the DAC replays
        // the finished frame in a continuous loop, so the link from the LAST emitted shape back
        // to the FIRST is scanned just as often as every other link. Starting the tour at the
        // shape nearest null (the natural greedy seed) puts that loop seam wherever it happens
        // to fall - rotating the visit order so the seam is the shortest available link keeps
        // the loop closed and smooth, which is repeated 40 times a second on a typical frame.
        var tourOrder = scratch.TourOrder;
        tourOrder.Clear();

        // Every consumed segment leaves the compact Remaining list, which both query strategies
        // answer from: the grid ring scan for spread-out content, a sequential scan otherwise.
        var segmentCount = starts.Count;
        if (scratch.Remaining.Length < segmentCount)
        {
            scratch.Remaining = new int[segmentCount];
            scratch.RemainingPosition = new int[segmentCount];
        }
        for (var i = 0; i < segmentCount; i++)
        {
            scratch.Remaining[i] = i;
            scratch.RemainingPosition[i] = i;
        }
        scratch.RemainingCount = segmentCount;

        // Dense frames (a mesh wireframe can be thousands of short segments) make the exhaustive
        // scan quadratic - seconds per frame at show densities. Spread-out frames answer the
        // nearest-unvisited question through a uniform grid of the scan field, expanding rings of
        // cells. A frame CONCENTRATED into a few cells (a whole wireframe seen small on screen -
        // the common case for a LaserCamera) would make every grid query sweep one enormous
        // linked list; those go sequential, which is the same answer over compact arrays for a
        // fraction of the cost.
        var useGrid = segmentCount > ExhaustiveSegmentLimit;
        if (useGrid)
        {
            BuildSegmentGrid(input, starts, ends, scratch);
            if (scratch.MaxCellEntries > DenseCellEntryLimit)
                useGrid = false;
        }

        // The sequential tour is quadratic in the segment count, and it runs on the render
        // thread. Past this size a concentrated frame keeps its original order (still blanked
        // and corner-dwelt) instead of stalling the editor for a reordering.
        if (!useGrid && segmentCount > MaxSequentialTourSegments)
        {
            ApplyCornerDwellingAndBlanking(input, inputCount, output, maxJumpDistance, blankingDelayPoints,
                                           cornerAngleThreshold, cornerAnchorCount, motionResponsePoints, transitionPoints, out outputCount);
            return;
        }

        for (var i = 0; i < starts.Count; i++)
        {
            var bestIndex = useGrid
                                ? FindNearestSegmentInGrid(input, starts, ends, currentX, currentY, scratch)
                                : FindNearestInRemaining(input, starts, ends, currentX, currentY, scratch);

            if (bestIndex == -1)
                break;

            // The walk-in side is decided on the chosen segment alone: entering from the end wins
            // only when it is strictly closer, exactly like the exhaustive scan's tie handling.
            var startToHere = CalculateDistanceSquared(currentX, currentY, input[starts[bestIndex]].X, input[starts[bestIndex]].Y);
            var endToHere = CalculateDistanceSquared(currentX, currentY, input[ends[bestIndex]].X, input[ends[bestIndex]].Y);
            var bestReverse = endToHere < startToHere;

            if (useGrid)
                UnlinkSegmentFromGrid(bestIndex, scratch);
            RemoveFromRemaining(bestIndex, scratch);
            tourOrder.Add(bestReverse ? ~bestIndex : bestIndex);

            var segStart = starts[bestIndex];
            var segEnd = ends[bestIndex];
            currentX = input[bestReverse ? segStart : segEnd].X;
            currentY = input[bestReverse ? segStart : segEnd].Y;
        }

        var rotation = FindBestSeamRotation(input, starts, ends, tourOrder);

        var emitX = 0;
        var emitY = 0;
        for (var i = 0; i < tourOrder.Count; i++)
        {
            var entry = tourOrder[(i + rotation) % tourOrder.Count];
            var bestReverse = entry < 0;
            var bestIndex = bestReverse ? ~entry : entry;
            var segStart = starts[bestIndex];
            var segEnd = ends[bestIndex];

            // The dark travel must land where this segment's first LIT sample is: its start when the
            // segment is drawn forward, its end when the tour reversed it. Approaching the other end
            // and then opening the beam across the whole segment is exactly the maximal-acceleration
            // lit jump the blanked ramps exist to prevent.
            var entrySample = bestReverse ? segEnd : segStart;
            InsertBlankingIfNeeded(output, ref outputCount, emitX, emitY, input[entrySample].X, input[entrySample].Y, maxJumpDistance, blankingDelayPoints, transitionPoints);

            // Motion response: the beam pauses at a shape's first sample after the jump - the
            // scanners need the time the µs budget grants before the shape is drawn.
            if (motionResponsePoints > 0)
            {
                var entryPoint = input[entrySample];
                for (var d = 0; d < motionResponsePoints && outputCount < output.Length; d++)
                    output[outputCount++] = entryPoint;
            }

            if (bestReverse)
            {
                for (var k = segEnd; k >= segStart; k--)
                {
                    if (!TryAddPoint(output, ref outputCount, input[k]))
                        break;
                }
            }
            else
            {
                for (var k = segStart; k <= segEnd; k++)
                {
                    if (!TryAddPoint(output, ref outputCount, input[k]))
                        break;
                }
            }

            emitX = input[bestReverse ? segStart : segEnd].X;
            emitY = input[bestReverse ? segStart : segEnd].Y;
        }

        ApplyCornerDwellingToOutput(output, ref outputCount, cornerAngleThreshold, cornerAnchorCount, scratch);
    }

    /// <summary>Up to this many lit segments the tour scans the compact remaining-list directly:
    /// the classic ordering, unchanged. A hand-drawn show never reaches it; a mesh wireframe is
    /// far beyond.</summary>
    private const int ExhaustiveSegmentLimit = 512;

    /// <summary>A frame whose most occupied grid cell holds more than this many segment endpoints
    /// is CONCENTRATED (a whole wireframe seen small): its grid queries would each sweep an
    /// enormous linked list, so the whole tour goes sequential over the remaining-list.</summary>
    private const int DenseCellEntryLimit = 256;

    /// <summary>Largest segment count the quadratic sequential tour is allowed to reorder
    /// (about 17M distance tests, a few milliseconds).</summary>
    private const int MaxSequentialTourSegments = 4096;

    /// <summary>Rings the grid scan expands before giving up and answering from the remaining-list
    /// - for the far-away-nearest case on spread-out frames.</summary>
    private const int GridFallbackRing = 4;

    /// <summary>Tour grid resolution. 128 cells over the ±32768 field = 512 units per cell, so a
    /// step inspects a handful of nearby segments instead of every segment in the frame.</summary>
    private const int GridCellsPerAxis = 128;

    private const int GridCellCount = GridCellsPerAxis * GridCellsPerAxis;

    private const float GridFieldExtent = 32768f;

    private const float GridCellSize = 2f * GridFieldExtent / GridCellsPerAxis;

    /// <summary>Nearest not-yet-toured segment, scanning the compact remaining list. Sequential
    /// memory access makes this several times faster per candidate than the grid's linked lists -
    /// it is the tour's workhorse for small and concentrated frames alike. Same rule everywhere:
    /// nearest endpoint wins, ties keep the lower segment index.</summary>
    private static int FindNearestInRemaining(LaserPoint[] input, List<int> starts, List<int> ends,
                                              int currentX, int currentY, Scratch scratch)
    {
        var bestDist = float.MaxValue;
        var bestIndex = -1;
        var remaining = scratch.Remaining;
        var count = scratch.RemainingCount;

        for (var i = 0; i < count; i++)
        {
            var j = remaining[i];
            var distToStart = CalculateDistanceSquared(currentX, currentY, input[starts[j]].X, input[starts[j]].Y);
            if (distToStart < bestDist || (distToStart == bestDist && j < bestIndex))
            {
                bestDist = distToStart;
                bestIndex = j;
            }

            var distToEnd = CalculateDistanceSquared(currentX, currentY, input[ends[j]].X, input[ends[j]].Y);
            if (distToEnd < bestDist || (distToEnd == bestDist && j < bestIndex))
            {
                bestDist = distToEnd;
                bestIndex = j;
            }
        }

        return bestIndex;
    }

    /// <summary>Swap-removes a consumed segment from the compact remaining list - O(1) via the
    /// id-to-position map. The list and the tour grid consume together, so a query may answer
    /// from either and see the same not-yet-toured set.</summary>
    private static void RemoveFromRemaining(int segment, Scratch scratch)
    {
        var position = scratch.RemainingPosition[segment];
        var last = scratch.Remaining[--scratch.RemainingCount];
        scratch.Remaining[position] = last;
        scratch.RemainingPosition[last] = position;
    }

    private static int GridCellOf(int x, int y, Scratch scratch)
    {
        var cx = Math.Clamp((int)((x - scratch.GridOriginX) / scratch.GridCellSizeCurrent), 0, GridCellsPerAxis - 1);
        var cy = Math.Clamp((int)((y - scratch.GridOriginY) / scratch.GridCellSizeCurrent), 0, GridCellsPerAxis - 1);
        return cy * GridCellsPerAxis + cx;
    }

    /// <summary>Buckets every segment's two endpoints into the tour grid (both endpoints, so the
    /// nearest end is found no matter which side the beam approaches from). The grid maps the
    /// content's bounding box: full-field cells would cram a small, centered frame into a
    /// handful of giant cell lists, which is exactly the shape a LaserCamera wireframe has.
    /// Also records each cell's list length - should a frame STILL pile into a few cells, the
    /// tour switches to the sequential remaining-scan.</summary>
    private static void BuildSegmentGrid(LaserPoint[] input, List<int> starts, List<int> ends, Scratch scratch)
    {
        if (scratch.GridHead.Length < GridCellCount)
        {
            scratch.GridHead = new int[GridCellCount];
            scratch.GridCellLength = new int[GridCellCount];
            Array.Fill(scratch.GridHead, -1);
        }
        else
        {
            // Only the cells the previous frame touched need clearing, and usually far fewer
            // than the whole grid.
            foreach (var cell in scratch.GridUsedCells)
            {
                scratch.GridHead[cell] = -1;
                scratch.GridCellLength[cell] = 0;
            }
        }

        scratch.GridUsedCells.Clear();
        scratch.MaxCellEntries = 0;

        // Content bounds -> cell size. A degenerate extent (all points on one spot) falls back
        // to the full-field mapping rather than dividing by zero.
        var minX = float.MaxValue;
        var minY = float.MaxValue;
        var maxX = float.MinValue;
        var maxY = float.MinValue;
        for (var i = 0; i < starts.Count; i++)
        {
            Ref(ref minX, ref maxX, input[starts[i]].X);
            Ref(ref minY, ref maxY, input[starts[i]].Y);
            Ref(ref minX, ref maxX, input[ends[i]].X);
            Ref(ref minY, ref maxY, input[ends[i]].Y);
        }

        var extentX = maxX - minX;
        var extentY = maxY - minY;
        var extent = MathF.Max(MathF.Max(extentX, extentY), 1f);
        if (extent > 2f * GridFieldExtent)
            extent = 2f * GridFieldExtent;

        scratch.GridOriginX = minX;
        scratch.GridOriginY = minY;
        scratch.GridCellSizeCurrent = MathF.Max(extent / GridCellsPerAxis, 0.001f);

        int entryCount = starts.Count * 2;
        if (scratch.GridNext.Length < entryCount)
        {
            scratch.GridNext = new int[entryCount];
            scratch.GridPrev = new int[entryCount];
            scratch.GridEntrySegment = new int[entryCount];
            scratch.GridEntryCell = new int[entryCount];
        }

        var entry = 0;
        for (var i = 0; i < starts.Count; i++)
        {
            var startPoint = input[starts[i]];
            AddGridEntry(GridCellOf(startPoint.X, startPoint.Y, scratch), i, ref entry, scratch);

            var endPoint = input[ends[i]];
            AddGridEntry(GridCellOf(endPoint.X, endPoint.Y, scratch), i, ref entry, scratch);
        }

        void Ref(ref float lo, ref float hi, int value)
        {
            if (value < lo)
                lo = value;
            if (value > hi)
                hi = value;
        }
    }

    private static void AddGridEntry(int cell, int segment, ref int entry, Scratch scratch)
    {
        var head = scratch.GridHead[cell];
        if (head == -1)
            scratch.GridUsedCells.Add(cell);

        var length = ++scratch.GridCellLength[cell];
        if (length > scratch.MaxCellEntries)
            scratch.MaxCellEntries = length;

        scratch.GridNext[entry] = head;
        scratch.GridPrev[entry] = -1;
        scratch.GridEntrySegment[entry] = segment;
        scratch.GridEntryCell[entry] = cell;
        if (head != -1)
            scratch.GridPrev[head] = entry;
        scratch.GridHead[cell] = entry;
        entry++;
    }

    /// <summary>Removes a consumed segment's two entries from the tour grid. The nearest query
    /// only ever skips visited entries, so the tour is unchanged - but every later query stops
    /// paying to traverse them, which is what degraded toward quadratic as the tour emptied a
    /// dense neighborhood (each scan re-walked hundreds of consumed entries per cell).</summary>
    private static void UnlinkSegmentFromGrid(int segment, Scratch scratch)
    {
        // BuildSegmentGrid assigns entries sequentially: segment i owns entries 2i and 2i+1.
        UnlinkGridEntry(segment * 2, scratch);
        UnlinkGridEntry(segment * 2 + 1, scratch);
    }

    private static void UnlinkGridEntry(int entry, Scratch scratch)
    {
        var prev = scratch.GridPrev[entry];
        var next = scratch.GridNext[entry];
        var cell = scratch.GridEntryCell[entry];

        if (prev != -1)
        {
            scratch.GridNext[prev] = next;
        }
        else
        {
            scratch.GridHead[cell] = next;
        }

        if (next != -1)
            scratch.GridPrev[next] = prev;
    }

    /// <summary>Same answer as the exhaustive scan for a spread-out frame: expand rings of cells
    /// around the current position and stop once no cell still to be visited can hold a closer
    /// endpoint. Ties keep the lower segment index, so the tour stays deterministic. When the
    /// rings don't converge quickly (the nearest not-yet-toured segment is far away, or the
    /// content is one concentrated blob), the compact remaining-list answers instead.</summary>
    private static int FindNearestSegmentInGrid(LaserPoint[] input, List<int> starts, List<int> ends,
                                                int currentX, int currentY, Scratch scratch)
    {
        var cx = Math.Clamp((int)((currentX - scratch.GridOriginX) / scratch.GridCellSizeCurrent), 0, GridCellsPerAxis - 1);
        var cy = Math.Clamp((int)((currentY - scratch.GridOriginY) / scratch.GridCellSizeCurrent), 0, GridCellsPerAxis - 1);

        var bestDist = float.MaxValue;
        var bestIndex = -1;

        for (var ring = 0; ring < GridCellsPerAxis; ring++)
        {
            // Cells in this and every later ring start at least (ring - 1) cells away; once the
            // best hit is strictly closer than that, no candidate left can beat it.
            if (bestIndex >= 0 && ring > 0)
            {
                var minDistance = (ring - 1) * scratch.GridCellSizeCurrent;
                if (bestDist < minDistance * minDistance)
                    break;
            }

            // Not converging: the nearest candidate is far away (sparse frame, long tour legs)
            // and the rings would sweep thousands of mostly empty cells. The sequential scan
            // over the remaining list returns the identical answer.
            if (ring > GridFallbackRing)
                return FindNearestInRemaining(input, starts, ends, currentX, currentY, scratch);

            var minY = Math.Max(0, cy - ring);
            var maxY = Math.Min(GridCellsPerAxis - 1, cy + ring);
            var minX = Math.Max(0, cx - ring);
            var maxX = Math.Min(GridCellsPerAxis - 1, cx + ring);

            for (var gy = minY; gy <= maxY; gy++)
            {
                var onRowEdge = gy == cy - ring || gy == cy + ring;
                for (var gx = minX; gx <= maxX; gx++)
                {
                    // Only the ring's border is new; its interior was scanned by earlier rings.
                    if (ring > 0 && !onRowEdge && gx != cx - ring && gx != cx + ring)
                        continue;

                    for (var e = scratch.GridHead[gy * GridCellsPerAxis + gx]; e != -1; e = scratch.GridNext[e])
                    {
                        var j = scratch.GridEntrySegment[e];
                        var toStart = CalculateDistanceSquared(currentX, currentY, input[starts[j]].X, input[starts[j]].Y);
                        var toEnd = CalculateDistanceSquared(currentX, currentY, input[ends[j]].X, input[ends[j]].Y);
                        var distance = MathF.Min(toStart, toEnd);

                        // Strict improvement keeps the lower segment index on a tie, which is what
                        // the sequential scan's comparison does too.
                        if (distance < bestDist || (distance == bestDist && (bestIndex < 0 || j < bestIndex)))
                        {
                            bestDist = distance;
                            bestIndex = j;
                        }
                    }
                }
            }
        }

        // Every cell is within 127 rings of any other, so this only triggers if the grid is empty -
        // belt and braces so a frame can never lose shapes to a bookkeeping slip.
        return bestIndex >= 0
                   ? bestIndex
                   : FindNearestInRemaining(input, starts, ends, currentX, currentY, scratch);
    }

    /// <summary>
    /// Picks the rotation of the greedy tour whose closing link (last shape's exit point back to
    /// the first shape's entry point) is shortest. Rotating a tour only changes which two
    /// neighbouring links become the seam, so this never adds travel inside the tour.
    /// Deterministic: ties resolve to the earliest rotation.
    /// </summary>
    private static int FindBestSeamRotation(LaserPoint[] input, List<int> starts, List<int> ends, List<int> tourOrder)
    {
        if (tourOrder.Count < 2)
            return 0;

        var bestRotation = 0;
        var bestSeamSq = float.MaxValue;

        for (var r = 0; r < tourOrder.Count; r++)
        {
            // Rotating to start at r: the seam link connects tour order r-1's exit to r's entry.
            var lastEntry = tourOrder[(r + tourOrder.Count - 1) % tourOrder.Count];
            var firstEntry = tourOrder[r];

            var lastIdx = lastEntry < 0 ? ~lastEntry : lastEntry;
            var firstIdx = firstEntry < 0 ? ~firstEntry : firstEntry;

            // Exit of a reversed segment is its start index; entry of a reversed segment is its end.
            var lastExitX = input[lastEntry < 0 ? starts[lastIdx] : ends[lastIdx]].X;
            var lastExitY = input[lastEntry < 0 ? starts[lastIdx] : ends[lastIdx]].Y;
            var firstEntryX = input[firstEntry < 0 ? ends[firstIdx] : starts[firstIdx]].X;
            var firstEntryY = input[firstEntry < 0 ? ends[firstIdx] : starts[firstIdx]].Y;

            var seamSq = CalculateDistanceSquared(lastExitX, lastExitY, firstEntryX, firstEntryY);
            if (seamSq < bestSeamSq)
            {
                bestSeamSq = seamSq;
                bestRotation = r;
            }
        }

        return bestRotation;
    }

    private static void FindSegments(LaserPoint[] input, int inputCount, List<int> startIndices, List<int> endIndices)
    {
        if (inputCount == 0)
            return;

        var segmentStart = 0;
        // Non-positive intensity is dark, not just exactly zero: a negative gate is a
        // malformed frame and must never be promoted into a lit segment.
        var isBlanked = input[0].I <= 0;

        for (var i = 1; i < inputCount; i++)
        {
            var currentlyBlanked = input[i].I <= 0;

            if (currentlyBlanked != isBlanked)
            {
                if (!isBlanked)
                {
                    startIndices.Add(segmentStart);
                    endIndices.Add(i - 1);
                }

                isBlanked = currentlyBlanked;
                segmentStart = i;
            }
        }

        if (!isBlanked && segmentStart < inputCount)
        {
            startIndices.Add(segmentStart);
            endIndices.Add(inputCount - 1);
        }
    }

    private static void ApplyCornerDwellingAndBlanking(
        LaserPoint[] input, int inputCount,
        LaserPoint[] output,
        float maxJumpDistance, int blankingDelayPoints, float cornerAngleThreshold, int cornerAnchorCount,
        int motionResponsePoints, int transitionPoints,
        out int outputCount)
    {
        outputCount = 0;
        if (inputCount == 0)
            return;

        var currentX = 0;
        var currentY = 0;

        for (var i = 0; i < inputCount; i++)
        {
            // Dark travel only where a shape starts (a lit point after a blanked one). Inserting it
            // before every point put blanked samples between consecutive lit points and turned
            // every drawn line into a dotted one.
            var isShapeEntry = input[i].I > 0 && (i == 0 || input[i - 1].I <= 0);
            if (isShapeEntry)
                InsertBlankingIfNeeded(output, ref outputCount, currentX, currentY, input[i].X, input[i].Y, maxJumpDistance, blankingDelayPoints, transitionPoints);

            if (!TryAddPoint(output, ref outputCount, input[i]))
                break;

            // Motion response: the beam pauses at a shape's first sample after the jump.
            if (isShapeEntry && motionResponsePoints > 0)
            {
                for (var d = 0; d < motionResponsePoints && outputCount < output.Length; d++)
                    output[outputCount++] = input[i];
            }

            currentX = input[i].X;
            currentY = input[i].Y;

            if (i < inputCount - 1 && input[i].I > 0 && input[i + 1].I > 0)
            {
                if (i < inputCount - 2)
                {
                    var angle = CalculateInteriorAngle(input[i], input[i + 1], input[i + 2]);
                    if (angle < cornerAngleThreshold)
                    {
                        for (var a = 1; a < cornerAnchorCount; a++)
                        {
                            if (outputCount < output.Length)
                                output[outputCount++] = input[i + 1];
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// Corner dwell on the finished tour. A sharp turn (angle at a lit point between its
    /// neighbours below the threshold) repeats the corner point so the beam lingers and the
    /// corner renders sharply. Reads only written samples: the original version probed the
    /// not-yet-written slot after the write head - an always-zero point that made every lit
    /// point register as a corner aimed at the origin and injected those zero samples into
    /// the frame (the scope's "beam goes to the middle between shapes").
    /// </summary>
    private static void ApplyCornerDwellingToOutput(
        LaserPoint[] output, ref int outputCount, float cornerAngleThreshold, int cornerAnchorCount, Scratch scratch)
    {
        if (outputCount < 3 || cornerAnchorCount <= 1)
            return;

        var originalCount = outputCount;
        if (scratch.Temp.Length < output.Length)
            scratch.Temp = new LaserPoint[output.Length];
        var tempArray = scratch.Temp;

        var writeIndex = 0;
        tempArray[writeIndex++] = output[0];

        for (var i = 1; i < originalCount; i++)
        {
            if (writeIndex >= tempArray.Length)
                break;

            tempArray[writeIndex++] = output[i];

            // Sharp corner at this point: measured between the two written neighbours and
            // the next input point, all real samples.
            if (i + 1 < originalCount && output[i].I > 0 && output[i + 1].I > 0 && writeIndex >= 2)
            {
                var angle = CalculateInteriorAngle(tempArray[writeIndex - 2], tempArray[writeIndex - 1], output[i + 1]);
                if (angle < cornerAngleThreshold)
                {
                    for (var a = 1; a < cornerAnchorCount && writeIndex < tempArray.Length; a++)
                    {
                        tempArray[writeIndex] = tempArray[writeIndex - 1];
                        writeIndex++;
                    }
                }
            }
        }

        Array.Copy(tempArray, output, writeIndex);
        outputCount = writeIndex;
    }


    /// <summary>
    /// The interior angle at <paramref name="p2"/> in degrees: 180 is straight, small is a sharp
    /// spike - the convention the corner threshold is documented in ("angles below this count as
    /// sharp corners"). Zero-length legs (dwell runs) read as straight.
    /// </summary>
    private static float CalculateInteriorAngle(LaserPoint p1, LaserPoint p2, LaserPoint p3)
    {
        // Float before multiplying: full-field steps squared overflow int and turned the angle into NaN.
        var dx1 = (float)(p2.X - p1.X);
        var dy1 = (float)(p2.Y - p1.Y);
        var dx2 = (float)(p3.X - p2.X);
        var dy2 = (float)(p3.Y - p2.Y);

        var len1 = MathF.Sqrt(dx1 * dx1 + dy1 * dy1);
        var len2 = MathF.Sqrt(dx2 * dx2 + dy2 * dy2);

        if (len1 < 0.001f || len2 < 0.001f)
            return 180f;

        var dot = dx1 * dx2 + dy1 * dy2;
        var cosAngle = dot / (len1 * len2);
        cosAngle = Math.Clamp(cosAngle, -1f, 1f);

        // The angle between the two travel directions is the TURN (0 = straight on); the
        // interior angle is its supplement. Comparing the turn against the threshold dwelt every
        // straight sample (tripling line point counts) and skipped the real corners.
        var turnDegrees = MathF.Acos(cosAngle) * (180f / MathF.PI);
        return 180f - turnDegrees;
    }

    private static float CalculateDistanceSquared(int x1, int y1, int x2, int y2)
    {
        // Cast to float before squaring to avoid int32 overflow on long jumps
        // (e.g. 60000*60000 > int.MaxValue), same fix as in LaserSafetyTransforms.
        var dx = (float)(x2 - x1);
        var dy = (float)(y2 - y1);
        return dx * dx + dy * dy;
    }
}
