#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using T3.Core.DataTypes;

namespace T3.Core.Output;

/// <summary>
/// Reads the ILDA image-data file format (the .ild test patterns shipped with the output setup) into
/// the pipeline's <see cref="LaserPoint"/> frame. Two record layouts turn up in the wild and are told
/// apart by their status byte: the true-color layout puts it at byte 4 (then B, G, R), the classic
/// indexed layout at byte 6 (then a palette index we render white, since a lone frame carries no
/// palette). The layout is detected per file, not assumed: a wrong guess would read the blanking bit
/// from the wrong byte and smear every jump.
///
/// Only the first frame is read - the test patterns are single-frame calibration images. Unknown or
/// broken files return null so the caller can fall back to a drawn pattern instead of a dark screen.
/// </summary>
public static class IldaPatternFile
{
    private const int HeaderLength = 32;

    /// <summary>Loads one of the embedded test patterns by file name (e.g. "ramps.ild").</summary>
    public static LaserPoint[]? LoadEmbedded(string fileName)
    {
        var assembly = Assembly.GetExecutingAssembly();
        var resource = $"TestPatterns.{fileName}";
        using var stream = assembly.GetManifestResourceStream(resource);
        return stream == null ? null : Load(stream);
    }

    public static LaserPoint[]? Load(Stream stream)
    {
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return Parse(buffer.ToArray());
    }

    public static LaserPoint[]? Parse(byte[] data)
    {
        if (data.Length < HeaderLength + 8 || !IsIlda(data, 0))
            return null;

        var records = (data[24] << 8) | data[25];
        if (records <= 0)
            return null;

        // BeamTracer appends a second 32-byte header (name "END") after the last frame, so the
        // record area is shorter than the file. Ignore it rather than reading 4 phantom records.
        var dataEnd = data.Length;
        if (data.Length >= HeaderLength * 2 && IsIlda(data, data.Length - HeaderLength))
            dataEnd -= HeaderLength;

        var recordLength = (dataEnd - HeaderLength) / records;
        if (recordLength is not (8 or 10) || HeaderLength + recordLength * records > dataEnd)
            return null;

        var statusOffset = recordLength == 10 ? 6 : DetectStatusOffset(data, records, recordLength);
        var points = new List<LaserPoint>(records);
        for (var r = 0; r < records; r++)
        {
            var o = HeaderLength + r * recordLength;
            var x = ReadInt16BigEndian(data, o);
            var y = ReadInt16BigEndian(data, o + 2);
            var status = data[o + statusOffset];
            var blanked = (status & 0x40) != 0;

            if (blanked)
            {
                points.Add(LaserPoint.CreateBlanked(x, y));
            }
            else if (recordLength == 10)
            {
                // Format 5: X, Y, Z, status, B, G, R (8-bit channels).
                points.Add(FromBytes(x, y, data[o + 7], data[o + 8], data[o + 9]));
            }
            else if (statusOffset == 4)
            {
                // True color with 8-byte records: X, Y, status, B, G, R.
                points.Add(FromBytes(x, y, data[o + 5], data[o + 6], data[o + 7]));
            }
            else
            {
                // Indexed layout with no palette in the file: draw it white so the geometry reads.
                points.Add(new LaserPoint(x, y, 65535, 65535, 65535));
            }

            if ((status & 0x80) != 0)
                break;
        }

        return points.Count == 0 ? null : points.ToArray();
    }

    /// <summary>Picks the byte that carries the ILDA status flags. The frame has exactly one
    /// "last point" bit, which identifies the status byte reliably; the blanking bit position is a
    /// secondary check (a test pattern blanks a few percent to a few tens of percent).</summary>
    private static int DetectStatusOffset(byte[] data, int records, int recordLength)
    {
        var best = 4;
        var bestScore = int.MinValue;
        foreach (var candidate in (ReadOnlySpan<int>)[4, 6])
        {
            var lastBits = 0;
            var blankBits = 0;
            var lastRecordBit = false;
            for (var r = 0; r < records; r++)
            {
                var status = data[HeaderLength + r * recordLength + candidate];
                if ((status & 0x80) != 0)
                {
                    lastBits++;
                    if (r == records - 1)
                        lastRecordBit = true;
                }

                if ((status & 0x40) != 0)
                    blankBits++;
            }

            var score = 0;
            if (lastBits == 1)
                score += 100;
            if (lastRecordBit)
                score += 50;

            var blankRatio = blankBits / (float)records;
            if (blankRatio is > 0.01f and < 0.6f)
                score += 20;

            score -= Math.Abs(lastBits - 1);
            if (score > bestScore)
            {
                bestScore = score;
                best = candidate;
            }
        }

        return best;
    }

    private static LaserPoint FromBytes(int x, int y, byte b, byte g, byte r)
        => new(x, y, r * 257, g * 257, b * 257, 65535);

    private static bool IsIlda(byte[] data, int offset)
        => data[offset] == 'I' && data[offset + 1] == 'L' && data[offset + 2] == 'D' && data[offset + 3] == 'A';

    private static short ReadInt16BigEndian(byte[] data, int offset)
        => (short)((data[offset] << 8) | data[offset + 1]);
}
