#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using T3.Core.Settings;
using T3.Serialization;

namespace T3.Core.Output;

/// <summary>
/// A measured camera-to-laser mapping for one projector model: the 3x3 homography from ILDA laser
/// coordinates to camera pixels plus a residual grid for everything a projective map cannot
/// explain (galvo nonlinearity, lens distortion, a tilted wall). Produced by [LaserCalibrator];
/// stored per device model name in the laser device database and applied to outgoing frames as a
/// per-point correction so content lands where the scene aims it.
/// </summary>
public sealed class LaserDeviceCalibration
{
    /// <summary>The device database key: the projector model this calibration was measured for.</summary>
    public string ModelName = string.Empty;

    /// <summary>When the fit succeeded (UTC).</summary>
    public DateTime TimestampUtc = DateTime.MinValue;

    /// <summary>NxN grid the pattern used; the residual grid is the same lattice.</summary>
    public int GridSize;

    /// <summary>Homography laser→camera, row-major M11..M33 (9 doubles). Named Matrix - the
    /// Homography struct shares the namespace and the field name would shadow it.</summary>
    public double[] Matrix = Array.Empty<double>();

    /// <summary>Camera resolution the fit was measured at (residuals are in those pixels).</summary>
    public int CameraWidth;
    public int CameraHeight;

    /// <summary>Reprojection error in camera pixels after the fit, before correction.</summary>
    public float MeanErrorPx;
    public float MaxErrorPx;

    /// <summary>Reprojection error in pixels after applying the correction — the number that matters.</summary>
    public float CorrectedMeanErrorPx;
    public float CorrectedMaxErrorPx;

    /// <summary>How many blob correspondences the fit consumed.</summary>
    public int SampleCount;

    /// <summary>Residual grid: GridSize×GridSize nodes over the full ±32767 laser field,
    /// row-major from -max to +max on both axes; two floats (dx, dy) per node in camera pixels.</summary>
    public float[] Residuals = Array.Empty<float>();

    /// <summary>True when the grid carried values (a degenerate fit leaves it empty and the
    /// correction runs on the homography alone).</summary>
    public bool HasResiduals => Residuals.Length >= GridSize * GridSize * 2;

    /// <summary>Measured per-diode lag in points (colour-timing stage; 0 = unmeasured). The
    /// driver applies the NEGATIVE of the stored value as the output's Colour Shift, so a diode
    /// that turns off late stops bleeding past corners without a manual transfer.</summary>
    public int ColorShiftR;
    public int ColorShiftG;
    public int ColorShiftB;

    /// <summary>Per-diode gains that equalise the three channels on camera (diode-balance
    /// stage; 1 = unmeasured/neutral). The driver applies them as the output's Colour Gains.</summary>
    public float ColorGainR = 1f;
    public float ColorGainG = 1f;
    public float ColorGainB = 1f;

    /// <summary>True when the colour-timing stage stored a shift for at least one channel.</summary>
    public bool HasColorCorrection => ColorShiftR != 0 || ColorShiftG != 0 || ColorShiftB != 0;

    [JsonIgnore]
    public bool IsValid => Matrix.Length == 9 && GridSize >= 2 && !string.IsNullOrWhiteSpace(ModelName);

    // --------------------------------------------------------------------------------------------
    // Apply: the outgoing correction
    // --------------------------------------------------------------------------------------------

    /// <summary>
    /// Maps an intended laser position to the command that makes the beam land there. The measured
    /// residual says "a command at c lands r camera-pixels away from H(c)", so the command is
    /// corrected against the local Jacobian of the homography (the camera-per-laser scale at the
    /// intent point): command = intent − J⁻¹·residual, re-sampled once because the correction
    /// moves the command onto a differently-curved patch of the grid. The residual is a DELTA in
    /// camera pixels — applying the full inverse homography (translation included) would wrap it
    /// around the field edge, so no plain H⁻¹ here. Returns the input unchanged for an invalid calibration.
    /// </summary>
    public Vector2 CorrectPoint(Vector2 laserPoint)
    {
        if (!IsValid || Matrix.Length != 9)
            return laserPoint;

        var intent = laserPoint;
        var command = intent;
        for (var iteration = 0; iteration < 2; iteration++)
        {
            SampleResidual(command, out var residual);
            command = intent - CameraDeltaToLaserStep(intent, residual);
        }

        return command;
    }

