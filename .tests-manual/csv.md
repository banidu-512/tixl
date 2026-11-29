# CSV files as assets (ReadCsv)

Manual test set for `.csv` / `.tsv` support and the [ReadCsv] op.

## Setup

- A project with an `Assets/` folder.
- A small CSV with a header row, e.g.:

```csv
Name,Value,Tag
alpha,1.5,"first, item"
beta,-2.25,
gamma,0,
```

## 1. Import by dropping

1. Drop the `.csv` file onto the graph window.
2. Expected: the file imports into `Assets/csv/` (no "Unsupported asset type" warning), and a [ReadCsv] op is created with `FilePath` set to the imported file.

## 2. Row dictionary

1. Select the [ReadCsv] op and open its output description / connect [ReadCsv].Row into a consumer that shows dictionary entries.
2. Expected: `Row` holds the cells of data row 0 keyed by their headers (`Name` = `alpha`, `Value` = `1.5`, `Tag` = `first, item` — the quoted comma stays inside the cell).
3. Change `RowIndex` to 1, then 5 (out of range).
4. Expected: the dictionary follows the row; an out-of-range index clamps to the last row.

## 3. Column values

1. Set `ColumnName` to `Value`.
2. Expected: `Values` returns `[1.5, -2.25, 0]`; the status shows no warning.
3. Set `ColumnName` to `name` (different capitalization) — column matching is case-insensitive.
4. Set `ColumnName` to `Missing`.
5. Expected: `Values` is empty and the status reports the missing column.

## 4. Delimiters and reload

1. Save a semicolon-delimited variant (headers `Name;Value`) — expected: parsed correctly without configuration.
2. Save a tab-separated `.tsv` variant — expected: parsed correctly.
3. With the editor running, edit the file on disk and save.
4. Expected: outputs update without touching the editor; pressing `TriggerUpdate` forces an immediate re-read.

## 5. Robustness

1. Point `FilePath` at a file that doesn't exist.
2. Expected: the op shows an error status; the editor does not crash.
3. An empty `.csv` file.
4. Expected: warning status, `RowCount` = 0, empty outputs.
