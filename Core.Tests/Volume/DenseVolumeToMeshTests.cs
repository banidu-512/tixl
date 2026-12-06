#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using T3.Core.DataTypes;
using T3.Core.DataTypes.Volume;
using Xunit;

namespace Core.Tests.Volume;

/** Dense marching cubes: watertightness, sizing, determinism and border handling. */
public class DenseVolumeToMeshTests
{
    /** Fills a dense grid with the analytic sphere SDF in world units (negative inside). */
    private static float[] SphereSdf(int dim, float radius, out float voxelSize)
    {
        voxelSize = (2f * (radius + 4f)) / dim;
        var values = new float[dim * dim * dim];
        for (var z = 0; z < dim; z++)
        {
            for (var y = 0; y < dim; y++)
            {
                for (var x = 0; x < dim; x++)
                {
                    var p = new Vector3(x - dim / 2f, y - dim / 2f, z - dim / 2f);
                    values[(z * dim + y) * dim + x] = Vector3.Distance(p, Vector3.Zero) - radius;
                }
            }
        }

        return values;
    }

    /** Counts triangle-edge usages; a watertight closed surface uses every edge exactly twice. */
    private static Dictionary<(int, int), int> CountEdges(MeshGeometry mesh)
    {
        var edgeCounts = new Dictionary<(int, int), int>();
        for (var f = 0; f < mesh.FaceCount; f++)
        {
            for (var c = 0; c < 3; c++)
            {
                var a = mesh.CornerPointIndices[mesh.FaceCornerOffsets[f] + c];
                var b = mesh.CornerPointIndices[mesh.FaceCornerOffsets[f] + (c + 1) % 3];
                var key = (Math.Min(a, b), Math.Max(a, b));
                edgeCounts[key] = edgeCounts.GetValueOrDefault(key) + 1;
            }
        }

        return edgeCounts;
    }

    [Fact]
    public void SphereMeshIsWatertightAndSized()
    {
        const int dim = 48;
        var values = SphereSdf(dim, 12f, out var voxelSize);
        var mesh = DenseVolumeToMesh.Extract(values, dim, dim, dim, 0f);

        Assert.True(mesh.FaceCount > 100, $"expected a real surface, got {mesh.FaceCount} faces");
        foreach (var (edge, count) in CountEdges(mesh))
        {
            Assert.True(count == 2, $"edge {edge} used {count} times - mesh is not watertight");
        }

        // Vertices sit near the sphere surface: the interpolation lands within a voxel of the exact sphere.
        var center = new Vector3(dim / 2f);
        foreach (var position in mesh.Positions)
        {
            var distance = Vector3.Distance(position, center);
            Assert.True(MathF.Abs(distance - 12f) < 1.5f * voxelSize + 0.1f,
                        $"vertex {position} is {distance:0.###} from the center, expected ~12");
        }
    }

    [Fact]
    public void SurfacesTouchingTheBorderAreCapped()
    {
        // A vertical half-space (everything below the middle plane is inside) must produce a closed solid:
        // the four grid borders cap it, so the mesh stays watertight and the cap sits at the border.
        const int dim = 16;
        var values = new float[dim * dim * dim];
        for (var z = 0; z < dim; z++)
        {
            for (var y = 0; y < dim; y++)
            {
                for (var x = 0; x < dim; x++)
                {
                    values[(z * dim + y) * dim + x] = y - dim / 2f;
                }
            }
        }

        var mesh = DenseVolumeToMesh.Extract(values, dim, dim, dim, 0f, background: 1f);
        Assert.True(mesh.FaceCount > 10, $"expected a capped solid, got {mesh.FaceCount} faces");
        foreach (var (edge, count) in CountEdges(mesh))
        {
            Assert.True(count == 2, $"edge {edge} used {count} times - capped mesh is not watertight");
        }

        // No vertex may stick out past the grid bounds.
        foreach (var position in mesh.Positions)
        {
            Assert.InRange(position.X, -1f, dim);
            Assert.InRange(position.Y, -1f, dim);
            Assert.InRange(position.Z, -1f, dim);
        }
    }

