# Lib.laser.calibrator

## Operators

- [**LaserCalibrator**](LaserCalibrator.md) — Measures a laser projector's true beam placement with a camera and stores a calibration in the laser device database. While Capture runs, this op is the routed output's content: an ILDA dot-grid row sweep (ambient background, corner anchor, one row per frame, a verify frame) streams to the laser while the camera connected to TextureIn watches the wall. OpenCV finds each dot's centroid, the sweep order assigns it to a grid node, and a RANSAC homography + residual grid becomes the device's calibration - saved under the ModelName when it verifies. Set ModelName to the projector's model (the same name the Output Setup's laser card uses) so the stored calibration binds to that device.

---

*Auto-generated from the operator library.*
