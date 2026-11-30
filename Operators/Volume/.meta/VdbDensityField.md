# VdbDensityField Operator

## Overview
Exposes a NanoVDB fog volume as a field with the usual negative-inside convention.

The output is IsoValue minus the sampled density, so dense smoke reads as "inside" to operators that expect a signed distance. Point Grid at the Buffer output of [LoadNanoVdb] or [VolumeToNanoVdb], and map BoundsMin/BoundsMax from the same operator's world bounds.

Use it where a level set makes no sense but the density still has to drive something: [FieldVolumeForce] to drag particles into smoke, [SampleFieldPoints] to write density onto points, or [SDFToColor] for shaded cross-sections.

AKA: vdb density, smoke field, fog field

Tips
- Set IsoValue to the density that should count as the surface; 0.5 suits normalized smoke.
- Raise ValueScale when the grid stores density in a small range.
- The result is not a true distance, so avoid marching it with fine steps in RaymarchField; use NanoVdbRender for volume shading.

## Inputs
- **BufferWithViews Grid** - NanoVDB buffer to sample, from LoadNanoVdb or VolumeToNanoVdb.
- **Vector3 BoundsMin** - World-space minimum of the grid box. Wire LoadNanoVdb's WorldMin.
- **Vector3 BoundsMax** - World-space maximum of the grid box. Wire LoadNanoVdb's WorldMax.
- **float ValueScale** - Multiplies the sampled density before the iso comparison.
- **float ValueOffset** - Added after scaling, to shift the density range.
- **float IsoValue** - Density treated as the surface; higher values shrink the inside region.
- **float OutsideValue** - Value reported outside the grid box.

## Outputs
- **ShaderGraphNode Result**

## Related
`FieldVolumeForce`, `LoadNanoVdb`, `SDFToColor`, `SampleFieldPoints`, `VolumeToNanoVdb`
