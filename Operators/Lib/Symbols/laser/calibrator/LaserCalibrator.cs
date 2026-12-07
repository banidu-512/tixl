#nullable enable
using System;
using System.Diagnostics;
using System.Numerics;
using System.Threading;
using Lib.Utils;
using OpenCvSharp;
using T3.Core.Animation;
using T3.Core.DataTypes;
using T3.Core.Operator;
using T3.Core.Operator.Attributes;
using T3.Core.Operator.Interfaces;
using T3.Core.Output;
using T3.Core.Resource;
using T3.Graphics.Compat;

namespace Lib.laser.calibrator;

/// <summary>
/// Measures a laser projector's true beam placement with a camera and stores the result in the
/// laser device database: while Capture runs, this op IS the output's content — an ILDA dot-grid
/// row sweep (ambient-background frame, corner anchor, one row per frame, verify frame) streams to
/// the routed laser output while the connected camera watches the wall. OpenCV detects each dot's
/// centroid, the sweep order assigns it to a grid node, and a RANSAC homography + residual grid
/// becomes the device's calibration, saved under the model name when the verify frame confirms it.
/// Detection quality lives in the status line: every row must show exactly its dot count, so aim
/// the camera at the whole field and adjust Threshold until rows lock.
/// Safety: the pattern's coordinates, dwell and intensity are hard-capped by the builder; the op
/// streams nothing outside a capture; a disconnected camera or a failed fit ends the stream.
/// </summary>
/// <summary>The processing resolution the detection and the debug view run at: the camera frame
/// is downscaled to this long-axis size before threshold and blobs. Auto caps at 1024 - the
/// sweet spot of detail against per-frame cost; larger values buy sub-pixel accuracy at setup
/// time, Full keeps every camera pixel.</summary>
public enum ProcessResolution
{
    Auto = 0,
    Small512 = 1,
    Medium1024 = 2,
    Large1536 = 3,
    Full = 4,
}

/// <summary>The calibration stages, in run order: the scan-rate grade first (it sets the
/// operating point), then the galvo geometry sweep, then colour timing (measured in points,
/// which depend on that rate), then diode balance.</summary>
public enum CalibrationStage
{
    ScanRate = 0,
    GalvoSweep = 1,
    ColorTiming = 2,
    DiodeBalance = 3,
}

[Guid("8f4d7e2a-3c51-4b89-a6d0-2e5f9b1c7a44")]
[ExportDependencies("OpenCvSharpExtern.dll", "libOpenCvSharpExtern.so", "libOpenCvSharpExtern.dylib")]
internal sealed class LaserCalibrator : Instance<LaserCalibrator>, ILaserContentSupplier, IStatusProvider
{
    /// <summary>The annotated setup view - FIRST output so the Output window's pinned preview
    /// shows the guidance view instead of the point list. Built when ShowDebug is on.</summary>
    [Output(Guid = "3b7ce41d-92fa-4c55-8ea1-7d24b06fa3e1", DirtyFlagTrigger = DirtyFlagTrigger.Animated)]
    public readonly Slot<Texture2D?> DebugTexture = new();

    [Output(Guid = "6b48fafa-44d7-4abb-980e-4cc67c5bffdc", DirtyFlagTrigger = DirtyFlagTrigger.Animated)]
    public readonly Slot<StructuredList> Frame = new();

    [Output(Guid = "9715eb45-69be-4702-bfe8-5f450b64151a")]
    public readonly Slot<LaserDeviceCalibration?> Calibration = new();

    /// <summary>The one-thing-to-do-next guidance line - the same text the debug view draws.</summary>
    [Output(Guid = "c2a7323f-fd61-4f76-82cd-6f11eb02b216", DirtyFlagTrigger = DirtyFlagTrigger.Animated)]
    public readonly Slot<string> Guidance = new();

    [Output(Guid = "ba3eb4d9-d82f-497f-82da-a16901ab5cb0", DirtyFlagTrigger = DirtyFlagTrigger.Animated)]
    public readonly Slot<float> Progress = new();

    /// <summary>Sweep steps locked (anchor + rows), of GridSize + 1.</summary>
    [Output(Guid = "507e78e7-56a1-4540-8bec-bc9676781213", DirtyFlagTrigger = DirtyFlagTrigger.Animated)]
    public readonly Slot<float> RowsLocked = new();

    [Output(Guid = "af26f62a-ac26-485e-8019-0f91c95b669a", DirtyFlagTrigger = DirtyFlagTrigger.Animated)]
    public readonly Slot<float> Detected = new();

    [Output(Guid = "deb19ad2-5c85-4db2-a3a1-ec71b580573e", DirtyFlagTrigger = DirtyFlagTrigger.Animated)]
    public readonly Slot<float> Matched = new();

    [Output(Guid = "28fd5ebd-6908-4bd4-b072-baf138992e9b", DirtyFlagTrigger = DirtyFlagTrigger.Animated)]
    public readonly Slot<float> MeanErrorPx = new();

    [Output(Guid = "469c18e9-947f-47b8-9f56-3c545bfa7c95", DirtyFlagTrigger = DirtyFlagTrigger.Animated)]
    public readonly Slot<float> MaxErrorPx = new();

    [Output(Guid = "ee40de10-98b6-40c5-a7d2-69017a6ee6d0", DirtyFlagTrigger = DirtyFlagTrigger.Animated)]
    public readonly Slot<float> VerifyErrorPx = new();

    /// <summary>The capture stage: Idle, Background, Sweep, Verify, Done or Failed.</summary>
    [Output(Guid = "95a63b7c-f4c6-4907-bb01-982be31e7d16", DirtyFlagTrigger = DirtyFlagTrigger.Animated)]
    public readonly Slot<string> Stage = new();

    /// <summary>The detection cut the last processed frame used - the live value Auto Threshold chose,
    /// or the manual Threshold. Seed the manual value from it when fine-tuning.</summary>
    [Output(Guid = "1bc3b700-eb17-41c4-a8e2-ba5cff5ed82a", DirtyFlagTrigger = DirtyFlagTrigger.Animated)]
    public readonly Slot<float> ThresholdUsed = new();

    /// <summary>Colour-timing results from the colour-square mode: each channel's lag along the
    /// beam path in points (positive = turns off late, bleeding past corners). To correct, set the
    /// output card's Colour Shift for that channel to the NEGATIVE of the measured value.</summary>
    [Output(Guid = "f471c2a9-5b30-4d8e-9a64-2c8b7e10d35f", DirtyFlagTrigger = DirtyFlagTrigger.Animated)]
    public readonly Slot<float> ColorShiftR = new();

    [Output(Guid = "a9b8d17e-4c25-4f31-8e70-b5d3f962c48a", DirtyFlagTrigger = DirtyFlagTrigger.Animated)]
    public readonly Slot<float> ColorShiftG = new();

    [Output(Guid = "c3d29e58-71a6-4b09-93f1-6ea4c825b07d", DirtyFlagTrigger = DirtyFlagTrigger.Animated)]
    public readonly Slot<float> ColorShiftB = new();

