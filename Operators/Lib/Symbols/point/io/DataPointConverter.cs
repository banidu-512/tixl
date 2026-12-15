#nullable enable
using System.Globalization;
using System.Text.Json;
using T3.Core.Resource.Assets;
using Lib.Utils;
using T3.Core.Utils;

namespace Lib.point.io;

/// <summary>
/// Loads a CSV or JSON file and routes its columns into the attributes of a point buffer,
/// and can export the mapped points back to CSV or JSON.
/// </summary>
/// <remarks>
/// <para>
/// Columns are matched by header name (dropdowns list the file's columns), so their order in
/// the file does not matter. Map a <c>Rotation W</c> column to read quaternions; otherwise the
/// rotation values are Euler degrees in XYZ order. Unit suffixes like <c>m</c> or <c>°</c> are
/// stripped from cells. Unmapped attributes keep their point defaults. The file is cached: it
/// is re-read when <c>FilePath</c> changes, when <c>Reload</c> or <c>Convert</c> flanks, or when
/// a mapping or transform changes (which rebuilds from the already parsed rows without
/// touching the disk).
/// </para>
/// <para>
/// Threading: <see cref="Update"/> runs on the evaluation thread; <see cref="ICustomDropdownHolder"/>
/// methods run on the UI thread. The shared state is limited to the published column-name snapshot,
/// the header source-path cache and the status snapshot. The arrays and status objects are immutable
/// and replaced as a whole, never mutated, so the UI can enumerate them while the evaluation thread
/// swaps them; claim and publish order is serialized by a small lock.
/// Everything else (parsed rows, header lookup, GPU buffer, applied mapping) is owned by the
/// evaluation thread.
/// </para>
/// <para>
/// Robustness: malformed cells fall back to attribute defaults, non-finite numbers are rejected,
/// file errors are reported through <see cref="IStatusProvider"/> instead of throwing, and the
/// parse/upload path is wrapped so a bad file cannot take the editor down. Files above 128 MiB and
/// files with more than <c>MaxPointCount</c> data rows are refused with a status message before a
/// point array is allocated.
/// </para>
/// </remarks>
[Guid("a1b2c3d4-e5f6-4a7b-8c9d-0e1f2a3b4c5d")]
public sealed class DataPointConverter : Instance<DataPointConverter>, IStatusProvider, ICustomDropdownHolder, IDescriptiveFilename
{
    private struct ColumnMap : IEquatable<ColumnMap>
    {
        public int PositionX;
        public int PositionY;
        public int PositionZ;
        public int RotationW;
        public int RotationX;
        public int RotationY;
        public int RotationZ;
        public int ColorR;
        public int ColorG;
        public int ColorB;
        public int ColorA;
        public int ScaleX;
        public int ScaleY;
        public int ScaleZ;
        public int F1;
        public int F2;

        public bool Equals(ColumnMap other)
        {
            return PositionX == other.PositionX
                   && PositionY == other.PositionY
                   && PositionZ == other.PositionZ
                   && RotationW == other.RotationW
                   && RotationX == other.RotationX
                   && RotationY == other.RotationY
                   && RotationZ == other.RotationZ
                   && ColorR == other.ColorR
                   && ColorG == other.ColorG
                   && ColorB == other.ColorB
                   && ColorA == other.ColorA
                   && ScaleX == other.ScaleX
                   && ScaleY == other.ScaleY
                   && ScaleZ == other.ScaleZ
                   && F1 == other.F1
                   && F2 == other.F2;
        }

