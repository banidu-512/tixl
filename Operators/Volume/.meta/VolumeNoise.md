# VolumeNoise Operator

## Overview
Adds procedural fractal noise to a volume.

Perlin, Simplex or Worley noise with fractal combination. Add and Multiply modulate the values, Displace pushes level-set surfaces along the noise for organic shapes, and Replace writes the noise itself.

AKA: turbulence, displacement, perlin, simplex, worley, fbm

Tips
- Animate Offset to make the noise flow.
- Displace scales the amplitude by the voxel size, so an Amplitude of 2 moves the surface up to about two voxels.

## Inputs
- **VdbVolume Volume** - The volume to modulate. In Replace mode only its topology is used.
- **int Seed** - Seed of the noise generator.
- **int NoiseType** - Perlin, Simplex or Worley.
- **int Fractal** - How octaves are combined: None, Fbm, Ridged or Billow.
- **int Octaves** - Number of noise layers (1 to 8). More octaves add fine detail and cost time.
- **float Frequency** - How quickly the noise varies across space. Higher values give finer features.
- **float Amplitude** - Strength of the noise. For Displace it is measured in voxels.
- **Vector3 Offset** - Shifts the noise lookup position in noise space. Animate it to flow the pattern.
- **int Mode** - Add, Multiply, Displace (level sets) or Replace.

## Outputs
- **VdbVolume Result**
