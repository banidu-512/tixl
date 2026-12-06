#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using OpenCvSharp;
using T3.Core.DataTypes;
using T3.Core.Output;
using T3.Core.Utils;

namespace Lib.Utils;

/// <summary>
/// The camera-side half of [LaserCalibrator]: drives the row-sweep capture sequence, detects the
/// projected dots in camera frames with OpenCV, and fits the device calibration from the
/// correspondences. One instance per operator; all state is private to one capture.
/// The camera must see the whole pattern; the sweep's temporal order is what makes correspondence
/// robust — the frame index names the grid row, the corner anchor pins the mirror ambiguity, and
/// within a row the dots chain from the previous row's first blob.
/// </summary>
public sealed class LaserCalibrationSession
{
    public enum Phase
    {
        /// <summary>Not capturing; the op streams nothing.</summary>
        Idle = 0,

        /// <summary>Laser dark: the camera's ambient frame gets subtracted from every detection.</summary>
        Background = 1,

        /// <summary>The anchor + row frames in sequence; blobs become correspondences.</summary>
        Sweep = 2,

        /// <summary>The full grid shown once more; the fit predicts each dot, the camera disagrees
        /// where the correction will not hold.</summary>
        Verify = 3,

        /// <summary>Calibration fitted and published.</summary>
        Done = 4,

        /// <summary>The sequence could not produce a usable fit.</summary>
        Failed = 5,

        /// <summary>Streaming the colour square in a loop while the camera reads the per-channel
        /// colour timing (the ColourTiming mode of the calibrator).</summary>
        ColorSquare = 6,

        /// <summary>Streaming the corner square while the camera grades corner rounding at the
        /// current device scan rate (the ScanRate stage).</summary>
        ScanSquare = 7,

        /// <summary>Streaming the R/G/B patches while the camera reads diode balance (the
        /// DiodeBalance stage).</summary>
        Balance = 8,
    }

    public Phase CurrentPhase { get; private set; } = Phase.Idle;

    /// <summary>0..1 through the capture sequence.</summary>
    public float Progress { get; private set; }

    /// <summary>Blobs found in the most recent camera frame (the op's detection output).</summary>
    public int LastDetected { get; private set; }

    /// <summary>Correspondences collected so far (dots matched to grid nodes).</summary>
    public int MatchedCount { get; private set; }

    /// <summary>The last detection/fit problem, for the operator's status line; null when healthy.</summary>
    public string? LastIssue { get; private set; }

    /// <summary>The fitted calibration; null until a capture succeeds.</summary>
    public LaserDeviceCalibration? Calibration { get; private set; }

    /// <summary>Bumped whenever the frame to stream changed its CONTENT (step change, lead-blank
    /// gap opening or closing, new capture): the op republishes when this moves, instead of
    /// rebuilding the list every pump.</summary>
    public int FrameVersion { get; private set; }

    /// <summary>How many sweep steps have locked (the anchor + each grid row), of {gridSize + 1}.</summary>
    public int RowsLocked => _rowMatched.Count(matched => matched);

    /// <summary>Camera-pixel spacing between adjacent dots, as measured on a locked row. MaxValue
    /// until one row locks.</summary>
    public float NodeSpacingPx => _nodeSpacingPx;

    /// <summary>The verify frame's round-trip quality gate: a fit whose corrected commands still
    /// miss the dots by more than a third of the dot spacing must not be stored or applied - that
    /// is the "first round was terrible" case, and the sequence answers it with a refine pass.</summary>
    public bool VerifyQualityAcceptable
    {
        get
        {
            if (VerifiedCount == 0 || float.IsInfinity(_nodeSpacingPx))
                return true; // nothing verified (or no spacing yet): the raw fit stats decide

            return VerifyMeanErrorPx <= _nodeSpacingPx * 0.35f;
        }
    }

    /// <summary>Grid rows + anchor the sweep wants to lock.</summary>
    public int StepsExpected => _gridSize + 1;

    /// <summary>
    /// The one thing to do next, for the debug view's guidance bar and the op's Guidance output.
    /// Camera-connected and camera-frozen come from the op (they are not session state); everything
    /// else reads the capture sequence.
    /// </summary>
    public string ComputeGuidance(bool cameraConnected, bool cameraFrozen, bool captureOn, string modelName, bool saved)
    {
        if (!cameraConnected)
            return GuidancePrefix + "CONNECT A CAMERA: wire a video source (Video Stream Input, Webcam) into Texture In";

        if (cameraFrozen)
            return GuidancePrefix + "CAMERA FROZEN: the view is not changing - keep THIS editor in the foreground, or reconnect the video stream";

        if (!captureOn)
            return GuidancePrefix + "READY: turn Capture on to run the calibration (the pattern goes to the laser)";

        var prefix = GuidancePrefix;

        return CurrentPhase switch
        {
            Phase.Background => prefix + "AMBIENT: measuring the room light - keep the scene still",
            Phase.Sweep when MatchedCount == 0 => prefix + "ANCHOR: the first dot must appear alone - green glow = detected, cyan = locked",
            Phase.Sweep => prefix + $"SWEEP: rows lock automatically - {RowsLocked}/{StepsExpected} locked"
                           + (string.IsNullOrEmpty(LastIssue) ? "" : $"  ({LastIssue})"),
            Phase.Verify => prefix + "VERIFY: grading the corrected aim against the wall",
            Phase.ColorSquare => ColorTimingMeasured
                ? prefix + "COLOUR TIMING measured - R " + ColorShiftR.ToString("+0.#;-0.#") + "  G " + ColorShiftG.ToString("+0.#;-0.#")
                  + "  B " + ColorShiftB.ToString("+0.#;-0.#") + " points (see Colour Shift outputs)"
                : prefix + "COLOUR TIMING: streaming the colour square - keep the camera still until all four corners read",
            Phase.ScanSquare => !ScanRateMeasured
                ? prefix + "SCAN RATE: streaming the corner square - the calibrator probes rates on its own, grading each corner cut"
                : CornerCutRatio <= ScanRateSearch.GoodCut
                    ? prefix + $"SCAN RATE: {CornerCutRatio * 100:0.#}% corner cut at this rate - clean; probing faster"
                    : prefix + $"SCAN RATE: {CornerCutRatio * 100:0.#}% corner cut at this rate - too much; probing slower",
            Phase.Balance => BalanceMeasured
                ? prefix + "DIODE BALANCE measured - set Colour Gain R/G/B on the output card to these gains"
                : prefix + "DIODE BALANCE: streaming R/G/B patches - keep the camera still until all three read",
            Phase.Done => saved
                              ? $"CALIBRATED - stored for '{modelName}'. Turn Capture off to resume shows"
                              : string.IsNullOrWhiteSpace(modelName)
                                  ? "CALIBRATED - set Model Name to store it in the device database"
                                  : "CALIBRATED",
            Phase.Failed => $"{prefix}FAILED: {LastIssue ?? "the fit did not converge"} - fix and turn Capture off/on to retry",
            _ => prefix + "Turn Capture on to start",
        };
    }

    private const int MaxBlobs = 512;

    /// <summary>Detection's default cap: frames larger than this on the long axis are downscaled
    /// first (see <see cref="TryProcessCameraFrame"/>). The op's Resolution input overrides it.</summary>
    public const int MaxProcessDimension = 1024;

    private Vector2[] _grid = [];

    /// <summary>Extra fiducials for the verify frame: the edge midpoints, where galvo bow shows most.</summary>
    private Vector2[] _edgeMidpoints = [];
    private int _gridSize;
    private int _halfExtent;
    private int _dwell;
    private int _intensity;
    private int _samplesPerSide = 160;

    /// <summary>Colour-timing results from the ColorSquare phase: each channel's lag along the
    /// beam path, in points (positive = the channel turns off late and bleeds past corners).</summary>
    public float ColorShiftR { get; private set; }
    public float ColorShiftG { get; private set; }
    public float ColorShiftB { get; private set; }
    public bool ColorTimingMeasured { get; private set; }
    public string ColorTimingNote { get; private set; } = string.Empty;

    /// <summary>Scan-rate stage: the mean corner-cut of the square, as a fraction of the square's
    /// own size (0.02 = corners cut by 2 percent). Rises with the device scan rate.</summary>
    public float CornerCutRatio { get; private set; }

    /// <summary>Scan-rate stage: true when the last measured square was usable.</summary>
    public bool ScanRateMeasured { get; private set; }

    /// <summary>Diode-balance stage: per-channel gain that makes the three diodes read equal on
    /// camera (1 = already equal).</summary>
    public float SuggestedGainR { get; private set; } = 1f;
    public float SuggestedGainG { get; private set; } = 1f;
    public float SuggestedGainB { get; private set; } = 1f;
    public bool BalanceMeasured { get; private set; }
    public string BalanceNote { get; private set; } = string.Empty;

    private readonly List<Vector2> _laserPoints = [];
    private readonly List<Vector2> _cameraPoints = [];

    private byte[]? _backgroundGray;
    private int _backgroundWidth;
    private int _backgroundHeight;
    private double[]? _sumWeightX;
    private double[]? _sumWeightY;
    private double[]? _sumWeight;
    private byte[]? _grayRow;
    private int[]? _labelRow;

    /// <summary>The annotated setup view, rebuilt on demand per processed frame (see BuildDebugView).</summary>
    private Mat? _debugMat;

    /// <summary>The annotated setup view for the op's Debug texture output; null until a frame was
    /// processed with the debug build requested.</summary>
    public Mat? DebugView => _debugMat;

