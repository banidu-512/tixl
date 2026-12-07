# MeshToLaserPoints

*in [Lib.laser.convert](README.md)*

Converts a mesh into laser points - brings 3D mesh content into the laser pipeline as 2D vector graphics.

Wireframe mode emits each unique triangle edge as an isolated lit run (blanked approach point, then straight-line samples at MaxEdgeStep), so each edge becomes its own shape. Vertices mode emits each vertex as an isolated dwell dot (blanked jump + dwell run, like LaserCamera in Points mode) so the mesh silhouette appears as a point cloud. Positions are projected through a Camera into ILDA 16-bit space; color comes from the vertex ColorRgb multiplied by Brightness.

Consume the LaserPoints output through [LaserPointsToBuffer]: into a [LaserCamera]'s PointBuffer input to project it to a laser output, or into a point draw op for on-screen preview. Optimization and safety run in the output setup, not in this operator.

## Input Parameters
| Name (Relevancy & Type) | Description |
|---|---|
| **Mesh** (MeshBuffers) | Mesh to convert (e.g. TorusMesh, SphereMesh, or any MeshBuffers source). Model-space positions; rotate/scale the mesh itself before this operator if needed. |
| **Camera** (Object) | Camera used to project the mesh into laser space. Use the same camera that renders the scene so the laser matches the audience view. |
| **Mode** (Int32) | Wireframe: scan the triangle edges as connected lines (each edge blanked-separated, deduplicated). Vertices: scan each vertex as an isolated dwell dot - the mesh appears as a point cloud, never with lit connecting lines. |
| **MaxEdgeStep** (Single) | Wireframe only: distance in 16-bit laser units between lit samples along an edge. Smaller = smoother/brighter lines but more points (default 4000 ≈ safety jump limit). |
| **DotDwellPoints** (Int32) | Vertices mode only: lit repeats per dot (1..64). More repeats = brighter, more stable dots at the cost of frame budget; stays under the output setup's static-dwell safety limiter. |
| **Brightness** (Single) | Global output brightness multiplier (0..1) applied on top of the vertex colors. |
| **UpdateContinuously** (Boolean) | When on, re-reads the mesh every frame (needed for animated/deforming meshes). When off, updates only on TriggerUpdate or when settings change - cheaper for static meshes. |
| **TriggerUpdate** (Boolean) | Pulse to re-read the mesh from the GPU once on the next frame (ignored when UpdateContinuously is on). Resets to false automatically. |

## Outputs
| Name | Type |
|---|---|
| **LaserPoints** | T3.Core.DataTypes.StructuredList |
| **PointCount** | System.Int32 |