    /// <summary>Scan-rate stage: the mean corner cut of the square at the device's current rate,
    /// as a fraction of the square's size (0.02 = corners cut 2%). Rises with the rate.</summary>
    [Output(Guid = "5e3f8a61-9d24-4c07-b518-3fa9d72e6c4b", DirtyFlagTrigger = DirtyFlagTrigger.Animated)]
    public readonly Slot<float> CornerCutRatio = new();

    /// <summary>Diode-balance stage: the per-channel gains that equalise the three diodes on
    /// camera - set the output card's Colour Gain R/G/B to these.</summary>
    [Output(Guid = "8a5c1e92-6b73-4d84-a0f9-1c2e7b45d8a3", DirtyFlagTrigger = DirtyFlagTrigger.Animated)]
    public readonly Slot<float> SuggestedGainR = new();

    [Output(Guid = "2f9d46b8-c1a5-4e07-93b2-7d48e6c1f5a0", DirtyFlagTrigger = DirtyFlagTrigger.Animated)]
    public readonly Slot<float> SuggestedGainG = new();

    [Output(Guid = "71c8e2a3-4d59-4b16-8c07-9e3a1f62b4d8", DirtyFlagTrigger = DirtyFlagTrigger.Animated)]
    public readonly Slot<float> SuggestedGainB = new();

    /// <summary>The scan-rate search's conclusion: the fastest point rate (pps) whose corners
    /// still read clean. 0 = nothing measured (stage not run, unreadable square, or no clean
    /// rate in range). The output setup stores it into the bound plugs' ScanRate when the
    /// capture ends.</summary>
    [Output(Guid = "9f2b4c81-6d3e-4a57-b8a4-1c5f2e7d9b30", DirtyFlagTrigger = DirtyFlagTrigger.Animated)]
    public readonly Slot<int> SuggestedScanRate = new();

    /// <summary>The active stage's own note: why it has not measured yet (visibility, unreadable
    /// corners), or its result summary (the corner cut, the colour shifts, the gains).</summary>
    [Output(Guid = "ee69ec80-035d-4ecf-afd1-4589144fb29f", DirtyFlagTrigger = DirtyFlagTrigger.Animated)]
    public readonly Slot<string> StageNotes = new();

    [Input(Guid = "fa5ec06f-725e-4609-a1fa-5f089d8c9491")]
    public readonly InputSlot<Texture2D> TextureIn = new();

    [Input(Guid = "13f2c216-ea42-4c87-bcb5-5a27d8289d88")]
    public readonly InputSlot<Guid> OutputRef = new();

    [Input(Guid = "05870a65-424d-422c-8ded-794caad8c17c")]
    public readonly InputSlot<string> ModelName = new(string.Empty);

    [Input(Guid = "55bb77a7-5117-414a-9236-221e1bb53f03")]
    public readonly InputSlot<bool> Capture = new();

    [Input(Guid = "200686fa-6a85-4b7d-b420-b6797f604176")]
    public readonly InputSlot<int> GridSize = new(7);

    /// <summary>Step time; at the 30 fps point pacing this is also the dwell points per dot
    /// (1 s = 30 points, the middle of the plan's 20-50 dwell band).</summary>
    [Input(Guid = "54447f27-6ee6-49b8-9a08-66731205f785")]
    public readonly InputSlot<float> DwellSeconds = new(1f);

    [Input(Guid = "ef6e355f-40bb-4557-85cd-97bc75b6ab66")]
    public readonly InputSlot<int> PatternIntensity = new(20000);

    /// <summary>The camera-stall watchdog: with no frame for this many seconds the pattern blanks
    /// immediately - a dwell-heavy pattern must never sit still on the wall unnoticed.</summary>
    [Input(Guid = "64ce0c0d-7dc3-4976-9e16-dac58ca1b4c0")]
    public readonly InputSlot<float> WatchdogSeconds = new(2f);

    [Input(Guid = "ea693ed0-a76c-4408-8438-dcf370896609")]
    public readonly InputSlot<int> PatternExtent = new(30000);

    [Input(Guid = "e3663dae-82c2-4ef5-a92c-4f0ff013260a")]
    public readonly InputSlot<int> Threshold = new(40);

    [Input(Guid = "12057a1c-1aae-4726-8b06-a7b48f735789")]
    public readonly InputSlot<Vector2> BlobAreaRange = new(new Vector2(4f, 4000f));

    [Input(Guid = "f9bbac19-ea0d-4ddb-973e-1fe846814cda")]
    public readonly InputSlot<bool> SaveOnSuccess = new(true);

    [Input(Guid = "fdfd12b3-a065-40e6-8d59-b3e692fa3df7")]
    public readonly InputSlot<bool> Update = new(true);

    [Input(Guid = "9f38dcfd-ded9-4c8b-a1d6-abfd3ce3187f")]
    public readonly InputSlot<bool> PrintToLog = new();

    /// <summary>Builds and publishes the Debug texture each processed camera frame - the visual
    /// way to aim the camera and tune Threshold/BlobAreaRange during setup.</summary>
    [Input(Guid = "5f98a774-5500-4de9-9849-5514cb46ecba")]
    public readonly InputSlot<bool> ShowDebug = new(false);

    /// <summary>The processing resolution for detection and the debug view: the camera frame is
    /// downscaled to this long-axis size before anything runs. Auto caps at 1024.</summary>
    [Input(Guid = "ab6224f2-49d0-42ef-89a0-ef61a73942ad", MappedType = typeof(ProcessResolution))]
    public readonly InputSlot<int> Resolution = new((int)ProcessResolution.Auto);

    /// <summary>What to measure: the dot-grid geometry sweep, or the colour square for colour timing.</summary>
    [Input(Guid = "d71a5c03-8e94-4b17-a2f3-9c6d41e85b70", MappedType = typeof(CalibrationStage))]
    public readonly InputSlot<int> Mode = new((int)CalibrationStage.ScanRate);

    /// <summary>One-button calibration: Capture then runs ALL FOUR stages in order (scan rate ->
    /// galvo sweep -> colour timing -> diode balance), auto-advancing and guiding on the debug
    /// view the whole way. Turn off to run only the stage selected in Mode. The scan-rate stage
    /// probes rates on its own in both modes and settles on the fastest clean one; the output
    /// setup stores it into the bound plugs' ScanRate when the capture ends.</summary>
    [Input(Guid = "b5f93c74-3b5b-4f11-8001-ff7c24733d96")]
    public readonly InputSlot<bool> RunAllStages = new(true);

    /// <summary>The detection cut picks itself per frame (Otsu on the background-subtracted view).
    /// When off, the manual Threshold value applies. The used cut lands in Threshold Used either way.</summary>
    [Input(Guid = "44c198c4-88c0-408c-9402-0201d7b55f69")]
    public readonly InputSlot<bool> AutoThreshold = new(true);

    /// <summary>Which colour channels this projector actually has - single- and dual-colour lasers
    /// exist. Colour timing and diode balance only measure the channels that exist; with fewer
    /// than two colours those stages report that they cannot run.</summary>
    [Input(Guid = "cc00fa8d-c93c-4266-9963-4e619bd9a93a")]
    public readonly InputSlot<bool> HasRed = new(true);