    /// <summary>The most recent stage-specific note (why a stage has not measured, or its result
    /// summary): the scan-rate, colour-timing and balance stages report here.</summary>
    public string LastStageNote { get; private set; } = string.Empty;

    /// <summary>The detection cut the last processed frame actually used (Otsu's pick in auto mode,
    /// the manual Threshold otherwise) - the HUD shows it and the op exposes it.</summary>
    public int LastAutoThreshold { get; private set; }

    /// <summary>Blob positions of the most recent ACCEPTED row frame - the cyan markers on the debug view.</summary>
    private List<Vector2>? _matchedBlobPositions;

    private int _stepIndex = -1;
    private double _stepStartSeconds;
    private double _nowSeconds;

    /// <summary>Dark lead-in at the start of every step and loop stage: the projector flushes
    /// the previous pattern before the new one lights, so the camera never sees both at once.</summary>
    private const double LeadBlankSeconds = 0.35;
    private bool _wasGap;
    private float _nodeSpacingPx = float.MaxValue;
    private bool _verificationDone;
    private string _modelName = string.Empty;
    private int _cameraWidth;
    private int _cameraHeight;
    private Vector2 _anchorCamera;
    private Vector2 _previousRowFirst;
    private bool[] _rowMatched = [];
    private Mat? _diffMat;

    /// <summary>Round-trip stats from the verify frame: the corrected commands' predicted landings
    /// against what the camera actually saw (camera pixels). The MEAN over the matched dots - the
    /// gate compares it against a per-dot spacing fraction, so a sum would reject good fits
    /// harder the bigger the grid. 0 when no verify dots matched.</summary>
    public float VerifyMeanErrorPx => VerifiedCount > 0 ? _verifyErrorSum / VerifiedCount : 0f;
    public float VerifyMaxErrorPx { get; private set; }
    public int VerifiedCount { get; private set; }
    private float _verifyErrorSum;

    // Blob payload of the frame currently being matched
    private readonly List<Vector2> _frameBlobs = [];

    // --------------------------------------------------------------------------------------------
    // Capture sequence
    // --------------------------------------------------------------------------------------------

    /// <summary>Starts a fresh capture: background, corner anchor, one frame per grid row, verify.</summary>
    public void StartCapture(int gridSize, int halfExtent, int dwell, int intensity, string modelName, int cameraWidth, int cameraHeight)
    {
        _gridSize = Math.Clamp(gridSize, 2, 21);
        _halfExtent = Math.Clamp(halfExtent, 2000, LaserCalibrationPatternBuilder.MaxExtent);
        _dwell = Math.Clamp(dwell, 1, LaserCalibrationPatternBuilder.MaxDwell);
        _intensity = Math.Clamp(intensity, 0, 65535);
        _grid = LaserCalibrationPatternBuilder.BuildGrid(_gridSize, _halfExtent);
        _edgeMidpoints = LaserCalibrationPatternBuilder.BuildEdgeMidpoints(_grid, _gridSize);
        _modelName = modelName ?? string.Empty;
        _cameraWidth = cameraWidth;
        _cameraHeight = cameraHeight;
        _nodeSpacingPx = float.MaxValue;

        _laserPoints.Clear();
        _cameraPoints.Clear();
        _backgroundGray = null;
        _rowMatched = new bool[_gridSize + 1];
        _stepIndex = -1;
        _stepStartSeconds = 0;
        _verificationDone = false;
        _verifyErrorSum = 0;
        VerifyMaxErrorPx = 0;
        VerifiedCount = 0;
        MatchedCount = 0;
        LastIssue = null;
        Calibration = null;
        TotalSteps = _gridSize + 2; // background + anchor + rows (verify comes after)
        CurrentPhase = Phase.Background;
        FrameVersion++;
    }

    /// <summary>
    /// Starts the colour-timing capture: the ColourSquare streams in a loop (four sides, four
    /// colours, transitions exactly at corners) while every camera frame is analysed for how far
    /// each channel bleeds past the corners. Results in <see cref="ColorShiftR/G/B"/> (points).
    /// </summary>
    public void StartColorTiming(int halfExtent)
    {
        _halfExtent = Math.Clamp(halfExtent, 2000, LaserCalibrationPatternBuilder.MaxExtent);
        _stepStartSeconds = 0;
        _intensity = Math.Clamp(_intensity, 0, 65535);
        _samplesPerSide = 160;
        _backgroundGray = null;
        MatchedCount = 0;
        LastIssue = null;
        Calibration = null;
        TotalSteps = 1;
        CurrentPhase = Phase.ColorSquare;
        FrameVersion++;
    }

    /// <summary>Starts the scan-rate capture: the corner square streams in a loop at the device's
    /// CURRENT scan rate (set it on the plug card first), and the camera grades the corner cut.</summary>
    public void StartScanRate(int halfExtent, int intensity)
    {
        _halfExtent = Math.Clamp(halfExtent, 2000, LaserCalibrationPatternBuilder.MaxExtent);
        _stepStartSeconds = 0;
        _intensity = Math.Clamp(intensity, 0, 65535);
        _backgroundGray = null;
        MatchedCount = 0;
        LastIssue = null;
        TotalSteps = 1;
        ScanRateMeasured = false;
        CornerCutRatio = 0;
        LastStageNote = string.Empty;
        CurrentPhase = Phase.ScanSquare;
        FrameVersion++;
    }

    /// <summary>Starts the diode-balance capture: R/G/B patches stream in a loop and the camera
    /// reads the per-channel response. Results in <see cref="SuggestedGainR/G/B"/>.</summary>
    public void StartBalance(int halfExtent, int intensity)
    {
        _halfExtent = Math.Clamp(halfExtent, 2000, LaserCalibrationPatternBuilder.MaxExtent);
        _stepStartSeconds = 0;
        _intensity = Math.Clamp(intensity, 0, 65535);
        _backgroundGray = null;
        MatchedCount = 0;
        LastIssue = null;
        TotalSteps = 1;
        CurrentPhase = Phase.Balance;
        FrameVersion++;
    }

    /// <summary>Background + anchor + rows, plus the verify frame at the end.</summary>
    public int TotalSteps { get; private set; }

    /// <summary>Every laser position the verify frame grades: the grid nodes plus the edge
    /// midpoints (the extra fiducials where galvo bow shows most).</summary>
    public IEnumerable<Vector2> VerifyTargets
    {
        get
        {
            foreach (var node in _grid)
                yield return node;
            foreach (var midpoint in _edgeMidpoints)
                yield return midpoint;
        }
    }

    /// <summary>Returns to Idle and forgets the capture in progress (the op's Capture input went off).</summary>
    public void Reset()
    {
        CurrentPhase = Phase.Idle;
        FrameVersion++;
        Progress = 0;
        _stepIndex = -1;
        _rowMatched = [];
        MatchedCount = 0;
        LastIssue = null;
    }

    /// <summary>The laser frame for the current step (builder-made, already safety-clamped).</summary>
    public LaserPoint[] BuildCurrentFrame()
    {
        var frame = BuildPhaseFrame();

        // Lead blank: every step's first moments stream dark, parked AT the first lit point of
        // the upcoming pattern - the projector flushes the previous step's dots and the beam is
        // already sitting where the next frame starts, so no travel line is ever drawn. Without
        // this the wall shows the old row (parked at the field centre) plus a centre-to-dot
        // travel line, and the anchor can never appear alone.
        var inGap = CurrentPhase is Phase.Sweep or Phase.Verify
                        ? _nowSeconds - _stepStartSeconds < LeadBlankSeconds
                        : CurrentPhase is Phase.ScanSquare or Phase.Balance or Phase.ColorSquare
                            ? _nowSeconds - _stepStartSeconds < LeadBlankSeconds * 2
                            : false;
        if (inGap && frame.Length > 0)
        {
            foreach (var p in frame)
            {
                if (p.R > 0 || p.G > 0 || p.B > 0)
                    return LaserCalibrationPatternBuilder.BuildBackgroundFrame(new Vector2(p.X, p.Y));
            }
        }

        return frame;
    }

    private LaserPoint[] BuildPhaseFrame()
    {
        if (CurrentPhase == Phase.Background)
        {
            // Park the galvos ON the anchor position: the background step flows into the anchor
            // frame at the same spot - the beam never travels between them (the user's rule:
            // when there is no new point, stay at the last position)
            var park = _grid.Length > 0 ? _grid[0] : Vector2.Zero;
            return LaserCalibrationPatternBuilder.BuildBackgroundFrame(park);
        }

        if (CurrentPhase == Phase.Sweep)
        {
            // Step 0 re-lights the anchor dot, steps 1.. grid rows
            if (_stepIndex == 0)
                return LaserCalibrationPatternBuilder.BuildSinglePointFrame(_grid[0], _dwell * 2, _intensity);

            var row = _stepIndex - 1;
            if ((uint)row < (uint)_gridSize)
                return LaserCalibrationPatternBuilder.BuildRowFrame(_grid, _gridSize, row, _dwell, _intensity);
        }

        if (CurrentPhase == Phase.Verify)
            return LaserCalibrationPatternBuilder.BuildGridFrame(_grid, _gridSize, _dwell, _intensity, _edgeMidpoints);

        if (CurrentPhase == Phase.ColorSquare)
            return LaserCalibrationPatternBuilder.BuildColorSquareFrame(_halfExtent, _samplesPerSide, _intensity,
                                                                       _hasRed, _hasGreen, _hasBlue);

        if (CurrentPhase == Phase.ScanSquare)
            return LaserCalibrationPatternBuilder.BuildSquareFrame(_halfExtent, 200, _intensity);

        if (CurrentPhase == Phase.Balance)
            return LaserCalibrationPatternBuilder.BuildBalanceFrame(_halfExtent, _intensity, 80,
                                                                    _hasRed, _hasGreen, _hasBlue);

        // Idle/Done/Failed stream nothing
        return [];
    }

