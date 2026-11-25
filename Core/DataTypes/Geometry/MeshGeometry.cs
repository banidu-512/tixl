#nullable enable
using System;
using System.Collections.Generic;

namespace T3.Core.DataTypes;

/// <summary>
/// CPU-side procedural mesh: N-gon faces over shared points, with typed attributes
/// per domain and an optional part table. This is the flexible authoring format -
/// triangulation and packing into <see cref="MeshBuffers"/> happen late, in the
/// compile step ([GeometryToMesh]).
///
/// Topology is CSR-style: face f uses corners FaceCornerOffsets[f] .. FaceCornerOffsets[f+1],
/// and each corner indexes a point via CornerPointIndices. Arrays are authoritative
/// (Length == element count). Instances flow through the graph by reference like
/// MeshBuffers: ops must not mutate their inputs - they build into their own reused
/// output instance and reallocate only when sizes change.
/// </summary>
public sealed class MeshGeometry
{
    /// <summary>Point positions; the Point domain's element count.</summary>
    public Vector3[] Positions = [];

    /// <summary>Per face: start offset into CornerPointIndices. Length FaceCount + 1 (last entry = corner count).</summary>
    public int[] FaceCornerOffsets = [0];

    /// <summary>Per corner: the point it references. The Corner domain's element count.</summary>
    public int[] CornerPointIndices = [];

    /// <summary>
    /// Contiguous face ranges forming semantic pieces (glyphs, fracture cells, ...).
    /// Empty means one implicit part covering all faces. Parts map 1:1 to chunks at compile time.
    /// </summary>
    public GeometryPart[] Parts = [];

    public GeometryAttributes Attributes { get; } = new();

    public int PointCount => Positions.Length;
    public int FaceCount => FaceCornerOffsets.Length - 1;
    public int CornerCount => CornerPointIndices.Length;

    public int GetFaceCornerCount(int faceIndex) => FaceCornerOffsets[faceIndex + 1] - FaceCornerOffsets[faceIndex];

    /// <summary>Call after changing faces or corners: bumps <see cref="Version"/> so consumers re-derive their caches.</summary>
    public void InvalidateTopologyCaches()
    {
        Version++;
    }

    /// <summary>
    /// Bumped on every <see cref="InvalidateTopologyCaches"/>. Instances are reused
    /// across rebuilds, so reference identity can't signal change - consumers that
    /// cache derived data (e.g. async computations) compare this counter instead.
    /// </summary>
    public int Version { get; private set; }

    /// <summary>Triangle count after fan-triangulating all N-gons (what the compile step will emit).</summary>
    public int GetTriangleCount()
    {
        var count = 0;
        for (var faceIndex = 0; faceIndex < FaceCount; faceIndex++)
        {
            var corners = GetFaceCornerCount(faceIndex);
            if (corners >= 3)
                count += corners - 2;
        }

        return count;
    }
}

/// <summary>A semantic piece of a <see cref="MeshGeometry"/>: a contiguous face range with placement metadata.</summary>
/// <param name="SeedIndex">Index of the generating element (e.g. the fracture seed point) - lets consumers map parts back to their source.</param>
public readonly record struct GeometryPart(int FaceStart, int FaceCount, Vector3 Pivot, int Id, int SeedIndex);