    /// <summary>Converts a small camera-pixel offset at a laser point into the laser-unit step
    /// that produces it: the 2x2 Jacobian of the homography at that point, inverted.</summary>
    private Vector2 CameraDeltaToLaserStep(Vector2 p, Vector2 cameraDelta)
    {
        double x = p.X, y = p.Y;
        double m0 = Matrix[0], m1 = Matrix[1], m2 = Matrix[2];
        double m3 = Matrix[3], m4 = Matrix[4], m5 = Matrix[5];
        double m6 = Matrix[6], m7 = Matrix[7], m8 = Matrix[8];

        var w = m6 * x + m7 * y + m8;
        var u = m0 * x + m1 * y + m2;
        var v = m3 * x + m4 * y + m5;
        if (Math.Abs(w) < 1e-12)
            return Vector2.Zero;

        // d(projected)/d(laser): row 0 = (u, v) over x, row 1 over y
        var dux = (m0 * w - u * m6) / (w * w);
        var duy = (m1 * w - u * m7) / (w * w);
        var dvx = (m3 * w - v * m6) / (w * w);
        var dvy = (m4 * w - v * m7) / (w * w);

        var det = dux * dvy - duy * dvx;
        if (Math.Abs(det) < 1e-20)
            return Vector2.Zero;

        var invDet = 1.0 / det;
        var stepX = (dvy * cameraDelta.X - duy * cameraDelta.Y) * invDet;
        var stepY = (-dvx * cameraDelta.X + dux * cameraDelta.Y) * invDet;
        return new Vector2((float)stepX, (float)stepY);
    }

    /// <summary>Residual (dx, dy) in camera pixels at a laser position: bilinear over the residual grid,
    /// clamped at the field border. Zero for a calibration without residuals.</summary>
    public void SampleResidual(Vector2 laserPoint, out Vector2 residual)
    {
        residual = Vector2.Zero;
        if (!HasResiduals || GridSize < 2)
            return;

        var n = GridSize;
        var max = 32767f;
        // Laser coordinate → grid cell, top-left node of the cell + bilinear weights
        var fx = (laserPoint.X + max) / (2f * max) * (n - 1);
        var fy = (laserPoint.Y + max) / (2f * max) * (n - 1);
        fx = Math.Clamp(fx, 0f, n - 1f);
        fy = Math.Clamp(fy, 0f, n - 1f);

        var x0 = (int)fx;
        var y0 = (int)fy;
        var x1 = Math.Min(x0 + 1, n - 1);
        var y1 = Math.Min(y0 + 1, n - 1);
        var tx = fx - x0;
        var ty = fy - y0;

        var r00 = ResidualAt(x0, y0);
        var r10 = ResidualAt(x1, y0);
        var r01 = ResidualAt(x0, y1);
        var r11 = ResidualAt(x1, y1);

        residual.X = Lerp(Lerp(r00.X, r10.X, tx), Lerp(r01.X, r11.X, tx), ty);
        residual.Y = Lerp(Lerp(r00.Y, r10.Y, tx), Lerp(r01.Y, r11.Y, tx), ty);
    }

    private Vector2 ResidualAt(int x, int y) => new(Residuals[(y * GridSize + x) * 2], Residuals[(y * GridSize + x) * 2 + 1]);

    private static float Lerp(float a, float b, float t) => a + (b - a) * t;

    /// <summary>Row-major M11..M33 → <see cref="Homography"/>; false when 9 values are missing.</summary>
    public static bool FromRowMajor(double[] rowMajor, out Homography homography)
    {
        homography = Homography.Identity;
        if (rowMajor == null || rowMajor.Length != 9)
            return false;

        homography = new Homography
                         {
                             M11 = rowMajor[0], M12 = rowMajor[1], M13 = rowMajor[2],
                             M21 = rowMajor[3], M22 = rowMajor[4], M23 = rowMajor[5],
                             M31 = rowMajor[6], M32 = rowMajor[7], M33 = rowMajor[8],
                         };
        return true;
    }

    /// <summary>Row-major M11..M33 of a <see cref="Homography"/> (M33 forced to 1 keeps the array canonical).</summary>
    public static double[] ToRowMajor(in Homography homography)
    {
        var scale = Math.Abs(homography.M33) > 1e-12 ? 1.0 / homography.M33 : 1.0;
        return new[]
                   {
                       homography.M11 * scale, homography.M12 * scale, homography.M13 * scale,
                       homography.M21 * scale, homography.M22 * scale, homography.M23 * scale,
                       homography.M31 * scale, homography.M32 * scale, homography.M33 * scale,
                   };
    }