    /// <summary>
    /// Advances the sequence by wall time: each step holds for <paramref name="stepSeconds"/> so the
    /// scanner settles and the camera averages over several frames. Returns true when the step
    /// changed (the op re-publishes its laser frame). The fit runs when verify STARTS; the verify
    /// window grades the fitted map.
    /// </summary>
    public bool AdvanceTime(double nowSeconds, double stepSeconds)
    {
        _nowSeconds = nowSeconds;

        // The lead-blank opening/closing changes the streamed content as much as a step does
        var inGap = CurrentPhase switch
        {
            Phase.Sweep or Phase.Verify => nowSeconds - _stepStartSeconds < LeadBlankSeconds,
            Phase.ScanSquare or Phase.Balance or Phase.ColorSquare => nowSeconds - _stepStartSeconds < LeadBlankSeconds * 2,
            _ => false,
        };
        if (inGap != _wasGap)
        {
            _wasGap = inGap;
            FrameVersion++;
        }

        if (CurrentPhase is Phase.Idle or Phase.Done or Phase.Failed
            or Phase.ColorSquare or Phase.ScanSquare or Phase.Balance)
            return false;

        var span = Math.Max(0.05, stepSeconds);
        Progress = (float)Math.Clamp((_stepIndex + 2) / (double)(TotalSteps + 1), 0.0, 1.0);
        if (nowSeconds - _stepStartSeconds < span)
            return false;

        if (CurrentPhase == Phase.Background)
        {
            // No background was captured (camera delivered nothing) - continue without subtraction
            if (_backgroundGray == null)
                LastIssue = "No background frame captured - continuing without ambient subtraction.";

            CurrentPhase = Phase.Sweep;
            _stepIndex = 0;
            _stepStartSeconds = nowSeconds;
            FrameVersion++;
            return true;
        }

        if (CurrentPhase == Phase.Sweep)
        {
            var row = _stepIndex - 1;
            if (_stepIndex >= 0 && row >= _gridSize - 1)
            {
                CurrentPhase = Phase.Verify;
                _stepIndex = 0;
                _stepStartSeconds = nowSeconds;
                FrameVersion++;

                // Fit NOW, from the sweep's own correspondences: the verify frames grade the
                // fitted map's predictions (VerifyFrame needs Calibration), so the fit must
                // exist while the verify pattern is on the wall - fitting only at the phase's
                // end made verification unreachable (the gate never ran and the fit error the
                // op refines against was always zero).
                if (!TryFit(out _, out var fitIssue))
                {
                    LastIssue = fitIssue;
                    CurrentPhase = Phase.Failed;
                }

                return true;
            }

            _stepIndex++;
            _stepStartSeconds = nowSeconds;
            FrameVersion++;
            return true;
        }

        if (CurrentPhase == Phase.Verify)
        {
            // The verify window ends: the fit already exists (made at the phase's start). The
            // op's verify gate + refine pass decide the fit's fate from the graded quality.
            CurrentPhase = Phase.Done;
            _stepStartSeconds = nowSeconds;
            return true;
        }

        return false;
    }

    // --------------------------------------------------------------------------------------------
    // Camera frames: OpenCV detection
    // --------------------------------------------------------------------------------------------

    /// <summary>
    /// Ingests one camera frame (BGRA staging bytes): gray, optional background subtraction,
    /// threshold, connected components with centroids. What happens with the blobs depends on the
    /// phase: Background stores the subtraction reference; Sweep matches them into the current row;
    /// Verify checks the fitted map's predictions. Returns false when the frame was unusable.
    /// </summary>
    public bool TryProcessCameraFrame(byte[] bgra, int rowPitch, int width, int height,
                                      int threshold, Vector2 areaRange, bool subtractBackground,
                                      bool buildDebug = false, int maxDimension = MaxProcessDimension,
                                      bool autoThreshold = false)
    {
        if (width <= 0 || height <= 0 || width > 8192 || height > 8192 || bgra.Length < rowPitch * (long)height)
            return false;

        if (CurrentPhase is Phase.Idle or Phase.Done or Phase.Failed)
            return false;

        if (CurrentPhase is Phase.ScanSquare or Phase.Balance)
        {
            using var src = Mat.FromPixelData(height, width, MatType.CV_8UC4, bgra, rowPitch);
            using var colorSmall = new Mat();
            var dim = Math.Max(width, height);
            if (dim > maxDimension)
            {
                var sc = maxDimension / (float)dim;
                Cv2.Resize(src, colorSmall, new OpenCvSharp.Size((int)MathF.Round(width * sc), (int)MathF.Round(height * sc)), 0, 0, InterpolationFlags.Area);
            }
            else
            {
                src.CopyTo(colorSmall);
            }

            if (CurrentPhase == Phase.ScanSquare)
                RunScanRate(colorSmall, buildDebug);
            else
                RunBalance(colorSmall, buildDebug);

            return true;
        }

        if (CurrentPhase == Phase.ColorSquare)
        {
            using var src = Mat.FromPixelData(height, width, MatType.CV_8UC4, bgra, rowPitch);
            using var colorSmall = new Mat();
            var dim = Math.Max(width, height);
            if (dim > maxDimension)
            {
                var sc = maxDimension / (float)dim;
                Cv2.Resize(src, colorSmall, new OpenCvSharp.Size((int)MathF.Round(width * sc), (int)MathF.Round(height * sc)), 0, 0, InterpolationFlags.Area);
            }
            else
            {
                src.CopyTo(colorSmall);
            }

            RunColorTiming(colorSmall, buildDebug);
            return true;
        }

        LastDetected = 0;
        _frameBlobs.Clear();

        // Process at a capped resolution: a 1080p camera would make every scan walk 2M pixels and
        // the per-frame scratch land in the large-object heap at camera rate. The calibration's
        // pixel units are internal to the fit (homography + residuals + errors all live in the
        // processed space), so a cap costs sub-pixel accuracy only. The op's Resolution input
        // sets the cap; 0 = the default.
        if (maxDimension <= 0)
            maxDimension = MaxProcessDimension;

        var maxDim = Math.Max(width, height);
        var scale = maxDim > maxDimension ? maxDimension / (float)maxDim : 1f;
        var workW = Math.Max(1, (int)MathF.Round(width * scale));
        var workH = Math.Max(1, (int)MathF.Round(height * scale));

        using var bgraMat = Mat.FromPixelData(height, width, MatType.CV_8UC4, bgra, rowPitch);
        using var gray = new Mat();
        if (scale < 1f)
        {
            Cv2.Resize(bgraMat, gray, new OpenCvSharp.Size(workW, workH), 0, 0, InterpolationFlags.Area);
            Cv2.CvtColor(gray, gray, ColorConversionCodes.BGRA2GRAY);
        }
        else
        {
            Cv2.CvtColor(bgraMat, gray, ColorConversionCodes.BGRA2GRAY);
        }

        width = workW;
        height = workH;
        var source = gray;

        if (subtractBackground && _backgroundGray != null
                                && width == _backgroundWidth && height == _backgroundHeight)
        {
            using var background = Mat.FromPixelData(height, width, MatType.CV_8UC1, _backgroundGray, width);
            Cv2.Absdiff(gray, background, _diffMat ??= new Mat());
            source = _diffMat!;
        }

        using var binary = new Mat();
        if (autoThreshold)
        {
            // The cut picks itself per frame: Otsu maximizes the separation between the
            // background-subtracted noise floor and the dots. The computed value lands in the
            // debug HUD and the ThresholdUsed output, so manual mode can start from it.
            using var otsuScratch = new Mat();
            var otsu = (int)Cv2.Threshold(source, otsuScratch, 0, 255,
                                          ThresholdTypes.Binary | ThresholdTypes.Otsu);
            threshold = Math.Clamp(otsu, 10, 240);
            Cv2.Threshold(source, binary, threshold, 255, ThresholdTypes.Binary);
            LastAutoThreshold = threshold;
        }
        else
        {
            Cv2.Threshold(source, binary, threshold, 255, ThresholdTypes.Binary);
            LastAutoThreshold = threshold;
        }

        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        var blobCount = Cv2.ConnectedComponentsWithStats(binary, labels, stats, centroids);
        var blobCentroids = IntensityWeightedCentroids(source, labels, centroids, blobCount, width, height);
        for (var label = 1; label < blobCount; label++)
        {
            var area = stats.At<int>(label, 4);
            if (area < areaRange.X || area > areaRange.Y)
                continue;

            var weighted = blobCentroids[label];
            if (_frameBlobs.Count < MaxBlobs)
                _frameBlobs.Add(weighted);
        }

        LastDetected = _frameBlobs.Count;

        switch (CurrentPhase)
        {
            case Phase.Background:
                StoreBackground(gray);
                break;
            case Phase.Sweep:
                MatchCurrentRow(_frameBlobs);
                break;
            case Phase.Verify:
                VerifyFrame(_frameBlobs);
                break;
        }

        if (buildDebug)
            BuildDebugView(source, binary, threshold, width, height);

        return true;
    }