    [Input(Guid = "c55d2d28-4fd3-4132-81c8-c808a71ea614")]
    public readonly InputSlot<bool> HasGreen = new(true);

    [Input(Guid = "44c03761-3f26-424d-a019-72652ab98aa5")]
    public readonly InputSlot<bool> HasBlue = new(true);

    public LaserCalibrator()
    {
        Frame.UpdateAction += UpdateCalibrator;
        Calibration.UpdateAction += UpdateCalibrator;
        Guidance.UpdateAction += UpdateCalibrator;
        Progress.UpdateAction += UpdateCalibrator;
        RowsLocked.UpdateAction += UpdateCalibrator;
        Detected.UpdateAction += UpdateCalibrator;
        Matched.UpdateAction += UpdateCalibrator;
        MeanErrorPx.UpdateAction += UpdateCalibrator;
        MaxErrorPx.UpdateAction += UpdateCalibrator;
        VerifyErrorPx.UpdateAction += UpdateCalibrator;
        Stage.UpdateAction += UpdateCalibrator;
        CornerCutRatio.UpdateAction += UpdateCalibrator;
        SuggestedGainR.UpdateAction += UpdateCalibrator;
        SuggestedGainG.UpdateAction += UpdateCalibrator;
        SuggestedGainB.UpdateAction += UpdateCalibrator;
        SuggestedScanRate.UpdateAction += UpdateCalibrator;
        ThresholdUsed.UpdateAction += UpdateCalibrator;
        ColorShiftR.UpdateAction += UpdateCalibrator;
        ColorShiftG.UpdateAction += UpdateCalibrator;
        ColorShiftB.UpdateAction += UpdateCalibrator;
        StageNotes.UpdateAction += UpdateCalibrator;
        DebugTexture.UpdateAction += UpdateCalibrator;
        LaserContentRegistry.Register(this);
    }

    StructuredList? ILaserContentSupplier.GetLaserPoints(EvaluationContext context)
    {
        return Frame.GetValue(context)!;
    }    bool ILaserContentSupplier.GetUpdateEnabled(EvaluationContext context) => Update.GetValue(context);

    IInputSlot ILaserContentSupplier.UpdateInput => Update;

    bool ILaserContentSupplier.TryGetRoutingInput(out Symbol.Child.Input input)
    {
        input = null!;
        var parent = Parent;
        if (parent == null || !parent.Symbol.Children.TryGetValue(SymbolChildId, out var child))
            return false;

        return child.Inputs.TryGetValue(RoutingInputId, out input!);
    }

    /// <summary>The OutputRef input's id as declared in this symbol's definition (.t3).</summary>
    private static readonly Guid RoutingInputId = new("13f2c216-ea42-4c87-bcb5-5a27d8289d88");

    protected override void Dispose(bool isDisposing)
    {
        if (!isDisposing)
            return;

        // The registry survives operator hot-reloads only if suppliers remove themselves:
        // a calibrator destroyed by a reload must not stay in the static supplier list,
        // where the output driver would keep enumerating (and pulling) a dead instance.
        LaserContentRegistry.Unregister(this);
        _textureReadAccess?.Dispose();
    }

    IStatusProvider.StatusLevel IStatusProvider.GetStatusLevel()
    {
        return _statusLevel;
    }

    string? IStatusProvider.GetStatusMessage()
    {
        return _statusMessage;
    }

    // --------------------------------------------------------------------------------------------
    // Update: capture arming, camera readback, session advance, publish
    // --------------------------------------------------------------------------------------------

    private void UpdateCalibrator(EvaluationContext context)
    {
        // Multi-output evaluation funnels through one frame guard, like every multi-output op
        if (_lastUpdateFrame == Playback.FrameCount)
            return;

        _lastUpdateFrame = Playback.FrameCount;

        try
        {
            UpdateCapture(context);
        }
        catch (Exception e)
        {
            // An exception escaping into evaluation kills the editor - degrade to an empty frame
            _statusLevel = IStatusProvider.StatusLevel.Error;
            _statusMessage = $"Update failed: {e.Message}";
            PublishFrame([]);
            Log.Warning($"{nameof(LaserCalibrator)}: update failed: {e}", this);
        }
    }

