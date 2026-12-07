# ImageToLaserPoints

*in [Lib.laser.convert](README.md)*

Vectorizes a texture into ILDA laser points - the graph-side Find Paths / Find Contours stage that turns rendered images into laser shapes. Bright strokes and edges on a black background become lit laser paths, isolated bright pixels become dwell dots.

Find Paths mode thresholds the image and skeletons it (Zhang-Suen thinning): every thin bright stroke becomes ONE lit centerline - the encoding line art wants. A blob wider than Thickness switches to region outlines (marching squares): a thin line becomes the two-sided ribbon of its edges, matching the Thickness reduction vectorizer guides describe. Find Contours mode runs a Canny edge detector (Gaussian blur, Sobel gradients, non-max suppression, hysteresis) and traces the edges as thin paths - outlines of everything with enough contrast, independent of fill.

The texture is read back through a staged ring buffer, so the vectorization runs one or two frames behind the rendered image - laser output tolerates this. Downscale uses max-pooling, so a thin bright line survives. Shapes are emitted as blanked approach point + evenly spaced lit samples (the encoding the output pipeline splits into shapes), so the output setup's optimizer (reorder, blanking, corner dwell) and safety stage run on the result unchanged.

Like [LaserCamera] it is laser content: it lists as CONTENT in the Output Setup and routes through its OutputRef; the LaserPoints output feeds [LaserPointsToBuffer] for in-graph preview. The driver's point budget caps the frame; a frame that hits the cap sets the op's status warning.

## Input Parameters
| Name (Relevancy & Type) | Description |
|---|---|
| **Texture** (Texture2D) | Image to vectorize - bright strokes or edges on a black background. Rendered frames, camera feeds and AI outputs all work; the brighter/cleaner the strokes (compression artifacts hurt), the better the result. |
| **Mode** (Int32) | Find Paths: threshold + skeleton - one lit centerline per thin stroke (or region outlines for blobs wider than Thickness). Find Contours: Canny edges of the image - outlines of everything with enough contrast. |
| **Threshold** (Single) | Brightness a pixel needs to count as content. Compression noise sits above zero - raise until the background drops out. Canny mode: how strong an edge must be (Sobel magnitude scale). |
| **UseColor** (Boolean) | When on, shapes take the source pixel's color; when off, they are white. |
| **BlurSize** (Int32) | Find Contours only: Gaussian blur before the Sobel gradient - None or 3/5/7/9 px kernel. Denoises the image so small parts are not detected; the guide's Blur Size. |
| **Thickness** (Int32) | Find Paths only: expected stroke width. 1 = skeletonize everything into centerlines. Higher = blobs wider than this trace as region outlines instead (a thin line then yields the two sides of its ribbon) - matches the Thickness reduction vectorizer guides describe. |
| **Denoise** (Int32) | Drop shapes shorter than this many working pixels - kills speckle noise from compressed sources. 0 keeps everything. |
| **MaxPaths** (Int32) | Cap on shapes per frame - the guard against pathological content producing a 3-second frame. Excess shapes are dropped and counted in the stats. |
| **PointSpacing** (Single) | A point every N working pixels along a shape - laser point distribution along the stroke (like LaserCamera's MaxEdgeStep). Smaller = smoother/brighter lines, more points. |
| **MaxRes** (Int32) | Working-resolution cap (256/512/1024/2048). Higher = finer detail, more CPU: 256 is real-time-safe on the laser pump budget; 1024+ is for offline-quality vectorization. |
| **Brightness** (Single) | Global color multiplier (0..1) applied to the emitted points. |
| **EndRepeat** (Int32) | Extra lit samples held at each shape's end position, so the scanner settles on the real endpoint instead of rounding it off. A dot's dwell time grows with it too - its point intensity. |
| **InFade** (Single) | Ramps each shape's first samples up from a dim level to full - the scanner is still accelerating when a path starts, which otherwise blooms the start point. 0 = off. |
| **OutFade** (Single) | Ramps the end-repeat samples down, so finishing a shape doesn't leave a bright pause dot of its own. 0 = the repeats hold at full brightness. |
| **PathMinLength** (Single) | Drops shapes shorter than this percentage of the working image's larger dimension - noise specks that would cost a blank jump each. 0 keeps everything. |
| **PathMaxLength** (Single) | Drops shapes longer than this percentage of the working image's larger dimension - runaway background strokes. 0 keeps everything. |
| **Update** (Boolean) | Supplier freeze: when off, the last frame keeps streaming and nothing re-vectorizes - the supplier gate every laser content op carries. |
| **OutputRef** (Guid) | Laser output this op feeds - drop the op on an output card in the Output Setup to set it. The driver pulls the frame at pump rate and runs the output's optimizer + safety pipeline. |

## Outputs
| Name | Type |
|---|---|
| **LaserPoints** | T3.Core.DataTypes.StructuredList |
| **PointCount** | System.Int32 |

