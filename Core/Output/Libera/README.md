# Libera transport port

C# port of the scheduling core from [libera-laser](https://github.com/sebleedelisle/libera-laser):

> MIT License, Copyright (c) 2025 Seb Lee-Delisle.
> The full licence text is at the link above; keep this notice with the ported files.

Files:

- `LaserBufferEstimator.cs` — projects a controller's buffer fullness between status snapshots.
- `LaserScheduledFrame.cs` — a submitted frame plus its playback cursor.
- `LaserFrameScheduler.cs` — frame queue, gating, looping, chunking, idle blank, dark transitions.

The port keeps libera's algorithm and gating rules, and changes only three things:

1. Coordinates are TiXL's signed 16-bit scanner field, not normalized floats.
2. Time is `Stopwatch` ticks.
3. An idle `FillFrame` produces a full dark frame, never an empty submission, so a receiver that
   replays its last buffer always receives a replacement.

The safety stage runs before this scheduler. Nothing here may bypass it.

See `.agentic/Plans/Plan_LiberaTransport.md` for the staged port.
