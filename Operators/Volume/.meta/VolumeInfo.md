# VolumeInfo Operator

## Overview
Reports statistics about a volume.

Active voxel count, memory footprint, value range, average and NaN or Inf corruption. Use it to catch broken volumes early in a graph.

AKA: stats, diagnose, inspect

Tips
- Enable LogToConsole once to see a full line with leaf count and value range in the log.

## Inputs
- **VdbVolume Volume** - The volume to inspect.
- **bool LogToConsole** - Write a summary line to the log whenever the volume changes.

## Outputs
- **float ActiveVoxels**
- **float MemoryMB**
- **bool HasNaN**
- **float Min**
- **float Max**
- **float Average**
