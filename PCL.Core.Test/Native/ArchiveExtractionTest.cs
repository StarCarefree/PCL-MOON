using System;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.IO;
using PCL.Core.Utils.Diff;
using PCL.Core.Utils.Native;

namespace PCL.Core.Test.Native;

[TestClass]
[DoNotParallelize]
public sealed class ArchiveExtractionTest
{
    private string _tempDir = null!;

    [TestInitialize]
    public void Setup()
    {
        Environment.SetEnvironmentVariable(PclNativeInterop.DisableEnvVarName, null);
        _tempDir = Path.Combine(
            Path.GetTempPath(),
            "PCLTest",
            nameof(ArchiveExtractionTest),
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [TestCleanup]
    public void Cleanup()
    {
        Environment.SetEnvironmentVariable(PclNativeInterop.DisableEnvVarName, null);
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [TestMethod]
    public async Task ZipExtraction_NativeAndManaged_MatchAcrossParallelEmptyAndGb18030()
    {
        var zipPath = Path.Combine(_tempDir, "parallel.zip");
        using (var fs = File.Create(zipPath))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            zip.CreateEntry("empty_dir/");
            zip.CreateEntry("nested/empty.txt");
            for (var i = 0; i < 160; i++)
            {
                var entry = zip.CreateEntry($"mods/group_{i % 4}/file_{i:D3}.txt", CompressionLevel.Fastest);
                using var s = entry.Open();
                var payload = Encoding.UTF8.GetBytes($"entry-{i}-content-" + new string((char)('a' + (i % 26)), 128));
                s.Write(payload);
            }
        }

        foreach (var disableNative in new[] { false, true })
        {
            Environment.SetEnvironmentVariable(PclNativeInterop.DisableEnvVarName, disableNative ? "1" : null);
            var outDir = Path.Combine(_tempDir, disableNative ? "zip_managed" : "zip_native");
            var progress = new List<double>();
            await Files.ExtractFileAsync(zipPath, outDir, p => progress.Add(p));

            Assert.IsTrue(Directory.Exists(Path.Combine(outDir, "empty_dir")));
            Assert.AreEqual(0L, new FileInfo(Path.Combine(outDir, "nested", "empty.txt")).Length);
            Assert.AreEqual(
                "entry-73-content-" + new string((char)('a' + (73 % 26)), 128),
                await File.ReadAllTextAsync(Path.Combine(outDir, "mods", "group_1", "file_073.txt")));
            Assert.IsTrue(progress.Count > 0);
            Assert.AreEqual(1.0, progress[^1], 1e-6);
        }

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var gbZipPath = Path.Combine(_tempDir, "gb18030.zip");
        var gbBytes = Encoding.GetEncoding("GB18030").GetBytes("整合包/配置说明.txt");
        WriteRawSingleEntryZip(gbZipPath, gbBytes, Encoding.UTF8.GetBytes("中文内容"));

        foreach (var disableNative in new[] { false, true })
        {
            Environment.SetEnvironmentVariable(PclNativeInterop.DisableEnvVarName, disableNative ? "1" : null);
            var outDir = Path.Combine(_tempDir, disableNative ? "gb_managed" : "gb_native");
            await Files.ExtractFileAsync(gbZipPath, outDir);
            Assert.AreEqual(
                "中文内容",
                await File.ReadAllTextAsync(Path.Combine(outDir, "整合包", "配置说明.txt")));
        }
    }

    [TestMethod]
    public async Task ZipExtraction_RejectsZipSlipInBothModes()
    {
        var evilZip = Path.Combine(_tempDir, "evil.zip");
        WriteRawSingleEntryZip(evilZip, Encoding.UTF8.GetBytes("../escaped.txt"), "boom"u8.ToArray());

        foreach (var disableNative in new[] { false, true })
        {
            Environment.SetEnvironmentVariable(PclNativeInterop.DisableEnvVarName, disableNative ? "1" : null);
            var outDir = Path.Combine(_tempDir, disableNative ? "slip_managed" : "slip_native");
            var threw = false;
            try
            {
                await Files.ExtractFileAsync(evilZip, outDir);
            }
            catch
            {
                threw = true;
            }
            Assert.IsTrue(threw, $"ZipSlip should be rejected when disableNative={disableNative}");
            Assert.IsFalse(File.Exists(Path.Combine(_tempDir, "escaped.txt")));
        }

        // 拒绝 NTFS Alternate Data Stream（非首段冒号）
        var adsZip = Path.Combine(_tempDir, "ads.zip");
        WriteRawSingleEntryZip(adsZip, Encoding.UTF8.GetBytes("sub/foo.txt:stream"), "boom"u8.ToArray());
        foreach (var disableNative in new[] { false, true })
        {
            Environment.SetEnvironmentVariable(PclNativeInterop.DisableEnvVarName, disableNative ? "1" : null);
            var outDir = Path.Combine(_tempDir, disableNative ? "ads_managed" : "ads_native");
            var threw = false;
            try
            {
                await Files.ExtractFileAsync(adsZip, outDir);
            }
            catch
            {
                threw = true;
            }
            Assert.IsTrue(threw, $"ADS path should be rejected when disableNative={disableNative}");
        }

        // 根条目 `.` / `./` 在两端均安全跳过，不误抛异常
        var dotTar = Path.Combine(_tempDir, "dot_root.tar");
        await using (var fs = File.Create(dotTar))
        await using (var tw = new TarWriter(fs, TarEntryFormat.Gnu))
        {
            await tw.WriteEntryAsync(new GnuTarEntry(TarEntryType.Directory, "./"));
            await tw.WriteEntryAsync(new GnuTarEntry(TarEntryType.Directory, "."));
            await tw.WriteEntryAsync(new GnuTarEntry(TarEntryType.RegularFile, "./ok.txt")
            {
                DataStream = new MemoryStream("dot ok"u8.ToArray())
            });
        }
        foreach (var disableNative in new[] { false, true })
        {
            Environment.SetEnvironmentVariable(PclNativeInterop.DisableEnvVarName, disableNative ? "1" : null);
            var outDir = Path.Combine(_tempDir, disableNative ? "dot_managed" : "dot_native");
            await Files.ExtractFileAsync(dotTar, outDir);
            Assert.AreEqual("dot ok", await File.ReadAllTextAsync(Path.Combine(outDir, "ok.txt")));
        }
    }

    [TestMethod]
    public async Task GzTgzTarBz2Extraction_AndManagedBZip2Decoder_MatchNative()
    {
        var gzPath = Path.Combine(_tempDir, "note.txt.gz");
        await using (var fs = File.Create(gzPath))
        await using (var gz = new GZipStream(fs, CompressionLevel.Fastest))
        {
            await gz.WriteAsync("hello gz world"u8.ToArray());
        }

        var tarPath = Path.Combine(_tempDir, "archive.tar");
        await using (var fs = File.Create(tarPath))
        await using (var tw = new TarWriter(fs, TarEntryFormat.Gnu))
        {
            var e = new GnuTarEntry(TarEntryType.RegularFile, "dir/hello.txt")
            {
                DataStream = new MemoryStream("tar file content"u8.ToArray())
            };
            await tw.WriteEntryAsync(e);
        }

        var tgzPath = Path.Combine(_tempDir, "archive.tar.gz");
        await using (var fs = File.Create(tgzPath))
        await using (var gz = new GZipStream(fs, CompressionLevel.Fastest))
        await using (var tw = new TarWriter(gz, TarEntryFormat.Gnu))
        {
            var e = new GnuTarEntry(TarEntryType.RegularFile, "sub/world.txt")
            {
                DataStream = new MemoryStream("tgz file content"u8.ToArray())
            };
            await tw.WriteEntryAsync(e);
        }

        var sb = new StringBuilder();
        for (var i = 0; i < 400; i++)
            sb.Append($"AAAAABBBCC-{i:D4}-DEFGHIJKLMNOPQRSTUVWXYZ0123456789\n");
        var bzPayload = Encoding.UTF8.GetBytes(sb.ToString());
        var bzBytes = CompressBz2(bzPayload);
        var bzPath = Path.Combine(_tempDir, "payload.txt.bz2");
        await File.WriteAllBytesAsync(bzPath, bzBytes);

        // 单独验证纯托管 BZip2 解码器输出与损坏 CRC 校验
        using (var dec = new ManagedBZip2Decoder(new MemoryStream(bzBytes)))
        using (var ms = new MemoryStream())
        {
            dec.CopyTo(ms);
            CollectionAssert.AreEqual(bzPayload, ms.ToArray());
        }

        var corruptBz = (byte[])bzBytes.Clone();
        corruptBz[^2] ^= 0xFF;
        var corruptThrew = false;
        try
        {
            using var dec = new ManagedBZip2Decoder(new MemoryStream(corruptBz));
            using var ms = new MemoryStream();
            dec.CopyTo(ms);
        }
        catch (InvalidDataException)
        {
            corruptThrew = true;
        }
        Assert.IsTrue(corruptThrew, "ManagedBZip2Decoder should reject corrupted CRC");

        foreach (var disableNative in new[] { false, true })
        {
            Environment.SetEnvironmentVariable(PclNativeInterop.DisableEnvVarName, disableNative ? "1" : null);
            var tag = disableNative ? "managed" : "native";

            var gzOut = Path.Combine(_tempDir, $"gz_{tag}");
            await Files.ExtractFileAsync(gzPath, gzOut);
            Assert.AreEqual("hello gz world", await File.ReadAllTextAsync(Path.Combine(gzOut, "note.txt")));

            var tarOut = Path.Combine(_tempDir, $"tar_{tag}");
            await Files.ExtractFileAsync(tarPath, tarOut);
            Assert.AreEqual("tar file content", await File.ReadAllTextAsync(Path.Combine(tarOut, "dir", "hello.txt")));

            var tgzOut = Path.Combine(_tempDir, $"tgz_{tag}");
            await Files.ExtractFileAsync(tgzPath, tgzOut);
            Assert.AreEqual("tgz file content", await File.ReadAllTextAsync(Path.Combine(tgzOut, "sub", "world.txt")));

            var bzOut = Path.Combine(_tempDir, $"bz_{tag}");
            await Files.ExtractFileAsync(bzPath, bzOut);
            CollectionAssert.AreEqual(bzPayload, await File.ReadAllBytesAsync(Path.Combine(bzOut, "payload.txt")));
        }
    }

    private static void WriteRawSingleEntryZip(string path, byte[] rawName, byte[] content)
    {
        var crc = ComputeCrc32(content);
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        bw.Write(0x0403_4B50u);
        bw.Write((ushort)20);
        bw.Write((ushort)0); // flags = 0 (no UTF-8 flag)
        bw.Write((ushort)0); // stored
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        bw.Write(crc);
        bw.Write((uint)content.Length);
        bw.Write((uint)content.Length);
        bw.Write((ushort)rawName.Length);
        bw.Write((ushort)0);
        bw.Write(rawName);
        bw.Write(content);

        var cdOffset = (uint)ms.Position;
        bw.Write(0x0201_4B50u);
        bw.Write((ushort)20);
        bw.Write((ushort)20);
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        bw.Write(crc);
        bw.Write((uint)content.Length);
        bw.Write((uint)content.Length);
        bw.Write((ushort)rawName.Length);
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        bw.Write(0u);
        bw.Write(0u);
        bw.Write(rawName);

        var cdSize = (uint)ms.Position - cdOffset;
        bw.Write(0x0605_4B50u);
        bw.Write((ushort)0);
        bw.Write((ushort)0);
        bw.Write((ushort)1);
        bw.Write((ushort)1);
        bw.Write(cdSize);
        bw.Write(cdOffset);
        bw.Write((ushort)0);

        File.WriteAllBytes(path, ms.ToArray());
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFF_FFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB8_8320u : crc >> 1;
        }
        return ~crc;
    }

    /// <summary>
    /// 极简纯托管 BZip2 编码器（仅用于单元测试生成合规测试流）。
    /// </summary>
    internal static byte[] CompressBz2(byte[] raw)
    {
        var bitWriter = new BitWriter();
        bitWriter.WriteBits('B', 8);
        bitWriter.WriteBits('Z', 8);
        bitWriter.WriteBits('h', 8);
        bitWriter.WriteBits('1', 8); // 100KB block size

        uint combinedCrc = 0;
        const int maxChunk = 4_000;
        for (var offset = 0; offset < raw.Length; offset += maxChunk)
        {
            var len = Math.Min(maxChunk, raw.Length - offset);
            var chunk = raw.AsSpan(offset, len);
            var blockCrc = ComputeBz2Crc32(chunk);
            combinedCrc = ((combinedCrc << 1) | (combinedCrc >> 31)) ^ blockCrc;

            var rle1 = EncodeRle1(chunk);
            var (bwt, origPtr) = ForwardBwt(rle1);
            var (symbols, inUse) = EncodeMtfAndZeroRun(bwt);

            var seqToUnseq = new List<byte>(256);
            for (var i = 0; i < 256; i++)
            {
                if (inUse[i])
                    seqToUnseq.Add((byte)i);
            }

            var nInUse = seqToUnseq.Count;
            var alphaSize = nInUse + 2;
            var eob = nInUse + 1;
            symbols.Add((ushort)eob);

            // 块头
            bitWriter.WriteBits(0x314159, 24);
            bitWriter.WriteBits(0x265359, 24);
            bitWriter.WriteBits((int)(blockCrc >> 16), 16);
            bitWriter.WriteBits((int)(blockCrc & 0xFFFF), 16);
            bitWriter.WriteBits(0, 1); // not randomised
            bitWriter.WriteBits(origPtr, 24);

            // symbol map
            var inUse16 = 0;
            for (var g = 0; g < 16; g++)
            {
                for (var b = 0; b < 16; b++)
                {
                    if (inUse[g * 16 + b])
                    {
                        inUse16 |= 1 << (15 - g);
                        break;
                    }
                }
            }
            bitWriter.WriteBits(inUse16, 16);
            for (var g = 0; g < 16; g++)
            {
                if ((inUse16 & (1 << (15 - g))) == 0) continue;
                var groupBits = 0;
                for (var b = 0; b < 16; b++)
                {
                    if (inUse[g * 16 + b])
                        groupBits |= 1 << (15 - b);
                }
                bitWriter.WriteBits(groupBits, 16);
            }

            // 固定 2 组等长 canonical Huffman（所有 selector 指向组 0）
            var codeLen = 1;
            while ((1 << codeLen) < alphaSize)
                codeLen++;

            var nSelectors = (symbols.Count + 49) / 50;
            bitWriter.WriteBits(2, 3);
            bitWriter.WriteBits(nSelectors, 15);
            for (var i = 0; i < nSelectors; i++)
                bitWriter.WriteBits(0, 1); // unary 0

            for (var g = 0; g < 2; g++)
            {
                bitWriter.WriteBits(codeLen, 5);
                for (var i = 0; i < alphaSize; i++)
                    bitWriter.WriteBits(0, 1); // delta = 0
            }

            foreach (var sym in symbols)
                bitWriter.WriteBits(sym, codeLen);
        }

        bitWriter.WriteBits(0x177245, 24);
        bitWriter.WriteBits(0x385090, 24);
        bitWriter.WriteBits((int)(combinedCrc >> 16), 16);
        bitWriter.WriteBits((int)(combinedCrc & 0xFFFF), 16);
        bitWriter.Flush();
        return bitWriter.ToArray();
    }

    private static byte[] EncodeRle1(ReadOnlySpan<byte> input)
    {
        var output = new List<byte>(input.Length);
        var i = 0;
        while (i < input.Length)
        {
            var b = input[i];
            var run = 1;
            while (i + run < input.Length && input[i + run] == b && run < 255)
                run++;
            if (run >= 4)
            {
                output.Add(b);
                output.Add(b);
                output.Add(b);
                output.Add(b);
                output.Add((byte)(run - 4));
            }
            else
            {
                for (var j = 0; j < run; j++)
                    output.Add(b);
            }
            i += run;
        }
        return output.ToArray();
    }

    private static (byte[] LastCol, int OrigPtr) ForwardBwt(byte[] data)
    {
        var n = data.Length;
        var indices = new int[n];
        for (var i = 0; i < n; i++)
            indices[i] = i;

        Array.Sort(indices, (a, b) =>
        {
            if (a == b) return 0;
            for (var k = 0; k < n; k++)
            {
                var da = data[(a + k) % n];
                var db = data[(b + k) % n];
                if (da != db) return da.CompareTo(db);
            }
            return 0;
        });

        var last = new byte[n];
        var origPtr = 0;
        for (var i = 0; i < n; i++)
        {
            var idx = indices[i];
            if (idx == 0) origPtr = i;
            last[i] = data[(idx + n - 1) % n];
        }
        return (last, origPtr);
    }

    private static (List<ushort> Symbols, bool[] InUse) EncodeMtfAndZeroRun(byte[] bwt)
    {
        var inUse = new bool[256];
        foreach (var b in bwt)
            inUse[b] = true;

        var mtf = new byte[256];
        for (var i = 0; i < 256; i++)
            mtf[i] = (byte)i;

        var unseqToSeq = new byte[256];
        var seqCount = 0;
        for (var i = 0; i < 256; i++)
        {
            if (inUse[i])
                unseqToSeq[i] = (byte)seqCount++;
        }

        var symbols = new List<ushort>(bwt.Length);
        var zeroRun = 0;

        void FlushZeros()
        {
            if (zeroRun <= 0) return;
            var v = zeroRun;
            while (v > 0)
            {
                v--;
                symbols.Add((ushort)(v & 1));
                v >>= 1;
            }
            zeroRun = 0;
        }

        foreach (var rawByte in bwt)
        {
            var sym = unseqToSeq[rawByte];
            var idx = 0;
            while (mtf[idx] != sym)
                idx++;

            if (idx == 0)
            {
                zeroRun++;
            }
            else
            {
                FlushZeros();
                var tmp = mtf[idx];
                for (var k = idx; k > 0; k--)
                    mtf[k] = mtf[k - 1];
                mtf[0] = tmp;
                symbols.Add((ushort)(idx + 1));
            }
        }
        FlushZeros();
        return (symbols, inUse);
    }

    private static uint ComputeBz2Crc32(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFF_FFFFu;
        foreach (var b in data)
        {
            crc ^= (uint)b << 24;
            for (var i = 0; i < 8; i++)
                crc = (crc & 0x8000_0000u) != 0 ? (crc << 1) ^ 0x04C1_1DB7u : crc << 1;
        }
        return ~crc;
    }

    private sealed class BitWriter
    {
        private readonly MemoryStream _ms = new();
        private ulong _buf;
        private int _count;

        public void WriteBits(int value, int count)
        {
            _buf = (_buf << count) | ((ulong)(uint)value & ((1UL << count) - 1UL));
            _count += count;
            while (_count >= 8)
            {
                _count -= 8;
                _ms.WriteByte((byte)((_buf >> _count) & 0xFF));
            }
        }

        public void Flush()
        {
            if (_count > 0)
            {
                _ms.WriteByte((byte)((_buf << (8 - _count)) & 0xFF));
                _buf = 0;
                _count = 0;
            }
        }

        public byte[] ToArray() => _ms.ToArray();
    }
}