    private void UpdateCapture(EvaluationContext context)
    {
        var capturing = Capture.GetValue(context);
        var now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        _captureActive = capturing;

        // The sequence starts on the CAPTURE RISING EDGE - never inside the arming block, whose
        // signature re-arm (a stage switch changes _mode) would otherwise reset the sequence to
        // stage 0 forever.
        if (capturing && !_wasCapturing)
        {
            _wasCapturing = true;
            // The sequence owns the running stage from here; the Mode input only seeds the
            // starting stage (and drives the stage directly when RunAllStages is off)
            _sequenceIndex = _runAllStages ? 0 : -1;
            _sequenceComplete = false;
            _galvoRefined = false;
            _refineCalibration = null;
            _stageSeenLive = false;
            _stage = _runAllStages ? (int)CalibrationStage.ScanRate : _modeInput;
            _sequenceStageStart = now;
            var baseRate = ResolvePlugRate(context);
            Log.Debug($"{nameof(LaserCalibrator)}: scan search base rate {baseRate:N0} pps "
                      + $"(outputRef {OutputRef.GetValue(context)}, machine {(T3.Core.Output.ActiveSetup.Machine != null ? "present" : "NULL")})", this);
            ScanRateSearch.Begin(_scanSearchState, baseRate);
            _scanSearchDone = false;
            _scanProbePps = 0;
            _scanAttemptForSignature = 0;
            _scanMeasuredThisAttempt = false;
            _scanAttemptStart = now;
            _colorAttached = false;
            _balanceAttached = false;
        }
        else if (!capturing && _wasCapturing)
        {
            _wasCapturing = false;
            _sequenceIndex = -1;
            _sequenceComplete = false;
            _stageSeenLive = false;
        }

        // Manual mode follows the Mode input directly (the signature below re-arms on a change);
        // sequence mode ignores it - the advance block owns the stage
        if (!_runAllStages && _modeInput != _stage)
            _stage = _modeInput;

        // Cache the knob values on the eval thread: the readback callback has no EvaluationContext,
        // and its .Value reads return the slots' initial values, never the live ones.
        _thresholdValue = Math.Clamp((int)Threshold.GetValue(context), 0, 255);
        var blobArea = BlobAreaRange.GetValue(context);
        _blobAreaMin = Math.Max(1f, blobArea.X);
        _blobAreaMax = Math.Max(_blobAreaMin + 1f, blobArea.Y);
        _showDebug = ShowDebug.GetValue(context);
        _printToLog = PrintToLog.GetValue(context);
        _saveOnSuccess = SaveOnSuccess.GetValue(context);
        _autoThreshold = AutoThreshold.GetValue(context);
        _hasRed = HasRed.GetValue(context);
        _hasGreen = HasGreen.GetValue(context);
        _hasBlue = HasBlue.GetValue(context);
        _session.SetChannels(_hasRed, _hasGreen, _hasBlue);
        _availableChannels = (_hasRed ? 1 : 0) + (_hasGreen ? 1 : 0) + (_hasBlue ? 1 : 0);
        _modeInput = Math.Clamp((int)Mode.GetValue(context), 0, 3);
        _runAllStages = RunAllStages.GetValue(context);
        _maxDimension = (int)Resolution.GetValue(context) switch
                            {
                                (int)ProcessResolution.Small512 => 512,
                                (int)ProcessResolution.Medium1024 => 1024,
                                (int)ProcessResolution.Large1536 => 1536,
                                (int)ProcessResolution.Full => int.MaxValue,
                                _ => LaserCalibrationSession.MaxProcessDimension, // Auto
                            };
        _watchdogSeconds = Math.Clamp(WatchdogSeconds.GetValue(context), 0.5f, 30f);

        if (!capturing)
        {
            if (_session.CurrentPhase != LaserCalibrationSession.Phase.Idle)
            {
                _session.Reset();
                PublishFrame([]);
                _statusLevel = IStatusProvider.StatusLevel.Notice;
                _statusMessage = "Capture off - nothing streams.";
            }

            _readPending = false;
            _textureReadAccess?.ClearQueue();
            return;
        }

        // Arming: a rising edge or a parameter change mid-capture restarts the sequence
        var gridSize = Math.Clamp((int)GridSize.GetValue(context), 2, 21);
        var extent = (int)PatternExtent.GetValue(context);
        var dwell = Math.Clamp((int)(DwellSeconds.GetValue(context) * 30f), 1, LaserCalibrationPatternBuilder.MaxDwell);
        var intensity = Math.Clamp((int)PatternIntensity.GetValue(context), 0, 65535);
        var modelName = (ModelName.GetValue(context) ?? string.Empty).Trim();
        var texture = TextureIn.GetValue(context);
        _textureConnected = texture != null && !texture.IsDisposed;

        var armSignature = (gridSize, extent, dwell, intensity, modelName, _stage, _scanAttemptForSignature);
        var signatureChanged = armSignature != _lastArmSignature;
        var stageHoldsResult = _runAllStages && _sequenceIndex >= 0
                               && _session.CurrentPhase is LaserCalibrationSession.Phase.Done
                               && _stage == (int)CalibrationStage.GalvoSweep;
        if (!stageHoldsResult
            && (_session.CurrentPhase == LaserCalibrationSession.Phase.Idle
                || _session.CurrentPhase == LaserCalibrationSession.Phase.Done
                || _session.CurrentPhase == LaserCalibrationSession.Phase.Failed
                || armSignature != _lastArmSignature))
        {
            if (texture == null)
            {
                _statusLevel = IStatusProvider.StatusLevel.Warning;
                _statusMessage = "Capture on, but no camera stream connected to TextureIn.";
                PublishFrame([]);
                return;
            }

            switch ((CalibrationStage)_stage)
            {
                case CalibrationStage.ScanRate:
                    _session.StartScanRate(extent, intensity);
                    break;
                case CalibrationStage.ColorTiming:
                    _session.StartColorTiming(extent);
                    break;
                case CalibrationStage.DiodeBalance:
                    _session.StartBalance(extent, intensity);
                    break;
                default:
                    _session.StartCapture(gridSize, extent, dwell, intensity, modelName,
                                          _lastCameraWidth, _lastCameraHeight);
                    break;
            }

            _lastArmArgs = (gridSize, extent, dwell, intensity, modelName);
            _lastArmSignature = armSignature;
            if (signatureChanged)
                _scanAttemptStart = now; // a new probe's soak clock starts when it actually arms
            _lastCameraFrameSeconds = now; // the watchdog clock starts at arming, not first frame
            _savedThisCapture = false;
            _statusLevel = IStatusProvider.StatusLevel.Notice;
            _statusMessage = "Capturing: aim the camera at the whole pattern.";
        }

        // The scan-rate search: each probe soaks the corner square at its rate, then grades the
        // corner cut and picks the next probe (climb / walk down / bisect). The attempt counter
        // rides in the arm signature, so the next eval re-arms the square at the new rate. The
        // soak clock starts at the first successful measurement - camera catch-up must not eat
        // it - and an attempt that never measures is graded after a doubled soak, so an unreadable
        // square bails instead of hanging the stage.
        if (_stage == (int)CalibrationStage.ScanRate && capturing && !_scanSearchState.Done)
        {
            if (_session.ScanRateMeasured && !_scanMeasuredThisAttempt)
            {
                _scanMeasuredThisAttempt = true;
                _scanAttemptStart = now;
            }

            var phaseReadsSquare = _session.CurrentPhase is LaserCalibrationSession.Phase.ScanSquare
                or LaserCalibrationSession.Phase.Done
                or LaserCalibrationSession.Phase.Failed;
            var soakElapsed = _scanMeasuredThisAttempt
                                  ? now - _scanAttemptStart > ScanRateSearch.ProbeSeconds
                                  : now - _scanAttemptStart > ScanRateSearch.ProbeSeconds * 2;
            if (phaseReadsSquare && soakElapsed)
            {
                var probedRate = _scanProbePps > 0 ? _scanProbePps : _scanSearchState.BaseRate;
                ScanRateSearch.Observe(_scanSearchState, probedRate, _session.CornerCutRatio, _session.ScanRateMeasured);
                Log.Debug($"{nameof(LaserCalibrator)}: scan probe #{_scanSearchState.Attempt} at {probedRate:N0} pps -> "
                          + $"cut {_session.CornerCutRatio * 100:0.#}% measured={_session.ScanRateMeasured} "
                          + $"next={(_scanSearchState.PendingProbe?.ToString("N0") ?? "hold")} note={_scanSearchState.Note}", this);
                _scanMeasuredThisAttempt = false;
                if (!_scanSearchState.Done && _scanSearchState.PendingProbe is { } nextProbe)
                {
                    _scanProbePps = nextProbe;
                    _scanAttemptForSignature++;
                    _scanAttemptStart = now;
                }
                else if (_scanSearchState.Done)
                {
                    _scanSearchDone = true;
                    // Hold the conclusion rate on the wall for the stage's remainder; the driver
                    // writes it into the plugs when the capture ends.
                    _scanProbePps = _scanSearchState.MeasuredPps;
                    _statusLevel = _scanSearchState.MeasuredPps > 0
                                       ? IStatusProvider.StatusLevel.Success
                                       : IStatusProvider.StatusLevel.Warning;
                    _statusMessage = _scanSearchState.MeasuredPps > 0
                                         ? $"Scan-rate search settled on {_scanSearchState.MeasuredPps:N0} pps."
                                         : "Scan-rate search found no clean rate - see Stage Notes.";
                }
            }
        }

        // The one-button sequence: advance to the next stage when this one's dwell elapsed. The
        // changed stage alters the arm signature, so the NEXT eval re-arms into the new pattern -
        // one frame of overlap, harmless.
        // The stage window counts only once the pattern is actually live: arming, the camera
        // stream catching up and the first swapped frame must not eat the measurement time
        var expectedPhase = ExpectedPhaseFor((CalibrationStage)_stage);
        if (_runAllStages && _sequenceIndex >= 0 && !_stageSeenLive)
        {
            if (_session.CurrentPhase == expectedPhase)
                _stageSeenLive = true;
            else
                _sequenceStageStart = now; // hold the countdown until the session catches up
        }

        // Stage 1's window is the search itself: it advances when the probe ladder concluded,
        // not after a fixed dwell like the other stages.
        var stageWindowElapsed = _stage == (int)CalibrationStage.ScanRate
                                     ? _scanSearchDone
                                     : now - _sequenceStageStart > StageDwellSeconds[Math.Clamp(_sequenceIndex, 0, 3)];
        if (_runAllStages && _sequenceIndex >= 0 && _stageSeenLive && stageWindowElapsed)
        {
            // advance, skipping stages this projector cannot run (fewer than two colours)
            while (_sequenceIndex < SequenceStages.Length - 1)
            {
                _sequenceIndex++;
                _stage = (int)SequenceStages[_sequenceIndex];
                _sequenceStageStart = now;
                _stageSeenLive = false;
                if (StagePossible((CalibrationStage)_stage))
                    break;
            }

            if (!StagePossible((CalibrationStage)_stage))
                _sequenceComplete = true;
            else if (_sequenceIndex == SequenceStages.Length - 1 && !_sequenceComplete)
            {
                // parked on the last stage's window end: done
                if (now - _sequenceStageStart > StageDwellSeconds[_sequenceIndex])
                    _sequenceComplete = true;
            }
        }

        if (_sequenceComplete)
        {
            PublishFrame(LaserCalibrationPatternBuilder.BuildBackgroundFrame(_lastLitPosition));
            _statusLevel = IStatusProvider.StatusLevel.Success;
            _statusMessage = "Calibration sequence complete - results on the outputs.";
            Guidance.Value = "CALIBRATION SEQUENCE COMPLETE - every measurement is on the outputs (corner cut, calibration, colour shifts, gains). Turn Capture off.";
            return;
        }

        var refineSuffix = _galvoRefined && _stage == (int)CalibrationStage.GalvoSweep ? " (refine pass)" : string.Empty;
        var probeSuffix = _stage == (int)CalibrationStage.ScanRate && capturing
            ? $" (probe {(_scanProbePps > 0 ? _scanProbePps.ToString("N0") : "plug") } pps)"
            : string.Empty;
        _session.GuidancePrefix = capturing
            ? (_runAllStages
                  ? $"Stage {_sequenceIndex + 1}/4 {_sequenceStageName(_sequenceIndex)}{refineSuffix}{probeSuffix}: "
                  : $"SCAN RATE{probeSuffix}: ")
            : string.Empty;

        // Camera readback: one request in flight, processed in the TextureReadAccess callback
        _textureReadAccess ??= new TextureReadAccess();
        _textureReadAccess.Update();
        if (!_readPending && texture != null && !texture.IsDisposed)
        {
            if (_readbacksInitiated < 3)
            {
                _readbacksInitiated++;
                Log.Debug($"{nameof(LaserCalibrator)}: initiating readback #{_readbacksInitiated} ({texture.Description.Width}x{texture.Description.Height} {texture.Description.Format}, disposed={texture.IsDisposed})", this);
            }

            if (_textureReadAccess.InitiateReadAndConvert(texture, OnCameraFrame))
                _readPending = true;
        }

        // Watchdog: a capture whose camera stops delivering frames must not keep dwelling on the
        // wall. A stalled loop (device died, USB dropped, exposure frozen) blanks the pattern
        // immediately and holds until frames flow again - the session keeps its place, so a short
        // stall resumes the same step, and the fit still works with whatever was matched.
        var stallSeconds = Math.Clamp(WatchdogSeconds.GetValue(context), 0.5f, 30f);
        var stallFor = now - _lastCameraFrameSeconds;
        if (stallFor > stallSeconds && _lastCameraFrameSeconds > 0)
        {
            PublishFrame(_blankedFrame ??= LaserCalibrationPatternBuilder.BuildBackgroundFrame(_lastLitPosition));
            _statusLevel = IStatusProvider.StatusLevel.Warning;
            _statusMessage = $"Camera stalled {stallFor:0.#} s (limit {stallSeconds:0.#} s) - pattern blanked until frames return.";
            return;
        }

        // Step pacing by wall clock; the frame version moves on step changes AND on the
        // lead-blank gap opening/closing - both change what the projector should show
        _session.AdvanceTime(now, DwellSeconds.GetValue(context));
        if (_session.FrameVersion != _publishedFrameVersion)
        {
            _publishedFrameVersion = _session.FrameVersion;
            PublishFrame(_session.BuildCurrentFrame());
        }

        PublishTelemetry();
    }

