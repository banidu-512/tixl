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

    /// <summary>How many sweep steps have locked (the anchor + each grid row), of {gridSize + 1}.</summary>
    public int RowsLocked => _rowMatched.Count(matched => matched);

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
            return "CONNECT A CAMERA: wire a video source (Video Stream Input, Webcam) into Texture In";

        if (cameraFrozen)
            return "CAMERA FROZEN: the view is not changing - reconnect the video stream";

        if (!captureOn)
            return "READY: turn Capture on to start the sweep (the pattern will go to the laser)";

        return CurrentPhase switch
        {
            Phase.Background => "AMBIENT: measuring the room light - keep the scene still",
            Phase.Sweep when MatchedCount == 0 => "ANCHOR: the first dot must appear alone - green glow = detected, cyan = locked",
            Phase.Sweep => $"SWEEP: rows lock automatically - {RowsLocked}/{StepsExpected} locked"
                           + (string.IsNullOrEmpty(LastIssue) ? "" : $"  ({LastIssue})"),
            Phase.Verify => "VERIFY: grading the corrected aim against the wall",
            Phase.Done => saved
                              ? $"CALIBRATED - stored for '{modelName}'. Turn Capture off to resume shows"
                              : string.IsNullOrWhiteSpace(modelName)
                                  ? "CALIBRATED - set Model Name to store it in the device database"
                                  : "CALIBRATED",
            Phase.Failed => $"FAILED: {LastIssue ?? "the fit did not converge"} - fix and turn Capture off/on to retry",
            _ => "Turn Capture on to start",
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

    /// <summary>The detection cut the last processed frame actually used (Otsu's pick in auto mode,
    /// the manual Threshold otherwise) - the HUD shows it and the op exposes it.</summary>
    public int LastAutoThreshold { get; private set; }

    /// <summary>Blob positions of the most recent ACCEPTED row frame - the cyan markers on the debug view.</summary>
    private List<Vector2>? _matchedBlobPositions;

    private int _stepIndex = -1;
    private double _stepStartSeconds;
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
    /// against what the camera actually saw (camera pixels). 0 when no verify dots matched.</summary>
    public float VerifyMeanErrorPx { get; private set; }
    public float VerifyMaxErrorPx { get; private set; }
    public int VerifiedCount { get; private set; }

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
        VerifyMeanErrorPx = 0;
        VerifyMaxErrorPx = 0;
        VerifiedCount = 0;
        MatchedCount = 0;
        LastIssue = null;
        Calibration = null;
        TotalSteps = _gridSize + 2; // background + anchor + rows (verify comes after)
        CurrentPhase = Phase.Background;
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
        Progress = 0;
        _stepIndex = -1;
        _rowMatched = [];
        MatchedCount = 0;
        LastIssue = null;
    }

    /// <summary>The laser frame for the current step (builder-made, already safety-clamped).</summary>
    public LaserPoint[] BuildCurrentFrame()
    {
        if (CurrentPhase == Phase.Background)
            return LaserCalibrationPatternBuilder.BuildBackgroundFrame();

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

        // Idle/Done/Failed stream nothing
        return [];
    }

    /// <summary>
    /// Advances the sequence by wall time: each step holds for <paramref name="stepSeconds"/> so the
    /// scanner settles and the camera averages over several frames. Returns true when the step
    /// changed (the op re-publishes its laser frame). The fit runs when verify ends.
    /// </summary>
    public bool AdvanceTime(double nowSeconds, double stepSeconds)
    {
        if (CurrentPhase is Phase.Idle or Phase.Done or Phase.Failed)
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
                return true;
            }

            _stepIndex++;
            _stepStartSeconds = nowSeconds;
            return true;
        }

        if (CurrentPhase == Phase.Verify)
        {
            // The verify frame had its window: fit with what was matched and finish
            CurrentPhase = Phase.Done;
            _stepStartSeconds = nowSeconds;
            if (!TryFit(out _, out var fitIssue))
            {
                LastIssue = fitIssue;
                CurrentPhase = Phase.Failed;
            }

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

        DrawGuidanceOverlay(threshold, width, height);
    }

    /// <summary>The guided-setup overlay: the checklist (every precondition with its state), the
    /// per-step lock strip, the progress bar and the one-thing-to-do-next guidance bar.</summary>
    private void DrawGuidanceOverlay(int threshold, int width, int height)
    {
        var white = new Scalar(255, 255, 255, 255);
        var dim = new Scalar(190, 190, 190, 255);
        var green = new Scalar(120, 255, 120, 255);
        var red = new Scalar(90, 90, 255, 255);
        var panel = new Scalar(0, 0, 0, 170);

        var guidance = ComputeGuidance(_cameraConnected, _cameraFrozen, _captureOn, _modelName, _savedToDatabase);

        // Guidance bar, top - the one thing to do next
        var barHeight = 46;
        _debugMat.Rectangle(new OpenCvSharp.Rect(0, 0, width, barHeight), panel, -1);
        Cv2.PutText(_debugMat, guidance, new OpenCvSharp.Point(10, 31), HersheyFonts.HersheySimplex, 0.62,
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
            Cv2.PutText(_debugMat, (check.Ok ? "[ok]   " : "[    ] ") + check.Label, new OpenCvSharp.Point(10, y),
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
                Cv2.Rectangle(_debugMat, new OpenCvSharp.Rect(10 + i * (boxSize + 5), stripY, boxSize, boxSize), boxColor, _rowMatched[i] ? -1 : 1);
            }

            var current = Math.Clamp(_stepIndex, 0, _rowMatched.Length - 1);
            Cv2.Rectangle(_debugMat, new OpenCvSharp.Rect(10 + current * (boxSize + 5) - 2, stripY - 2, boxSize + 4, boxSize + 4),
                          white, 1);
        }

        // Progress + threshold readout, bottom-right
        var progressText = $"progress {(int)(Progress * 100)}%   threshold {threshold}   grid {_gridSize}x{_gridSize}";
        var size = Cv2.GetTextSize(progressText, HersheyFonts.HersheySimplex, 0.48, 1, out _);
        Cv2.PutText(_debugMat, progressText, new OpenCvSharp.Point(width - size.Width - 12, height - 14),
                    HersheyFonts.HersheySimplex, 0.48, dim, 1, LineTypes.AntiAlias);
    }

    private string MeanErrorLabel()
    {
        return Calibration is { IsValid: true } c ? $"{c.MeanErrorPx:0.#}px" : string.Empty;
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

        if (_sumWeightX == null || _sumWeightX.Length < blobCount)
        {
            _sumWeightX = new double[blobCount];
            _sumWeightY = new double[blobCount];
            _sumWeight = new double[blobCount];
        }
        else
        {
            Array.Clear(_sumWeightX, 0, blobCount);
            Array.Clear(_sumWeightY, 0, blobCount);
            Array.Clear(_sumWeight, 0, blobCount);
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
                _sumWeightX[label] += x * weight;
                _sumWeightY[label] += y * weight;
                _sumWeight[label] += weight;
            }
        }

        for (var label = 0; label < blobCount; label++)
        {
            var w = _sumWeight[label];
            if (w > 0)
            {
                centroids[label] = new Vector2((float)(_sumWeightX[label] / w), (float)(_sumWeightY[label] / w));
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
            VerifyMeanErrorPx += error;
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
        BuildResiduals(homography, calibrationOut);
        calibration = calibrationOut;
        Calibration = calibrationOut;
        return true;
    }

    /// <summary>
    /// Residual grid + error stats: at each grid node the projective map misses the observed
    /// centroid by the residual (camera pixels), and the corrected command's predicted landing
    /// grades the correction itself.
    /// </summary>
    private void BuildResiduals(Mat homography, LaserDeviceCalibration calibrationOut)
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
        calibrationOut.MeanErrorPx = rawMean / Math.Max(1, _laserPoints.Count);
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
