#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using T3.Core.DataTypes;
using T3.Core.Resource;
using T3.Core.Stats;
using T3.Core.Utils;

namespace Lib.io.file;

/// <summary>
/// Reads a CSV or TSV file and exposes its table as data: one <see cref="Dict{T}"/> holding the
/// selected row's cells keyed by their headers, the numeric values of one column as a float array,
/// the row count and the header names. The file is cached and re-read when it changes on disk or
/// when <c>TriggerUpdate</c> flanks.
/// </summary>
[Guid("1df84b61-c84f-4a7c-8520-4477da97c6b2")]
internal sealed class ReadCsv : Instance<ReadCsv>, IStatusProvider, IDescriptiveFilename
{
    public ReadCsv()
    {
        _fileContents = new Resource<string>(FilePath, TryLoad);
        _fileContents.AddDependentSlots(Headers);
        _fileContents.AddDependentSlots(Row);
        _fileContents.AddDependentSlots(Values);
        _fileContents.AddDependentSlots(RowCount);
        Headers.UpdateAction += Update;
        Row.UpdateAction += Update;
        Values.UpdateAction += Update;
        RowCount.UpdateAction += Update;
        TriggerUpdate.UpdateAction += OnTriggerUpdate;
    }

    private void OnTriggerUpdate(EvaluationContext context)
    {
        _fileContents.MarkFileAsChanged();
    }

    private bool TryLoad(FileResource file, string currentValue, out string newValue, out string failureReason)
    {
        if (!file.TryOpenFileStream(out var stream, out failureReason, FileAccess.Read))
        {
            newValue = null;
            return false;
        }

        try
        {
            using var fileStream = stream;
            using var reader = new StreamReader(fileStream);
            newValue = reader.ReadToEnd();
            this.ClearErrorState();
            return true;
        }
        catch (Exception e)
        {
            failureReason = $"Failed to read file {file.AbsolutePath}: {e.Message}";
            this.LogErrorState(failureReason);
            newValue = null;
            return false;
        }
    }

    private void Update(EvaluationContext context)
    {
        TriggerUpdate.GetValue(context);
        var content = _fileContents.GetValue(context);
        if (!ReferenceEquals(content, _parsedContent))
        {
            _parsedContent = content;
            Parse(content);
        }

        Headers.Value = _headersText;
        Headers.DirtyFlag.Clear();
        RowCount.Value = _rowCount;
        RowCount.DirtyFlag.Clear();

        var rowIndex = RowIndex.GetValue(context);
        var row = _rowCount > 0 ? Math.Clamp(rowIndex, 0, _rowCount - 1) : -1;
        if (row != _publishedRow || _rowVersion != _parsedVersion)
        {
            _publishedRow = row;
            _rowVersion = _parsedVersion;
            _row.Clear();
            if (row >= 0)
            {
                var cells = _rows[row];
                var columnCount = Math.Min(cells.Length, _headers.Count);
                for (var index = 0; index < columnCount; index++)
                    _row[_headers[index]] = cells[index];
            }
        }

        Row.Value = _row;
        Row.DirtyFlag.Clear();

        var columnName = ColumnName.GetValue(context);
        if (columnName != _columnName || _valuesVersion != _parsedVersion)
        {
            _columnName = columnName;
            _valuesVersion = _parsedVersion;
            FillColumn(columnName);
        }

        Values.Value = _values;
        Values.DirtyFlag.Clear();
    }