    private static LaserCalibrationSession.Phase ExpectedPhaseFor(CalibrationStage stage)
    {
        return stage switch
        {
            CalibrationStage.ScanRate => LaserCalibrationSession.Phase.ScanSquare,
            CalibrationStage.ColorTiming => LaserCalibrationSession.Phase.ColorSquare,
            CalibrationStage.DiodeBalance => LaserCalibrationSession.Phase.Balance,
            _ => LaserCalibrationSession.Phase.Sweep,
        };
    }

    /// <summary>The base rate the scan-rate search starts from: the slowest rate configured on
    /// the plugs bound to the routed output (the same value the output's pipeline resolves), or
    /// the 30 kpps default when nothing is bound or configured.</summary>
    private int ResolvePlugRate(EvaluationContext context)
    {
        var machine = T3.Core.Output.ActiveSetup.Machine;
        var outputId = OutputRef.GetValue(context);
        if (machine == null || outputId == Guid.Empty)
            return 30000;

        var slowest = int.MaxValue;
        foreach (var binding in machine.FindLaserBindings(outputId))
        {
            var plug = machine.FindLaserPlug(binding.PlugId);
            if (plug == null)
                continue;

            var rate = plug.ConfiguredScanRate;
            slowest = Math.Min(slowest, rate == 0 ? 30000 : rate);
        }

        return slowest == int.MaxValue ? 30000 : slowest;
    }

    private bool StagePossible(CalibrationStage stage)
    {
        return stage switch
        {
            CalibrationStage.ColorTiming => _availableChannels >= 2,
            CalibrationStage.DiodeBalance => _availableChannels >= 2,
            _ => true,
        };
    }

    private static string _sequenceStageName(int index)
    {
        return SequenceStages[Math.Clamp(index, 0, 3)] switch
        {
            CalibrationStage.ScanRate => "SCAN RATE",
            CalibrationStage.GalvoSweep => "GALVO SWEEP",
            CalibrationStage.ColorTiming => "COLOUR TIMING",
            _ => "DIODE BALANCE",
        };
    }

