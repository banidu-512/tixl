# CSV files as assets (CsvToPoints)

Manual test set for `.csv` / `.tsv` asset support and the [CsvToPoints] op.

## 1. Drop a CSV file into the graph

1. Drag a `.csv` or `.tsv` file from Explorer onto the graph.
2. Expected: the file imports into `Assets/csv/` (no "Unsupported asset type" warning), and a [CsvToPoints] op is created with `FilePath` set to the imported file.

## 2. CsvToPoints column mapping

1. Select the [CsvToPoints] op: the node shows the selected file name; the parameter panel lists one column dropdown per point attribute (Position X/Y/Z, Rotation W/X/Y/Z, Color RGBA, Scale XYZ, F1, F2).
2. Expected: the dropdowns list the file's header row; mapping Position X/Y/Z moves the points; the status line reads "Loaded N points · M attributes mapped".
3. Map a header that does not exist in the file.
   Expected: warning status "No column '<name>' in the CSV file.", the attribute keeps its default.

## 3. Invert switches and offsets

1. Toggle Invert X / Y / Z on mapped position columns.
   Expected: the affected points mirror around the origin; toggling back restores positions.
2. Toggle Invert Rot X / Y / Z on mapped rotation columns.
   Expected: euler angles negate per axis; with RotationMode = Quaternion the quaternion conjugates (inverse rotation).
3. Set PositionOffset to a non-zero vector.
   Expected: every point shifts by the same world-space offset, after the inversion.
4. Set RotationOffset (yaw, pitch, roll in degrees).
   Expected: every orientation is rotated by the offset in world space, on top of the mapped rotation and its inversion.

## 4. Delimiter detection and unit suffixes

1. Load a semicolon- or tab-separated file; quoted cells with embedded delimiters or line breaks.
   Expected: rows split correctly regardless of delimiter.
2. Cells with unit suffixes (`1.5m`, `90°`, `12W`).
   Expected: parsed as numbers; invalid cells read as 0 with a warning.

## 5. Reload

1. Edit the loaded file on disk and save.
   Expected: the points stay until [CsvToPoints] re-evaluates with a changed path; press `Reload` to re-read the same file.
2. Delete or rename the loaded file.
   Expected: warning status "File not found: ..."; points drop to none; press `Reload` after restoring the file to bring them back.