    private void FillColumn(string columnName)
    {
        var columnIndex = -1;
        for (var index = 0; index < _headers.Count; index++)
        {
            if (!string.Equals(_headers[index], columnName, StringComparison.OrdinalIgnoreCase))
                continue;

            columnIndex = index;
            break;
        }

        if (columnIndex < 0)
        {
            _values = [];
            if (_rowCount > 0 && !string.IsNullOrEmpty(columnName))
                SetStatusWarning($"No column '{columnName}' in the CSV file.");
            return;
        }

        var values = new float[_rowCount];
        var unparsable = 0;
        for (var row = 0; row < _rowCount; row++)
        {
            var cells = _rows[row];
            if (columnIndex >= cells.Length || !float.TryParse(cells[columnIndex], NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            {
                values[row] = 0f;
                unparsable++;
                continue;
            }

            values[row] = value;
        }

        _values = values;
        if (unparsable > 0)
            SetStatusWarning($"{unparsable} of {_rowCount} cells in '{columnName}' are not numeric and read as 0.");
    }

    private void Parse(string content)
    {
        _parsedVersion++;
        _headers.Clear();
        _rows.Clear();
        _values = [];
        _publishedRow = -1;
        _columnName = null;

        if (string.IsNullOrEmpty(content))
        {
            _headersText = string.Empty;
            _rowCount = 0;
            SetStatusWarning("The CSV file is empty.");
            return;
        }

        var delimiter = DetectDelimiter(content);
        var records = ParseRecords(content, delimiter);
        if (records.Count == 0)
        {
            _headersText = string.Empty;
            _rowCount = 0;
            SetStatusWarning("The CSV file has no rows.");
            return;
        }

        _headers.AddRange(records[0]);
        _rowCount = records.Count - 1;
        for (var index = 1; index < records.Count; index++)
            _rows.Add(records[index]);

        _headersText = string.Join("\n", _headers);
        SetStatusSuccess($"Loaded {_rowCount} rows x {_headers.Count} columns.");
    }

    private static char DetectDelimiter(string content)
    {
        var lineEnd = content.IndexOf('\n');
        if (lineEnd < 0)
            lineEnd = content.Length;

        int commaCount = 0;
        int semicolonCount = 0;
        int tabCount = 0;
        var inQuotes = false;
        for (var index = 0; index < lineEnd; index++)
        {
            var c = content[index];
            if (c == '"')
                inQuotes = !inQuotes;
            else if (!inQuotes)
            {
                if (c == ',')
                    commaCount++;
                else if (c == ';')
                    semicolonCount++;
                else if (c == '\t')
                    tabCount++;
            }
        }

        if (semicolonCount > commaCount && semicolonCount > tabCount)
            return ';';
        if (tabCount > commaCount)
            return '\t';
        return ',';
    }

    private static List<string[]> ParseRecords(string content, char delimiter)
    {
        var records = new List<string[]>();
        var cells = new List<string>();
        var cell = new System.Text.StringBuilder();
        var inQuotes = false;
        var cellStarted = false;
        for (var index = 0; index < content.Length; index++)
        {
            var c = content[index];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (index + 1 < content.Length && content[index + 1] == '"')
                    {
                        cell.Append('"');
                        index++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    cell.Append(c);
                }

                continue;
            }

            switch (c)
            {
                case '"':
                    inQuotes = true;
                    cellStarted = true;
                    break;
                case '\r':
                    break;
                case '\n':
                    cells.Add(cell.ToString());
                    records.Add(cells.ToArray());
                    cells.Clear();
                    cell.Clear();
                    cellStarted = false;
                    break;
                case ';':
                case ',':
                case '\t':
                    if (c != delimiter)
                    {
                        cell.Append(c);
                        cellStarted = true;
                        break;
                    }

                    cells.Add(cell.ToString());
                    cell.Clear();
                    cellStarted = false;
                    break;
                default:
                    cell.Append(c);
                    cellStarted = true;
                    break;
            }
        }

        if (cellStarted || cell.Length > 0 || cells.Count > 0)
        {
            cells.Add(cell.ToString());
            records.Add(cells.ToArray());
        }

        return records;
    }

    private void SetStatusWarning(string message)
    {
        _statusLevel = IStatusProvider.StatusLevel.Warning;
        _statusMessage = message;
    }

    private void SetStatusSuccess(string message)
    {
        _statusLevel = IStatusProvider.StatusLevel.Success;
        _statusMessage = message;
    }

    IStatusProvider.StatusLevel IStatusProvider.GetStatusLevel() => _statusLevel;
    string? IStatusProvider.GetStatusMessage() => _statusMessage;

    private IStatusProvider.StatusLevel _statusLevel = IStatusProvider.StatusLevel.Undefined;
    private string? _statusMessage;
    private string? _parsedContent;
    private int _parsedVersion;
    private readonly List<string> _headers = [];
    private readonly List<string[]> _rows = [];
    private string _headersText = string.Empty;
    private int _rowCount;
    private readonly Dict<string> _row = new(string.Empty);
    private int _publishedRow = -1;
    private int _rowVersion = -1;
    private string? _columnName;
    private float[] _values = [];
    private int _valuesVersion = -1;
    private Resource<string> _fileContents;

    public IEnumerable<string> FileFilter => ["*.csv", "*.tsv"];
    public InputSlot<string> SourcePathSlot => FilePath;

    [Input(Guid = "ad2c76b9-58bb-47b2-9af1-cdbfa45701c1")]
    public readonly InputSlot<string> FilePath = new();

    [Input(Guid = "83c7feb7-0347-4159-beb1-ef648e70d71f")]
    public readonly InputSlot<bool> TriggerUpdate = new();

    [Input(Guid = "7603b857-663e-4935-b2f1-5cf9f381bfe7")]
    public readonly InputSlot<int> RowIndex = new();

    [Input(Guid = "523c712f-177c-414d-9f50-8dd6e85cb604")]
    public readonly InputSlot<string> ColumnName = new();

    [Output(Guid = "76f1a302-3724-41e7-a983-5f497f909c56")]
    public readonly Slot<Dict<string>> Row = new();

    [Output(Guid = "33e2beb6-d6d5-47e4-b8d7-f18a9deebb60")]
    public readonly Slot<float[]> Values = new();

    [Output(Guid = "090c3cdd-a074-4d61-9c0b-fbffd7da0bbb")]
    public readonly Slot<string> Headers = new();

    [Output(Guid = "6e4da5e2-b72d-4bb2-a016-d9c38acadbc8")]
    public readonly Slot<int> RowCount = new();
}
