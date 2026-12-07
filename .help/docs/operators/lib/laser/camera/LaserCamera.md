# LaserCamera

*in [Lib.laser.camera](README.md)*

Geometry-to-laser converter and a standard camera in one: it aims with its own lens (Position/Target or Use Rotation angles, FieldOfView — camera dropdown, mouse control, gizmo) or borrows the lens of a camera wired into CameraReference, and every point/line/mesh drawn inside the Scene connected to it is captured and encoded into a laser frame — dots, line segments and mesh wireframes merged, with Group/transform scopes applied.

The Command output renders NOTHING — the only thing it carries is the gizmo. Laser data leaves exclusively through LaserPoints: route it via OutputRef to a laser output of the active output setup, whose driver streams it to the bound device. Each camera keeps its own viewpoint, so multiple cameras stay separate, and the scene is captured once per laser pump on the pump's budget — never per rendered frame.

All positions are projected into ILDA 16-bit (depth/|NDC| culling), colors from the source geometry, 16-bit.

Mesh wireframes draw as faces: coplanar triangle seams (a quad's diagonal) are always dropped, and by default so is the mesh's hidden side. The cull mode and the crease are set on the routed laser output (Output Setup - Content): Crease decides which folds count as one flat surface, while the mesh's visible outline always survives it, so on a curved mesh a high value sketches the sharp folds plus the outline. When the scene needs more points than the frame budget, the op's status line reports the drop.

Optimization, safety and content settings are managed on the laser output in the Output Setup - the dot dwell, edge density, crease, culling, depth lift and occlusion that shape this camera's points travel with the output, not with the op. The app bar's LASER button is the master enable.

Like SendToOutput it lists as content in the Output Setup, where Update freezes the camera on its last frame.

Raster content the vertex capture cannot see (raymarched fields, volumes, video textures) can be handled by the optional vectorize stage, a content setting of the routed laser output: an offscreen render of the scene with the same lens is read back and run through the [ImageToLaserPoints] pipeline, and its shapes merge into the same frame under the transport budget - each shape is emitted whole, vectorized content yields to captured content. Costs one more scene evaluation per pump while enabled, one pump behind the render like the depth lift.

## Input Parameters
| Name (Relevancy & Type) | Description |
|---|---|
| **Scene** (Command) | Subtree to evaluate and capture. Wire the scene here; every point/line/mesh drawn inside is merged into the laser frame, transformed by the Group/transform scopes active at draw time. The Command output renders nothing — route the frame with OutputRef instead. Capture cost: one CPU readback per unique buffer per frame. |
| **OutputRef** (Guid) | Routes this op's laser frame to a laser output of the active output setup (the output's driver streams it to the bound device). The projection is always this op's own aim - Position/Target or Use Rotation angles, FieldOfView. New cameras attach themselves to a free laser output automatically. |
| **Update** (Boolean) | When off, the camera holds its last laser frame and stops evaluating its scene. Also switchable from the content card in the Output Setup. |
| **CameraReference** (Object) | Reference output of another camera, e.g. [Camera], [OrbitCamera] or a rig's master [LaserCamera]. Connected: that camera's view and lens drive the projection, and this op's own Position/Target/Rotation/FieldOfView are ignored (its gizmo handles disappear). Empty: the op aims itself. |
| **Position** (Vector3) | X (-left / +right), Y (-down / +up), Z (-forward / +backwards) view position of the camera. Draggable from the output window when this op is selected, and through the gizmo. |
| **Target** (Vector3) | The point the camera looks at. Draggable from the output window when this op is selected, and through the gizmo's target handle. Ignored while Use Rotation is on. |
| **Up** (Vector3) | Camera up vector. |
| **FieldOfView** (Single) | Field of view of the camera in degrees. Same lens for the screen render and the laser projection. |
| **Roll** (Single) | Rotates the camera right/left. |
| **AspectRatio** (Single) | Aspect ratio of the projection. -1 = square scanner field (the laser frame is square). Set explicitly only for anamorphic framing - any other value squeezes the picture to match. |
| **ClipPlanes** (Vector2) | Near/far clip planes of the projection matrix. |
| **UseRotation** (Boolean) | Aim by rotation angles instead of a target point: the camera looks along Pitch°/Yaw°/Roll° around the Position and the Target vector is ignored. |
| **Rotation** (Vector3) | The aim angles in degrees, used when Use Rotation is on (same order as the transform ops): X = Pitch°, Y = Yaw°, Z = Roll°. The gizmo's target drag converts back into these angles. |
| **BeamGizmo** (Boolean) | Editor gizmo only: draws the glowing laser beam and corner fan on this camera's view gizmo. When off, the gizmo falls back to plain aim lines - useful when the glow of a big rig is too busy. |
| **PrintToLog** (Boolean) | Logs per-source counts (captured sources / dots / segments / wireframe edges) on every update. |

## Outputs
| Name | Type |
|---|---|
| **Output** | T3.Core.DataTypes.Command |
| **LaserPoints** | T3.Core.DataTypes.StructuredList |
| **Reference** | System.Object |

