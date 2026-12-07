# Lib.io.video

## Operators

- [**CameraCalibrator**](CameraCalibrator.md) — Calibrates a camera to determine its intrinsic parameters (like focal length and lens distortion) and to remove distortion from the video feed.
- [**PlayVideo**](PlayVideo.md) — Plays a video file as a texture, decoded with FFmpeg.
- [**SpoutInput**](SpoutInput.md) — Spout live video input
- [**SpoutOutput**](SpoutOutput.md) — Spout live video output. We recommend using the R8G8B8A8_UNorm texture format for output. You can adjust the render format by using a [RenderTarget] like in this example: [TorusMesh]->[DrawMesh]->[RenderTarget]->[SpoutOutput].
- [**StabilizeVideo**](StabilizeVideo.md) — An experimental setup that uses [MarkerTracking] to stabilize videos.
- [**SwiftCamDevice**](SwiftCamDevice.md) — Captures live video from a Swift Imaging scientific USB camera via the vendor SDK.
- [**VideoClip**](VideoClip.md) — Plays a video file as a clip on the timeline, decoded with FFmpeg.
- [**VideoClipPlayer**](VideoClipPlayer.md) — Manages the playback and rendering of [VideoClip]s into a Texture.
- [**VideoDeviceInput**](VideoDeviceInput.md) — Captures live video from a connected device like a webcam or capture card, with the basic camera hardware configs built in: Pan, Tilt, Zoom, Focus, Exposure and Brightness are applied to the camera automatically whenever their input changes — several settings at once, and each can be patched/animated.
- [**VideoStreamInput**](VideoStreamInput.md) — Receives a live video stream from the network or from a publisher and outputs it as a texture.
- [**WebcamInput**](WebcamInput.md) — Captures live video from a connected device like a webcam or capture card.

---

*Auto-generated from the operator library.*