    /// <summary>
    /// Builds the annotated setup view: the (background-subtracted) camera image, the detection
    /// threshold as a green glow - so the cut is tunable by eye - the accepted blobs in cyan and
    /// the rejected ones in orange, the fitted map's predictions in magenta once a calibration
    /// exists, and a HUD line with the phase and counters. Reuses one Mat; the op uploads it to
    /// its Debug texture output.
    /// </summary>
    // Op-fed state for the guided view (set via SetGuidanceState from UpdateCapture)
    private bool _cameraConnected;
    private bool _cameraFrozen;
    private bool _captureOn;
    private bool _savedToDatabase;

    /// <summary>The op sets this each frame when running the auto sequence, so the guidance bar
    /// and the Guidance output both carry the stage banner ("Stage 2/4 GALVO SWEEP").</summary>
    public string GuidancePrefix { get; set; } = string.Empty;

    private bool _hasRed = true;
    private bool _hasGreen = true;
    private bool _hasBlue = true;
    private int[] _colorSides = [0, 1, 2, 3];
    private int _availableChannelCount = 3;

    /// <summary>Which colour channels this projector actually has (single- and dual-colour lasers
    /// exist). Colour timing and diode balance only measure the channels that exist.</summary>
    public void SetChannels(bool red, bool green, bool blue)
    {
        _hasRed = red;
        _hasGreen = green;
        _hasBlue = blue;
        _availableChannelCount = (red ? 1 : 0) + (green ? 1 : 0) + (blue ? 1 : 0);

        if (_hasRed && _hasGreen && _hasBlue)
            _colorSides = [0, 1, 2, 3]; // R G B W
        else
        {
            var available = new List<int>();
            if (_hasRed) available.Add(0);
            if (_hasGreen) available.Add(1);
            if (_hasBlue) available.Add(2);
            var sides = new List<int>();
            // No channel at all: the colour stages report that they cannot run (StagePossible
            // gates on <2 channels) - leave the sides empty rather than dividing by zero here,
            // which would brick every evaluation with "Update failed".
            while (sides.Count < 4 && available.Count > 0)
                sides.Add(available[sides.Count % available.Count]);
            _colorSides = sides.ToArray();
        }
    }

    /// <summary>Feeds the op-side state the guidance needs (the session cannot see the op's inputs).</summary>
    public void SetGuidanceState(bool cameraConnected, bool cameraFrozen, bool captureOn, bool savedToDatabase)
    {
        _cameraConnected = cameraConnected;
        _cameraFrozen = cameraFrozen;
        _captureOn = captureOn;
        _savedToDatabase = savedToDatabase;
    }

    private void BuildDebugView(Mat source, Mat binary, int threshold, int width, int height)
    {
        _debugMat ??= new Mat();
        using var grayBgra = new Mat();
        Cv2.CvtColor(source, grayBgra, ColorConversionCodes.GRAY2BGRA);
        grayBgra.CopyTo(_debugMat);

        // Green glow where the detection threshold bites: pixels above the cut read as green.
        // Merge takes single-channel mats (B, G, B, A) into a fresh destination - a 4-channel
        // input among them, or a destination aliasing an input, throws OpenCV's size/type error.
        using var zeros = Mat.Zeros(height, width, MatType.CV_8UC1);
        using var greenMask = new Mat();
        Cv2.Merge([zeros, binary, zeros, binary], greenMask);
        Cv2.Max(_debugMat, greenMask, _debugMat);

        // The fitted map's node predictions - the correction quality made visible
        if (Calibration is { IsValid: true })
        {
            foreach (var node in VerifyTargets)
            {
                var predicted = Transform(Calibration.Matrix, node);
                Cv2.Circle(_debugMat, (int)predicted.X, (int)predicted.Y, 9, new Scalar(255, 0, 255, 255), 1, LineTypes.AntiAlias);
            }
        }

        // The blobs this frame's detection accepted: cyan when their row matched, orange when not
        foreach (var blob in _frameBlobs)
        {
            var matched = _matchedBlobPositions != null && _matchedBlobPositions.Count > 0
                              && _matchedBlobPositions.Any(m => Vector2.Distance(m, blob) < 4f);
            var color = matched ? new Scalar(255, 255, 0, 255) : new Scalar(0, 165, 255, 255);
            Cv2.Circle(_debugMat, (int)blob.X, (int)blob.Y, 5, color, 1, LineTypes.AntiAlias);
        }

        DrawGuidanceOverlay(_debugMat, threshold, width, height);
    }

    /// <summary>The guided-setup overlay: the checklist (every precondition with its state), the
    /// per-step lock strip, the progress bar and the one-thing-to-do-next guidance bar.</summary>
    private void DrawGuidanceOverlay(Mat mat, int threshold, int width, int height)
    {
        var white = new Scalar(255, 255, 255, 255);
        var dim = new Scalar(190, 190, 190, 255);
        var green = new Scalar(120, 255, 120, 255);
        var red = new Scalar(90, 90, 255, 255);
        var panel = new Scalar(0, 0, 0, 170);

        var guidance = ComputeGuidance(_cameraConnected, _cameraFrozen, _captureOn, _modelName, _savedToDatabase);

        // Guidance bar, top - the one thing to do next
        var barHeight = 46;
        mat.Rectangle(new OpenCvSharp.Rect(0, 0, width, barHeight), panel, -1);
        Cv2.PutText(mat, guidance, new OpenCvSharp.Point(10, 31), HersheyFonts.HersheySimplex, 0.62,
                    CurrentPhase is Phase.Done ? green : white, 1, LineTypes.AntiAlias);

        // Checklist, top-left under the bar: every precondition and its state
        var fitLabel = Calibration is { IsValid: true } c
                           ? (c.CorrectedMeanErrorPx <= 5f ? $"good ({c.CorrectedMeanErrorPx:0.#} px)" : $"{c.CorrectedMeanErrorPx:0.#} px - consider a retry")
                           : "pending";
        var savedLabel = _savedToDatabase ? _modelName : (string.IsNullOrWhiteSpace(_modelName) ? "no model name" : "not yet");
        (string Label, bool Ok)[] checks =
        [
            ($"camera connected", _cameraConnected),
            ($"stream delivering", !_cameraFrozen && _cameraConnected),
            ($"dots locked {RowsLocked}/{StepsExpected}", RowsLocked >= StepsExpected),
            ($"fit quality {fitLabel}", Calibration is { IsValid: true }),
            ($"saved: {savedLabel}", _savedToDatabase),
        ];
        var y = barHeight + 26;
        foreach (var check in checks)
        {
            Cv2.PutText(mat, (check.Ok ? "[ok]   " : "[    ] ") + check.Label, new OpenCvSharp.Point(10, y),
                        HersheyFonts.HersheySimplex, 0.48, check.Ok ? green : dim, 1, LineTypes.AntiAlias);
            y += 22;
        }

        // Per-step lock strip, bottom-left: one box per sweep step (anchor + rows)
        if (_rowMatched.Length > 0 && CurrentPhase is Phase.Sweep or Phase.Verify)
        {
            const int boxSize = 16;
            var stripY = height - boxSize - 10;
            for (var i = 0; i < _rowMatched.Length; i++)
            {
                var boxColor = _rowMatched[i] ? green : dim;
                Cv2.Rectangle(mat, new OpenCvSharp.Rect(10 + i * (boxSize + 5), stripY, boxSize, boxSize), boxColor, _rowMatched[i] ? -1 : 1);
            }

            var current = Math.Clamp(_stepIndex, 0, _rowMatched.Length - 1);
            Cv2.Rectangle(mat, new OpenCvSharp.Rect(10 + current * (boxSize + 5) - 2, stripY - 2, boxSize + 4, boxSize + 4),
                          white, 1);
        }

        // Progress + threshold readout, bottom-right
        var progressText = $"progress {(int)(Progress * 100)}%   threshold {threshold}   grid {_gridSize}x{_gridSize}";
        var size = Cv2.GetTextSize(progressText, HersheyFonts.HersheySimplex, 0.48, 1, out _);
        Cv2.PutText(mat, progressText, new OpenCvSharp.Point(width - size.Width - 12, height - 14),
                    HersheyFonts.HersheySimplex, 0.48, dim, 1, LineTypes.AntiAlias);
    }

    private string MeanErrorLabel()
    {
        return Calibration is { IsValid: true } c ? $"{c.MeanErrorPx:0.#}px" : string.Empty;
    }

    // ------------------------------------------------------------------------------------------
    // Colour timing: the ColourSquare streams (R/G/B/W sides, transitions exactly at corners)
    // and each camera frame is analysed for how far every channel's colour boundary sits past
    // the corner it should turn at. Four corners per frame, two boundary readings per corner -
    // each channel is measured twice, then averaged.
    // ------------------------------------------------------------------------------------------

    private byte[]? _colorRow;

    /// <summary>Channel indices for the timing masks: R=0, G=1, B=2, W(white)=3.</summary>
    private const int Channels = 4;

