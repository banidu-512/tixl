# LoadVdb Operator

## Overview
Loads grids from an OpenVDB file, or one frame of a numbered sequence such as an EmberGen or Houdini cache.

Reads uncompressed, zip and blosc-compressed data as written by Houdini, Blender or TiXL. Float grids become the primary data of the volume; vector grids such as velocity or color ride along in the same set. The file is reloaded when it changes and the operator is evaluated. Parsing runs on a background thread, so a large file does not stall the renderer; the output appears once the read has finished.

AKA: import vdb, read openvdb, vdb sequence, embergen

Tips
- Leave GridName empty to load every supported grid.
- While a file is being read the previous value is kept; the output turns null only if the file is missing or invalid.
- To play a sequence, put #### or %d where the frame number goes in Path and drive Frame from time; frames that load slower than the playback are skipped, not queued.
- Scale, ZUp and Translation place a file in the scene when it is read, so every operator downstream works in scene units.

## Inputs
- **string Path** - File path of the .vdb file. For a sequence, mark the frame number with #### or %d, as in fire_####.vdb or fire_%d.vdb.
- **string GridName** - Load only the grid with this name. Empty loads all supported grids.
- **int Frame** - Frame of a sequence: replaces the #### or %d in Path. Ignored for a single file.
- **float Scale** - Scales the grids on load, for files in centimetres or in voxel units. Level-set distances scale along. (default: `1f`)
- **bool ZUp** - The file is Z-up, as caches from Blender and EmberGen are: stand it upright in TiXL's Y-up space.
- **Vector3 Translation** - Moves the grids after scaling and turning them.

## Outputs
- **VdbVolume Volume**
