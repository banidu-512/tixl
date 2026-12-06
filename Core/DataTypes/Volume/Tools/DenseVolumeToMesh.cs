#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading.Tasks;
using T3.Core.DataTypes.Volume.Tools;

namespace T3.Core.DataTypes.Volume;

/// <summary>
/// Classic marching-cubes surface extraction over a dense float grid, the dense counterpart of
/// <see cref="VolumeToMesh"/>: values are ordered x fastest, then y, then z, and the surface is where
/// they cross the isovalue. Grid borders act as walls: out-of-grid corners count as background, so a
/// surface reaching the border is capped with a flat wall.
/// Vertices on shared edges are deduplicated across cells and bands so the mesh is watertight, and
/// normals come from central-difference gradients. Positions are in voxel-index space (voxel (0,0,0)'s
/// center sits at the origin, one step between neighbors); the caller maps them into world space.
/// </summary>
public static class DenseVolumeToMesh
{
    /// <summary>
    /// Upper bound for an extracted surface, matched to <see cref="VolumeToMesh.MaxVertices"/>: eight million
    /// vertices already need roughly 300 MB; beyond that a runaway volume is reported instead of exhausting memory.
    /// </summary>
    public const int MaxVertices = 8_000_000;

    /// <summary>
    /// Upper bound for the grid: the padded working copy and the readback need roughly 12 bytes per voxel,
    /// so 2^24 voxels (256 cubed) is the largest volume processable with a bounded memory spike.
    /// </summary>
    public const long MaxVoxels = 1 << 24;

    public static MeshGeometry Extract(float[] values, int width, int height, int depth, float isovalue = 0f, float background = 1f)
    {
        var voxelCount = (long)width * height * depth;
        if (width < 1 || height < 1 || depth < 1 || voxelCount > MaxVoxels || values.Length < voxelCount)
            throw new ArgumentException(
                $"DenseVolumeToMesh needs a {width}x{height}x{depth} grid within {MaxVoxels} voxels and matching data.");

        // The padded copy gives every cell a defined neighborhood, so the march reads the border through the
        // same array access as the interior: out-of-grid corners hold background, which caps surfaces at the border.
        var pw = width + 2;
        var ph = height + 2;
        var pd = depth + 2;
        var padded = new float[pw * ph * pd];
        Array.Fill(padded, background);
        var fillOptions = VolumeParallelism.Options;
        Parallel.For(0, depth, fillOptions, z =>
                     {
                         var target = ((z + 1) * ph + 1) * pw + 1;
                         for (var y = 1; y <= height; y++)
                         {
                             Array.Copy(values, (z * height + (y - 1)) * width, padded, target + (y - 1) * pw, width);
                         }
                     });

        // Cells are partitioned into bands over padded z-planes and marched in parallel into per-band parts.
        // Vertices on edges shared between bands are computed by both sides from the same corner values and
        // deduplicated by the merge in band order, so the mesh is watertight and independent of thread count.
        // Every cell of the padded lattice is marched: the border cells read background and cap surfaces
        // that reach the grid border.
        var cellDepth = pd - 1;
        var bandCount = Math.Min(cellDepth, VolumeParallelism.Options.MaxDegreeOfParallelism);
        var bandHeight = (cellDepth + bandCount - 1) / bandCount;
        var parts = new BandPart?[bandCount];
        Parallel.For(0, bandCount, fillOptions, b =>
                     {
                         var planeStart = b * bandHeight;
                         var planeEnd = Math.Min(planeStart + bandHeight, pd - 1);
                         parts[b] = MarchBand(padded, pw, ph, planeStart, planeEnd, isovalue, background);
                     });

        return MergeParts(parts, bandCount);
    }

    /// <summary>The triangles one band contributes, with its vertices keyed by the edge they sit on.</summary>
    private sealed class BandPart
    {
        public readonly List<long> Keys = new();
        public readonly List<Vector3> Positions = new();
        public readonly List<Vector3> Normals = new();
        public readonly List<int> Corners = new();
    }

    /// <summary>Per-thread state: the cell's corner values, per-edge scratch and the band-local edge dedup.</summary>
    private sealed class BandScratch
    {
        public readonly float[] CornerValues = new float[8];
        public readonly int[] EdgeVertices = new int[12];
        public readonly Dictionary<long, int> LocalEdges = new();
    }

