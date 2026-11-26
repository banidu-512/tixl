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
