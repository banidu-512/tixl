# StreamDiffusion Operator

## Overview
Realtime video-to-video diffusion with the StreamDiffusion V2 causal Wan2.1 model on ONNX Runtime. Every frame of the connected video or camera input is restyled with the prompt; the output size comes from the export.

Produce the ONNX export once with the scripts in Operators/StreamDiffusion/tools/streamdiffusionv2; the checkpoint download in the model browser (Settings > AI Models) provides model.pt, the T5 text encoder and the tokenizer.

Tips:
- Connect a video or camera to `InputImage` - the model is video-only and cannot generate from text alone.
- `Model` picks the export from the model store (Auto = first valid); models are installed in Settings > AI Models.
- `Steps` is the KV-cache batch size (1-4); every extra step doubles the cache.
- `Strength` is how strongly each frame is re-noised: lower keeps more of the previous frame.
- `FastDecode` decodes one latent instead of a three-latent window: faster, less temporal smoothing.
- `Feedback` blends the previous output frame to smooth flicker.
- Use a CUDA or TensorRT GPU; DirectML and CPU work but are far slower.

AKA: ai, generation, diffusion, onnx, streamdiffusion, streamdiffusion v2, video diffusion, wan, video to video, restyle

## Inputs
- **string Model** - Which export in the model store to run. Auto picks the first valid one; the dropdown lists everything Settings > AI Models has installed. Models are managed in the AI settings, never as paths here.
- **string Prompt** - Text prompt describing the desired image. Be descriptive for better results.
- **Texture2D? InputImage** - Source image for img2img and Stream mode. Ignored in txt2img mode. Accepts RGBA images and float render targets; linear float values are encoded to sRGB before generation.
- **int Seed** - A changed seed re-primes the stream with fresh noise. -1 keeps the current seed. (default: `-1`)
- **float Strength** - In img2img mode, how much to transform the input (0.0 = no change, 1.0 = completely new). (default: `0.8f`)
- **int Steps** - The V2 step count is the KV-cache batch size: 1 is realtime, 2-4 add temporal context at twice the cache per step. Changing it restarts the stream. (default: `2`)
- **int ResizeMode** - How the input image fits the output: Stretch = fill, CenterCrop = crop then fill, Pad = fit with borders. (default: `0`)
- **float Feedback** (default: `0.0f`)
- **float TargetFps** - Pace the stream at this many frames per second (default 16, matching capture and downstream). 0 runs as fast as the GPU allows; identical input frames cost nothing at any rate. (default: `16f`)
- **bool MatchInputAspect** - Stretches the model output (e.g. 256x256) back over the input image dimensions, so the output matches the source aspect ratio and pixel size for compositing.
- **int CudaDevice** - DirectML device index for multi-GPU systems. Shows available adapters in dropdown. (default: `0`)
- **int ExecutionProvider** - Hardware used for inference. The dropdown lists only the accelerations that can actually run this model on this operating system: Windows and Linux offer CUDA and TensorRT, macOS offers CoreML. DirectML cannot run the V2 model (its DiT/VAE 5D reshapes fail on the DML provider), and a saved DirectML choice snaps to CUDA. A provider that cannot initialize falls back to the next one, ending at CPU. (default: `(int)t3.streamdiffusion.Onnx.ExecutionProvider.Auto`)
- **bool FastDecode** - V2 only: decode one latent instead of a three-latent window. Saves about 20 ms per frame on TensorRT with slightly less temporal smoothing.
- **bool TriggerGenerate** - Momentarily true to trigger a single generation when AutoGenerate is off.
- **bool AutoGenerate** - Continuously regenerate when inputs change. Disable for manual trigger mode.
- **bool ResetStream** - Momentarily true to drop the rolling KV cache and re-prime the stream from the next input frame - useful on scene cuts or when the style drifts over a long take.
- **bool Debug** - Logs detailed timing and state information. (default: `false`)

## Outputs
- **Texture2D? Output**
- **Int2 OutputSize**
- **float GenerationTime**
- **float NoiseScale**
- **float EncodeMs**
- **float DenoiseMs**
- **float DecodeMs**
