# SaveVdb Operator

## Overview
Writes the volume's grids to an OpenVDB file.

The file is readable by Houdini, Blender, Maya and TiXL. It is written once whenever Save switches from off to on. The write runs on a background thread, so large volumes do not stall the renderer.

AKA: export vdb, write openvdb

Tips
- Toggle Save from a button or trigger operator. The output pulses true for one evaluation after a successful write.

## Inputs
- **VdbVolume Volume** - The volume to write. All grids of the volume are saved.
- **string PathSaved** - Target file path. Missing folders are created.
- **bool Save** - Writes the file on the rising edge.
- **bool ZipCompression** - Compress the voxel data with zip. Smaller files, slightly slower writing.

## Outputs
- **bool Saved**
