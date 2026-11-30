# VolumeToPoints Operator

## Overview
Converts volume voxels into a point list.

Either the active voxels above a threshold (highest values first), or a uniform random subset of them. The same points are also uploaded to a GPU buffer for point renderers.

AKA: voxels to points, scatter, sample volume

Tips
- Use Scatter mode for a stable, evenly spread cloud and ActiveVoxels mode to keep the densest voxels.
- Level sets have negative values inside; lower Isovalue to include them.

## Inputs
- **VdbVolume Volume** - The volume to read. Only active voxels are considered.
- **int Mode** - ActiveVoxels keeps the highest-valued voxels when there are more than MaxPoints. Scatter keeps a uniform random subset.
- **float Isovalue** - Only voxels with a value above this threshold become points.
- **int MaxPoints** - Upper limit of the point count (up to 2,000,000).
- **int Seed** - Random seed for Scatter mode. The same seed gives the same points.

## Outputs
- **StructuredList Points**
- **BufferWithViews GPoints**
