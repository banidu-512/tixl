# TriangulateGeometry

*in [Lib.geometry.modify](README.md)*

Converts all N-gon faces of a geometry into triangles, remapping corner attributes and part ranges.

By default each face is triangulated with a constrained Delaunay triangulation, so concave faces keep their shape. Fan mode splits every face from its first corner: cheaper, but it folds over concave faces.

Works on polygons; curve primitives pass through unchanged and come after all parts.

Rendering triangulates implicitly in [GeometryToMesh] - use this op when downstream geometry operations need triangles explicitly.

## Input Parameters
| Name (Relevancy & Type) | Description |
|---|---|
| **Geometry** (Geometry Required) | — |
| **Mode** (Int32) | Delaunay keeps concave faces inside their outline, Fan is cheaper but folds over them. |

## Outputs
| Name | Type |
|---|---|
| **Result** | T3.Core.DataTypes.Geometry |

