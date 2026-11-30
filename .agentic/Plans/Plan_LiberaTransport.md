# Native libera transport port

**Status:** stages 1–2 landed. EtherDream streams through the scheduler and is verified on the wall (aim rectangle + name frame); stages 3–5 remain.
**Source:** https://github.com/sebleedelisle/libera-laser — MIT, Copyright (c) 2025 Seb Lee-Delisle

## Goal

Give every TiXL laser transport the same scheduling model — bounded backlog, one frame queue,
dark frame-to-frame transitions, oversized-frame chunking, buffer estimation and a fail-closed
idle deadline — by porting libera's transport core to C#, without a native DLL or a sidecar.

The point generator and the safety stage stay in TiXL. libera-wide robot code never sees safety
state: `LaserMasterEnable`, masks, dwell and the brightness ceiling all run before a frame reaches
the scheduler, exactly as they do today.

## Why

The current transports each grew their own send loop, their own watchdog and their own frame
handling. That is why PONK, showNET, IDN, Helios and EtherDream diverge on blanking, oversize and
idle behaviour and why every fix has to be made N times. libera's scheduler is a small, tested,
transport-agnostic core that fixes that class of bug once.

It does **not** fix drawing artifacts (open loops, corner dwell, scan speed); those live in
`LaserPipeline` / `LaserVectorize` / `LaserOptimizerTransforms`.

## Non-goals

- No native interop (`libera.dll` / P/Invoke) and no sidecar process as the first step.
- No plugin loading in the first port.
- PONK, showNET and CITP stay custom: libera does not implement those protocols.
- The LASER master never moves out of the editor process.

## Stages

### 1. Core scheduling primitives — done

- `Core/Output/Libera/LaserBufferEstimator.cs` — `BufferEstimator` port (snapshot projection,
  minimum/target buffer sizing, sleep clamps), clocked by `Stopwatch` ticks.
- `Core/Output/Libera/LaserScheduledFrame.cs` — `Frame` port (owned points, schedule time, play
  cursor, hold bookkeeping).
- `Core/Output/Libera/LaserFrameScheduler.cs` — `FrameScheduler` port: pending/active queues,
  stale-frame skipping, time gating, looping, chunking, `maxFrameHoldTime` fail-closed blanking,
  cubic-eased dark transitions with distance-scaled point counts.
- `Core.Tests/LaserFrameSchedulerTests.cs` — 12 deterministic tests (injected clock).
- Deliberate deviations: signed-16-bit field units instead of normalized floats; idle `FillFrame`
  emits a full dark frame instead of an empty one (a receiver replaying its last buffer must get a
  replacement); `FillFrame` writes into a caller list.

### 2. Controller abstraction + EtherDream adapter — done

**Done:** `ILaserController`, `LaserControllerCapabilities`, `LaserControllerStatus`,
`LaserControllerState`, `LaserControllerBase` (content source + lifecycle + status events),
`LaserControllerManager` (id-keyed registry, add/remove/snapshot/dispose-all), and 8 tests with a
fake controller covering connect/arm/stop, streaming, idle blanks, frame-mode chunking and the
registry.

**EtherDream:** `LaserOutputStream.EtherDream` now submits frames to `LaserFrameScheduler` and
feeds the DAC with `FillPoints(min: 32, max: room, hold: watchdog)`. The old `_pointQueue`,
`PrependDarkApproach` on every frame and `BuildTopUpChunk` repeats are gone; the scheduler owns
looping, chunking and the dark seam. A six-point ramp from park is still prepended to the first
frame of a session, and master-off/recovery reset the queue.

**Verified on the wall (2026-11-30):** master on, uncalibrated aim rectangle (189 points) and the
name test frame (346 points) both lit, complete and stable; no watchdog or recovery warnings.

**Blank policy:** `LaserOutputStream.SubmitBlank()` now asks the transport to drop its queue
(default: queue one dark frame; EtherDream: reset the scheduler) instead of queueing a
one-point dark frame. The queued-frame version let a burst of "nothing to draw" pumps fill the
scheduler with tiny blanks that each had to play before later content — the beam parked dark for
seconds while lit frames waited behind them.

**Still to bench:** master re-arm after a stop, watchdog blank at 1 s, mid-show reconnect, and
teardown with the DAC replaying its last buffer.

### 3. Remaining transports

- Helios (frame-ingester: `AdvanceWhenAvailable = true`), IDN (scheduled time), LaserCube USB/Net,
  LightSpace Net, AVB.
- PONK, showNET and CITP become adapters that consume the scheduler's frames and keep their own
  encoders — they get the scheduler's seam blanking and chunking for free.

### 4. Discovery and registry

- One manager owning discovery, hot-plug, identity/alias and reconnect, replacing the per-protocol
  discovery code. Per-controller settings stay in `LaserPlug`.
- Health surface feeds the existing laser status/`getLaserStatus` diagnostics.

### 5. Extensibility

- Optional provider assemblies (a C# analogue of libera's plugins) once the core is stable.

## Invariants

- Safety before scheduling: a frame that reached the scheduler has already passed the stream door.
- Fail closed: no frame, a watchdog expiry or an oversized frame never leaves lit content behind.
- No steady-state allocations: stage 2 must move the scheduler's output to pooled buffers
  (`LaserPointQueue`-style ownership), not the current `List<LaserPoint>` appends.
- Time is `Stopwatch` ticks everywhere; controllers convert to their own pacing units.

## Verification

- Stage 1: unit tests above.
- Stage 2+: loopback tests per transport (the existing `LaserCitpStreamTests` pattern), plus the
  hardware matrix in `.tests-manual/output-setup-laser.md`.