    // --------------------------------------------------------------------------------------------
    // JSON
    // --------------------------------------------------------------------------------------------

    /// <summary>The stored form: 9 doubles for the homography, the residual lattice, and the
    /// measurement metadata (when, errors, sample count) — everything a recalibration must beat.</summary>
    public void WriteToJson(JsonTextWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("Model", ModelName);
        writer.WriteString("Utc", TimestampUtc.ToString("o"));
        writer.WriteValue("GridSize", GridSize);
        writer.WriteValue("CameraWidth", CameraWidth);
        writer.WriteValue("CameraHeight", CameraHeight);
        writer.WriteValue("MeanErrorPx", MeanErrorPx);
        writer.WriteValue("MaxErrorPx", MaxErrorPx);
        writer.WriteValue("CorrectedMeanErrorPx", CorrectedMeanErrorPx);
        writer.WriteValue("CorrectedMaxErrorPx", CorrectedMaxErrorPx);
        writer.WriteValue("Samples", SampleCount);
        if (ColorShiftR != 0)
            writer.WriteValue("ColorShiftR", ColorShiftR);
        if (ColorShiftG != 0)
            writer.WriteValue("ColorShiftG", ColorShiftG);
        if (ColorShiftB != 0)
            writer.WriteValue("ColorShiftB", ColorShiftB);
        if (ColorGainR != 1f)
            writer.WriteValue("ColorGainR", ColorGainR);
        if (ColorGainG != 1f)
            writer.WriteValue("ColorGainG", ColorGainG);
        if (ColorGainB != 1f)
            writer.WriteValue("ColorGainB", ColorGainB);

        writer.WritePropertyName("Homography");
        writer.WriteStartArray();
        foreach (var value in Matrix)
            writer.WriteValue(value);

        writer.WriteEndArray();

        writer.WritePropertyName("Residuals");
        writer.WriteStartArray();
        foreach (var value in Residuals)
            writer.WriteValue(value);

        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    public static LaserDeviceCalibration ReadFromJson(JToken token)
    {
        var calibration = new LaserDeviceCalibration
                              {
                                  ModelName = token.ReadValueSafe("Model", string.Empty) ?? string.Empty,
                                  GridSize = token.ReadValueSafe("GridSize", 0),
                                  CameraWidth = token.ReadValueSafe("CameraWidth", 0),
                                  CameraHeight = token.ReadValueSafe("CameraHeight", 0),
                                  MeanErrorPx = token.ReadValueSafe("MeanErrorPx", 0f),
                                  MaxErrorPx = token.ReadValueSafe("MaxErrorPx", 0f),
                                  CorrectedMeanErrorPx = token.ReadValueSafe("CorrectedMeanErrorPx", 0f),
                                  CorrectedMaxErrorPx = token.ReadValueSafe("CorrectedMaxErrorPx", 0f),
                                  SampleCount = token.ReadValueSafe("Samples", 0),
                                  ColorShiftR = token.ReadValueSafe("ColorShiftR", 0),
                                  ColorShiftG = token.ReadValueSafe("ColorShiftG", 0),
                                  ColorShiftB = token.ReadValueSafe("ColorShiftB", 0),
                                  ColorGainR = token.ReadValueSafe("ColorGainR", 1f),
                                  ColorGainG = token.ReadValueSafe("ColorGainG", 1f),
                                  ColorGainB = token.ReadValueSafe("ColorGainB", 1f),
                              };

        if (DateTime.TryParse(token.ReadValueSafe("Utc", string.Empty), out var timestamp))
            calibration.TimestampUtc = timestamp.ToUniversalTime();

        if (token["Homography"] is JArray homography && homography.Count == 9)
        {
            calibration.Matrix = new double[9];
            for (var i = 0; i < 9; i++)
                calibration.Matrix[i] = homography[i].Value<double>();
        }

        if (token["Residuals"] is JArray residuals)
        {
            var count = Math.Min(residuals.Count, calibration.GridSize * calibration.GridSize * 2);
            calibration.Residuals = new float[count];
            for (var i = 0; i < count; i++)
                calibration.Residuals[i] = residuals[i].Value<float>();
        }

        return calibration;
    }
}

/// <summary>
/// The laser device database's calibration records, keyed by projector model name — the machine-side
/// counterpart of the model preset list. One file in the user's settings directory, loaded lazily,
/// rewritten on every save; an unknown model reads as "no correction". Thread-safe: the calibrator op
/// saves from the evaluation thread while the output card reads on the UI thread.
/// </summary>
public static class LaserDeviceCalibrations
{
    /// <summary>The calibration stored for a model, or false. Whitespace in the key is trimmed.</summary>
    public static bool TryGet(string modelName, out LaserDeviceCalibration calibration)
    {
        calibration = null!;
        if (string.IsNullOrWhiteSpace(modelName))
            return false;

        EnsureLoaded();
        lock (_lock)
        {
            return _byModel.TryGetValue(modelName.Trim(), out calibration!) && calibration.IsValid;
        }
    }

