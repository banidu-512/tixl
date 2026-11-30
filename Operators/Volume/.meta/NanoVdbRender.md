# NanoVdbRender Operator

## Overview
Renders NanoVDB liquid, smoke and fire inside a glass box.

The shader traverses the NanoVDB tree uploaded by [VolumeToNanoVdb] directly on the GPU. The liquid grid is shaded as a reflective surface; the smoke and fire grids use the depth below their zero level as density and temperature, broken up by procedural noise. Place the op inside a camera such as [OrbitCamera] and render it into a texture.

AKA: NanoVDB raymarch, volume render, fluid box

Tips
- Connect all three grid inputs; use LiquidAmount, SmokeDensity and FireIntensity at 0 to hide one of them.
- Grids are rebuilt on the CPU, so keep voxel sizes moderate for animated volumes.

## Inputs
- **ShaderResourceView Liquid** - NanoVDB level set of the liquid. Connect the ShaderResourceView output of [VolumeToNanoVdb]. All three grid inputs must be connected so the shader registers stay in order; use the amount inputs to switch one off.
- **ShaderResourceView Smoke** - NanoVDB level set whose inside is rendered as smoke density.
- **ShaderResourceView Fire** - NanoVDB level set whose inside is rendered as hot, emissive fire.
- **System.Numerics.Vector3 BoxMin** - Lower corner of the glass box in world space. Rays are clipped to the box.
- **System.Numerics.Vector3 BoxMax** - Upper corner of the glass box in world space.
- **float Time** - Drives the scrolling of the procedural smoke and flame detail.
- **float StepCount** - Raymarch steps across the box. Higher is smoother and slower.
- **System.Numerics.Vector3 LightDirection** - Direction towards the light.
- **float LiquidAmount** - Opacity of the liquid surface. 0 hides the liquid.
- **System.Numerics.Vector4 LiquidColor** - Body color of the liquid.
- **System.Numerics.Vector4 SmokeColor** - Albedo of the smoke. Alpha is unused.
- **float SmokeDensity** - Opacity scale of the smoke. 0 hides the smoke.
- **float FireIntensity** - Brightness of the flames. 0 hides the fire.
- **float SmokeSoftness** - Depth below the surface in world units over which the smoke fades from transparent to full density.
- **float FireSoftness** - Depth below the surface in world units over which the flame goes from cool to hottest.
- **float NoiseAmount** - How strongly procedural noise breaks up smoke and flames.
- **System.Numerics.Vector4 EdgeColor** - Color and opacity of the glass box edges.

## Outputs
- **Command DrawCommand**

## Related
`OrbitCamera`, `VolumeToNanoVdb`
