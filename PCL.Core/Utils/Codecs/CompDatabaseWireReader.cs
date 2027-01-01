using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace PCL.Core.Utils.Codecs;

public readonly record struct CompDatabaseRecord(
    int WikiId,
    string ChineseName,
    string? CurseForgeSlug,
    string? ModrinthSlug);

/// <summary>
/// 零依赖 Protobuf wire-format 解码器，兼容 protobuf-net 序列化的 List&lt;CompDatabaseEntry&gt;。
/// </summary>
public static class CompDatabaseWireReader
{
    public static List<CompDatabaseRecord> ReadEntries(ReadOnlySpan<byte> data)
    {
        var entries = new List<CompDatabaseRecord>();
        var offset = 0;

        while (offset < data.Length)
        {
            var tag = ReadVarint64(data, ref offset);
            var fieldNumber = tag >> 3;
            var wireType = (int)(tag & 0x07);

            if (fieldNumber == 0)
                throw new InvalidDataException("Invalid protobuf field number 0.");

            if (fieldNumber == 1)
            {
                if (wireType != 2)
                    throw new InvalidDataException($"Unexpected wire type {wireType} for repeated entry field 1.");

                var length = ReadLength(data, ref offset);
                var submessage = data.Slice(offset, length);
                offset += length;
                entries.Add(ReadEntry(submessage));
            }
            else
            {
                SkipField(data, ref offset, wireType);
            }
        }

        return entries;
    }

    private static CompDatabaseRecord ReadEntry(ReadOnlySpan<byte> data)
    {
        var wikiId = 0;
        var chineseName = "";
        string? curseForgeSlug = null;
        string? modrinthSlug = null;
        var offset = 0;

        while (offset < data.Length)
        {
            var tag = ReadVarint64(data, ref offset);
            var fieldNumber = tag >> 3;
            var wireType = (int)(tag & 0x07);

            if (fieldNumber == 0)
                throw new InvalidDataException("Invalid protobuf field number 0 in entry.");

            switch (fieldNumber)
            {
                case 1:
                    if (wireType != 0)
                        throw new InvalidDataException($"Unexpected wire type {wireType} for WikiId field 1.");
                    wikiId = unchecked((int)ReadVarint64(data, ref offset));
                    break;
                case 2:
                    if (wireType != 2)
                        throw new InvalidDataException($"Unexpected wire type {wireType} for ChineseName field 2.");
                    chineseName = ReadString(data, ref offset);
                    break;
                case 3:
                    if (wireType != 2)
                        throw new InvalidDataException($"Unexpected wire type {wireType} for CurseForgeSlug field 3.");
                    curseForgeSlug = ReadString(data, ref offset);
                    break;
                case 4:
                    if (wireType != 2)
                        throw new InvalidDataException($"Unexpected wire type {wireType} for ModrinthSlug field 4.");
                    modrinthSlug = ReadString(data, ref offset);
                    break;
                default:
                    SkipField(data, ref offset, wireType);
                    break;
            }
        }

        return new CompDatabaseRecord(wikiId, chineseName, curseForgeSlug, modrinthSlug);
    }

    private static ulong ReadVarint64(ReadOnlySpan<byte> data, ref int offset)
    {
        ulong result = 0;
        var shift = 0;

        for (var i = 0; i < 10; i++)
        {
            if (offset >= data.Length)
                throw new InvalidDataException("Truncated protobuf varint.");

            var b = data[offset++];
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                return result;

            shift += 7;
        }

        throw new InvalidDataException("Protobuf varint exceeds 10 bytes.");
    }

    private static int ReadLength(ReadOnlySpan<byte> data, ref int offset)
    {
        var rawLength = ReadVarint64(data, ref offset);
        var remaining = data.Length - offset;
        if (rawLength > (ulong)remaining)
            throw new InvalidDataException($"Protobuf length-delimited field ({rawLength}) exceeds remaining buffer ({remaining}).");

        return (int)rawLength;
    }

    private static string ReadString(ReadOnlySpan<byte> data, ref int offset)
    {
        var length = ReadLength(data, ref offset);
        if (length == 0)
            return string.Empty;

        var value = Encoding.UTF8.GetString(data.Slice(offset, length));
        offset += length;
        return value;
    }

    private static void SkipField(ReadOnlySpan<byte> data, ref int offset, int wireType)
    {
        switch (wireType)
        {
            case 0:
                _ = ReadVarint64(data, ref offset);
                break;
            case 1:
                if (data.Length - offset < 8)
                    throw new InvalidDataException("Truncated protobuf 64-bit field.");
                offset += 8;
                break;
            case 2:
                var length = ReadLength(data, ref offset);
                offset += length;
                break;
            case 3:
                SkipGroup(data, ref offset);
                break;
            case 5:
                if (data.Length - offset < 4)
                    throw new InvalidDataException("Truncated protobuf 32-bit field.");
                offset += 4;
                break;
            default:
                throw new InvalidDataException($"Unsupported protobuf wire type {wireType}.");
        }
    }

    private static void SkipGroup(ReadOnlySpan<byte> data, ref int offset)
    {
        var depth = 1;
        while (depth > 0)
        {
            var tag = ReadVarint64(data, ref offset);
            var fieldNumber = tag >> 3;
            var wireType = (int)(tag & 0x07);

            if (fieldNumber == 0)
                throw new InvalidDataException("Invalid protobuf field number 0 in group.");

            if (wireType == 3)
                depth++;
            else if (wireType == 4)
                depth--;
            else
                SkipField(data, ref offset, wireType);
        }
    }
}
