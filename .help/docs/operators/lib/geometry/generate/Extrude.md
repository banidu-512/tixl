# Extrude

*in [Lib.geometry.generate](README.md)*

Extrudes the closed curves of a Geometry straight along -Z into a solid, keeping the caps as N-gons and the walls as quads.

Unlike [ExtrudeCurves] it does not fill, resolve overlaps, bevel or triangulate: every contour becomes one cap polygon, so a shape can be modelled further without its outline being split into triangles. Nested contours become holes by splicing each one into its outline at the closest pair of points, like a keyhole: the part keeps one cap N-gon, the hole is cut correctly, and the two bridge edges carry the IsBridge edge attribute and get no walls. Contours are oriented by nesting (outlines counter-clockwise, holes clockwise); overlapping contours are not resolved, so use [MergeCurves] first. Only closed curves are extruded; open curves and polygons are ignored. Depth 0 keeps the flat caps only. With Segments > 1 the side walls are split along Z into several rings; GainAndBias shifts where those rings sit, using the same curve as [LinePoints]. Caps stay N-gons even with segments, so they can still be beveled or inset; on a shape with holes the keyhole slit of the cap is exposed by the extra rings.

AKA: extrude shape, extrude outlines, solid from curves

## Input Parameters
| Name (Relevancy & Type) | Description |
|---|---|
| **Curves** (Geometry Required) | — |
| **Depth** (Single) | Extrusion depth along -Z. 0 extrudes the flat caps only. |
| **Tolerance** (Single) | Maximum deviation when flattening curves into straight segments. Smaller values give smoother outlines and more walls. |
| **Segments** (Int32) | Number of wall segments along the extrusion. 1 keeps one quad per side; higher values add rings for deformation or smoother profiles. |
| **GainAndBias** (Vector2) | Distributes the wall segments along Depth like [LinePoints] distributes its points: 0.5/0.5 is even, lower gain clusters segments towards one end and bias shifts the cluster. |
| **Front** (Boolean) | Generates the front cap at the input curves' positions. |
| **Back** (Boolean) | Generates the back cap, Depth below the front. |
| **Sides** (Boolean) | Generates the quad walls between the caps. Only used with Depth > 0. |

## Outputs
| Name | Type |
|---|---|
| **Result** | T3.Core.DataTypes.Geometry |