    /** Marches the cells whose lowest corner plane lies in [planeStart, planeEnd) into one band part. */
    private static BandPart? MarchBand(float[] padded, int pw, int ph, int planeStart, int planeEnd, float isovalue, float background)
    {
        var scratch = new BandScratch();
        var cornerValues = scratch.CornerValues;
        var edgeVertices = scratch.EdgeVertices;
        var localEdges = scratch.LocalEdges;
        BandPart? part = null;

        for (var z = planeStart; z < planeEnd; z++)
        {
            for (var y = 0; y < ph - 1; y++)
            {
                var row = (z * ph + y) * pw;
                for (var x = 0; x < pw - 1; x++)
                {
                    var caseIndex = 0;
                    for (var c = 0; c < 8; c++)
                    {
                        var (dx, dy, dz) = CornerOffset(c);
                        var value = padded[row + x + dx + dy * pw + dz * ph * pw];

                        // Non-finite samples act as background: they never count as inside (NaN compares
                        // false) and must not leak into the interpolation.
                        cornerValues[c] = float.IsFinite(value) ? value : background;
                        if (cornerValues[c] < isovalue)
                            caseIndex |= 1 << c;
                    }

                    if (caseIndex == 0 || caseIndex == 255)
                        continue;

                    part ??= new BandPart();
                    Array.Clear(edgeVertices);
                    var tris = MarchingCubesTables.TriTable[caseIndex];
                    for (var t = 0; t < tris.Length; t += 3)
                    {
                        if (tris[t] < 0)
                            break;

                        // The table winds triangles clockwise seen from the inside; meshes in TiXL face
                        // outward counter-clockwise, so the last two corners are swapped.
                        for (var v = 0; v < 3; v++)
                        {
                            var edge = tris[t + (v == 0 ? 0 : 3 - v)];
                            var cornerIndex = edgeVertices[edge];
                            if (cornerIndex != 0)
                            {
                                part.Corners.Add(cornerIndex - 1);
                                continue;
                            }

                            var (cornerA, cornerB) = EdgeCorners(edge);
                            var (dx, dy, dz) = CornerOffset(cornerA);
                            var (ex, ey, ez) = CornerOffset(cornerB);
                            var axis = dx != ex ? 0 : dy != ey ? 1 : 2;
                            // The key is the edge's canonical lowest corner, so the up to four cells sharing
                            // it mint the same key, and both bands compute their own copy of a shared vertex
                            // that the merge in band order deduplicates - the mesh stays watertight.
                            var mx = x + Math.Min(dx, ex);
                            var my = y + Math.Min(dy, ey);
                            var mz = z + Math.Min(dz, ez);
                            var key = ((long)mz * ph + my) * pw + mx << 2 | (uint)axis;
                            if (!localEdges.TryGetValue(key, out cornerIndex))
                            {
                                cornerIndex = AddVertex(padded, pw, ph, x + dx, y + dy, z + dz, x + ex, y + ey, z + ez,
                                                        cornerValues[cornerA], cornerValues[cornerB], isovalue, part, key);
                                localEdges.Add(key, cornerIndex);
                            }

                            edgeVertices[edge] = cornerIndex + 1;
                            part.Corners.Add(cornerIndex);
                        }
                    }
                }
            }
        }

        return part;
    }

    private static int AddVertex(float[] padded, int pw, int ph, int ax, int ay, int az, int bx, int by, int bz,
                                 float va, float vb, float isovalue, BandPart part, long key)
    {
        var t = MathF.Abs(vb - va) < 1e-20f ? 0.5f : (isovalue - va) / (vb - va);

        // Lerp handles edges whose cornerA holds the larger coordinate: t always runs from a to b.
        // Positions come out in values' voxel-index space: the padded array's interior is offset by one
        // border voxel, so subtract it again (a border cap then lands between the outermost sample and background).
        var position = Vector3.Lerp(new Vector3(ax - 1, ay - 1, az - 1), new Vector3(bx - 1, by - 1, bz - 1), t);

        var normal = Gradient(padded, pw, ph, ax, ay, az) + Gradient(padded, pw, ph, bx, by, bz);
        var length = normal.Length();
        part.Positions.Add(position);
        part.Normals.Add(length > 1e-9f ? normal / length : Vector3.UnitY);
        part.Keys.Add(key);
        return part.Keys.Count - 1;
    }