    /// <summary>Inserts or replaces a model's calibration and persists the file. Returns false when
    /// the calibration itself is invalid (nothing is written).</summary>
    public static bool Save(LaserDeviceCalibration calibration)
    {
        if (calibration == null || !calibration.IsValid)
            return false;

        lock (_lock)
        {
            // Load first: without this, the first save in a fresh editor process would write a
            // file containing only the new entry - silently wiping every other model's stored
            // calibration (Remove/TryGet/All load; Save is the one writer that forgot).
            EnsureLoaded();
            _byModel[calibration.ModelName.Trim()] = calibration;
            WriteFile();
        }

        return true;
    }

    /// <summary>Deletes a model's calibration and persists the file; false when nothing was stored.</summary>
    public static bool Remove(string modelName)
    {
        EnsureLoaded();
        lock (_lock)
        {
            if (!_byModel.Remove(modelName.Trim()))
                return false;

            WriteFile();
            return true;
        }
    }

    /// <summary>A snapshot for UI listing, newest first.</summary>
    public static List<LaserDeviceCalibration> All()
    {
        EnsureLoaded();
        lock (_lock)
        {
            var list = new List<LaserDeviceCalibration>(_byModel.Values);
            list.Sort((a, b) => b.TimestampUtc.CompareTo(a.TimestampUtc));
            return list;
        }
    }

    /// <summary>Forgets the in-memory cache and returns the store to the real settings file
    /// (tests, external edits).</summary>
    public static void ResetForTests()
    {
        UseFilePathForTests(null);
    }

    /// <summary>Points the store at a test-owned file so a crashed test can never strand an entry
    /// in the user's real database; null restores the default path. For tests only.</summary>
    public static void UseFilePathForTests(string? path)
    {
        lock (_lock)
        {
            _filePathOverride = path;
            _loaded = false;
            _byModel.Clear();
        }
    }

    private static void EnsureLoaded()
    {
        if (_loaded)
            return;

        lock (_lock)
        {
            if (_loaded)
                return;

            _loaded = true;
            if (JsonUtils.TryLoadingJson<List<LaserDeviceCalibration>>(FilePath) is not { } list)
                return;

            foreach (var calibration in list)
            {
                if (calibration is { IsValid: true })
                    _byModel[calibration.ModelName.Trim()] = calibration;
            }
        }
    }

    private static void WriteFile()
    {
        // Serialize to a string and write through the temp-file+rename helper: a crash mid-save
        // must leave the previous database file whole, not a truncated file that fails to load
        // (and would then be rewritten from an empty map on the next save).
        var list = new List<LaserDeviceCalibration>(_byModel.Values);
        var serializer = JsonSerializer.Create();
        serializer.Formatting = Formatting.Indented;
        var text = new System.Text.StringBuilder();
        using (var stringWriter = new System.IO.StringWriter(text))
            serializer.Serialize(stringWriter, list);

        SetupFiles.WriteFileAtomically(FilePath, text.ToString());
    }

    private static readonly object _lock = new();
    private static readonly string DefaultFilePath = Path.Combine(FileLocations.SettingsDirectory, "laser-device-calibrations.json");

    /** Set by <see cref="UseFilePathForTests"/>; null means the real settings file. */
    private static string? _filePathOverride;

    /** The file the store reads and writes - the real one, or the test override. */
    private static string FilePath => _filePathOverride ?? DefaultFilePath;

    private static bool _loaded;
    private static readonly Dictionary<string, LaserDeviceCalibration> _byModel = new(StringComparer.OrdinalIgnoreCase);
}