    private void RunColorTiming(Mat color, bool buildDebug)
    {
        int w = color.Width;
        int h = color.Height;

        // Luma + Otsu lit mask: the square's pixels against the room
        using var gray = new Mat();
        Cv2.CvtColor(color, gray, ColorConversionCodes.BGRA2GRAY);
        using var lit = new Mat();
        Cv2.Threshold(gray, lit, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);

        // One pass over the lit pixels: per-channel dominance masks + a lit-point sample
        if (_colorRow == null || _colorRow.Length < w * 4)
            _colorRow = new byte[w * 4];
        var litPts = new List<OpenCvSharp.Point>();
        var masks = new Mat[Channels];
        for (var i = 0; i < Channels; i++)
            masks[i] = new Mat(h, w, MatType.CV_8UC1, Scalar.All(0));

        var rowR = new byte[w];
        var rowG = new byte[w];
        var rowB = new byte[w];
        var rowW = new byte[w];
        var litRow = new byte[w];
        var colorPtr = color.Ptr(0);
        var litPtr = lit.Ptr(0);
        var mR = masks[0].Ptr(0);
        var mG = masks[1].Ptr(0);
        var mB = masks[2].Ptr(0);
        var mW = masks[3].Ptr(0);

        for (var y = 0; y < h; y++)
        {
            Marshal.Copy(IntPtr.Add(colorPtr, y * 4 * w), _colorRow, 0, w * 4);
            Marshal.Copy(IntPtr.Add(litPtr, y * w), litRow, 0, w);
            for (var x = 0; x < w; x++)
            {
                if (litRow[x] == 0)
                    continue;

                if ((x & 3) == 0 && litPts.Count < 20000)
                    litPts.Add(new OpenCvSharp.Point(x, y));

                var o = x * 4;
                var b = _colorRow[o];
                var g = _colorRow[o + 1];
                var r = _colorRow[o + 2];
                const int margin = 30;
                if (r > g + margin && r > b + margin)
                    rowR[x] = 255;
                else if (g > r + margin && g > b + margin)
                    rowG[x] = 255;
                else if (b > r + margin && b > g + margin)
                    rowB[x] = 255;
                else if (r > 140 && g > 140 && b > 140)
                    rowW[x] = 255;
            }

            Marshal.Copy(rowR, 0, IntPtr.Add(mR, y * w), w);
            Marshal.Copy(rowG, 0, IntPtr.Add(mG, y * w), w);
            Marshal.Copy(rowB, 0, IntPtr.Add(mB, y * w), w);
            Marshal.Copy(rowW, 0, IntPtr.Add(mW, y * w), w);
            Array.Clear(rowR);
            Array.Clear(rowG);
            Array.Clear(rowB);
            Array.Clear(rowW);
        }

        var measured = MeasureColorTiming(masks, litPts, w, h);

        foreach (var m in masks)
            m.Dispose();

        if (buildDebug)
            BuildColorDebugView(color, measured);
    }

    /// <summary>The square's corners, classified by which two channels meet there, in travel order.</summary>
    private sealed class ColorCorner
    {
        public OpenCvSharp.Point2f Position;
        public int Incoming;
        public int Outgoing;
        public string Label => ChannelName(Incoming) + ">" + ChannelName(Outgoing);
    }

    private static string ChannelName(int channel)
    {
        return channel switch
        {
            0 => "R",
            1 => "G",
            2 => "B",
            3 => "W",
            _ => "?",
        };
    }

    private (float R, float G, float B, string Note) MeasureColorTiming(Mat[] masks, List<OpenCvSharp.Point> litPts, int width, int height)
    {
        if (_availableChannelCount < 2)
        {
            ColorTimingMeasured = false;
            ColorTimingNote = "needs at least two colours - set the Red/Green/Blue checkboxes to what this projector has";
            LastStageNote = ColorTimingNote;
            return (0, 0, 0, ColorTimingNote);
        }

        if (litPts.Count < 150)
        {
            ColorTimingMeasured = false;
            ColorTimingNote = "square not bright enough in view";
            LastStageNote = ColorTimingNote;
            return (0, 0, 0, ColorTimingNote);
        }

        var box = Cv2.MinAreaRect(litPts);
        var corners = box.Points().ToList();
        if (corners.Count != 4)
        {
            ColorTimingMeasured = false;
            ColorTimingNote = "square outline unclear";
            LastStageNote = ColorTimingNote;
            return (0, 0, 0, ColorTimingNote);
        }

        // classify: each corner gets the set of channel masks present around it, matched to the
        // travel-order pairs (R>G) (G>B) (B>W) (W>R)
        var radius = 0.045f * Math.Min(width, height);
        var classified = new ColorCorner[4];
        var usedCorners = new bool[4];
        // Corner k sits between side k-1 and side k (cyclic): the incoming colour is side k-1's,
        // the outgoing is side k's. With a subset laser the sides repeat the available channels.
        var n = _colorSides.Length;
        var pairs = new (int Incoming, int Outgoing)[4];
        for (var i = 0; i < 4; i++)
            pairs[i] = (_colorSides[(i - 1 + n) % n], _colorSides[i]);

        for (var pairIndex = 0; pairIndex < pairs.Length; pairIndex++)
        {
            var (incoming, outgoing) = pairs[pairIndex];
            var bestI = -1;
            var bestScore = -1;
            for (var ci = 0; ci < 4; ci++)
            {
                if (usedCorners[ci])
                    continue;

                var c = corners[ci];
                var scoreIn = ChannelPresence(masks[incoming], c, radius, width, height);
                var scoreOut = ChannelPresence(masks[outgoing], c, radius, width, height);
                var score = Math.Min(scoreIn, scoreOut);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestI = ci;
                }
            }

            if (bestI < 0 || bestScore < 12)
            {
                ColorTimingMeasured = false;
                ColorTimingNote = "corner " + ChannelName(incoming) + ">" + ChannelName(outgoing) + " not readable - check aim/exposure";
                LastStageNote = ColorTimingNote;
                return (0, 0, 0, ColorTimingNote);
            }

            usedCorners[bestI] = true;
            classified[pairIndex] = new ColorCorner { Position = corners[bestI], Incoming = incoming, Outgoing = outgoing };
        }

        // per-edge boundary readings: edge k runs junction k -> junction k+1; its side belongs to
        // the SHARED channel (junction k's outgoing = junction k+1's incoming); the boundary of the
        // previous channel bleeding into it sits at a fraction of the edge - that fraction is the
        // channel's lag in side-lengths, converted to points by the pattern's samples per side.
        var lagPx = new float[Channels];
        var lagCount = new int[Channels];
        var samples = 64;

        for (var k = 0; k < 4; k++)
        {
            var from = classified[k];
            var to = classified[(k + 1) & 3];
            var incoming = from.Outgoing; // the side's own colour
            var previous = from.Incoming; // the colour that should have ended at this corner
            var edgeLen = Vector2.Distance(new Vector2(from.Position.X, from.Position.Y),
                                           new Vector2(to.Position.X, to.Position.Y));
            if (edgeLen < 20)
                continue;

            var walks = SampleEdge(masks, from.Position, to.Position, samples, width, height);

            var prevEnd = PresenceEnd(walks[previous], samples);
            var ownStart = PresenceStart(walks[incoming], samples);
            if (prevEnd < 0 || ownStart < 0)
                continue;

            var boundary = (prevEnd + ownStart) * 0.5f / samples; // 0..1 of the edge
            var shiftPx = boundary * edgeLen;
            lagPx[previous] += shiftPx;
            lagCount[previous]++;
            lagPx[incoming] += shiftPx;
            lagCount[incoming]++;
        }

