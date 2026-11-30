# VolumeFilter Operator

## Overview
Smoothing and value filters on the active voxels.

Gaussian and Box smooth noisy data, Median removes outliers, and Offset shifts all values. Inactive voxels keep their values, so the sign of a solid's interior is preserved.

AKA: blur, smooth, denoise, median

Tips
- Smooth a point density volume before extracting a liquid surface.
- Radius is rounded to whole voxels, so values below half a voxel have no effect.

## Inputs
- **VdbVolume Volume** - The volume to filter.
- **int FilterType** - Gaussian, Box, Median or Offset.
- **float Radius** - Filter radius in world units. It is converted to whole voxels (up to 8; the median uses 1 or 2).
- **int Iterations** - How many times the filter is applied (1 to 10).
- **float Offset** - Value added to every voxel. Used by the Offset filter only.

## Outputs
- **VdbVolume Result**
