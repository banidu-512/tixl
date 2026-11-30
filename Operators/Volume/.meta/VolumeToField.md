# VolumeToField Operator

## Overview
Wraps a volume in a CPU scalar field that samples it trilinearly in world space.

The field plugs into everything that consumes scalar fields, such as [DisplaceGeometry], [ScatterPointsInVolume] density or field SDF combinations.

AKA: volume as field, sample volume

Tips
- Outside the active bounds the field returns OutsideValue, so use a large positive value for signed distance fields.

The Vectors output is the volume's vector grid, such as a cached velocity, or the gradient of its float grid when there is none. Connect it to the Field input of [RigidForce] to steer rigid bodies with a volume. Scale multiplies it; outside the volume it is zero.

## Inputs
- **VdbVolume Volume** - The volume to sample. Only the first float grid is used.
- **float Scale** - Multiplies the sampled value.
- **float Offset** - Added to the sampled value after scaling.
- **float OutsideValue** - Value returned for positions outside the bounding box of the active voxels.

## Outputs
- **ScalarField Field**
- **VectorField Vectors**

## Related
`DisplaceGeometry`, `RigidForce`, `ScatterPointsInVolume`
