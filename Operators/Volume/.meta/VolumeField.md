# VolumeField Operator

## Overview
Samples a baked 3D texture as a distance field for [RaymarchField].

This is how volumes get rendered with TiXL's field pipeline: bake the volume with [VolumeToTexture3D], then map the texture and its bounds one to one into this operator.

AKA: raymarch volume, 3D texture field, volume SDF

Tips
- Outside the bounds the field returns the distance to the bounding box plus the clamped edge value, so rays approach the volume without overshooting. OutsideValue caps that distance.

## Inputs
- **Texture3dWithViews Texture** - The baked volume texture from [VolumeToTexture3D].
- **Vector3 BoundsMin** - World-space corner of the texture with the lowest coordinates. Connect from [VolumeToTexture3D].
- **Vector3 BoundsMax** - World-space corner of the texture with the highest coordinates. Connect from [VolumeToTexture3D].
- **float ValueScale** - Multiplies the sampled value. Use values below 1 if the stored distances overestimate.
- **float ValueOffset** - Added to the sampled value. Negative values grow the surface, positive values shrink it.
- **float OutsideValue** - Upper limit for the distance reported outside the bounds. Keep it large unless you want to clip the field.

## Outputs
- **ShaderGraphNode Result**

## Related
`RaymarchField`, `VolumeToTexture3D`