        public override bool Equals(object? obj)
        {
            return obj is ColumnMap other && Equals(other);
        }

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(PositionX);
            hash.Add(PositionY);
            hash.Add(PositionZ);
            hash.Add(RotationW);
            hash.Add(RotationX);
            hash.Add(RotationY);
            hash.Add(RotationZ);
            hash.Add(ColorR);
            hash.Add(ColorG);
            hash.Add(ColorB);
            hash.Add(ColorA);
            hash.Add(ScaleX);
            hash.Add(ScaleY);
            hash.Add(ScaleZ);
            hash.Add(F1);
            hash.Add(F2);
            return hash.ToHashCode();
        }
    }

    [Output(Guid = "013eb3d8-8e97-44fc-83e4-c777231d8434")]
    public readonly Slot<BufferWithViews?> Points = new();

    [Input(Guid = "537605b3-5d85-4989-bf95-3324107b34c7")]
    public readonly InputSlot<string> FilePath = new();

    [Input(Guid = "d8311eeb-ab1e-4d51-bb6c-3a416868a4a5")]
    public readonly InputSlot<bool> Reload = new();

    /** Forces one re-read of the file, same as Reload. */
    [Input(Guid = "4d5e6f7a-8b9c-4d1e-9f8a-4b5c6d7e8f9a")]
    public readonly InputSlot<bool> Convert = new();

    /** Writes the mapped points to ExportFilePath as CSV (Euler degrees) or JSON (quaternions). */
    [Input(Guid = "2b3c4d5e-6f7a-4b1c-9d8e-2f3a4b5c6d7e")]
    public readonly InputSlot<bool> Export = new();

    /** Destination of the export; the extension picks CSV or JSON. */
    [Input(Guid = "6f7a8b9c-0d1e-4f2a-8b3c-4d5e6f7a8b9c")]
    public readonly InputSlot<string> ExportFilePath = new();

    [Input(Guid = "dce9bb44-a12e-4c28-876d-d6fd7c19af16")]
    public readonly InputSlot<string> RotationW = new();

    [Input(Guid = "e03929c8-b50f-4c46-b283-74b76d1fcc58")]
    public readonly InputSlot<string> RotationX = new("Rotation X");

    [Input(Guid = "fe1a935d-9cb2-4f08-8a6f-7fdb97977b26")]
    public readonly InputSlot<bool> InvertRotX = new();

    [Input(Guid = "a1037cf2-10db-432e-a65d-526e2cd58583")]
    public readonly InputSlot<string> RotationY = new("Rotation Y");

    [Input(Guid = "25e7cb49-2364-4d41-bce9-9cf5affcc17f")]
    public readonly InputSlot<bool> InvertRotY = new();

    [Input(Guid = "074a03c5-08a8-4edc-9906-edef98dbb754")]
    public readonly InputSlot<string> RotationZ = new("Rotation Z");

    [Input(Guid = "0133a57c-dd33-43ab-bec0-961f72d44333")]
    public readonly InputSlot<bool> InvertRotZ = new();

    [Input(Guid = "9217e8a1-470f-478f-8756-8a76bb0f8bd8")]
    public readonly InputSlot<Vector3> PositionOffset = new();

    [Input(Guid = "79a8e58f-3d99-46ff-b717-562cf41995c6")]
    public readonly InputSlot<Vector3> RotationOffset = new();

    [Input(Guid = "1b668fd3-5ad8-4e50-8ad3-359d3de9b404")]
    public readonly InputSlot<string> PositionX = new("Position X");

    [Input(Guid = "4d04391e-b271-4617-8328-0655bc8e4065")]
    public readonly InputSlot<bool> InvertX = new();

    [Input(Guid = "1074083c-0ede-4821-9a64-381fc19502dc")]
    public readonly InputSlot<string> PositionY = new("Position Y");

    [Input(Guid = "c0c0058d-d19f-4785-9608-313bddad9be2")]
    public readonly InputSlot<bool> InvertY = new();

    [Input(Guid = "ba625921-0efd-49f9-b7f5-b335bb39c6c3")]
    public readonly InputSlot<string> PositionZ = new("Position Z");

    [Input(Guid = "615c1c23-ec00-401b-8dca-1e42f8b4b542")]
    public readonly InputSlot<bool> InvertZ = new();

    [Input(Guid = "7854f719-d7a4-42c5-b52d-22ae1f0e76b1")]
    public readonly InputSlot<string> ColorR = new("Color R");

    [Input(Guid = "723a2460-2db4-485d-9763-42f00c987350")]
    public readonly InputSlot<string> ColorG = new("Color G");

    [Input(Guid = "4cf2dead-6843-4ec6-a8b7-a639b4bb63f4")]
    public readonly InputSlot<string> ColorB = new("Color B");

    [Input(Guid = "1ad9c3d6-5497-4be4-8f3d-ed935ca7e1ae")]
    public readonly InputSlot<string> ColorA = new("Color A");

    [Input(Guid = "c2d008e4-5553-465c-a9fc-b8c7d41f2296")]
    public readonly InputSlot<bool> ColorIs0To255 = new();

    [Input(Guid = "bd3a1311-caee-4283-83a4-59b93a971d38")]
    public readonly InputSlot<string> ScaleX = new("Scale X");

    [Input(Guid = "cc323942-e0e7-4a66-84d3-066fa23c3ed7")]
    public readonly InputSlot<string> ScaleY = new("Scale Y");

    [Input(Guid = "73b148ac-4669-4738-b18d-4790adf174ba")]
    public readonly InputSlot<string> ScaleZ = new("Scale Z");

    [Input(Guid = "eaefda89-f7ad-4456-be37-ed9d4e6b0245")]
    public readonly InputSlot<string> F1 = new("F1");

    [Input(Guid = "2d59cb93-d544-42c9-ade4-2f871110ca0d")]
    public readonly InputSlot<string> F2 = new("F2");

    public DataPointConverter()
    {
        Points.UpdateAction += Update;
    }

    public InputSlot<string> SourcePathSlot => FilePath;

    IStatusProvider.StatusLevel IStatusProvider.GetStatusLevel()
    {
        return _status.Level;
    }

    string? IStatusProvider.GetStatusMessage()
    {
        return _status.Message;
    }

    string? ICustomDropdownHolder.GetValueForInput(Guid inputId)
    {
        return GetMappingSlot(inputId)?.Value ?? string.Empty;
    }

    IEnumerable<string> ICustomDropdownHolder.GetOptionsForInput(Guid inputId)
    {
        var path = FilePath.Value ?? string.Empty;
        if (!string.Equals(path, _headerSourcePath, StringComparison.Ordinal))
        {
            LoadColumnNamesFromHeader(path);
        }

        // The published snapshot is never mutated; returning it directly is safe across threads.
        return _columnOptions;
    }

    void ICustomDropdownHolder.HandleResultForInput(Guid inputId, string? selected, bool isAListItem)
    {
        var slot = GetMappingSlot(inputId);
        if (slot == null || selected == null)
        {
            return;
        }

        slot.SetTypedInputValue(selected == NoColumnOption ? string.Empty : selected);
    }

    /// <summary>
    /// Seeds the standard column names into mapping inputs the user never touched, once per
    /// instance. Placed instances do not inherit the symbol's default values, so the first
    /// evaluation applies them explicitly - this keeps manually placed ops working against
    /// conventionally named exports out of the box.
    /// </summary>
    private void ApplyMappingDefaultsOnce()
    {
        if (_defaultsApplied)
            return;

        _defaultsApplied = true;
        SeedMappingDefault(PositionX, "Position X");
        SeedMappingDefault(PositionY, "Position Y");
        SeedMappingDefault(PositionZ, "Position Z");
        // RotationW stays empty on purpose: mapping it switches the op to quaternion mode.
        SeedMappingDefault(RotationX, "Rotation X");
        SeedMappingDefault(RotationY, "Rotation Y");
        SeedMappingDefault(RotationZ, "Rotation Z");
        SeedMappingDefault(ColorR, "Color R");
        SeedMappingDefault(ColorG, "Color G");
        SeedMappingDefault(ColorB, "Color B");
        SeedMappingDefault(ColorA, "Color A");
        SeedMappingDefault(ScaleX, "Scale X");
        SeedMappingDefault(ScaleY, "Scale Y");
        SeedMappingDefault(ScaleZ, "Scale Z");
        SeedMappingDefault(F1, "F1");
        SeedMappingDefault(F2, "F2");
    }

    private static void SeedMappingDefault(InputSlot<string> slot, string name)
    {
        if (!string.IsNullOrEmpty(slot.Value))
            return;

        slot.SetTypedInputValue(name);
    }

    private void Update(EvaluationContext context)
    {
        try
        {
            UpdateInternal(context);
        }
        catch (Exception exception)
        {
            // User data must never be able to take the editor down. Report the failure and keep
            // the output empty; pressing Reload retries the file.
            LogError($"Failed to load CSV: {exception.Message}");
            UpdatePointBuffer(null);
            SetStatus($"Failed to load CSV: {exception.Message}", IStatusProvider.StatusLevel.Error);
            Points.Value = _pointBuffer;
        }
    }

    private void UpdateInternal(EvaluationContext context)
    {
        ApplyMappingDefaultsOnce();

        var reloadRequested = MathUtils.WasTriggered(Reload.GetValue(context), ref _reloadTriggered);
        if (reloadRequested)
        {
            Reload.SetTypedInputValue(false);
        }

        // Convert is an alias of Reload: force one re-read of the file.
        if (MathUtils.WasTriggered(Convert.GetValue(context), ref _convertTriggered))
        {
            Convert.SetTypedInputValue(false);
            reloadRequested = true;
        }

        // Export runs after this frame's rebuild so it always writes the current points.
        var exportRequested = MathUtils.WasTriggered(Export.GetValue(context), ref _exportTriggered);
        if (exportRequested)
        {
            Export.SetTypedInputValue(false);
        }

        var path = FilePath.GetValue(context) ?? string.Empty;
        var colorIs0To255 = ColorIs0To255.GetValue(context);
        var invertX = InvertX.GetValue(context);
        var invertY = InvertY.GetValue(context);
        var invertZ = InvertZ.GetValue(context);
        var invertRotX = InvertRotX.GetValue(context);
        var invertRotY = InvertRotY.GetValue(context);
        var invertRotZ = InvertRotZ.GetValue(context);
        var positionOffset = PositionOffset.GetValue(context);
        var rotationOffset = RotationOffset.GetValue(context);

        if (string.IsNullOrWhiteSpace(path))
        {
            if (_columnOptions.Length > 1 || !string.IsNullOrEmpty(_headerSourcePath))
            {
                InvalidateColumnOptions();
            }

            _loadedPath = string.Empty;
            _rows = null;
            _headers.Clear();
            _headerIndices.Clear();
            _lastLoggedError = string.Empty;
            _appliedMap = UnmappedColumns;
            _appliedColorIs0To255 = colorIs0To255;
            _appliedInvertX = invertX;
            _appliedInvertY = invertY;
            _appliedInvertZ = invertZ;
            _appliedInvertRotX = invertRotX;
            _appliedInvertRotY = invertRotY;
            _appliedInvertRotZ = invertRotZ;
            _appliedPositionOffset = positionOffset;
            _appliedRotationOffset = rotationOffset;
            UpdatePointBuffer(null);
            SetStatus("No CSV file selected.", IStatusProvider.StatusLevel.Notice);
            Points.Value = _pointBuffer;
            return;
        }

        var fileChanged = reloadRequested || !string.Equals(path, _loadedPath, StringComparison.Ordinal);

        if (fileChanged)
        {
            if (LoadFile(path))
            {
                _appliedMap = ResolveColumns(context);
                    _appliedColorIs0To255 = colorIs0To255;
                _appliedInvertX = invertX;
                _appliedInvertY = invertY;
                _appliedInvertZ = invertZ;
                _appliedInvertRotX = invertRotX;
                _appliedInvertRotY = invertRotY;
                _appliedInvertRotZ = invertRotZ;
                _appliedPositionOffset = positionOffset;
                _appliedRotationOffset = rotationOffset;
                RebuildPoints(_appliedMap, colorIs0To255, invertX, invertY, invertZ, invertRotX, invertRotY, invertRotZ, positionOffset, rotationOffset);
            }
            else
            {
                _appliedMap = UnmappedColumns;
                    _appliedColorIs0To255 = colorIs0To255;
                _appliedInvertX = invertX;
                _appliedInvertY = invertY;
                _appliedInvertZ = invertZ;
                _appliedInvertRotX = invertRotX;
                _appliedInvertRotY = invertRotY;
                _appliedInvertRotZ = invertRotZ;
                _appliedPositionOffset = positionOffset;
                _appliedRotationOffset = rotationOffset;
            }
        }
        else
        {
            var map = ResolveColumns(context);
            if (!map.Equals(_appliedMap)
                || colorIs0To255 != _appliedColorIs0To255
                || invertX != _appliedInvertX
                || invertY != _appliedInvertY
                || invertZ != _appliedInvertZ
                || invertRotX != _appliedInvertRotX
                || invertRotY != _appliedInvertRotY
                || invertRotZ != _appliedInvertRotZ
                || positionOffset != _appliedPositionOffset
                || rotationOffset != _appliedRotationOffset)
            {
                _appliedMap = map;
                    _appliedColorIs0To255 = colorIs0To255;
                _appliedInvertX = invertX;
                _appliedInvertY = invertY;
                _appliedInvertZ = invertZ;
                _appliedInvertRotX = invertRotX;
                _appliedInvertRotY = invertRotY;
                _appliedInvertRotZ = invertRotZ;
                _appliedPositionOffset = positionOffset;
                _appliedRotationOffset = rotationOffset;
                RebuildPoints(map, colorIs0To255, invertX, invertY, invertZ, invertRotX, invertRotY, invertRotZ, positionOffset, rotationOffset);
            }
        }

        if (exportRequested)
        {
            ExportPoints(ExportFilePath.GetValue(context));
        }

        Points.Value = _pointBuffer;
    }

    /// <summary>
    /// Parses the whole file into rows. Sets <c>_loadedPath</c> even on failure so the file is not
    /// re-read on every frame; an explicit <c>Reload</c> flank retries it.
    /// </summary>
    /// <remarks>Evaluation thread only.</remarks>
    private bool LoadFile(string path)
    {
        _loadedPath = path;
        InvalidateColumnOptions();
        _rows = null;
        _headers.Clear();
        _headerIndices.Clear();
        _lastLoggedError = string.Empty;

        if (!TryGetFilePath(path, out var resolvedPath))
        {
            LogWarn($"File not found: {path}");
            UpdatePointBuffer(null);
            SetStatus($"File not found: {path}", IStatusProvider.StatusLevel.Warning);
            return false;
        }

        try
        {
            // One stream for the length check and the read, so the length cannot drift between them.
            using var stream = new FileStream(resolvedPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > MaxCsvFileSizeInBytes)
            {
                var megabyteLimit = MaxCsvFileSizeInBytes / (1024 * 1024);
                var message = $"The CSV is {stream.Length / (1024f * 1024f):0.0} MB; files above {megabyteLimit} MB are not loaded to protect memory.";
                LogWarn(message);
                UpdatePointBuffer(null);
                SetStatus(message, IStatusProvider.StatusLevel.Error);
                return false;
            }

            using var reader = new StreamReader(stream);
            var text = reader.ReadToEnd();
            var isJson = Path.GetExtension(resolvedPath).Equals(".json", StringComparison.OrdinalIgnoreCase);

            List<string[]> rows;
            var headersInserted = false;
            if (isJson)
            {
                rows = ParseJsonRecords(text, out var jsonExceeded, out var jsonHeaders);
                if (jsonExceeded)
                {
                    var message = $"The file has more than {MaxPointCount} records; only buffers of up to {MaxPointCount} points are supported.";
                    LogWarn(message);
                    UpdatePointBuffer(null);
                    SetStatus(message, IStatusProvider.StatusLevel.Error);
                    return false;
                }

                if (rows.Count == 0)
                {
                    LogWarn("The JSON file has no records.");
                    UpdatePointBuffer(null);
                    SetStatus("The JSON file has no records.", IStatusProvider.StatusLevel.Warning);
                    return false;
                }

                // Normalize JSON records into the same header/row shape as CSV: the headers are
                // the union of the record keys in first-seen order, cells keep their raw text so
                // the unit-suffix stripping and number parsing treat both formats alike.
                _headers.AddRange(jsonHeaders);
                headersInserted = true;
            }
            else
            {
                rows = CsvPointParser.Parse(text, MaxPointCount + 1, out var exceededRowLimit);
                if (exceededRowLimit)
                {
                    var message = $"The CSV has more than {MaxPointCount} data rows; only buffers of up to {MaxPointCount} points are supported.";
                    LogWarn(message);
                    UpdatePointBuffer(null);
                    SetStatus(message, IStatusProvider.StatusLevel.Error);
                    return false;
                }

                if (rows.Count == 0)
                {
                    LogWarn("The CSV file is empty.");
                    UpdatePointBuffer(null);
                    SetStatus("The CSV file is empty.", IStatusProvider.StatusLevel.Warning);
                    return false;
                }
            }

            if (!headersInserted)
            {
                _headers.AddRange(rows[0]);
                rows.RemoveAt(0);
            }

            for (var i = 0; i < _headers.Count; i++)
            {
                var header = CsvPointParser.NormalizeHeader(_headers[i]);
                _headers[i] = header;
                if (header.Length > 0)
                {
                    _headerIndices.TryAdd(header, i);
                }
            }

            _rows = rows;
            PublishColumnOptions(path, _headers);
            return true;
        }
        catch (Exception exception)
        {
            LogError($"Failed to read CSV: {exception.Message}");
            UpdatePointBuffer(null);
            SetStatus($"Failed to read CSV: {exception.Message}", IStatusProvider.StatusLevel.Error);
            return false;
        }
    }

    /// <summary>
    /// Parses JSON records into the same header/row shape the CSV path produces: headers are the
    /// union of the record keys in first-seen order, cells keep their raw text so the unit-suffix
    /// stripping and number parsing treat both formats alike.
    /// </summary>
    private static List<string[]> ParseJsonRecords(string text, out bool exceededRowLimit, out List<string> headers)
    {
        exceededRowLimit = false;
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var records = JsonSerializer.Deserialize<List<Dictionary<string, JsonElement>>>(text, options)
                      ?? new List<Dictionary<string, JsonElement>>();

        if (records.Count > MaxPointCount)
        {
            exceededRowLimit = true;
            headers = new List<string>();
            return new List<string[]>();
        }

        headers = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var record in records)
        {
            foreach (var key in record.Keys)
            {
                if (seen.Add(key))
                    headers.Add(key);
            }
        }

        var rows = new List<string[]>(records.Count);
        foreach (var record in records)
        {
            var row = new string[headers.Count];
            for (var i = 0; i < headers.Count; i++)
            {
                row[i] = record.TryGetValue(headers[i], out var element)
                            ? element.ValueKind switch
                                  {
                                      JsonValueKind.String => element.GetString() ?? string.Empty,
                                      JsonValueKind.Null => string.Empty,
                                      _ => element.GetRawText(),
                                  }
                            : string.Empty;
            }

            rows.Add(row);
        }

        return rows;
    }

    /// <summary>
    /// Reads only the header line for the column dropdown. Runs on the UI thread and must not touch
    /// evaluation-thread state; the result is published as a new immutable snapshot under the
    /// header lock, so an older request can never overwrite a newer one.
    /// </summary>
    private void LoadColumnNamesFromHeader(string path)
    {
        int version;
        lock (_headerLock)
        {
            version = ++_headerVersion;
            _headerSourcePath = path;
        }

        var options = new[] { NoColumnOption };
        var hasResult = false;

        if (string.IsNullOrWhiteSpace(path))
        {
            hasResult = true; // No file: the dropdown offers only "(none)".
        }
        else if (TryGetFilePath(path, out var resolvedPath))
        {
            try
            {
                using var reader = new StreamReader(resolvedPath);
                var firstLine = reader.ReadLine();
                if (firstLine == null)
                {
                    hasResult = true; // Empty file: no columns to offer.
                }
                else
                {
                    var rows = CsvPointParser.Parse(firstLine);
                    if (rows.Count > 0)
                    {
                        options = BuildColumnOptions(rows[0]);
                    }

                    hasResult = true;
                }
            }
            catch
            {
                // The evaluation pass reports unreadable files; the dropdown just stays empty here.
            }
        }

        lock (_headerLock)
        {
            if (version != _headerVersion)
            {
                return; // A newer request or a full load owns the snapshot now.
            }

            if (!string.Equals(_headerSourcePath, path, StringComparison.Ordinal))
            {
                return; // Another path was claimed while this header was being read.
            }

            if (hasResult)
            {
                _columnOptions = options;
            }
            else
            {
                // Release the claim so a later frame can retry a file that was briefly unavailable.
                _headerSourcePath = string.Empty;
            }
        }
    }

    private void InvalidateColumnOptions()
    {
        lock (_headerLock)
        {
            _headerVersion++;
            _headerSourcePath = string.Empty;
            _columnOptions = new[] { NoColumnOption };
        }
    }

    private void PublishColumnOptions(string path, IReadOnlyList<string> headers)
    {
        var options = BuildColumnOptions(headers);

        lock (_headerLock)
        {
            // A newer UI request for another path wins; keep its snapshot instead.
            if (_headerSourcePath.Length > 0 && !string.Equals(_headerSourcePath, path, StringComparison.Ordinal))
            {
                return;
            }

            _headerVersion++;
            _headerSourcePath = path;
            _columnOptions = options;
        }
    }

    private static string[] BuildColumnOptions(IReadOnlyList<string> headers)
    {
        var options = new string[headers.Count + 1];
        options[0] = NoColumnOption;
        var count = 1;

        for (var i = 0; i < headers.Count; i++)
        {
            var header = CsvPointParser.NormalizeHeader(headers[i]);
            if (header.Length > 0)
            {
                options[count++] = header;
            }
        }

        if (count != options.Length)
        {
            Array.Resize(ref options, count);
        }

        return options;
    }

    private ColumnMap ResolveColumns(EvaluationContext context)
    {
        return new ColumnMap
                   {
                       PositionX = ResolveIndex(PositionX.GetValue(context)),
                       PositionY = ResolveIndex(PositionY.GetValue(context)),
                       PositionZ = ResolveIndex(PositionZ.GetValue(context)),
                       RotationW = ResolveIndex(RotationW.GetValue(context)),
                       RotationX = ResolveIndex(RotationX.GetValue(context)),
                       RotationY = ResolveIndex(RotationY.GetValue(context)),
                       RotationZ = ResolveIndex(RotationZ.GetValue(context)),
                       ColorR = ResolveIndex(ColorR.GetValue(context)),
                       ColorG = ResolveIndex(ColorG.GetValue(context)),
                       ColorB = ResolveIndex(ColorB.GetValue(context)),
                       ColorA = ResolveIndex(ColorA.GetValue(context)),
                       ScaleX = ResolveIndex(ScaleX.GetValue(context)),
                       ScaleY = ResolveIndex(ScaleY.GetValue(context)),
                       ScaleZ = ResolveIndex(ScaleZ.GetValue(context)),
                       F1 = ResolveIndex(F1.GetValue(context)),
                       F2 = ResolveIndex(F2.GetValue(context)),
                   };
    }

    private int ResolveIndex(string? columnName)
    {
        if (string.IsNullOrWhiteSpace(columnName))
        {
            return -1;
        }

        return _headerIndices.TryGetValue(columnName, out var index) ? index : -1;
    }

    /// <remarks>Evaluation thread only.</remarks>
    private void RebuildPoints(in ColumnMap map, bool colorIs0To255,
                               bool invertX, bool invertY, bool invertZ,
                               bool invertRotX, bool invertRotY, bool invertRotZ,
                               Vector3 positionOffset, Vector3 rotationOffset)
    {
        var rows = _rows;
        if (rows == null || rows.Count == 0)
        {
            LogWarn("The CSV has no data rows.");
            _lastPoints = null;
            UpdatePointBuffer(null);
            SetStatus("The CSV has no data rows.", IStatusProvider.StatusLevel.Warning);
            return;
        }

        if (rows.Count > MaxPointCount)
        {
            LogWarn($"The CSV has {rows.Count} rows; a point buffer supports at most {MaxPointCount}.");
            _lastPoints = null;
            UpdatePointBuffer(null);
            SetStatus($"The CSV has {rows.Count} rows; a point buffer supports at most {MaxPointCount}.",
                      IStatusProvider.StatusLevel.Error);
            return;
        }

        var isQuaternion = map.RotationW >= 0;
        var points = new Point[rows.Count];
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            points[i] = new Point
                            {
                                Position = CsvPointParser.ApplyPosition(new Vector3(GetCellFloat(row, map.PositionX, 0),
                                                                                     GetCellFloat(row, map.PositionY, 0),
                                                                                     GetCellFloat(row, map.PositionZ, 0)),
                                                                         invertX, invertY, invertZ, positionOffset),
                                F1 = GetCellFloat(row, map.F1, 1),
                                F2 = GetCellFloat(row, map.F2, 1),
                                Color = new Vector4(GetCellColor(row, map.ColorR, colorIs0To255),
                                                    GetCellColor(row, map.ColorG, colorIs0To255),
                                                    GetCellColor(row, map.ColorB, colorIs0To255),
                                                    GetCellColor(row, map.ColorA, colorIs0To255)),
                                Scale = new Vector3(GetCellFloat(row, map.ScaleX, 1),
                                                    GetCellFloat(row, map.ScaleY, 1),
                                                    GetCellFloat(row, map.ScaleZ, 1)),
                                Orientation = BuildOrientation(row, map, isQuaternion, invertRotX, invertRotY, invertRotZ, rotationOffset),
                            };
        }

        _lastPoints = points;
        UpdatePointBuffer(points);
        SetStatus($"Loaded {points.Length} points · {CountMapped(map)} attributes mapped", IStatusProvider.StatusLevel.Success);
    }

    /// <summary>
    /// Builds the point's orientation: mapped rotation values, the invert switches and the
    /// rotation offset, in that order.
    /// </summary>
    private static Quaternion BuildOrientation(string[] row, in ColumnMap map, bool isQuaternion,
                                               bool invertRotX, bool invertRotY, bool invertRotZ,
                                               Vector3 rotationOffset)
    {
        var w = GetCellFloat(row, map.RotationW, 1);
        var x = GetCellFloat(row, map.RotationX, 0);
        var y = GetCellFloat(row, map.RotationY, 0);
        var z = GetCellFloat(row, map.RotationZ, 0);
        var orientation = CsvPointParser.BuildOrientation(w, x, y, z, isQuaternion, invertRotX, invertRotY, invertRotZ);
        return CsvPointParser.ApplyRotationOffset(orientation, rotationOffset);
    }

    /// <summary>Parses a cell, stripping unit suffixes like <c>m</c> or <c>°</c> first.</summary>
    private static float GetCellFloat(string[] row, int index, float fallback)
    {
        if (index < 0 || index >= row.Length)
            return fallback;

        return TryParseCell(row[index], out var value) ? value : fallback;
    }

    /// <summary>Parses a color cell, stripping unit suffixes and optionally scaling 8-bit values.</summary>
    private static float GetCellColor(string[] row, int index, bool colorIs0To255)
    {
        if (index < 0 || index >= row.Length)
            return 1;

        return TryParseCell(row[index], out var value) ? (colorIs0To255 ? value / 255f : value) : 1;
    }

    private static bool TryParseCell(string? raw, out float value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var cleaned = raw.Replace("m", string.Empty).Replace("°", string.Empty).Trim();
        return float.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>
    /// Writes the mapped points to the export file; the extension picks CSV (Euler degrees) or
    /// JSON (quaternion components). Reports failures through the status line.
    /// </summary>
    private void ExportPoints(string exportPath)
    {
        var points = _lastPoints;
        if (points == null || points.Length == 0)
        {
            SetStatus("Nothing to export - load a file first.", IStatusProvider.StatusLevel.Warning);
            return;
        }

        var path = exportPath ?? string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            SetStatus("Set an export file address first: PackageName:folder/file.ext or an absolute path.",
                      IStatusProvider.StatusLevel.Warning);
            return;
        }

        if (!AssetRegistry.TryResolveAddressForWriting(path, this, out var resolvedPath, out var failureReason))
        {
            SetStatus($"Can't export: {failureReason}", IStatusProvider.StatusLevel.Warning);
            return;
        }

        try
        {
            var ext = Path.GetExtension(resolvedPath).ToLowerInvariant();
            if (ext == ".json")
                SavePointsAsJson(resolvedPath, points);
            else if (ext == ".csv")
                SavePointsAsCsv(resolvedPath, points);
            else
                throw new NotSupportedException($"Unsupported export format '{ext}'. Use .csv or .json.");

            SetStatus($"Exported {points.Length} points to {Path.GetFileName(resolvedPath)}", IStatusProvider.StatusLevel.Success);
        }
        catch (Exception exception)
        {
            SetStatus($"Export failed: {exception.Message}", IStatusProvider.StatusLevel.Error);
            Log.Error($"DataPointConverter: export failed: {exception.Message}", this);
        }
    }

    private static void SavePointsAsJson(string filePath, Point[] points)
    {
        var jsonPoints = points.Select(p => new
                                               {
                                                   Position = new { p.Position.X, p.Position.Y, p.Position.Z },
                                                   Orientation = new { p.Orientation.W, p.Orientation.X, p.Orientation.Y, p.Orientation.Z },
                                                   Scale = new { p.Scale.X, p.Scale.Y, p.Scale.Z },
                                                   p.F1,
                                                   p.F2,
                                                   Color = new { p.Color.X, p.Color.Y, p.Color.Z, p.Color.W },
                                               })
                                .ToList();

        var options = new JsonSerializerOptions { WriteIndented = true };
        File.WriteAllText(filePath, JsonSerializer.Serialize(jsonPoints, options));
    }

    private static void SavePointsAsCsv(string filePath, Point[] points)
    {
        using var writer = new StreamWriter(filePath);
        writer.WriteLine("Position X,Position Y,Position Z,Rotation X,Rotation Y,Rotation Z,F1,F2,Scale X,Scale Y,Scale Z,Color R,Color G,Color B,Color A");

        foreach (var p in points)
        {
            var euler = ToEulerAngles(p.Orientation);
            writer.WriteLine(string.Format(CultureInfo.InvariantCulture,
                                           "{0},{1},{2},{3},{4},{5},{6},{7},{8},{9},{10},{11},{12},{13},{14}",
                                           p.Position.X, p.Position.Y, p.Position.Z,
                                           euler.X, euler.Y, euler.Z,
                                           p.F1, p.F2,
                                           p.Scale.X, p.Scale.Y, p.Scale.Z,
                                           p.Color.X, p.Color.Y, p.Color.Z, p.Color.W));
        }
    }

    private static Vector3 ToEulerAngles(Quaternion q)
    {
        Vector3 angles = new();
        double sinrCosp = 2 * (q.W * q.X + q.Y * q.Z);
        double cosrCosp = 1 - 2 * (q.X * q.X + q.Y * q.Y);
        angles.X = (float)Math.Atan2(sinrCosp, cosrCosp);

        double sinp = 2 * (q.W * q.Y - q.Z * q.X);
        if (Math.Abs(sinp) >= 1)
            angles.Y = (float)Math.CopySign(Math.PI / 2, sinp);
        else
            angles.Y = (float)Math.Asin(sinp);

        double sinyCosp = 2 * (q.W * q.Z + q.X * q.Y);
        double cosyCosp = 1 - 2 * (q.Y * q.Y + q.Z * q.Z);
        angles.Z = (float)Math.Atan2(sinyCosp, cosyCosp);
        return angles;
    }

    private static int CountMapped(in ColumnMap map)
    {
        var count = 0;
        if (map.PositionX >= 0) count++;
        if (map.PositionY >= 0) count++;
        if (map.PositionZ >= 0) count++;
        if (map.RotationW >= 0) count++;
        if (map.RotationX >= 0) count++;
        if (map.RotationY >= 0) count++;
        if (map.RotationZ >= 0) count++;
        if (map.ColorR >= 0) count++;
        if (map.ColorG >= 0) count++;
        if (map.ColorB >= 0) count++;
        if (map.ColorA >= 0) count++;
        if (map.ScaleX >= 0) count++;
        if (map.ScaleY >= 0) count++;
        if (map.ScaleZ >= 0) count++;
        if (map.F1 >= 0) count++;
        if (map.F2 >= 0) count++;
        return count;
    }

    /// <summary>
    /// Uploads the points, reusing the GPU buffer while the point count is unchanged.
    /// </summary>
    /// <remarks>
    /// Evaluation thread only. A count change disposes and recreates the buffer because a structured
    /// buffer cannot be resized in place; downstream operators re-read the slot every frame.
    /// </remarks>
    private void UpdatePointBuffer(Point[]? points)
    {
        var count = points?.Length ?? 0;
        if (count == 0)
        {
            _pointBuffer?.Dispose();
            _pointBuffer = null;
            return;
        }

        var currentCount = _pointBuffer?.Buffer != null ? _pointBuffer.Buffer.Description.SizeInBytes / Point.Stride : 0;
        if (count != currentCount)
        {
            _pointBuffer?.Dispose();
            _pointBuffer = null;
        }

        if (_pointBuffer == null)
        {
            _pointBuffer = new BufferWithViews();
            ResourceManager.SetupStructuredBuffer(points!, Point.Stride * count, Point.Stride, ref _pointBuffer.Buffer);
            ResourceManager.CreateStructuredBufferSrv(_pointBuffer.Buffer, ref _pointBuffer.Srv);
            ResourceManager.CreateStructuredBufferUav(_pointBuffer.Buffer, UnorderedAccessViewBufferFlags.None, ref _pointBuffer.Uav);
        }
        else
        {
            ResourceManager.Device.ImmediateContext.UpdateSubresource(points!, _pointBuffer.Buffer!);
        }
    }

    private void SetStatus(string message, IStatusProvider.StatusLevel level)
    {
        // One immutable snapshot keeps the message and level consistent for a reader.
        _status = new StatusSnapshot(message, level);
    }

    private void LogWarn(string message)
    {
        Log.Warning($"DataPointConverter: {message}", this);
    }

    private void LogError(string message)
    {
        // File failures happen once per load; the catch-all can repeat every frame. Log the first
        // occurrence of a message and stay quiet while it persists.
        if (string.Equals(_lastLoggedError, message, StringComparison.Ordinal))
        {
            return;
        }

        _lastLoggedError = message;
        Log.Error($"DataPointConverter: {message}", this);
    }

    private InputSlot<string>? GetMappingSlot(Guid inputId)
    {
        if (inputId == PositionX.Id) return PositionX;
        if (inputId == PositionY.Id) return PositionY;
        if (inputId == PositionZ.Id) return PositionZ;
        if (inputId == RotationW.Id) return RotationW;
        if (inputId == RotationX.Id) return RotationX;
        if (inputId == RotationY.Id) return RotationY;
        if (inputId == RotationZ.Id) return RotationZ;
        if (inputId == ColorR.Id) return ColorR;
        if (inputId == ColorG.Id) return ColorG;
        if (inputId == ColorB.Id) return ColorB;
        if (inputId == ColorA.Id) return ColorA;
        if (inputId == ScaleX.Id) return ScaleX;
        if (inputId == ScaleY.Id) return ScaleY;
        if (inputId == ScaleZ.Id) return ScaleZ;
        if (inputId == F1.Id) return F1;
        if (inputId == F2.Id) return F2;
        return null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _pointBuffer?.Dispose();
            _pointBuffer = null;
            _rows = null;
            _headers.Clear();
            _headerIndices.Clear();
        }

        base.Dispose(disposing);
    }

    private static readonly ColumnMap UnmappedColumns = new()
                                                            {
                                                                PositionX = -1,
                                                                PositionY = -1,
                                                                PositionZ = -1,
                                                                RotationW = -1,
                                                                RotationX = -1,
                                                                RotationY = -1,
                                                                RotationZ = -1,
                                                                ColorR = -1,
                                                                ColorG = -1,
                                                                ColorB = -1,
                                                                ColorA = -1,
                                                                ScaleX = -1,
                                                                ScaleY = -1,
                                                                ScaleZ = -1,
                                                                F1 = -1,
                                                                F2 = -1,
                                                            };

    private const string NoColumnOption = "(none)";

    /// <summary>Refuse files that would need more memory than the editor should reserve for one op.</summary>
    private const long MaxCsvFileSizeInBytes = 128L * 1024 * 1024;

    /// <summary>
    /// Upper bound for one point buffer. Also keeps <see cref="Point.Stride"/> * count inside an
    /// <see cref="int"/>; the parser stops after this many data rows.
    /// </summary>
    private const int MaxPointCount = 2_000_000;

    /// <summary>Reports a status message and level as one consistent pair.</summary>
    private sealed class StatusSnapshot
    {
        public readonly string Message;
        public readonly IStatusProvider.StatusLevel Level;

        public StatusSnapshot(string message, IStatusProvider.StatusLevel level)
        {
            Message = message;
            Level = level;
        }
    }

    // Shared with the UI thread. The options array is published as a whole, never mutated.
    private readonly object _headerLock = new();
    private volatile string[] _columnOptions = new[] { NoColumnOption };
    private volatile string _headerSourcePath = string.Empty;

    // Guards the publish order of _columnOptions; only touched inside _headerLock.
    private int _headerVersion;

    // Evaluation-thread-only state.
    private readonly List<string> _headers = new();
    private readonly Dictionary<string, int> _headerIndices = new(StringComparer.OrdinalIgnoreCase);
    private List<string[]>? _rows;
    private string _loadedPath = string.Empty;
    private BufferWithViews? _pointBuffer;
    private ColumnMap _appliedMap = UnmappedColumns;
    private bool _appliedColorIs0To255;
    private bool _appliedInvertX;
    private bool _appliedInvertY;
    private bool _appliedInvertZ;
    private bool _appliedInvertRotX;
    private bool _appliedInvertRotY;
    private bool _appliedInvertRotZ;
    private Vector3 _appliedPositionOffset;
    private Vector3 _appliedRotationOffset;
    private bool _defaultsApplied;
    private bool _reloadTriggered;
    private bool _convertTriggered;
    private bool _exportTriggered;
    private Point[]? _lastPoints;
    private string _lastLoggedError = string.Empty;

    // Read by the UI thread; replaced atomically on the evaluation thread.
    private volatile StatusSnapshot _status = new("No CSV file selected.", IStatusProvider.StatusLevel.Notice);
}
