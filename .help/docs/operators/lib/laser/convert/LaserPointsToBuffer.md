# LaserPointsToBuffer

*in [Lib.laser.convert](README.md)*

Converts a laser point list (StructuredList<LaserPoint>) into a GPU structured buffer (BufferWithViews) with T3.Core.DataTypes.Point layout.

LaserPoint X/Y are scaled to world-space positions; R/G/B/I become the Color vector. This is the bridge from laser frames back into the graph: feed the buffer into a [LaserCamera]'s PointBuffer input to project received/generated frames to a laser output, or into a point draw op (DrawPoints, DrawBillboards) to preview laser frames on screen. Use Scale to fit the points into a reasonable world-space range (default = 1/32767 maps ILDA units to roughly [-1,1]).

## Input Parameters
| Name (Relevancy & Type) | Description |
|---|---|
| **LaserPoints** (StructuredList) | Laser point list to convert. Blanked points (I = 0) are preserved as zero-alpha entries. |
| **Scale** (Single) | Multiplier applied to each X/Y coordinate. Default 1/32767 maps ILDA 16-bit signed range to roughly [-1, 1]. Use 1 for raw integer units. |

## Outputs
| Name | Type |
|---|---|
| **Buffer** | T3.Core.DataTypes.BufferWithViews |
| **PointCount** | System.Int32 |

