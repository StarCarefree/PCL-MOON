using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.Utils.Codecs;

namespace PCL.Core.Test.Codecs;

[TestClass]
public class CompDatabaseWireReaderTest
{
    [TestMethod]
    public void ReadEntries_EmptyBuffer_ReturnsEmptyList()
    {
        var entries = CompDatabaseWireReader.ReadEntries(ReadOnlySpan<byte>.Empty);
        Assert.AreEqual(0, entries.Count);
    }

    [TestMethod]
    public void ReadEntries_SingleAndMultipleEntries_DecodesUtf8AndLargeIds()
    {
        var buf = new List<byte>();
        AppendMessage(buf, 1, BuildEntry(2, "工业时代2 (Industrial Craft 2)", "industrial-craft", "industrial-craft"));
        AppendMessage(buf, 1, BuildEntry(int.MaxValue, "红石力量2 (RedPower2)", null, "redpower2-core"));
        AppendMessage(buf, 1, BuildEntry(-42, "测试模组", "test-mod", null));

        var entries = CompDatabaseWireReader.ReadEntries(buf.ToArray());
        Assert.AreEqual(3, entries.Count);

        Assert.AreEqual(new CompDatabaseRecord(2, "工业时代2 (Industrial Craft 2)", "industrial-craft", "industrial-craft"), entries[0]);
        Assert.AreEqual(new CompDatabaseRecord(int.MaxValue, "红石力量2 (RedPower2)", null, "redpower2-core"), entries[1]);
        Assert.AreEqual(new CompDatabaseRecord(-42, "测试模组", "test-mod", null), entries[2]);
    }

    [TestMethod]
    public void ReadEntries_MissingOptionalFieldsAndEmptySubmessage_UsesDefaults()
    {
        var buf = new List<byte>();
        AppendMessage(buf, 1, Array.Empty<byte>());

        var onlyWikiId = new List<byte>();
        AppendVarintField(onlyWikiId, 1, 12345);
        AppendMessage(buf, 1, onlyWikiId.ToArray());

        var entries = CompDatabaseWireReader.ReadEntries(buf.ToArray());
        Assert.AreEqual(2, entries.Count);

        Assert.AreEqual(new CompDatabaseRecord(0, "", null, null), entries[0]);
        Assert.AreEqual(new CompDatabaseRecord(12345, "", null, null), entries[1]);
    }

    [TestMethod]
    public void ReadEntries_UnknownFieldsAndWireTypes_SafelySkipped()
    {
        var sub = new List<byte>();
        AppendVarintField(sub, 1, 77);
        AppendVarintField(sub, 5, 999999999UL);
        AppendTag(sub, 6, 1);
        sub.AddRange(BitConverter.GetBytes(0x0102030405060708UL));
        AppendStringField(sub, 2, "机械动力 (Create)");
        AppendTag(sub, 7, 5);
        sub.AddRange(BitConverter.GetBytes(0x11223344U));
        AppendStringField(sub, 8, "extra-ignored");
        AppendStringField(sub, 4, "create");

        var buf = new List<byte>();
        AppendVarintField(buf, 2, 1UL);
        AppendTag(buf, 3, 1);
        buf.AddRange(new byte[8]);
        AppendTag(buf, 4, 5);
        buf.AddRange(new byte[4]);
        AppendStringField(buf, 5, "top-level-unknown");
        AppendMessage(buf, 1, sub.ToArray());

        var entries = CompDatabaseWireReader.ReadEntries(buf.ToArray());
        Assert.AreEqual(1, entries.Count);
        Assert.AreEqual(new CompDatabaseRecord(77, "机械动力 (Create)", null, "create"), entries[0]);
    }

    [TestMethod]
    public void ReadEntries_UnknownGroupField_SafelySkipped()
    {
        var sub = new List<byte>();
        AppendVarintField(sub, 1, 9);
        AppendTag(sub, 10, 3);
        AppendVarintField(sub, 1, 42);
        AppendTag(sub, 11, 3);
        AppendStringField(sub, 2, "nested");
        AppendTag(sub, 11, 4);
        AppendTag(sub, 10, 4);
        AppendStringField(sub, 2, "分组测试");

        var buf = new List<byte>();
        AppendMessage(buf, 1, sub.ToArray());

        var entries = CompDatabaseWireReader.ReadEntries(buf.ToArray());
        Assert.AreEqual(1, entries.Count);
        Assert.AreEqual(new CompDatabaseRecord(9, "分组测试", null, null), entries[0]);
    }