    private void OnCameraFrame(TextureReadAccess.ReadRequestItem request)
    {
        _readPending = false;
        var texture = request.CpuAccessTexture;
        if (texture.IsDisposed)
            return;

        // Runs inside TextureReadAccess.Update: an exception here would consume the request with
        // _readPending still true - the op would never read again. Degrade instead, like the
        // readback-failure convention in ImageToLaserPoints.
        try
        {
            ResourceManager.Device.ImmediateContext.MapSubresource(texture, 0, 0, MapMode.Read, MapFlags.None, out var sourceStream);
            try
            {
                var desc = texture.Description;
                var bytesPerPixel = 4;
                var rowPitch = desc.Width * bytesPerPixel;
                var totalBytes = rowPitch * desc.Height;
                if (_stagingBytes.Length < totalBytes)
                    _stagingBytes = new byte[Math.Max(totalBytes, _stagingBytes.Length * 2)];

                sourceStream.Position = 0;
                var readTotal = 0;
                while (readTotal < totalBytes)
                {
                    var readNow = sourceStream.Read(_stagingBytes, readTotal, totalBytes - readTotal);
                    if (readNow <= 0)
                        break;

                    readTotal += readNow;
                }

                _lastCameraWidth = desc.Width;
                _lastCameraHeight = desc.Height;

                // Watchdog freshness = NEW frame content, not readback completion: a camera that
                // died usually leaves its last texture pinned, and the readback would keep
                // "succeeding" on identical bytes forever. Sample-sum over a prime stride is
                // noise-sensitive (real cameras never repeat exactly) and costs ~2k adds.
                var totalBytesL = rowPitch * (long)desc.Height;
                long sample = 0;
                for (var offset = 0; offset < totalBytesL; offset += 97)
                    sample += _stagingBytes[offset];

                var nowSeconds = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
                var frozen = nowSeconds - _lastCameraFrameSeconds > _watchdogSeconds && _lastCameraFrameSeconds > 0;
                _session.SetGuidanceState(cameraConnected: true, cameraFrozen: frozen,
                                          captureOn: true, savedToDatabase: _savedThisCapture);

                var showDebug = _showDebug;
                if (_framesLogged < 3)
                {
                    _framesLogged++;
                    Log.Debug($"{nameof(LaserCalibrator)}: frame readback #{_framesLogged} {desc.Width}x{desc.Height} fmt {desc.Format} showDebug={showDebug} threshold={_thresholdValue}", this);
                }

                if (sample == _lastFrameSample)
                {
                    // Frozen frame (the stream died but the last texture is still delivered):
                    // processing it again would duplicate correspondences and poison the fit -
                    // the watchdog already blanks the pattern on the eval thread.
                    return;
                }

                _lastFrameSample = sample;
                _lastCameraFrameSeconds = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

                _session.TryProcessCameraFrame(_stagingBytes, rowPitch, desc.Width, desc.Height,
                                               _thresholdValue,
                                               new Vector2(_blobAreaMin, _blobAreaMax),
                                               true,
                                               buildDebug: showDebug,
                                               maxDimension: _maxDimension,
                                               autoThreshold: _autoThreshold);
                if (showDebug)
                    UploadDebugTexture();
            }
            finally
            {
                sourceStream.Dispose();
            }
        }
        catch (Exception e)
        {
            // Full exception (not just Message): the intermittent null-Mat cases must name the
            // OpenCV call that threw, or they stay invisible behind the banner
            Log.Debug($"{nameof(LaserCalibrator)}: camera readback failed, keeping the last state: {e.GetType().Name}: {e.Message} @ {e.StackTrace}");
        }
    }

    /// <summary>
    /// Uploads the session's annotated view to the Debug texture output. The texture is recreated
    /// when the processed resolution changes and updated in place otherwise - the same lifecycle
    /// as the frame uploads in CameraCalibrator. Called on the eval thread inside the readback
    /// callback, which is where every other texture-upload op runs its immediate-context work.
    /// </summary>
    private void UploadDebugTexture()
    {
        try
        {
            UploadDebugTextureInner();
        }
        catch (Exception e)
        {
            // A failed upload must not kill the readback callback - the frame processing above it
            // already succeeded. Loud once per session, quiet afterwards.
            if (_debugUploadErrors++ == 0)
                Log.Warning($"{nameof(LaserCalibrator)}: debug texture upload failed - {e.Message}", this);
        }
    }

    private void UploadDebugTextureInner()
    {
        var mat = _session.DebugView;
        if (mat == null || mat.Empty())
        {
            if (_uploadsLogged < 3)
            {
                _uploadsLogged++;
                Log.Debug($"{nameof(LaserCalibrator)}: debug upload skipped - DebugView null/empty (showDebug was on)", this);
            }

            DebugTexture.Value = null;
            return;
        }

        if (_uploadsLogged < 3)
        {
            _uploadsLogged++;
            Log.Debug($"{nameof(LaserCalibrator)}: debug upload #{_uploadsLogged} {mat.Width}x{mat.Height} -> texture", this);
        }

        var needsNew = _debugTexture == null
                       || _debugTexture.Description.Width != mat.Width
                       || _debugTexture.Description.Height != mat.Height;
        var dataPtr = mat.Ptr(0);
        var rowPitch = (int)mat.Step();
        if (needsNew)
        {
            _debugTexture?.Dispose();
            _debugTexture = Texture2D.CreateTexture2D(new Texture2DDescription
                                                          {
                                                              Width = mat.Width,
                                                              Height = mat.Height,
                                                              MipLevels = 1,
                                                              ArraySize = 1,
                                                              Format = Format.B8G8R8A8_UNorm,
                                                              SampleDescription = new SampleDescription(1, 0),
                                                              Usage = ResourceUsage.Default,
                                                              BindFlags = BindFlags.ShaderResource,
                                                          },
                                                      [new DataRectangle(dataPtr, rowPitch)]);
        }
        else if (_debugTexture != null)
        {
            ResourceManager.Device.ImmediateContext.UpdateSubresource(
                new DataBox(dataPtr, rowPitch, 0), _debugTexture);
        }

        DebugTexture.Value = _debugTexture;
    }

    // --------------------------------------------------------------------------------------------
    // Publish
    // --------------------------------------------------------------------------------------------

    /// <summary>Pattern frames republish as the same StructuredList until the step changes - the
    /// frame loops at pump rate, so a fresh list per pull would churn the heap.</summary>
    private void PublishFrame(LaserPoint[] points)
    {
        // Refine pass: the pattern dots are projected THROUGH the first pass's correction, so the
        // second sweep measures what that correction leaves over and the new fit composes on top
        if (_galvoRefined && _refineCalibration is { IsValid: true } && points.Length > 0)
        {
            if (_refineScratch.Length < points.Length)
                _refineScratch = new LaserPoint[points.Length];

            for (var i = 0; i < points.Length; i++)
            {
                var p = points[i];
                var corrected = _refineCalibration.CorrectPoint(new Vector2(p.X, p.Y));
                p.X = Math.Clamp((int)MathF.Round(corrected.X), -32767, 32767);
                p.Y = Math.Clamp((int)MathF.Round(corrected.Y), -32767, 32767);
                _refineScratch[i] = p;
            }

            points = _refineScratch;
        }

        // Pad small frames to a transport-healthy size: the gap and anchor frames are tiny
        // (6-70 points) and some DAC sessions misbehave on sub-chunk frames. The pad holds
        // blanked at the last point's position - invisible, scanners at rest.
        if (points.Length < MinTransportPoints && points.Length > 0)
        {
            var padTo = Math.Min(points.Length + 512, 4000);
            var padded = new LaserPoint[padTo];
            Array.Copy(points, padded, points.Length);
            var last = points[^1];
            for (var i = points.Length; i < padTo; i++)
                padded[i] = LaserPoint.CreateBlanked(last.X, last.Y);
            points = padded;
        }

        for (var i = points.Length - 1; i >= 0; i--)
        {
            if (points[i].R > 0 || points[i].G > 0 || points[i].B > 0)
            {
                _lastLitPosition = new Vector2(points[i].X, points[i].Y);
                break;
            }
        }

        if (_publishedFrame != null && _publishedPoints == points)
        {
            Frame.Value = _publishedFrame;
            return;
        }

        var list = new StructuredList<LaserPoint>(points);
        _publishedFrame = list;
        _publishedPoints = points;
        Frame.Value = list;
    }

