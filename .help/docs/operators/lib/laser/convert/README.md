# Lib.laser.convert

## Operators

- [**ImageToLaserPoints**](ImageToLaserPoints.md) — Vectorizes a texture into ILDA laser points - the graph-side Find Paths / Find Contours stage that turns rendered images into laser shapes. Bright strokes and edges on a black background become lit laser paths, isolated bright pixels become dwell dots.
- [**LaserPointsToBuffer**](LaserPointsToBuffer.md) — Converts a laser point list (StructuredList<LaserPoint>) into a GPU structured buffer (BufferWithViews) with T3.Core.DataTypes.Point layout.
- [**MeshToLaserPoints**](MeshToLaserPoints.md) — Converts a mesh into laser points - brings 3D mesh content into the laser pipeline as 2D vector graphics.

---

*Auto-generated from the operator library.*