    [Fact]
    public void ExtractionIsDeterministic()
    {
        const int dim = 32;
        var values = SphereSdf(dim, 8f, out _);
        var a = DenseVolumeToMesh.Extract(values, dim, dim, dim, 0f);
        var b = DenseVolumeToMesh.Extract(values, dim, dim, dim, 0f);

        Assert.Equal(a.FaceCount, b.FaceCount);
        Assert.Equal(a.Positions, b.Positions);
        Assert.Equal(a.CornerPointIndices, b.CornerPointIndices);
    }

    [Fact]
    public void UniformFieldProducesNoSurface()
    {
        const int dim = 8;
        var empty = new float[dim * dim * dim];
        Array.Fill(empty, 1f);
        var mesh = DenseVolumeToMesh.Extract(empty, dim, dim, dim);
        Assert.Equal(0, mesh.FaceCount);
        Assert.Equal(0, mesh.Positions.Length);

        // Fully inside volumes produce the grid's boundary wall: still a closed surface.
        Array.Fill(empty, -1f);
        mesh = DenseVolumeToMesh.Extract(empty, dim, dim, dim);
        Assert.True(mesh.FaceCount > 0);
        foreach (var (edge, count) in CountEdges(mesh))
        {
            Assert.True(count == 2, $"edge {edge} used {count} times - boundary wall is not watertight");
        }
    }

    [Fact]
    public void NonFiniteSamplesDoNotCreateSurfaces()
    {
        // NaN compares false against every isovalue, so a NaN block behaves like background and
        // must neither crash the extraction nor create geometry of its own.
        const int dim = 16;
        var values = SphereSdf(dim, 4f, out _);
        for (var z = 6; z < 10; z++)
        {
            for (var y = 6; y < 10; y++)
            {
                for (var x = 6; x < 10; x++)
                {
                    values[(z * dim + y) * dim + x] = float.NaN;
                }
            }
        }

        var mesh = DenseVolumeToMesh.Extract(values, dim, dim, dim, 0f);
        Assert.True(mesh.FaceCount > 0);
        foreach (var position in mesh.Positions)
        {
            Assert.True(float.IsFinite(position.X + position.Y + position.Z), $"vertex {position} is not finite");
        }
    }

    [Fact]
    public void IsovalueMovesTheSurface()
    {
        // The same field extracted at a positive isovalue yields the larger zero set of (field - isovalue):
        // the sphere inflates by roughly isovalue voxels.
        const int dim = 48;
        var values = SphereSdf(dim, 10f, out var voxelSize);
        var atZero = DenseVolumeToMesh.Extract(values, dim, dim, dim, 0f);
        var atOne = DenseVolumeToMesh.Extract(values, dim, dim, dim, 1f);

        Assert.True(atOne.FaceCount > atZero.FaceCount);
        var maxRadiusAt = (MeshGeometry mesh) =>
        {
            var center = new Vector3(dim / 2f);
            var max = 0f;
            foreach (var position in mesh.Positions)
                max = MathF.Max(max, Vector3.Distance(position, center));

            return max;
        };
        // The field is in voxel units, so isovalue 1 inflates the surface by about one voxel.
        Assert.True(maxRadiusAt(atOne) > maxRadiusAt(atZero) + 0.5f, "positive isovalue should inflate the surface");
    }

    [Fact]
    public void RejectionsAreThrown()
    {
        const int dim = 8;
        var values = new float[dim * dim * dim];
        Assert.Throws<ArgumentException>(() => DenseVolumeToMesh.Extract(values, 0, dim, dim));
        Assert.Throws<ArgumentException>(() => DenseVolumeToMesh.Extract(values, dim, dim, dim * 2));
    }
}