    private void PublishTelemetry()
    {
        var phase = _session.CurrentPhase;
        Progress.Value = phase is LaserCalibrationSession.Phase.Done or LaserCalibrationSession.Phase.Failed ? 1f : _session.Progress;
        Detected.Value = _session.LastDetected;
        Matched.Value = _session.MatchedCount;
        Stage.Value = phase.ToString();
        RowsLocked.Value = _session.RowsLocked;
        ThresholdUsed.Value = _session.LastAutoThreshold;
        ColorShiftR.Value = _session.ColorShiftR;
        ColorShiftG.Value = _session.ColorShiftG;
        ColorShiftB.Value = _session.ColorShiftB;
        StageNotes.Value = _session.LastStageNote;
        CornerCutRatio.Value = _session.CornerCutRatio;
        SuggestedGainR.Value = _session.SuggestedGainR;
        SuggestedGainG.Value = _session.SuggestedGainG;
        SuggestedGainB.Value = _session.SuggestedGainB;
        SuggestedScanRate.Value = _scanSearchState.MeasuredPps;

        // Colour results ride into the stored calibration: the DB entry gains the measured shifts
        // and gains, so the output applies them alongside the galvo warp - no manual transfer of
        // numbers to the output card (the driver reads them from the database per frame).
        if (_session.Calibration is { } storedCalibration)
        {
            var attached = false;
            if (_session.ColorTimingMeasured && !_colorAttached)
            {
                storedCalibration.ColorShiftR = (int)MathF.Round(_session.ColorShiftR);
                storedCalibration.ColorShiftG = (int)MathF.Round(_session.ColorShiftG);
                storedCalibration.ColorShiftB = (int)MathF.Round(_session.ColorShiftB);
                _colorAttached = true;
                attached = true;
            }

            if (_session.BalanceMeasured && !_balanceAttached)
            {
                storedCalibration.ColorGainR = _session.SuggestedGainR;
                storedCalibration.ColorGainG = _session.SuggestedGainG;
                storedCalibration.ColorGainB = _session.SuggestedGainB;
                _balanceAttached = true;
                attached = true;
            }

            if (attached && _saveOnSuccess && !string.IsNullOrWhiteSpace(storedCalibration.ModelName))
                LaserDeviceCalibrations.Save(storedCalibration);
        }
        else if (_saveOnSuccess && !string.IsNullOrWhiteSpace(_lastArmSignature.modelName)
                 && (_session.ColorTimingMeasured || _session.BalanceMeasured))
        {
            // Manual single-stage runs (colour timing / balance without a fresh galvo fit in the
            // session): merge the measurements into the model's stored database entry, so they
            // persist the same way the one-button sequence's do.
            if (LaserDeviceCalibrations.TryGet(_lastArmSignature.modelName, out var dbEntry))
            {
                var touched = false;
                if (_session.ColorTimingMeasured && !_colorAttached)
                {
                    dbEntry.ColorShiftR = (int)MathF.Round(_session.ColorShiftR);
                    dbEntry.ColorShiftG = (int)MathF.Round(_session.ColorShiftG);
                    dbEntry.ColorShiftB = (int)MathF.Round(_session.ColorShiftB);
                    _colorAttached = true;
                    touched = true;
                }

                if (_session.BalanceMeasured && !_balanceAttached)
                {
                    dbEntry.ColorGainR = _session.SuggestedGainR;
                    dbEntry.ColorGainG = _session.SuggestedGainG;
                    dbEntry.ColorGainB = _session.SuggestedGainB;
                    _balanceAttached = true;
                    touched = true;
                }

                if (touched)
                    LaserDeviceCalibrations.Save(dbEntry);
            }
        }

        var frozen = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency - _lastCameraFrameSeconds > _watchdogSeconds && _lastCameraFrameSeconds > 0;
        Guidance.Value = _session.ComputeGuidance(_textureConnected, frozen, true,
                                                  _lastArmSignature.modelName, _savedThisCapture);

        var calibration = _session.Calibration;
        if (calibration != null)
        {
            MeanErrorPx.Value = calibration.MeanErrorPx;
            MaxErrorPx.Value = calibration.MaxErrorPx;
            VerifyErrorPx.Value = _session.VerifiedCount > 0 ? _session.VerifyMeanErrorPx : 0f;
        }

        var calibrated = _session.CurrentPhase == LaserCalibrationSession.Phase.Done && calibration != null;
        if (calibration != null && calibrated && Calibration.Value != calibration)
        {
            Calibration.Value = calibration;
            SaveCalibration(calibration);
        }

        // The two-pass galvo refinement the wall taught us: the FIRST sweep runs raw (no
        // correction exists yet - every scanner wobble shows full strength and the fit can be
        // poor). Once it stores, the sequence immediately re-runs the sweep with that correction
        // applied to the projected dots; the second pass then measures what the correction left
        // over, and the refined fit is what gets kept.
        if (_runAllStages && _sequenceIndex >= 0
            && _stage == (int)CalibrationStage.GalvoSweep
            && calibrated && !_galvoRefined)
        {
            if (!_session.VerifyQualityAcceptable)
            {
                // The first pass missed too badly - its correction would displace dots. Drop it
                // (the DB save was gated too) and run the sweep again from scratch, unwarped.
                Calibration.Value = null;
                _galvoRefined = true; // one retry only
                _refineCalibration = null;
                _stageSeenLive = false;
                _session.StartCapture(_lastArmArgs.gridSize, _lastArmArgs.extent, _lastArmArgs.dwell,
                                      _lastArmArgs.intensity, _lastArmArgs.modelName,
                                      _lastCameraWidth, _lastCameraHeight);
                _statusLevel = IStatusProvider.StatusLevel.Warning;
                _statusMessage = "First pass was poor - running a clean second pass.";
            }
            else
            {
                _galvoRefined = true;
                _refineCalibration = calibration;
                _stageSeenLive = false;
                _session.StartCapture(_lastArmArgs.gridSize, _lastArmArgs.extent, _lastArmArgs.dwell,
                                      _lastArmArgs.intensity, _lastArmArgs.modelName,
                                      _lastCameraWidth, _lastCameraHeight);
                _statusLevel = IStatusProvider.StatusLevel.Notice;
                _statusMessage = "First pass stored - refining through the measured correction.";
            }
        }

        // The live status line: phase + the session's issue, or the success summary
        if (_session.CurrentPhase == LaserCalibrationSession.Phase.Done && calibration != null)
        {
            _statusLevel = IStatusProvider.StatusLevel.Success;
            _statusMessage = $"Calibrated '{(calibration.ModelName.Length > 0 ? calibration.ModelName : "unnamed device")}'"
                             + $" - {calibration.SampleCount} dots, mean {calibration.MeanErrorPx:0.#} px, verify {_session.VerifyMeanErrorPx:0.#} px"
                             + (_saveOnSuccess && calibration.ModelName.Length > 0 ? " - saved to the device database." : string.Empty);
        }
        else if (_session.CurrentPhase == LaserCalibrationSession.Phase.Failed)
        {
            _statusLevel = IStatusProvider.StatusLevel.Error;
            _statusMessage = _session.LastIssue ?? "Capture failed.";
        }
        else if (_session.CurrentPhase != LaserCalibrationSession.Phase.Idle)
        {
            _statusLevel = _session.LastIssue != null
                               ? IStatusProvider.StatusLevel.Warning
                               : IStatusProvider.StatusLevel.Notice;
            _statusMessage = $"[{_session.CurrentPhase}] {_session.MatchedCount} dots matched"
                             + (_session.LastIssue != null ? $" - {_session.LastIssue}" : string.Empty);
        }
    }