        var lagR = lagCount[0] > 0 ? lagPx[0] / lagCount[0] : 0f;
        var lagG = lagCount[1] > 0 ? lagPx[1] / lagCount[1] : 0f;
        var lagB = lagCount[2] > 0 ? lagPx[2] / lagCount[2] : 0f;
        ColorTimingMeasured = lagCount[0] > 0 && lagCount[1] > 0 && lagCount[2] > 0;
        var sideLen = AverageSideLength(classified);
        var pxPerPoint = sideLen / _samplesPerSide;
        ColorShiftR = lagR / pxPerPoint;
        ColorShiftG = lagG / pxPerPoint;
        ColorShiftB = lagB / pxPerPoint;
        ColorTimingNote = ColorTimingMeasured
                              ? "R " + ColorShiftR.ToString("+0.#;-0.#") + "  G " + ColorShiftG.ToString("+0.#;-0.#")
                                + "  B " + ColorShiftB.ToString("+0.#;-0.#") + " points"
                              : "some corners unreadable - values incomplete";
        LastStageNote = ColorTimingNote;
        return (ColorShiftR, ColorShiftG, ColorShiftB, ColorTimingNote);
    }

    /// <summary>Count of mask pixels in a disc around a point (nearest-neighbour sampling).</summary>
    private static int ChannelPresence(Mat mask, OpenCvSharp.Point2f center, float radius, int width, int height)
    {
        var count = 0;
        var cx = (int)center.X;
        var cy = (int)center.Y;
        var r = (int)radius;
        var basePtr = mask.Ptr(0);
        for (var y = Math.Max(0, cy - r); y <= Math.Min(height - 1, cy + r); y++)
        {
            for (var x = Math.Max(0, cx - r); x <= Math.Min(width - 1, cx + r); x++)
            {
                var dx = x - cx;
                var dy = y - cy;
                if (dx * dx + dy * dy > r * r)
                    continue;

                var v = Marshal.ReadByte(IntPtr.Add(basePtr, y * width + x));
                if (v != 0)
                    count++;
            }
        }

        return count;
    }

    /// <summary>Samples the four channel masks along the edge between two points.</summary>
    private static byte[][] SampleEdge(Mat[] masks, OpenCvSharp.Point2f from, OpenCvSharp.Point2f to, int samples, int width, int height)
    {
        var result = new byte[Channels][];
        for (var i = 0; i < Channels; i++)
            result[i] = new byte[samples];

        var basePtrs = new IntPtr[Channels];
        for (var i = 0; i < Channels; i++)
            basePtrs[i] = masks[i].Ptr(0);

        for (var s = 0; s < samples; s++)
        {
            var t = s / (float)(samples - 1);
            var x = Math.Clamp((int)MathF.Round(from.X + (to.X - from.X) * t), 0, width - 1);
            var y = Math.Clamp((int)MathF.Round(from.Y + (to.Y - from.Y) * t), 0, height - 1);
            for (var i = 0; i < Channels; i++)
                result[i][s] = Marshal.ReadByte(IntPtr.Add(basePtrs[i], y * width + x));
        }

        return result;
    }

    /// <summary>Last sample index where the mask is lit, or -1 when never lit (searches the first half).</summary>
    private static int PresenceEnd(byte[] walk, int samples)
    {
        var last = -1;
        for (var s = 0; s <= samples / 2; s++)
        {
            if (walk[s] != 0)
                last = s;
        }

        return last;
    }

    /// <summary>First sample index where the mask is lit, or -1 when never lit (searches the first half).</summary>
    private static int PresenceStart(byte[] walk, int samples)
    {
        for (var s = 0; s <= samples / 2; s++)
        {
            if (walk[s] != 0)
                return s;
        }

        return -1;
    }

    private static float AverageSideLength(ColorCorner[] classified)
    {
        var total = 0f;
        for (var k = 0; k < 4; k++)
        {
            var a = classified[k].Position;
            var b = classified[(k + 1) & 3].Position;
            total += Vector2.Distance(new Vector2(a.X, a.Y), new Vector2(b.X, b.Y));
        }

        return total / 4f;
    }

    /// <summary>
    /// Scan-rate stage: the square streams at the device's current rate; the camera measures how
    /// far each drawn corner is cut below its ideal position. The cut grows with the rate - the
    /// highest rate with an acceptable cut is the scanner's clean operating point.
    /// </summary>
    private void RunScanRate(Mat color, bool buildDebug)
    {
        using var gray = new Mat();
        Cv2.CvtColor(color, gray, ColorConversionCodes.BGRA2GRAY);
        using var lit = new Mat();
        Cv2.Threshold(gray, lit, 0, 255, ThresholdTypes.Binary | ThresholdTypes.Otsu);

        var pts = new List<OpenCvSharp.Point>();
        var litPtr = lit.Ptr(0);
        int w = color.Width, h = color.Height;
        var litRow = new byte[w];

        // The square only: connected components first, because ANY stray lit pixel elsewhere in
        // the camera view (bloom, ambient, reflections) inflates the min-area rectangle and puts
        // its corners in empty space - a constant fake corner cut that rate changes cannot move
        // (the live rig showed a 14% plateau from exactly this). The largest component is the
        // square; everything else is noise the metric must ignore.
        using var labels = new Mat();
        using var stats = new Mat();
        using var centroids = new Mat();
        var componentCount = Cv2.ConnectedComponentsWithStats(lit, labels, stats, centroids);
        var largestLabel = 0;
        var largestArea = 0;
        for (var i = 1; i < componentCount; i++)
        {
            var area = stats.At<int>(i, (int)ConnectedComponentsTypes.Area);
            if (area > largestArea)
            {
                largestArea = area;
                largestLabel = i;
            }
        }

        var compLeft = stats.At<int>(largestLabel, (int)ConnectedComponentsTypes.Left);
        var compTop = stats.At<int>(largestLabel, (int)ConnectedComponentsTypes.Top);
        var compWidth = stats.At<int>(largestLabel, (int)ConnectedComponentsTypes.Width);
        var compHeight = stats.At<int>(largestLabel, (int)ConnectedComponentsTypes.Height);

        for (var y = 0; y < h; y++)
        {
            Marshal.Copy(IntPtr.Add(litPtr, y * w), litRow, 0, w);
            for (var x = 0; x < w; x++)
            {
                var inComponent = x >= compLeft && x < compLeft + compWidth
                                  && y >= compTop && y < compTop + compHeight;
                if (litRow[x] != 0 && inComponent && (x & 3) == 0 && (y & 3) == 0 && pts.Count < 20000)
                    pts.Add(new OpenCvSharp.Point(x, y));
            }
        }

        if (pts.Count < 150)
        {
            ScanRateMeasured = false;
            CornerCutRatio = 0;
            ColorTimingNote = "square not visible - check aim";
            LastStageNote = ColorTimingNote;
            if (buildDebug)
            {
                _debugMat ??= new Mat();
                color.CopyTo(_debugMat);
            }

            return;
        }

        var box = Cv2.MinAreaRect(pts);
        var corners = box.Points().ToList();
        if (corners.Count != 4)
        {
            ScanRateMeasured = false;
            CornerCutRatio = 0;
            if (buildDebug)
            {
                _debugMat ??= new Mat();
                color.CopyTo(_debugMat);
            }

            return;
        }

        // corner cut: how far the drawn path stays away from each ideal corner (the fill
        // distance along the diagonal), as a fraction of the mean side length. A chamfer of
        // size c sits at c/sqrt(2) from the corner, so the fraction converts back to the chamfer.
        var sideLen = 0f;
        for (var k = 0; k < 4; k++)
        {
            var a = corners[k];
            var b = corners[(k + 1) & 3];
            sideLen += Vector2.Distance(new Vector2(a.X, a.Y), new Vector2(b.X, b.Y));
        }

        sideLen /= 4f;
        var searchRadius = sideLen * 0.3f;
        var cutDistance = 0f;
        for (var k = 0; k < 4; k++)
        {
            var c = corners[k];
            var nearest = float.MaxValue;
            foreach (var pt in pts)
            {
                var dx = pt.X - c.X;
                var dy = pt.Y - c.Y;
                var d = dx * dx + dy * dy;
                if (d < nearest)
                    nearest = d;
            }

            nearest = MathF.Sqrt(nearest);
            if (nearest > searchRadius)
                nearest = searchRadius; // the corner region is empty beyond this - treat as the cap
            cutDistance += nearest;
        }

        cutDistance /= 4f;
        var cut = Math.Clamp(cutDistance * 1.4142f / sideLen, 0f, 1f);

        CornerCutRatio = cut;
        ScanRateMeasured = true;
        LastStageNote = $"corner cut {cut * 100f:0.0}%";

        if (buildDebug)
        {
            _debugMat ??= new Mat();
            color.CopyTo(_debugMat);
            for (var k = 0; k < 4; k++)
            {
                var a = corners[k];
                var b = corners[(k + 1) & 3];
                Cv2.Line(_debugMat, (int)a.X, (int)a.Y, (int)b.X, (int)b.Y, new Scalar(255, 255, 0, 255), 1, LineTypes.AntiAlias);
            }

            var quality = cut <= 0.02f ? "good" : cut <= 0.05f ? "acceptable" : "too much";
            var hud = $"corner cut {cut * 100f:0.0}% of size ({quality}) at the current rate"
                      + "   lower the rate until this reads good";
            Cv2.PutText(_debugMat, hud, new OpenCvSharp.Point(10, color.Height - 14),
                        HersheyFonts.HersheySimplex, 0.5, cut <= 0.02f ? greenDebug : orangeDebug, 1, LineTypes.AntiAlias);
            DrawGuidanceOverlay(_debugMat, 0, color.Width, color.Height);
        }
    }

    private readonly Scalar greenDebug = new(120, 255, 120, 255);
    private readonly Scalar orangeDebug = new(0, 165, 255, 255);

    /// <summary>
    /// Diode-balance stage: R/G/B patches stream; the camera reads each patch's mean colour and
    /// derives the per-channel gains that equalise the three diodes on camera.
    /// </summary>
    private void RunBalance(Mat color, bool buildDebug)
    {
        int w = color.Width, h = color.Height;

        // Per-channel dominance means: for every pixel where one channel clearly dominates, that
        // pixel belongs to that channel's patch - no position assumptions, so the patches can sit
        // anywhere the camera sees the field. The mean of the DOMINANT channel's own value over
        // its pixels is the patch's on-camera response.
        var colorPtr = color.Ptr(0);
        var row = new byte[w * 4];
        var sumResponse = new double[3];
        var count = new int[3];
        const int margin = 25;
        const int floor = 40;

        for (var y = 0; y < h; y++)
        {
            Marshal.Copy(IntPtr.Add(colorPtr, y * 4 * w), row, 0, w * 4);
            for (var x = 0; x < w; x++)
            {
                var o = x * 4;
                var b = row[o];
                var g = row[o + 1];
                var r = row[o + 2];
                if (r > g + margin && r > b + margin && r > floor)
                {
                    sumResponse[0] += r;
                    count[0]++;
                }
                else if (g > r + margin && g > b + margin && g > floor)
                {
                    sumResponse[1] += g;
                    count[1]++;
                }
                else if (b > r + margin && b > g + margin && b > floor)
                {
                    sumResponse[2] += b;
                    count[2]++;
                }
            }
        }

        var meanR = count[0] > 60 ? sumResponse[0] / count[0] : 0;
        var meanG = count[1] > 60 ? sumResponse[1] / count[1] : 0;
        var meanB = count[2] > 60 ? sumResponse[2] / count[2] : 0;
        var lit = Math.Min(meanR, Math.Min(meanG, meanB));
        if (lit < 12)
        {
            BalanceMeasured = false;
            BalanceNote = "patches not bright enough in view (need all three colours clearly)";
            LastStageNote = BalanceNote;
            if (buildDebug)
            {
                _debugMat ??= new Mat();
                color.CopyTo(_debugMat);
            }

            return;
        }

        SuggestedGainR = (float)(lit / meanR);
        SuggestedGainG = (float)(lit / meanG);
        SuggestedGainB = (float)(lit / meanB);
        BalanceMeasured = true;
        BalanceNote = $"R x{SuggestedGainR:0.00}  G x{SuggestedGainG:0.00}  B x{SuggestedGainB:0.00}";
        LastStageNote = BalanceNote;

        if (buildDebug)
        {
            _debugMat ??= new Mat();
            color.CopyTo(_debugMat);
            var hud = "diode balance " + (BalanceMeasured ? "measured: " : "") + BalanceNote
                      + "   set Colour Gain R/G/B to these values";
            Cv2.PutText(_debugMat, hud, new OpenCvSharp.Point(10, color.Height - 14),
                        HersheyFonts.HersheySimplex, 0.5, dimDebug, 1, LineTypes.AntiAlias);
            DrawGuidanceOverlay(_debugMat, 0, color.Width, color.Height);
        }
    }

    private readonly Scalar dimDebug = new(190, 190, 190, 255);

    private void BuildColorDebugView(Mat color, (float R, float G, float B, string Note) measured)
    {
        if (_debugMat == null)
            return;

        color.CopyTo(_debugMat);

        var white = new Scalar(255, 255, 255, 255);
        var dim = new Scalar(190, 190, 190, 255);
        var green = new Scalar(120, 255, 120, 255);

        var guidance = ComputeGuidance(_cameraConnected, _cameraFrozen, _captureOn, _modelName, _savedToDatabase);
        _debugMat.Rectangle(new OpenCvSharp.Rect(0, 0, color.Width, 46), new Scalar(0, 0, 0, 170), -1);
        Cv2.PutText(_debugMat, guidance, new OpenCvSharp.Point(10, 31), HersheyFonts.HersheySimplex, 0.62,
                    ColorTimingMeasured ? green : white, 1, LineTypes.AntiAlias);

        var hud = "colour timing " + (ColorTimingMeasured ? "measured: " : "") + ColorTimingNote
                  + "   thr " + LastAutoThreshold;
        Cv2.PutText(_debugMat, hud, new OpenCvSharp.Point(10, color.Height - 14),
                    HersheyFonts.HersheySimplex, 0.5, dim, 1, LineTypes.AntiAlias);
    }

    private void StoreBackground(Mat gray)
    {
        // Keep the FIRST background of the step: frames later in the window only overwrite it when
        // the op re-arms the step (a re-capture restarts the sequence anyway)
        if (_backgroundGray != null)
            return;

        var w = gray.Width;
        var h = gray.Height;
        if (_backgroundGray == null || _backgroundGray.Length < w * h)
            _backgroundGray = new byte[w * h];

        // Row-wise copy into the reused buffer - Mat.GetArray would allocate a fresh array
        // (large-object-heap churn at camera rate) for every background frame
        if (!CopyGrayRows(gray, _backgroundGray, w, h))
        {
            LastIssue = "Background frame could not be read.";
            return;
        }

        _backgroundWidth = w;
        _backgroundHeight = h;
    }

    /// <summary>Copies a CV_8UC1 mat into <paramref name="destination"/> row by row (reused
    /// buffers, no per-frame allocation). False when the mat's shape is unusable.</summary>
    private static bool CopyGrayRows(Mat gray, byte[] destination, int width, int height)
    {
        if (gray.Width != width || gray.Height != height || destination.Length < width * (long)height)
            return false;

        var basePtr = gray.Ptr(0);
        if (basePtr == IntPtr.Zero)
            return false;

        for (var y = 0; y < height; y++)
            Marshal.Copy(IntPtr.Add(basePtr, y * width), destination, y * width, width);

        return true;
    }

    /// <summary>
    /// Intensity-weighted centroids per connected component: one scan over the (post-subtraction)
    /// gray image accumulates x·weight, y·weight and weight per label, so a blob whose brightness
    /// falls off toward one side reports the centroid its light distribution implies, not the
    /// geometric middle of its threshold mask. The plan's centroid rule. Scratch arrays are reused
    /// across frames. Falls back to the geometric centroids when the mats cannot be read as arrays.
    /// </summary>
    private Vector2[] IntensityWeightedCentroids(Mat source, Mat labels, Mat geometric, int blobCount, int width, int height)
    {
        var centroids = new Vector2[blobCount];
        var basePtr = source.Ptr(0);
        var labelPtr = labels.Ptr(0);
        if (basePtr == IntPtr.Zero || labelPtr == IntPtr.Zero || labels.Width != width || labels.Height != height)
        {
            for (var label = 1; label < blobCount; label++)
                centroids[label] = new Vector2((float)geometric.At<double>(label, 0), (float)geometric.At<double>(label, 1));

            return centroids;
        }

        var sumWeightX = _sumWeightX;
        var sumWeightY = _sumWeightY;
        var sumWeight = _sumWeight;
        if (sumWeightX == null || sumWeightX.Length < blobCount
                                 || sumWeightY == null || sumWeightY.Length < blobCount
                                 || sumWeight == null || sumWeight.Length < blobCount)
        {
            sumWeightX = _sumWeightX = new double[blobCount];
            sumWeightY = _sumWeightY = new double[blobCount];
            sumWeight = _sumWeight = new double[blobCount];
        }
        else
        {
            Array.Clear(sumWeightX, 0, blobCount);
            Array.Clear(sumWeightY, 0, blobCount);
            Array.Clear(sumWeight, 0, blobCount);
        }

        // Row-wise Marshal copies into reused buffers: GetArray would allocate a fresh gray[]
        // and an int[] of width*height (a large-object-heap hit) on every camera frame
        if (_grayRow == null || _grayRow.Length < width)
            _grayRow = new byte[width];
        if (_labelRow == null || _labelRow.Length < width)
            _labelRow = new int[width];

        for (var y = 0; y < height; y++)
        {
            Marshal.Copy(IntPtr.Add(basePtr, y * width), _grayRow, 0, width);
            Marshal.Copy(IntPtr.Add(labelPtr, y * 4 * width), _labelRow, 0, width);
            var rowBase = y * width;
            for (var x = 0; x < width; x++)
            {
                var weight = _grayRow[x];
                if (weight == 0)
                    continue;

                var label = _labelRow[x];
                sumWeightX[label] += x * weight;
                sumWeightY[label] += y * weight;
                sumWeight[label] += weight;
            }
        }

        for (var label = 0; label < blobCount; label++)
        {
            var w = sumWeight[label];
            if (w > 0)
            {
                centroids[label] = new Vector2((float)(sumWeightX[label] / w), (float)(sumWeightY[label] / w));
                continue;
            }

            // No lit pixel in the label's area (shouldn't happen - components exist only where the
            // binary is set): fall back to the geometric centroid
            centroids[label] = new Vector2((float)geometric.At<double>(label, 0), (float)geometric.At<double>(label, 1));
        }

        return centroids;
    }

    /// <summary>
    /// Row matching: the sweep order names the row; within it, blobs sort along their spread axis,
    /// sign-chained from the previous row's first blob so any camera roll keeps a consistent order.
    /// Only an exact dot count accepts the frame - extra blobs mean noise or a misaimed camera, and
    /// the next frame of the same step gets another chance.
    /// </summary>
    private void MatchCurrentRow(List<Vector2> blobs)
    {
        if (_rowMatched[_stepIndex])
            return;

        var expectedCount = _stepIndex == 0 ? 1 : _gridSize;
        if (blobs.Count != expectedCount)
        {
            LastIssue = _stepIndex == 0
                            ? "Anchor dot not isolated in view - clear the line of sight or lower the detection threshold."
                            : $"Row shows {blobs.Count} dots instead of {_gridSize} - adjust threshold or camera.";
            _matchedBlobPositions = null;
            return;
        }

        List<Vector2> ordered;
        if (_stepIndex == 0)
        {
            // The anchor IS grid node 0
            ordered = blobs;
            _anchorCamera = blobs[0];
        }
        else
        {
            ordered = SortRowBlobs(blobs, _stepIndex == 1 ? _anchorCamera : _previousRowFirst);
            if (ordered.Count == _gridSize)
            {
                _previousRowFirst = ordered[0];
                // Row extent ÷ (N-1): the camera-pixel spacing the verify gate scales with
                _nodeSpacingPx = Vector2.Distance(ordered[0], ordered[^1]) / (_gridSize - 1);
            }
        }

        var row = _stepIndex - 1;
        for (var x = 0; x < ordered.Count; x++)
        {
            _laserPoints.Add(row < 0 ? _grid[0] : _grid[row * _gridSize + x]);
            _cameraPoints.Add(ordered[x]);
        }

        MatchedCount = _cameraPoints.Count;
        _rowMatched[_stepIndex] = true;
        _matchedBlobPositions = blobs.ToList();
        LastIssue = null;
    }

    /// <summary>
    /// Sorts a row's blobs along their spread axis (the row direction under any camera pose), then
    /// flips the order so it starts nearest <paramref name="chainFrom"/> - the previous row's first
    /// dot, or the anchor's position for the first row. Rows are adjacent and their first dots are
    /// cross-row neighbors, so the chain tolerates arbitrary camera roll.
    /// </summary>
    private List<Vector2> SortRowBlobs(List<Vector2> blobs, Vector2 chainFrom)
    {
        // Spread axis: covariance major direction of the blob set
        var mx = 0f;
        var my = 0f;
        foreach (var b in blobs)
        {
            mx += b.X;
            my += b.Y;
        }

        mx /= blobs.Count;
        my /= blobs.Count;
        var sxx = 0f;
        var syy = 0f;
        var sxy = 0f;
        foreach (var b in blobs)
        {
            sxx += (b.X - mx) * (b.X - mx);
            syy += (b.Y - my) * (b.Y - my);
            sxy += (b.X - mx) * (b.Y - my);
        }

        var angle = 0.5f * MathF.Atan2(2f * sxy, sxx - syy);
        var dirX = MathF.Cos(angle);
        var dirY = MathF.Sin(angle);

        blobs.Sort((a, b) => ((a.X - mx) * dirX + (a.Y - my) * dirY).CompareTo((b.X - mx) * dirX + (b.Y - my) * dirY));
        if (Vector2.Distance(blobs[0], chainFrom) > Vector2.Distance(blobs[^1], chainFrom))
            blobs.Reverse();

        return blobs;
    }

    /// <summary>
    /// Verify frames are matched by the fitted map's own prediction: each blob takes the nearest
    /// expected position, and predictions farther than a third of the node spacing stay unmatched -
    /// that gap is exactly what the verification exists to report.
    /// </summary>
    private void VerifyFrame(List<Vector2> blobs)
    {
        if (_verificationDone || Calibration == null)
            return;

        // The step's lead-blank gap streams a blanked frame first: a verify measurement taken
        // there grades the empty wall (0 blobs -> 0 verified) and latches, so the lit verify
        // dots arriving after the gap would be ignored. Wait until at least half the expected
        // dots are visible before grading - also skips half-cropped fields. (_grid.Length +
        // _edgeMidpoints.Length is VerifyTargets' count without re-enumerating the iterator.)
        var targetCount = _grid.Length + _edgeMidpoints.Length;
        if (blobs.Count < targetCount / 2)
            return;

        foreach (var node in VerifyTargets)
        {
            var predicted = Transform(Calibration.Matrix, node);
            var bestDistance = float.MaxValue;
            var best = -1;
            for (var i = 0; i < blobs.Count; i++)
            {
                var d = Vector2.Distance(blobs[i], predicted);
                if (d < bestDistance)
                {
                    bestDistance = d;
                    best = i;
                }
            }

            if (best < 0 || bestDistance > _nodeSpacingPx * 0.45f)
                continue;

            // The corrected command should land the beam on the same spot the raw pattern did
            var command = Calibration.CorrectPoint(node);
            var landed = Transform(Calibration.Matrix, command);
            var error = Vector2.Distance(landed, blobs[best]);
            _verifyErrorSum += error;
            VerifyMaxErrorPx = MathF.Max(VerifyMaxErrorPx, error);
            VerifiedCount++;
        }

        _verificationDone = true;
    }

    /// <summary>
    /// Fits the calibration from the sweep's correspondences: RANSAC homography through OpenCV
    /// (the plan's DLT + LM under the hood), then the residual grid from what it fails to explain.
    /// Returns false with a user-facing reason when the data cannot carry a fit.
    /// </summary>
    public bool TryFit(out LaserDeviceCalibration? calibration, out string error)
    {
        calibration = null;
        error = string.Empty;
        if (_cameraPoints.Count < 8)
        {
            error = $"Only {MatchedCount} dots matched - the camera must see every row's dots isolated.";
            return false;
        }

        using var laserMat = new Mat(_laserPoints.Count, 1, MatType.CV_32FC2);
        using var cameraMat = new Mat(_cameraPoints.Count, 1, MatType.CV_32FC2);
        for (var i = 0; i < _laserPoints.Count; i++)
        {
            laserMat.Set(i, 0, new Vec2f(_laserPoints[i].X, _laserPoints[i].Y));
            cameraMat.Set(i, 0, new Vec2f(_cameraPoints[i].X, _cameraPoints[i].Y));
        }

        using var mask = new Mat();
        var homography = Cv2.FindHomography(laserMat, cameraMat,
                                            HomographyMethods.Ransac, 3.0, mask);
        if (homography == null || homography.Empty())
        {
            error = "The homography fit failed - the dot pattern may be mirrored or flat in view.";
            return false;
        }

        if (homography.Rows != 3 || homography.Cols != 3)
        {
            error = "The homography solve returned an unexpected shape.";
            return false;
        }

        if (!homography.GetArray(out double[] matrix))
        {
            error = "The homography values could not be read.";
            return false;
        }

        // Count inliers from the RANSAC mask
        if (!mask.GetArray(out byte[] maskValues))
        {
            error = "The fit's inlier mask could not be read.";
            return false;
        }

        var inliers = 0;
        foreach (var value in maskValues)
        {
            if (value != 0)
                inliers++;
        }

        if (inliers < Math.Max(8, _cameraPoints.Count * 6 / 10))
        {
            error = $"Only {inliers} of {_cameraPoints.Count} dots agree on one mapping - unstable detection.";
            return false;
        }

        // Residuals per grid node: what the projective map leaves unexplained (galvo bow, lens)
        var calibrationOut = new LaserDeviceCalibration
                                 {
                                     ModelName = _modelName,
                                     GridSize = _gridSize,
                                     Matrix = matrix,
                                     SampleCount = inliers,
                                     TimestampUtc = DateTime.UtcNow,
                                 };
        BuildResiduals(homography, calibrationOut, maskValues);
        calibration = calibrationOut;
        Calibration = calibrationOut;
        return true;
    }

    /// <summary>
    /// Residual grid + error stats: at each grid node the projective map misses the observed
    /// centroid by the residual (camera pixels), and the corrected command's predicted landing
    /// grades the correction itself.
    /// </summary>
    private void BuildResiduals(Mat homography, LaserDeviceCalibration calibrationOut, byte[] inlierMask)
    {
        var n = _gridSize;
        var residuals = new float[n * n * 2];
        double m0 = calibrationOut.Matrix[0], m1 = calibrationOut.Matrix[1], m2 = calibrationOut.Matrix[2];
        double m3 = calibrationOut.Matrix[3], m4 = calibrationOut.Matrix[4], m5 = calibrationOut.Matrix[5];
        double m6 = calibrationOut.Matrix[6], m7 = calibrationOut.Matrix[7], m8 = calibrationOut.Matrix[8];

        var rawMean = 0f;
        var rawMax = 0f;
        var correctedMean = 0f;
        var correctedMax = 0f;
        var correctedCount = 0;

        for (var i = 0; i < _laserPoints.Count; i++)
        {
            // RANSAC-rejected correspondences must not shape the residual grid: one bad dot here
            // used to displace exactly that spot on the wall after the calibration was applied
            if (inlierMask != null && i < inlierMask.Length && inlierMask[i] == 0)
                continue;

            var laser = _laserPoints[i];
            var camera = _cameraPoints[i];
            var predicted = Transform(homography, laser);
            var error = Vector2.Distance(predicted, camera);
            rawMean += error;
            rawMax = MathF.Max(rawMax, error);

            var index = GridIndexOf(laser);
            if (index >= 0)
            {
                residuals[index * 2] = camera.X - predicted.X;
                residuals[index * 2 + 1] = camera.Y - predicted.Y;
            }

            var command = calibrationOut.CorrectPoint(laser);
            var landed = new Vector2(
                (float)((m0 * command.X + m1 * command.Y + m2) / (m6 * command.X + m7 * command.Y + m8)),
                (float)((m3 * command.X + m4 * command.Y + m5) / (m6 * command.X + m7 * command.Y + m8)));
            var correctedError = Vector2.Distance(landed, camera);
            correctedMean += correctedError;
            correctedMax = MathF.Max(correctedMax, correctedError);
            correctedCount++;
        }

        calibrationOut.Residuals = residuals;
        calibrationOut.MeanErrorPx = rawMean / Math.Max(1, correctedCount);
        calibrationOut.MaxErrorPx = rawMax;
        calibrationOut.CorrectedMeanErrorPx = correctedCount > 0 ? correctedMean / correctedCount : 0;
        calibrationOut.CorrectedMaxErrorPx = correctedMax;
        calibrationOut.CameraWidth = _cameraWidth;
        calibrationOut.CameraHeight = _cameraHeight;
    }

    /// <summary>Row-major 3x3 homography applied to a point.</summary>
    private static Vector2 Transform(Mat homography, Vector2 point)
    {
        var x = homography.At<double>(0, 0) * point.X + homography.At<double>(0, 1) * point.Y + homography.At<double>(0, 2);
        var y = homography.At<double>(1, 0) * point.X + homography.At<double>(1, 1) * point.Y + homography.At<double>(1, 2);
        var w = homography.At<double>(2, 0) * point.X + homography.At<double>(2, 1) * point.Y + homography.At<double>(2, 2);
        return new Vector2((float)(x / w), (float)(y / w));
    }

    /// <summary>Row-major 9-double form, same projection.</summary>
    private static Vector2 Transform(double[] matrix, Vector2 point)
    {
        var w = matrix[6] * point.X + matrix[7] * point.Y + matrix[8];
        var x = matrix[0] * point.X + matrix[1] * point.Y + matrix[2];
        var y = matrix[3] * point.X + matrix[4] * point.Y + matrix[5];
        return new Vector2((float)(x / w), (float)(y / w));
    }

    /// <summary>The grid node index of a correspondence point, or -1 for the anchor duplicate.</summary>
    private int GridIndexOf(Vector2 laserPoint)
    {
        for (var i = 0; i < _grid.Length; i++)
        {
            if (Vector2.Distance(_grid[i], laserPoint) < 0.5f)
                return i;
        }

        return -1;
    }
}
