# LaserCalibrator

*in [Lib.laser.calibrator](README.md)*

Measures a laser projector's true beam placement with a camera and stores a calibration in the laser device database. While Capture runs, this op is the routed output's content: an ILDA dot-grid row sweep (ambient background, corner anchor, one row per frame, a verify frame) streams to the laser while the camera connected to TextureIn watches the wall. OpenCV finds each dot's centroid, the sweep order assigns it to a grid node, and a RANSAC homography + residual grid becomes the device's calibration - saved under the ModelName when it verifies. Set ModelName to the projector's model (the same name the Output Setup's laser card uses) so the stored calibration binds to that device.

The stored calibration corrects the routed output's frames: galvo bow, lens distortion and a tilted wall fold into a per-point warp applied before the safety pipeline. Delete it with the Remove Calibration action in the Output Setup (or by recalibrating).

AKA: laser calibration, projector calibration, camera-based laser alignment, homography fit

Tips
- Fix the camera before you start: exposure, gain, white balance and focus to manual - auto settings shift blob positions between frames and bend the fit.
- The camera must see the whole pattern with every row's dots isolated. Watch the Detected output: a row shows its dot count only when Threshold and BlobAreaRange suit the scene.
- DwellSeconds sets how long each row shows; keep it above ~0.2 s so the scanner settles and the camera averages several frames.
- PatternIntensity defaults to 20000 - dwell-heavy patterns do not need full power; keep the beam off people and reflective surfaces.

## Input Parameters
| Name (Relevancy & Type) | Description |
|---|---|
| **TextureIn** (Texture2D) | The camera stream watching the laser: [WebcamInput] or any texture source. The whole dot grid must be in view; lock the camera's exposure, gain and focus before capturing. |
| **OutputRef** (Guid) | The laser output the pattern streams through - the same routing every laser content op uses (drop it on an output in the Output Setup). |
| **ModelName** (String) | The device database key: the projector model the calibration belongs to, e.g. 'Kvant ATOM XR 30 2.0'. Should match the Output Setup's laser model choice so the stored calibration binds to that output. |
| **Capture** (Boolean) | Pulse to run one calibration sequence: background, anchor, rows, verify. When it completes, the fit is graded by the verify frame and stored if it verifies. |
| **GridSize** (Int32) | The dot grid's N (rows = columns). 7 covers most rooms; 9 or more buys sub-pixel correction at the cost of a longer sweep and tighter blob spacing on camera. |
| **DwellSeconds** (Single) | How long each pattern step shows: one background frame, the anchor, each grid row, the verify grid. Keep at or above ~0.2 s so the scanner settles and the camera averages several frames. |
| **PatternIntensity** (Int32) | ILDA intensity of the pattern dots (0..65535). 20000 is plenty for a camera in a dim room; raise only when the camera can barely see the beam, and never put dwell-heavy patterns near eyes or reflective surfaces. |
| **WatchdogSeconds** (Single) | Camera-stall watchdog: when no frame arrives for this long during a capture, the pattern blanks immediately (a dwell-heavy pattern must never sit still on the wall unnoticed) and the status says so. A short stall resumes the same step once frames return. |
| **PatternExtent** (Int32) | Half-extent of the pattern in ILDA units (30000 of the 32767 field). Shrink it when the projector's safe zone is smaller or the camera cannot cover the full field. |
| **Threshold** (Int32) | Detection brightness cut (0..255) applied after background subtraction. Lower until each row shows exactly its dot count in Detected; raise when stray light sneaks in as blobs. |
| **BlobAreaRange** (Vector2) | Accepted blob areas in camera pixels (min, max) - rejects noise specks below and glare patches above. Widen the max for longer throws: the dots shrink with distance squared. |
| **SaveOnSuccess** (Boolean) | When on, a verified fit is stored in the laser device database under ModelName (laser-device-calibrations.json in the settings directory), where the Output Setup picks it up for that model. |
| **Update** (Boolean) | Freezes the op when off: the last frame keeps streaming and no new capture starts. The output setup uses this to freeze its content. |
| **PrintToLog** (Boolean) | Logs each step transition, the fit result and the stored calibration - the offscreen way to follow a capture on a headless rig. |
| **ShowDebug** (Boolean) | Builds the Debug texture output each processed camera frame: the background-subtracted view with the threshold cut as a green glow, blobs in cyan (accepted) or orange (rejected), the fitted map's node predictions in magenta, and a HUD with phase and counters. The visual way to aim the camera and tune Threshold and Blob Area Range. Costs one image build per frame while on. |
| **Resolution** (Int32) | The processing resolution for detection and the debug view - the camera frame is downscaled to this long-axis size before anything runs. Auto caps at 1024 (the detail/cost sweet spot); larger values buy sub-pixel accuracy at setup cost, Full keeps every camera pixel. |
| **Mode** (Int32) | The calibration stage, in run order: ScanRate grades the corners at the device's current rate (set the plug's scan rate, capture, raise/lower, repeat - the corner cut readout tells you when to stop). GalvoSweep is the dot-grid geometry sweep (homography + residual warp so every beam lands where the scene aims). ColorTiming streams the colour square and reads how far each channel bleeds past corners. DiodeBalance streams R/G/B patches and reads the per-channel gains. Run them in that order. |
| **RunAllStages** (Boolean) | One-button calibration: Capture runs ALL FOUR stages in order (scan rate grade, galvo sweep, colour timing, diode balance), auto-advancing with the guidance bar narrating each stage on the debug view. Stages this projector cannot run (colour stages on fewer than two colours) are skipped. About 30 s total at the default dwell. Turn off to run only the stage selected in Mode. |
| **AutoThreshold** (Boolean) | The detection cut picks itself per frame: Otsu's method separates the dots from the subtracted background automatically - usually the right answer indoors. Turn off to use the manual Threshold value; the used cut is always on Threshold Used. |
| **HasRed** (Boolean) | This projector has a red diode. Untick what it does not have - single- and dual-colour lasers exist: colour timing and diode balance only measure the channels that exist and are skipped when fewer than two remain. |
| **HasGreen** (Boolean) | This projector has a green diode. |
| **HasBlue** (Boolean) | This projector has a blue diode. |

## Outputs
| Name | Type |
|---|---|
| **DebugTexture** | T3.Core.DataTypes.Texture2D |
| **Frame** | T3.Core.DataTypes.StructuredList |
| **Calibration** | T3.Core.Output.LaserDeviceCalibration |
| **Guidance** | System.String |
| **Progress** | System.Single |
| **RowsLocked** | System.Single |
| **Detected** | System.Single |
| **Matched** | System.Single |
| **MeanErrorPx** | System.Single |
| **MaxErrorPx** | System.Single |
| **VerifyErrorPx** | System.Single |
| **Stage** | System.String |
| **ThresholdUsed** | System.Single |
| **ColorShiftR** | System.Single |
| **ColorShiftG** | System.Single |
| **ColorShiftB** | System.Single |
| **CornerCutRatio** | System.Single |
| **SuggestedGainR** | System.Single |
| **SuggestedGainG** | System.Single |
| **SuggestedGainB** | System.Single |
| **SuggestedScanRate** | System.Int32 |
| **StageNotes** | System.String |

