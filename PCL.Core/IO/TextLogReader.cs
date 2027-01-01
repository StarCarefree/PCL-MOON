using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using PCL.Core.Utils.Codecs;

namespace PCL.Core.IO;

public static class TextLogReader
{
    private const int SmallFileThresholdBytes = 512 * 1024;
    private const int DetectSampleSizeBytes = 64 * 1024;
    private const int ChunkSizeBytes = 64 * 1024;
    public const int DefaultMaxTailBytes = 2 * 1024 * 1024;

    private static readonly object Gb18030InitLock = new();
    private static Encoding? _gb18030;

    public static string[] ReadHeadTailLines(
        string filePath,
        int headLines,
        int tailLines,
        Encoding? encoding = null)
    {
        headLines = Math.Max(0, headLines);
        tailLines = Math.Max(0, tailLines);
        if (headLines == 0 && tailLines == 0)
            return [];

        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var fileLen = fs.Length;
        if (fileLen == 0)
            return [];

        if (fileLen <= SmallFileThresholdBytes)
        {
            var (effectiveEncoding, bomLen) = ResolveEncodingAndBom(fs, encoding);
            var payloadLen = checked((int)(fileLen - bomLen));
            if (payloadLen <= 0)
                return [];

            var bytes = new byte[payloadLen];
            fs.Position = bomLen;
            var read = ReadExact(fs, bytes, payloadLen);
            var text = effectiveEncoding.GetString(bytes, 0, read);
            var allLines = SplitLines(text);
            return SliceHeadTail(allLines, headLines, tailLines);
        }

        var (largeEncoding, largeBomLen) = ResolveEncodingAndBom(fs, encoding);
        if (fileLen <= largeBomLen)
            return [];

        if (!IsAsciiLineSafe(largeEncoding))
            return ReadHeadTailStreamingFallback(fs, largeBomLen, largeEncoding, headLines, tailLines);

        var dataEndPos = TrimSingleTrailingNewline(fs, largeBomLen, fileLen);
        if (dataEndPos <= largeBomLen)
            return [];

        long headEndPos = largeBomLen;
        List<string> head;
        if (headLines > 0)
        {
            headEndPos = FindHeadEndOffset(fs, largeBomLen, dataEndPos, headLines);
            head = ReadLinesInRange(fs, largeBomLen, headEndPos, largeEncoding, headLines, emitTrailingEmptyOnNewline: headEndPos >= dataEndPos);
        }
        else
        {
            head = [];
        }

        if (tailLines == 0 || headEndPos >= dataEndPos)
            return head.ToArray();

        var tailStartPos = FindTailStartOffset(fs, headEndPos, dataEndPos, tailLines);
        var tail = ReadLinesInRange(fs, tailStartPos, dataEndPos, largeEncoding, tailLines, emitTrailingEmptyOnNewline: true);

        if (head.Count == 0)
            return tail.ToArray();
        if (tail.Count == 0)
            return head.ToArray();

        var combined = new string[head.Count + tail.Count];
        head.CopyTo(combined, 0);
        tail.CopyTo(combined, head.Count);
        return combined;
    }

    public static bool ContainsTextStreaming(
        string filePath,
        string needle,
        Encoding? encoding = null)
    {
        if (string.IsNullOrEmpty(needle))
            return true;

        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (fs.Length == 0)
            return false;

        var (effectiveEncoding, bomLen) = ResolveEncodingAndBom(fs, encoding);
        if (fs.Length <= bomLen)
            return false;

        fs.Position = bomLen;
        using var reader = new StreamReader(
            fs,
            effectiveEncoding,
            detectEncodingFromByteOrderMarks: false,
            bufferSize: ChunkSizeBytes,
            leaveOpen: true);

        var overlapLen = needle.Length - 1;
        var readChunkSize = Math.Max(ChunkSizeBytes / 2, needle.Length * 2);
        var buffer = new char[overlapLen + readChunkSize];
        var carried = 0;

        while (true)
        {
            var read = reader.Read(buffer, carried, readChunkSize);
            if (read == 0)
                return false;

            var total = carried + read;
            if (buffer.AsSpan(0, total).IndexOf(needle.AsSpan(), StringComparison.Ordinal) >= 0)
                return true;

            if (overlapLen > 0)
            {
                carried = Math.Min(overlapLen, total);
                Array.Copy(buffer, total - carried, buffer, 0, carried);
            }
        }
    }

