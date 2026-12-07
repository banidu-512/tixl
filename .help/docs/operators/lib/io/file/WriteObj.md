# WriteObj

*in [Lib.io.file](README.md)*

Exports the connected mesh as a Wavefront .obj file.

Per vertex it writes the position, the normal and the first UV set. Vertex colors are written if they exist. Faces are exported as triangles.

Vertices are welded by identical position within each geometry part and the parts are written as separate `o`/`g` objects (part_000, part_001, ...), so Blender imports the chunks of a [VoronoiFracture] as separate objects instead of one cloud of loose triangles. Per-corner normals and UVs are kept, so hard edges and UV seams still shade correctly. Meshes without part information are written as before.

Limitations: OBJ can only store one UV set, so a second UV set (TexCoord2) is dropped and no materials or textures are written.

The file is written when Trigger Write is triggered. An existing file is overwritten without warning.

See also: [LoadObj], [LoadObjGeometry], [WriteToFile], [LoadObjAsPoints]

## Input Parameters
| Name (Relevancy & Type) | Description |
|---|---|
| **MeshBuffer** (MeshBuffers) | The mesh to export; its vertex positions, normals, UVs and optional vertex colors are written. If the mesh carries the parts of its source geometry, they become separate objects and their vertices are welded. |
| **Folder** (String) | Target folder as a project asset address (e.g. Username.MyProject:geometry) or an absolute path. Missing folders are created. |
| **FileName** (String) | Name of the file to write; the .obj extension is enforced and any other extension is replaced (mesh.ply becomes mesh.obj). Invalid characters are replaced with underscores. |
| **TriggerWrite** (Boolean) | Writes the file, if it already exists it'll be overwritten, no warning. |

## Outputs
| Name | Type |
|---|---|
| **Data** | T3.Core.DataTypes.MeshBuffers |
| **Result** | System.String |
| **OutFilepath** | System.String |

