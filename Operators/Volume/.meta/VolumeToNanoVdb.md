# VolumeToNanoVdb Operator

## Overview
Flattens the volume into a NanoVDB buffer and uploads it to the GPU.

NanoVDB is the linear grid layout used by CUDA and GPU renderers. The buffer is uploaded as a structured uint buffer for custom HLSL traversal; the tree offsets are given relative to the start of the buffer.

AKA: GPU grid, linear grid, nvdb

Tips
- Use [SaveNanoVdb] to write the same layout to a file.

## Inputs
- **VdbVolume Volume** - The volume to convert. Only the first float grid is used.

## Outputs
- **BufferWithViews Buffer**
- **ShaderResourceView ShaderResourceView**
- **Vector4 TreeOffsets**
- **float VoxelCount**
- **float VoxelSize**
- **Vector3 WorldMin**
- **Vector3 WorldMax**

## Related
`SaveNanoVdb`
