# MeshToGeometry

*in [Lib.geometry](README.md)*

Reads a GPU mesh back into a polygon geometry.

Meshes from [LoadGltf], [CubeMesh], [AssimpImport] and the other mesh operators become geometry that the geometry operators and [RigidBody] can use. Every triangle becomes a face and every mesh chunk a part, so a model loaded with several pieces keeps them apart. Normals and texture coordinates are kept per corner.

AKA: mesh readback, mesh to polygons, GPU to CPU mesh, physics collider from mesh

Tips
- The readback briefly stalls the GPU, so it only runs when the incoming mesh changes. Avoid feeding it a mesh that is animated every frame.
- For a physics collider: [LoadGltf] -> MeshToGeometry -> the Geometry input of [RigidBody].

## Input Parameters
| Name (Relevancy & Type) | Description |
|---|---|
| **Mesh** (MeshBuffers Required) | The GPU mesh to read back. |
| **WeldPoints** (Boolean) | Joins vertices at the same position into one point, so faces that a mesh splits for its normals or UVs are connected again. Off keeps one point per mesh vertex. |

## Outputs
| Name | Type |
|---|---|
| **Result** | T3.Core.DataTypes.Geometry |

