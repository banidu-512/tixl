using System;
using System.Numerics;

namespace T3.Core.DataTypes;

/// <summary>
/// Two-way bridge between the fork's <see cref="MeshGeometry"/> CSR form and the unified <see cref="Geometry"/>
/// type the upstream operators exchanged. The fork's physics, volume and assimp pipelines still compute on
/// MeshGeometry internally; their public operator slots speak Geometry and convert at the boundary.
/// </summary>
public static class MeshGeometryInterop
{
    /// <summary>
    /// Maps MeshGeometry onto the unified Geometry: faces become closed polygons, parts keep their ranges and
    /// identity, attribute objects carry over by reference - valid as long as the source outlives the result,
    /// which holds for the per-frame operator handoffs this is used in.
    /// </summary>
    public static Geometry ToGeometry(MeshGeometry mesh)
    {
        if (mesh == null)
            return null;

        var faceCount = mesh.FaceCount;
        var converted = new Geometry
        {
            Positions = mesh.Positions,
            PrimitiveVertexOffsets = mesh.FaceCornerOffsets,
            VertexPoints = mesh.CornerPointIndices,
            PrimitiveKind = new PrimitiveKinds[faceCount],
            PrimitiveClosed = new bool[faceCount],
            Parts = new PrimitivePart[mesh.Parts.Length],
        };
        for (var faceIndex = 0; faceIndex < faceCount; faceIndex++)
        {
            converted.PrimitiveKind[faceIndex] = PrimitiveKinds.Polygon;
            converted.PrimitiveClosed[faceIndex] = true;
        }

        for (var partIndex = 0; partIndex < mesh.Parts.Length; partIndex++)
        {
            var part = mesh.Parts[partIndex];
            converted.Parts[partIndex] = new PrimitivePart(part.FaceStart, part.FaceCount, part.Pivot, part.Id, part.SeedIndex);
        }

        foreach (var attribute in mesh.Attributes)
            converted.Attributes.Add(attribute);

        return converted;
    }

    /// <summary>
    /// In-place variant of <see cref="ToGeometry"/> for per-frame publishers: refills an existing
    /// <see cref="Geometry"/> so its identity stays stable and downstream mesh compilers and GPU uploads
    /// keep caching instead of rebuilding megabytes every frame. Arrays are reused when lengths match —
    /// the constant per-face arrays are only refilled when the face count changed — and the attribute set
    /// is replaced with the source's attribute objects, carried by reference as in <see cref="ToGeometry"/>.
    /// </summary>
    public static void FillGeometry(MeshGeometry mesh, Geometry target)
    {
        if (mesh == null)
            return;

        var faceCount = mesh.FaceCount;
        target.Positions = mesh.Positions;
        target.PrimitiveVertexOffsets = mesh.FaceCornerOffsets;
        target.VertexPoints = mesh.CornerPointIndices;

        // Mesh faces are always closed polygons; the constant per-face arrays are refilled only on a
        // topology change, so a steady mesh costs nothing per frame.
        if (target.PrimitiveKind.Length != faceCount)
        {
            var kinds = new PrimitiveKinds[faceCount];
            Array.Fill(kinds, PrimitiveKinds.Polygon);
            target.PrimitiveKind = kinds;
        }

        if (target.PrimitiveClosed.Length != faceCount)
        {
            var closed = new bool[faceCount];
            Array.Fill(closed, true);
            target.PrimitiveClosed = closed;
        }

        var parts = mesh.Parts;
        if (target.Parts.Length != parts.Length)
            target.Parts = new PrimitivePart[parts.Length];

        for (var partIndex = 0; partIndex < parts.Length; partIndex++)
        {
            var part = parts[partIndex];
            target.Parts[partIndex] = new PrimitivePart(part.FaceStart, part.FaceCount, part.Pivot, part.Id, part.SeedIndex);
        }

        target.Attributes.Clear();
        foreach (var attribute in mesh.Attributes)
            target.Attributes.Add(attribute);

        target.InvalidateTopologyCaches();
    }

    /// <summary>
    /// The reverse mapping for graphs where upstream operators feed fork pipelines: polygon primitives become faces.
    /// Curve primitives are skipped (the fork's collision and volume pipelines are polygon-based); when no polygon
    /// remains, null is returned so callers can fall back gracefully.
    /// </summary>
    public static MeshGeometry ToMeshGeometry(Geometry geometry)
    {
        if (geometry == null || geometry.PrimitiveCount == 0)
            return null;

        var offsets = geometry.PrimitiveVertexOffsets;
        var kinds = geometry.PrimitiveKind;
        var closed = geometry.PrimitiveClosed;

        var polygonCount = 0;
        for (var primitiveIndex = 0; primitiveIndex < geometry.PrimitiveCount; primitiveIndex++)
        {
            if (kinds[primitiveIndex] == PrimitiveKinds.Polygon)
                polygonCount++;
        }

        if (polygonCount == 0)
            return null;

        var mesh = new MeshGeometry { Positions = geometry.Positions };
        var faceOffsets = new int[polygonCount + 1];
        var cornerPoints = new int[geometry.VertexPoints.Length];
        var faceIndex = 0;
        var cornerIndex = 0;
        faceOffsets[0] = 0;
        for (var primitiveIndex = 0; primitiveIndex < geometry.PrimitiveCount; primitiveIndex++)
        {
            if (kinds[primitiveIndex] != PrimitiveKinds.Polygon)
                continue;

            var start = offsets[primitiveIndex];
            var end = offsets[primitiveIndex + 1];
            for (var vertex = start; vertex < end; vertex++)
            {
                cornerPoints[cornerIndex] = geometry.VertexPoints[vertex];
                cornerIndex++;
            }

            faceIndex++;
            faceOffsets[faceIndex] = cornerIndex;
        }

        mesh.FaceCornerOffsets = faceOffsets;
        mesh.CornerPointIndices = cornerPoints;
        if (geometry.Parts.Length > 0)
        {
            var parts = new GeometryPart[geometry.Parts.Length];
            for (var partIndex = 0; partIndex < geometry.Parts.Length; partIndex++)
            {
                var part = geometry.Parts[partIndex];
                parts[partIndex] = new GeometryPart(part.PrimitiveStart, part.PrimitiveCount, part.Pivot, part.Id, part.SeedIndex);
            }

            mesh.Parts = parts;
        }

        foreach (var attribute in geometry.Attributes)
            mesh.Attributes.Add(attribute);

        return mesh;
    }
}