    /**
     * Central-difference gradient at a padded lattice point. Border corners clamp to the outermost
     * interior plane, which turns their difference one-sided instead of reading past the array.
     */
    private static Vector3 Gradient(float[] padded, int pw, int ph, int x, int y, int z)
    {
        var pd = padded.Length / (pw * ph);
        var cx = Math.Clamp(x, 1, pw - 2);
        var cy = Math.Clamp(y, 1, ph - 2);
        var cz = Math.Clamp(z, 1, pd - 2);
        var row = (cz * ph + cy) * pw;
        var plane = ph * pw;
        return new Vector3(padded[row + cx + 1] - padded[row + cx - 1],
                           padded[row + pw + cx] - padded[row - pw + cx],
                           padded[row + plane + cx] - padded[row - plane + cx]);
    }

    /** Merges the band parts in band order: shared edge vertices deduplicate into one, later bands reference the merged ids. */
    private static MeshGeometry MergeParts(BandPart?[] parts, int bandCount)
    {
        var vertexCount = 0;
        var cornerCount = 0;
        for (var band = 0; band < bandCount; band++)
        {
            var part = parts[band];
            if (part == null)
                continue;

            vertexCount += part.Keys.Count;
            cornerCount += part.Corners.Count;
        }

        if (vertexCount > MaxVertices)
            throw new InvalidOperationException(
                $"Extracted surface exceeds {MaxVertices} vertices; raise the isovalue or use a smaller volume.");

        var positions = new List<Vector3>(vertexCount);
        var normals = new List<Vector3>(vertexCount);
        var cornerIndices = new int[cornerCount];
        var edgeToVertex = new Dictionary<long, int>(vertexCount);
        var cornerWrite = 0;
        var localToGlobal = new List<int>();
        for (var band = 0; band < bandCount; band++)
        {
            var part = parts[band];
            if (part == null)
                continue;

            localToGlobal.Clear();
            for (var local = 0; local < part.Keys.Count; local++)
            {
                if (!edgeToVertex.TryGetValue(part.Keys[local], out var global))
                {
                    global = positions.Count;
                    positions.Add(part.Positions[local]);
                    normals.Add(part.Normals[local]);
                    edgeToVertex.Add(part.Keys[local], global);
                }

                localToGlobal.Add(global);
            }

            foreach (var corner in part.Corners)
                cornerIndices[cornerWrite++] = localToGlobal[corner];
        }

        var geometry = new MeshGeometry
                           {
                               Positions = positions.ToArray(),
                               FaceCornerOffsets = BuildFaceOffsets(cornerIndices.Length / 3),
                               CornerPointIndices = cornerIndices,
                           };
        var normalAttribute = geometry.Attributes.GetOrCreate<Vector3>(GeometryAttributeNames.Normal, AttributeDomain.Corner, geometry.CornerCount);
        for (var corner = 0; corner < cornerIndices.Length; corner++)
            normalAttribute.Values[corner] = normals[cornerIndices[corner]];
        return geometry;
    }

    private static int[] BuildFaceOffsets(int triangleCount)
    {
        var offsets = new int[triangleCount + 1];
        for (var i = 0; i <= triangleCount; i++)
            offsets[i] = i * 3;

        return offsets;
    }

    private static (int X, int Y, int Z) CornerOffset(int corner) => corner switch
    {
        1 => (1, 0, 0),
        2 => (1, 1, 0),
        3 => (0, 1, 0),
        4 => (0, 0, 1),
        5 => (1, 0, 1),
        6 => (1, 1, 1),
        7 => (0, 1, 1),
        _ => (0, 0, 0),
    };

    private static (int A, int B) EdgeCorners(int edge) => edge switch
    {
        0 => (0, 1),
        1 => (1, 2),
        2 => (2, 3),
        3 => (3, 0),
        4 => (4, 5),
        5 => (5, 6),
        6 => (6, 7),
        7 => (7, 4),
        8 => (0, 4),
        9 => (1, 5),
        10 => (2, 6),
        _ => (3, 7),
    };
}