    /// <summary>Persists a successful fit under the model name - the "add to the device database"
    /// moment of the plan. Without a model name the calibration stays op-local and the status says so.</summary>
    private void SaveCalibration(LaserDeviceCalibration calibration)
    {
        // Never store a fit the verify frame disproved: a terrible first pass must not reach the
        // database (or the applied warp displaces every dot). The refine pass answers it instead.
        if (!_session.VerifyQualityAcceptable)
        {
            Log.Debug(nameof(LaserCalibrator) + ": fit rejected by the verify gate "
                      + "(verify " + _session.VerifyMeanErrorPx.ToString("0.#") + " px vs spacing "
                      + _session.NodeSpacingPx.ToString("0.#") + " px) - refining instead of storing.", this);
            return;
        }

        if (!_saveOnSuccess || string.IsNullOrWhiteSpace(calibration.ModelName))
        {
            if (string.IsNullOrWhiteSpace(calibration.ModelName))
                Log.Debug($"{nameof(LaserCalibrator)}: calibration succeeded but no ModelName - set one to store it in the device database.", this);
            return;
        }

        _savedThisCapture = LaserDeviceCalibrations.Save(calibration);
        if (_savedThisCapture)
        {
            if (_printToLog)
                Log.Debug($"{nameof(LaserCalibrator)}: stored calibration for '{calibration.ModelName}'"
                          + $" (mean {calibration.MeanErrorPx:0.#} px, max {calibration.MaxErrorPx:0.#} px, {calibration.SampleCount} dots)", this);
        }
    }

    // --------------------------------------------------------------------------------------------
    // State
    // --------------------------------------------------------------------------------------------

    private readonly LaserCalibrationSession _session = new();
    private TextureReadAccess? _textureReadAccess;
    private byte[] _stagingBytes = [];
    private bool _readPending;
    private StructuredList? _publishedFrame;
    private LaserPoint[]? _publishedPoints;
    private LaserPoint[]? _blankedFrame;
    private Vector2 _lastLitPosition;
    private double _lastCameraFrameSeconds;
    private long _lastFrameSample = -1;
    private Texture2D? _debugTexture;
    private int _debugUploadErrors;
    private int _framesLogged;
    private int _readbacksInitiated;
    private int _uploadsLogged;
    // Knob values cached on the eval thread each frame (see UpdateCapture) - the readback
    // callback has no context and its .Value reads are stale
    private int _thresholdValue;
    private float _blobAreaMin = 1f;
    private float _blobAreaMax = 4000f;
    private bool _showDebug;
    private bool _printToLog;
    private bool _saveOnSuccess = true;
    private bool _hasRed = true;
    private bool _hasGreen = true;
    private bool _hasBlue = true;
    private int _availableChannels = 3;
    private bool _autoThreshold = true;
    private bool _runAllStages = true;

    /// <summary>Auto-sequence state: the current stage index and when it began (wall seconds).</summary>
    private int _sequenceIndex;
    private double _sequenceStageStart;
    private static readonly double[] StageDwellSeconds = [10.0, 24.0, 6.0, 6.0]; // galvo gets two passes
    private static readonly CalibrationStage[] SequenceStages =
        [CalibrationStage.ScanRate, CalibrationStage.GalvoSweep, CalibrationStage.ColorTiming, CalibrationStage.DiodeBalance];
    /// <summary>The stage actually running (the sequence owns it while RunAllStages is on).</summary>
    private int _stage;
    private int _modeInput;
    private int _maxDimension;
    private bool _textureConnected;
    private float _watchdogSeconds = 2f;
    private bool _savedThisCapture;
    private (int gridSize, int extent, int dwell, int intensity, string modelName, int stage, int scanAttempt) _lastArmSignature;
    private bool _wasCapturing;

    /// <summary>Scan-rate search state: the probe ladder plus what the driver reads from it
    /// (the probed pps while capturing, the conclusion after the capture ends).</summary>
    private readonly ScanRateSearch.State _scanSearchState = new();
    private int _scanProbePps;
    private int _scanAttemptForSignature;
    private double _scanAttemptStart;
    private bool _scanMeasuredThisAttempt;
    private bool _scanSearchDone;
    private bool _colorAttached;
    private bool _balanceAttached;

    /// <summary>True while a calibration capture is running - the driver reads this (through the
    /// interface) to bypass the output's path optimizer, which must not reorder a pattern the
    /// camera is measuring dot-for-dot.</summary>
    public bool IsCalibrationCaptureActive => _captureActive;
    private bool _captureActive;

    /// <summary>The scan-rate search's current probe rate while capturing (0 = the plug's own
    /// rate) - the driver paces the output's pipeline math and live streams at it (through the
    /// interface).</summary>
    int ILaserContentSupplier.RequestedScanRatePps => _captureActive ? _scanProbePps : 0;

    /// <summary>The finished search's conclusion (0 = nothing measured) - the driver writes it
    /// into the bound plugs' rate knob when the capture ends (through the interface).</summary>
    int ILaserContentSupplier.MeasuredScanRatePps => _scanSearchState.MeasuredPps;

    /** An idle calibrator publishes nothing, so the driver must never route it over show content. */
    bool ILaserContentSupplier.IsIdleCalibration => !_captureActive;
    private bool _sequenceComplete;
    private bool _galvoRefined;
    private bool _stageSeenLive;
    private LaserDeviceCalibration? _refineCalibration;
    private LaserPoint[] _refineScratch = [];
    private const int MinTransportPoints = 512;
    private (int gridSize, int extent, int dwell, int intensity, string modelName) _lastArmArgs;
    private int _lastCameraWidth;
    private int _lastCameraHeight;
    private IStatusProvider.StatusLevel _statusLevel = IStatusProvider.StatusLevel.Notice;
    private string? _statusMessage = "Capture off - nothing streams.";
    private int _lastUpdateFrame = -1;
    private int _publishedFrameVersion = -1;
}