    public static string[]? ReadLinesAfterLastMarker(
        string filePath,
        string marker,
        int maxTailBytes = DefaultMaxTailBytes,
        Encoding? encoding = null)
    {
        if (string.IsNullOrEmpty(marker))
            return null;

        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var fileLen = fs.Length;
        if (fileLen == 0)
            return null;

        var (effectiveEncoding, bomLen) = ResolveEncodingAndBom(fs, encoding);
        if (fileLen <= bomLen)
            return null;

        if (!IsAsciiLineSafe(effectiveEncoding) || marker.IndexOfAny(['\r', '\n']) >= 0)
            return ReadLinesAfterLastMarkerFallback(fs, bomLen, effectiveEncoding, marker, maxTailBytes);

        var markerBytes = effectiveEncoding.GetBytes(marker);
        if (markerBytes.Length == 0 || markerBytes.Length > fileLen - bomLen)
            return null;

        var overlap = markerBytes.Length - 1;
        var buffer = new byte[ChunkSizeBytes + overlap];
        var tailScratch = overlap > 0 ? new byte[overlap] : [];
        var overlapValid = 0;
        var pos = fileLen;

        while (pos > bomLen)
        {
            var chunkStart = Math.Max(bomLen, pos - ChunkSizeBytes);
            var chunkLen = checked((int)(pos - chunkStart));
            fs.Position = chunkStart;
            var bytesRead = ReadExact(fs, buffer, chunkLen);
            if (bytesRead <= 0)
                break;

            if (overlapValid > 0)
                Buffer.BlockCopy(tailScratch, 0, buffer, bytesRead, overlapValid);

            var searchEnd = bytesRead + overlapValid;
            while (searchEnd >= markerBytes.Length)
            {
                var foundRel = buffer.AsSpan(0, searchEnd).LastIndexOf(markerBytes);
                if (foundRel < 0)
                    break;

                if (foundRel < bytesRead)
                {
                    var absPos = chunkStart + foundRel;
                    var (lineStart, lineEnd) = FindLineBounds(fs, bomLen, fileLen, absPos);
                    var lineBytesLen = checked((int)(lineEnd - lineStart));
                    var lineBytes = new byte[lineBytesLen];
                    fs.Position = lineStart;
                    var lineRead = ReadExact(fs, lineBytes, lineBytesLen);
                    var lineText = effectiveEncoding.GetString(lineBytes, 0, lineRead);

                    if (lineText.Contains(marker, StringComparison.Ordinal))
                        return ExtractAfterMarkerLine(fs, fileLen, lineEnd, effectiveEncoding, maxTailBytes);
                }

                searchEnd = foundRel;
            }

            if (overlap > 0)
            {
                overlapValid = Math.Min(overlap, bytesRead);
                Buffer.BlockCopy(buffer, 0, tailScratch, 0, overlapValid);
            }

            pos = chunkStart;
        }

        return null;
    }

    private static string[] ExtractAfterMarkerLine(
        FileStream fs,
        long fileLen,
        long lineEnd,
        Encoding effectiveEncoding,
        int maxTailBytes)
    {
        var afterMarkerPos = AdvancePastLineEnding(fs, fileLen, lineEnd);
        if (afterMarkerPos >= fileLen)
            return [];

        var readStart = afterMarkerPos;
        if (maxTailBytes > 0 && fileLen - readStart > maxTailBytes)
        {
            readStart = AlignForwardToNextLine(fs, fileLen - maxTailBytes, fileLen);
            if (readStart >= fileLen)
                return [];
        }

        var dataEnd = TrimSingleTrailingNewline(fs, readStart, fileLen);
        if (dataEnd <= readStart)
            return [];

        return ReadLinesInRange(fs, readStart, dataEnd, effectiveEncoding, int.MaxValue, emitTrailingEmptyOnNewline: true).ToArray();
    }