    [TestMethod]
    public void ReadEntries_EmptyStrings_PreservedAsEmptyNotNull()
    {
        var sub = new List<byte>();
        AppendVarintField(sub, 1, 5);
        AppendStringField(sub, 2, "");
        AppendStringField(sub, 3, "");
        AppendStringField(sub, 4, "");

        var buf = new List<byte>();
        AppendMessage(buf, 1, sub.ToArray());

        var entries = CompDatabaseWireReader.ReadEntries(buf.ToArray());
        Assert.AreEqual(1, entries.Count);
        Assert.AreEqual("", entries[0].ChineseName);
        Assert.AreEqual("", entries[0].CurseForgeSlug);
        Assert.AreEqual("", entries[0].ModrinthSlug);
    }

    [TestMethod]
    public void ReadEntries_TruncatedAndInvalidWire_ThrowsInvalidDataException()
    {
        Assert.ThrowsExactly<InvalidDataException>(() => CompDatabaseWireReader.ReadEntries(new byte[] { 0x0A, 0x05, 0x08, 0x01 }));
        Assert.ThrowsExactly<InvalidDataException>(() => CompDatabaseWireReader.ReadEntries(new byte[] { 0x08, 0x01 }));
        Assert.ThrowsExactly<InvalidDataException>(() => CompDatabaseWireReader.ReadEntries(new byte[] { 0x0A, 0x02, 0x09, 0x01 }));
        Assert.ThrowsExactly<InvalidDataException>(() => CompDatabaseWireReader.ReadEntries(new byte[] { 0x00 }));
        Assert.ThrowsExactly<InvalidDataException>(() => CompDatabaseWireReader.ReadEntries(new byte[] { 0x0E }));
        Assert.ThrowsExactly<InvalidDataException>(() => CompDatabaseWireReader.ReadEntries(new byte[] { 0x0A, 0x80 }));
        Assert.ThrowsExactly<InvalidDataException>(() => CompDatabaseWireReader.ReadEntries(new byte[] { 0x0A, 0x03, 0x12, 0x05, 0x61 }));
    }

    [TestMethod]
    public void ReadEntries_RealMcModBufIfPresent_DecodesAllEntries()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? mcmodPath = null;
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "Plain Craft Launcher 2", "Resources", "mcmod.buf");
            if (File.Exists(candidate))
            {
                mcmodPath = candidate;
                break;
            }
            dir = dir.Parent;
        }

        if (mcmodPath is null)
            Assert.Inconclusive("mcmod.buf not found relative to test output directory.");

        using var fileStream = File.OpenRead(mcmodPath);
        using var gzipStream = new GZipStream(fileStream, CompressionMode.Decompress);
        using var ms = new MemoryStream();
        gzipStream.CopyTo(ms);

        var entries = CompDatabaseWireReader.ReadEntries(ms.GetBuffer().AsSpan(0, (int)ms.Length));
        Assert.IsGreaterThan(20000, entries.Count);
        Assert.AreEqual(2, entries[0].WikiId);
        Assert.AreEqual("industrial-craft", entries[0].CurseForgeSlug);
        Assert.AreEqual("industrial-craft", entries[0].ModrinthSlug);
        Assert.IsTrue(entries[0].ChineseName.Contains("工业时代2"));
    }

    private static byte[] BuildEntry(int wikiId, string? chineseName, string? curseForgeSlug, string? modrinthSlug)
    {
        var sub = new List<byte>();
        AppendVarintField(sub, 1, unchecked((ulong)(long)wikiId));
        if (chineseName is not null)
            AppendStringField(sub, 2, chineseName);
        if (curseForgeSlug is not null)
            AppendStringField(sub, 3, curseForgeSlug);
        if (modrinthSlug is not null)
            AppendStringField(sub, 4, modrinthSlug);
        return sub.ToArray();
    }

    private static void AppendTag(List<byte> buf, uint fieldNumber, int wireType)
        => AppendVarint(buf, ((ulong)fieldNumber << 3) | (uint)wireType);

    private static void AppendVarintField(List<byte> buf, uint fieldNumber, ulong value)
    {
        AppendTag(buf, fieldNumber, 0);
        AppendVarint(buf, value);
    }

    private static void AppendStringField(List<byte> buf, uint fieldNumber, string value)
        => AppendMessage(buf, fieldNumber, Encoding.UTF8.GetBytes(value));

    private static void AppendMessage(List<byte> buf, uint fieldNumber, byte[] payload)
    {
        AppendTag(buf, fieldNumber, 2);
        AppendVarint(buf, (ulong)payload.Length);
        buf.AddRange(payload);
    }

    private static void AppendVarint(List<byte> buf, ulong value)
    {
        while (value >= 0x80)
        {
            buf.Add((byte)((value & 0x7F) | 0x80));
            value >>= 7;
        }
        buf.Add((byte)value);
    }
}