    private static string[]? ReadLinesAfterLastMarkerFallback(
        FileStream fs,
        long bomLen,
        Encoding encoding,
        string marker,
        int maxTailBytes)
    {
        fs.Position = bomLen;
        using var reader = new StreamReader(
            fs,
            encoding,
            detectEncodingFromByteOrderMarks: false,
            bufferSize: ChunkSizeBytes,
            leaveOpen: true);

        var found = false;
        var lines = new List<string>();
        long byteEstimate = 0;

        while (reader.ReadLine() is { } line)
        {
            if (line.Contains(marker, StringComparison.Ordinal))
            {
                found = true;
                lines.Clear();
                byteEstimate = 0;
                continue;
            }

            if (!found)
                continue;

            lines.Add(line);
            byteEstimate += (line.Length + 1L) * 2L;
            if (maxTailBytes > 0 && byteEstimate > maxTailBytes && lines.Count > 1)
            {
                var removeCount = 0;
                while (byteEstimate > maxTailBytes && removeCount < lines.Count - 1)
                {
                    byteEstimate -= (lines[removeCount].Length + 1L) * 2L;
                    removeCount++;
                }
                lines.RemoveRange(0, removeCount);
            }
        }

        return found ? lines.ToArray() : null;
    }

    private static (Encoding Encoding, int BomLength) ResolveEncodingAndBom(FileStream fs, Encoding? explicitEncoding)
    {
        fs.Position = 0;
        var sampleLen = (int)Math.Min(fs.Length, DetectSampleSizeBytes);
        var sample = new byte[sampleLen];
        var read = ReadExact(fs, sample, sampleLen);
        var span = sample.AsSpan(0, read);

        var bomLen = DetectBom(span, out var bomEncoding);
        if (explicitEncoding is not null)
        {
            var preamble = explicitEncoding.GetPreamble();
            var matchBom = preamble.Length > 0 && span.Length >= preamble.Length && span[..preamble.Length].SequenceEqual(preamble)
                ? preamble.Length
                : 0;
            return (explicitEncoding, matchBom);
        }

        if (bomEncoding is not null)
            return (bomEncoding, bomLen);

        var truncated = read < fs.Length;
        return IsValidUtf8Sample(span, truncated)
            ? (Encoding.UTF8, 0)
            : (GetGb18030(), 0);
    }

    private static int DetectBom(ReadOnlySpan<byte> span, out Encoding? encoding)
    {
        if (span.Length >= 4)
        {
            if (span[0] == 0x00 && span[1] == 0x00 && span[2] == 0xFE && span[3] == 0xFF)
            {
                encoding = new UTF32Encoding(bigEndian: true, byteOrderMark: true);
                return 4;
            }
            if (span[0] == 0xFF && span[1] == 0xFE && span[2] == 0x00 && span[3] == 0x00)
            {
                encoding = Encoding.UTF32;
                return 4;
            }
        }

        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF)
        {
            encoding = Encoding.UTF8;
            return 3;
        }

        if (span.Length >= 2)
        {
            if (span[0] == 0xFE && span[1] == 0xFF)
            {
                encoding = Encoding.BigEndianUnicode;
                return 2;
            }
            if (span[0] == 0xFF && span[1] == 0xFE)
            {
                encoding = Encoding.Unicode;
                return 2;
            }
        }

        encoding = null;
        return 0;
    }

    private static bool IsValidUtf8Sample(ReadOnlySpan<byte> span, bool truncated)
    {
        var i = 0;
        while (i < span.Length)
        {
            var b0 = span[i];
            if (b0 <= 0x7F)
            {
                i++;
                continue;
            }

            if (b0 is >= 0xC2 and <= 0xDF)
            {
                if (i + 1 >= span.Length)
                    return truncated;
                if ((span[i + 1] & 0xC0) != 0x80)
                    return false;
                i += 2;
            }
            else if (b0 is >= 0xE0 and <= 0xEF)
            {
                if (i + 2 >= span.Length)
                    return truncated && AreValidContinuations(span[(i + 1)..]);
                var b1 = span[i + 1];
                var b2 = span[i + 2];
                if ((b1 & 0xC0) != 0x80 || (b2 & 0xC0) != 0x80)
                    return false;
                if (b0 == 0xE0 && b1 < 0xA0)
                    return false;
                if (b0 == 0xED && b1 >= 0xA0)
                    return false;
                i += 3;
            }
            else if (b0 is >= 0xF0 and <= 0xF4)
            {
                if (i + 3 >= span.Length)
                    return truncated && AreValidContinuations(span[(i + 1)..]);
                var b1 = span[i + 1];
                var b2 = span[i + 2];
                var b3 = span[i + 3];
                if ((b1 & 0xC0) != 0x80 || (b2 & 0xC0) != 0x80 || (b3 & 0xC0) != 0x80)
                    return false;
                if (b0 == 0xF0 && b1 < 0x90)
                    return false;
                if (b0 == 0xF4 && b1 >= 0x90)
                    return false;
                i += 4;
            }
            else
            {
                return false;
            }
        }

        return true;
    }

    private static bool AreValidContinuations(ReadOnlySpan<byte> rest)
    {
        foreach (var b in rest)
        {
            if ((b & 0xC0) != 0x80)
                return false;
        }
        return true;
    }

    private static Encoding GetGb18030()
    {
        if (_gb18030 is not null)
            return _gb18030;

        lock (Gb18030InitLock)
        {
            if (_gb18030 is null)
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                _gb18030 = Encodings.GB18030;
            }
        }
        return _gb18030;
    }

    private static bool IsAsciiLineSafe(Encoding encoding)
    {
        // Only single-byte ASCII line terminators (0x0A/0x0D) that never occur inside multi-byte sequences.
        var cp = encoding.CodePage;
        return cp is not (1200 or 1201 or 12000 or 12001);
    }

    private static long TrimSingleTrailingNewline(FileStream fs, long startPos, long endPos)
    {
        if (endPos <= startPos)
            return endPos;

        fs.Position = endPos - 1;
        var last = fs.ReadByte();
        if (last == '\n')
        {
            var newEnd = endPos - 1;
            if (newEnd > startPos)
            {
                fs.Position = newEnd - 1;
                if (fs.ReadByte() == '\r')
                    newEnd--;
            }
            return newEnd;
        }

        if (last == '\r')
            return endPos - 1;

        return endPos;
    }

    private static long FindHeadEndOffset(FileStream fs, long startPos, long endPos, int headLines)
    {
        var buffer = new byte[ChunkSizeBytes];
        var pos = startPos;
        var lineCount = 0;
        var prevWasCr = false;

        fs.Position = startPos;
        while (pos < endPos)
        {
            var toRead = (int)Math.Min(ChunkSizeBytes, endPos - pos);
            var read = ReadExact(fs, buffer, toRead);
            if (read <= 0)
                break;

            for (var i = 0; i < read; i++)
            {
                var b = buffer[i];
                if (b == '\n')
                {
                    lineCount++;
                    prevWasCr = false;
                    if (lineCount >= headLines)
                        return pos + i + 1;
                }
                else if (prevWasCr)
                {
                    lineCount++;
                    if (lineCount >= headLines)
                        return pos + i;
                    prevWasCr = b == '\r';
                }
                else if (b == '\r')
                {
                    prevWasCr = true;
                }
            }

            pos += read;
        }

        return endPos;
    }

    private static long FindTailStartOffset(FileStream fs, long minPos, long endPos, int tailLines)
    {
        var buffer = new byte[ChunkSizeBytes];
        var pos = endPos;
        var found = 0;
        byte nextByte = 0;

        while (pos > minPos)
        {
            var chunkStart = Math.Max(minPos, pos - ChunkSizeBytes);
            var toRead = checked((int)(pos - chunkStart));
            fs.Position = chunkStart;
            var read = ReadExact(fs, buffer, toRead);
            if (read <= 0)
                break;

            for (var i = read - 1; i >= 0; i--)
            {
                var b = buffer[i];
                if (b == '\n' || (b == '\r' && nextByte != '\n'))
                {
                    found++;
                    if (found >= tailLines)
                        return chunkStart + i + 1;
                }
                nextByte = b;
            }

            pos = chunkStart;
        }

        return minPos;
    }

    private static (long LineStart, long LineEnd) FindLineBounds(FileStream fs, long minPos, long fileLen, long anyPos)
    {
        var buffer = new byte[ChunkSizeBytes];

        var lineStart = minPos;
        var pos = anyPos;
        while (pos > minPos)
        {
            var chunkStart = Math.Max(minPos, pos - ChunkSizeBytes);
            var toRead = checked((int)(pos - chunkStart));
            fs.Position = chunkStart;
            var read = ReadExact(fs, buffer, toRead);
            if (read <= 0)
                break;

            var hit = -1;
            for (var i = read - 1; i >= 0; i--)
            {
                if (buffer[i] is (byte)'\n' or (byte)'\r')
                {
                    hit = i;
                    break;
                }
            }

            if (hit >= 0)
            {
                lineStart = chunkStart + hit + 1;
                break;
            }

            pos = chunkStart;
        }

        var lineEnd = fileLen;
        pos = anyPos;
        fs.Position = anyPos;
        while (pos < fileLen)
        {
            var toRead = (int)Math.Min(ChunkSizeBytes, fileLen - pos);
            var read = ReadExact(fs, buffer, toRead);
            if (read <= 0)
                break;

            var hit = -1;
            for (var i = 0; i < read; i++)
            {
                if (buffer[i] is (byte)'\n' or (byte)'\r')
                {
                    hit = i;
                    break;
                }
            }

            if (hit >= 0)
            {
                lineEnd = pos + hit;
                break;
            }

            pos += read;
        }

        return (lineStart, lineEnd);
    }

    private static long AdvancePastLineEnding(FileStream fs, long fileLen, long lineEnd)
    {
        if (lineEnd >= fileLen)
            return fileLen;

        fs.Position = lineEnd;
        var b = fs.ReadByte();
        if (b == '\r')
        {
            if (lineEnd + 1 < fileLen && fs.ReadByte() == '\n')
                return lineEnd + 2;
            return lineEnd + 1;
        }
        if (b == '\n')
            return lineEnd + 1;
        return lineEnd;
    }

    private static long AlignForwardToNextLine(FileStream fs, long startPos, long fileLen)
    {
        var buffer = new byte[ChunkSizeBytes];
        var pos = startPos;
        fs.Position = startPos;

        while (pos < fileLen)
        {
            var toRead = (int)Math.Min(ChunkSizeBytes, fileLen - pos);
            var read = ReadExact(fs, buffer, toRead);
            if (read <= 0)
                break;

            for (var i = 0; i < read; i++)
            {
                if (buffer[i] == '\n')
                    return pos + i + 1;
                if (buffer[i] == '\r')
                    return AdvancePastLineEnding(fs, fileLen, pos + i);
            }

            pos += read;
        }

        return fileLen;
    }

    private static List<string> ReadLinesInRange(
        FileStream fs,
        long startPos,
        long endPos,
        Encoding encoding,
        int expectedCapacity,
        bool emitTrailingEmptyOnNewline)
    {
        var lines = new List<string>(expectedCapacity == int.MaxValue ? 256 : Math.Min(expectedCapacity, 4096));
        if (endPos <= startPos)
            return lines;

        fs.Position = startPos;
        var remaining = endPos - startPos;
        var decoder = encoding.GetDecoder();
        var byteBuf = new byte[ChunkSizeBytes];
        var charBuf = new char[encoding.GetMaxCharCount(ChunkSizeBytes)];
        var lineBuilder = new StringBuilder();
        var prevWasCr = false;
        var endedOnNewline = false;

        while (remaining > 0)
        {
            var toRead = (int)Math.Min(ChunkSizeBytes, remaining);
            var read = ReadExact(fs, byteBuf, toRead);
            if (read <= 0)
                break;

            remaining -= read;
            var flush = remaining == 0;
            var charCount = decoder.GetChars(byteBuf, 0, read, charBuf, 0, flush);
            AppendDecodedChars(charBuf.AsSpan(0, charCount), lines, lineBuilder, ref prevWasCr, ref endedOnNewline);
        }

        if (prevWasCr)
        {
            lines.Add(lineBuilder.ToString());
            if (emitTrailingEmptyOnNewline)
                lines.Add(string.Empty);
        }
        else if (lineBuilder.Length > 0)
        {
            lines.Add(lineBuilder.ToString());
        }
        else if (emitTrailingEmptyOnNewline && endedOnNewline)
        {
            lines.Add(string.Empty);
        }

        return lines;
    }

    private static void AppendDecodedChars(
        ReadOnlySpan<char> chars,
        List<string> lines,
        StringBuilder lineBuilder,
        ref bool prevWasCr,
        ref bool endedOnNewline)
    {
        var segStart = 0;
        for (var i = 0; i < chars.Length; i++)
        {
            var ch = chars[i];
            if (prevWasCr)
            {
                if (ch == '\n')
                {
                    lines.Add(lineBuilder.ToString());
                    lineBuilder.Clear();
                    segStart = i + 1;
                    prevWasCr = false;
                    endedOnNewline = true;
                    continue;
                }

                lines.Add(lineBuilder.ToString());
                lineBuilder.Clear();
                segStart = i;
                prevWasCr = false;
                endedOnNewline = false;
            }

            if (ch == '\r')
            {
                if (i > segStart)
                    lineBuilder.Append(chars.Slice(segStart, i - segStart));
                prevWasCr = true;
                endedOnNewline = true;
                segStart = i + 1;
            }
            else if (ch == '\n')
            {
                if (i > segStart)
                    lineBuilder.Append(chars.Slice(segStart, i - segStart));
                lines.Add(lineBuilder.ToString());
                lineBuilder.Clear();
                endedOnNewline = true;
                segStart = i + 1;
            }
            else
            {
                endedOnNewline = false;
            }
        }

        if (segStart < chars.Length)
            lineBuilder.Append(chars.Slice(segStart));
    }

    private static string[] ReadHeadTailStreamingFallback(
        FileStream fs,
        long bomLen,
        Encoding encoding,
        int headLines,
        int tailLines)
    {
        fs.Position = bomLen;
        using var reader = new StreamReader(
            fs,
            encoding,
            detectEncodingFromByteOrderMarks: false,
            bufferSize: ChunkSizeBytes,
            leaveOpen: true);

        var head = new List<string>(Math.Min(headLines, 4096));
        var tail = tailLines > 0 ? new Queue<string>(Math.Min(tailLines, 4096)) : null;

        while (reader.ReadLine() is { } line)
        {
            if (head.Count < headLines)
            {
                head.Add(line);
                continue;
            }

            if (tail is null)
                break;

            if (tail.Count == tailLines)
                tail.Dequeue();
            tail.Enqueue(line);
        }

        if (tail is null || tail.Count == 0)
            return head.ToArray();
        if (head.Count == 0)
            return tail.ToArray();

        var result = new string[head.Count + tail.Count];
        head.CopyTo(result, 0);
        tail.CopyTo(result, head.Count);
        return result;
    }

    private static string[] SplitLines(string text)
    {
        if (string.IsNullOrEmpty(text))
            return [];

        var lines = new List<string>();
        var start = 0;
        var len = text.Length;
        var i = 0;

        while (i < len)
        {
            var ch = text[i];
            if (ch == '\r')
            {
                lines.Add(text.Substring(start, i - start));
                if (i + 1 < len && text[i + 1] == '\n')
                    i += 2;
                else
                    i++;
                start = i;
            }
            else if (ch == '\n')
            {
                lines.Add(text.Substring(start, i - start));
                i++;
                start = i;
            }
            else
            {
                i++;
            }
        }

        if (start < len)
            lines.Add(text.Substring(start, len - start));

        return lines.ToArray();
    }

    private static string[] SliceHeadTail(string[] lines, int headLines, int tailLines)
    {
        if (lines.Length == 0)
            return [];

        if (headLines + tailLines >= lines.Length)
            return lines;

        var result = new string[headLines + tailLines];
        if (headLines > 0)
            Array.Copy(lines, 0, result, 0, headLines);
        if (tailLines > 0)
            Array.Copy(lines, lines.Length - tailLines, result, headLines, tailLines);
        return result;
    }

    private static int ReadExact(Stream stream, byte[] buffer, int count)
    {
        var total = 0;
        while (total < count)
        {
            var read = stream.Read(buffer, total, count - total);
            if (read == 0)
                break;
            total += read;
        }
        return total;
    }
}
