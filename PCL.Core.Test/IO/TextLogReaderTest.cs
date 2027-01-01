using System;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.IO;

namespace PCL.Core.Test.IO;

[TestClass]
public class TextLogReaderTest
{
    private const string LauncherMarker = "以下为游戏输出的最后一段内容";
    private string _tempDir = string.Empty;

    [ClassInitialize]
    public static void ClassInit(TestContext _)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    [TestInitialize]
    public void Setup()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"pcl-textlogreader-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    private string TempFile(string name) => Path.Combine(_tempDir, name);

    [TestMethod]
    public void ReadHeadTailLines_EmptyAndZeroQuotas()
    {
        var path = TempFile("empty.log");
        File.WriteAllText(path, string.Empty, Encoding.UTF8);

        CollectionAssert.AreEqual(Array.Empty<string>(), TextLogReader.ReadHeadTailLines(path, 10, 10));
        CollectionAssert.AreEqual(Array.Empty<string>(), TextLogReader.ReadHeadTailLines(path, 0, 0));
    }

    [TestMethod]
    public void ReadHeadTailLines_SmallFile_CrlfLfAndNoSpuriousBlankLines()
    {
        var crlf = TempFile("small-crlf.log");
        File.WriteAllText(crlf, "L1\r\nL2\r\n\r\nL4\r\nL5\r\n", new UTF8Encoding(false));
        CollectionAssert.AreEqual(
            new[] { "L1", "L2", "", "L4", "L5" },
            TextLogReader.ReadHeadTailLines(crlf, 10, 10));
        CollectionAssert.AreEqual(
            new[] { "L1", "L2", "L4", "L5" },
            TextLogReader.ReadHeadTailLines(crlf, 2, 2));
        CollectionAssert.AreEqual(
            new[] { "L1", "L2" },
            TextLogReader.ReadHeadTailLines(crlf, 2, 0));
        CollectionAssert.AreEqual(
            new[] { "L4", "L5" },
            TextLogReader.ReadHeadTailLines(crlf, 0, 2));

        var lf = TempFile("small-lf.log");
        File.WriteAllText(lf, "A1\nA2\nA3\n", new UTF8Encoding(false));
        CollectionAssert.AreEqual(
            new[] { "A1", "A2", "A3" },
            TextLogReader.ReadHeadTailLines(lf, 2, 2));
    }

    [TestMethod]
    public void ReadHeadTailLines_Utf8BomStripped()
    {
        var path = TempFile("bom.log");
        File.WriteAllText(path, "第一行\r\n第二行\r\n第三行\r\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        var lines = TextLogReader.ReadHeadTailLines(path, 10, 10);
        CollectionAssert.AreEqual(new[] { "第一行", "第二行", "第三行" }, lines);
        Assert.AreNotEqual('\uFEFF', lines[0][0]);
    }

    [TestMethod]
    public void ReadHeadTailLines_Large10MbSpamLog_ReadsExactHeadAndTail()
    {
        var path = TempFile("large-10mb.log");
        var utf8 = new UTF8Encoding(false);
        const int totalLines = 120_000;
        var pad = new string('x', 80);

        using (var writer = new StreamWriter(path, false, utf8, 65536))
        {
            writer.NewLine = "\r\n";
            for (var i = 0; i < totalLines; i++)
                writer.WriteLine($"[{i:D6}] INFO {pad}");
        }

        Assert.IsGreaterThan(10 * 1024 * 1024, new FileInfo(path).Length);

        var lines = TextLogReader.ReadHeadTailLines(path, 50, 30);
        Assert.HasCount(80, lines);
        StringAssert.StartsWith(lines[0], "[000000] INFO ");
        StringAssert.StartsWith(lines[49], "[000049] INFO ");
        StringAssert.StartsWith(lines[50], $"[{totalLines - 30:D6}] INFO ");
        StringAssert.StartsWith(lines[79], $"[{totalLines - 1:D6}] INFO ");

        var tailOnly = TextLogReader.ReadHeadTailLines(path, 0, 5);
        Assert.HasCount(5, tailOnly);
        StringAssert.StartsWith(tailOnly[4], $"[{totalLines - 1:D6}] INFO ");

        var headOnly = TextLogReader.ReadHeadTailLines(path, 5, 0);
        Assert.HasCount(5, headOnly);
        StringAssert.StartsWith(headOnly[0], "[000000] INFO ");
    }

    [TestMethod]
    public void ReadHeadTailLines_Utf8MultibyteAcross64KbBoundary()
    {
        var path = TempFile("utf8-boundary.log");
        var utf8 = new UTF8Encoding(false);

        using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write))
        {
            // Place a 3-byte Chinese character ('中' = E4 B8 AD) straddling offset 65536.
            var prefix = new byte[65535];
            Array.Fill(prefix, (byte)'a');
            fs.Write(prefix);
            fs.Write(utf8.GetBytes("中文测试边界换行\n"));

            var bodyLine = utf8.GetBytes(new string('b', 100) + "\n");
            for (var i = 0; i < 6000; i++)
                fs.Write(bodyLine);

            // Also place a 3-byte Chinese character across a 64 KB boundary near the tail.
            var tailPad = new byte[65534];
            Array.Fill(tailPad, (byte)'c');
            fs.Write(utf8.GetBytes("\n"));
            fs.Write(tailPad);
            fs.Write(utf8.GetBytes("星遥启动器崩溃日志\r\n结尾行\r\n"));
        }

        Assert.IsGreaterThan(512 * 1024, new FileInfo(path).Length);

        var lines = TextLogReader.ReadHeadTailLines(path, 1, 2);
        Assert.HasCount(3, lines);
        StringAssert.EndsWith(lines[0], "中文测试边界换行");
        StringAssert.EndsWith(lines[1], "星遥启动器崩溃日志");
        Assert.AreEqual("结尾行", lines[2]);
    }

    [TestMethod]
    public void ReadHeadTailLines_CrlfSplitAcross64KbBoundary()
    {
        var path = TempFile("crlf-boundary.log");
        using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write))
        {
            var head = new byte[65535];
            Array.Fill(head, (byte)'H');
            fs.Write(head);
            // '\r' at 65535, '\n' at 65536.
            fs.Write("\r\n"u8);

            var filler = System.Text.Encoding.ASCII.GetBytes(new string('M', 100) + "\r\n");
            for (var i = 0; i < 5500; i++)
                fs.Write(filler);

            fs.Write("TAIL_LAST\r\n"u8);
        }

        var lines = TextLogReader.ReadHeadTailLines(path, 2, 1);
        Assert.HasCount(3, lines);
        Assert.AreEqual(65535, lines[0].Length);
        Assert.AreEqual(new string('M', 100), lines[1]);
        Assert.AreEqual("TAIL_LAST", lines[2]);
    }

    [TestMethod]
    public void ReadHeadTailLines_Gb18030LargeFile()
    {
        var gb18030 = Encoding.GetEncoding("GB18030");
        var path = TempFile("gb18030-large.log");
        var midLine = "[INFO] 游戏加载模组进度测试日志\r\n";
        var midBytes = gb18030.GetBytes(midLine);

        using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write))
        {
            fs.Write(gb18030.GetBytes("开头：启动游戏核心线程\r\n"));
            for (var i = 0; i < 20_000; i++)
                fs.Write(midBytes);
            fs.Write(gb18030.GetBytes("末尾：发生致命崩溃错误\r\n"));
        }

        Assert.IsGreaterThan(512 * 1024, new FileInfo(path).Length);

        var lines = TextLogReader.ReadHeadTailLines(path, 1, 2);
        Assert.HasCount(3, lines);
        Assert.AreEqual("开头：启动游戏核心线程", lines[0]);
        Assert.AreEqual("[INFO] 游戏加载模组进度测试日志", lines[1]);
        Assert.AreEqual("末尾：发生致命崩溃错误", lines[2]);
    }

    [TestMethod]
    public void ContainsTextStreaming_FindsAcrossBoundaryAndHandlesMissing()
    {
        var path = TempFile("contains.log");
        var utf8 = new UTF8Encoding(false);
        var markerBytes = utf8.GetBytes(LauncherMarker);

        using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write))
        {
            // Place marker so it straddles offset 65536.
            var padLen = 65536 - (markerBytes.Length / 2);
            var pad = new byte[padLen];
            Array.Fill(pad, (byte)'x');
            fs.Write(pad);
            fs.Write(markerBytes);
            fs.Write(utf8.GetBytes("\n后续内容\n"));
        }

        Assert.IsTrue(TextLogReader.ContainsTextStreaming(path, LauncherMarker));
        Assert.IsFalse(TextLogReader.ContainsTextStreaming(path, "不存在的标记_XYZ"));
        Assert.IsTrue(TextLogReader.ContainsTextStreaming(path, string.Empty));
    }

    [TestMethod]
    public void ReadLinesAfterLastMarker_MultipleMarkersAndBoundaryAndMaxTailBytes()
    {
        var path = TempFile("marker.log");
        var utf8 = new UTF8Encoding(false);

        using (var fs = new FileStream(path, FileMode.Create, FileAccess.Write))
        {
            var pad = utf8.GetBytes(new string('p', 120) + "\r\n");
            fs.Write(utf8.GetBytes($"INFO {LauncherMarker}：\r\nOLD_OUT_1\r\n"));
            for (var i = 0; i < 600; i++)
                fs.Write(pad);

            // Force second marker right across a 64 KB boundary.
            var rem = 65536 - (int)(fs.Length % 65536);
            if (rem < 12) rem += 65536;
            fs.Write(new byte[rem - 10].Select(_ => (byte)'q').ToArray());
            fs.Write(utf8.GetBytes($"{LauncherMarker}：\r\nNEW_OUT_1\r\nNEW_OUT_2中文\r\n"));
        }

        var extracted = TextLogReader.ReadLinesAfterLastMarker(path, LauncherMarker);
        Assert.IsNotNull(extracted);
        CollectionAssert.AreEqual(new[] { "NEW_OUT_1", "NEW_OUT_2中文" }, extracted);

        // Verify reverse-scan chunk boundary straddling (marker sits at EOF - 65536).
        var revPath = TempFile("marker-rev-boundary.log");
        using (var fs = new FileStream(revPath, FileMode.Create, FileAccess.Write))
        {
            var markerBytes = utf8.GetBytes($"{LauncherMarker}：\r\n");
            fs.Write(utf8.GetBytes("HEADER\r\n"));
            fs.Write(markerBytes);
            var afterBytes = new byte[65536 - 25];
            Array.Fill(afterBytes, (byte)'z');
            fs.Write(afterBytes);
            fs.Write(utf8.GetBytes("\r\nFINAL_MARKER_TAIL\r\n"));
        }

        var revExtracted = TextLogReader.ReadLinesAfterLastMarker(revPath, LauncherMarker);
        Assert.IsNotNull(revExtracted);
        Assert.AreEqual("FINAL_MARKER_TAIL", revExtracted[^1]);

        // Missing marker returns null.
        Assert.IsNull(TextLogReader.ReadLinesAfterLastMarker(path, "NO_SUCH_MARKER"));

        // Marker on very last line returns empty array.
        var lastLinePath = TempFile("marker-last.log");
        File.WriteAllText(lastLinePath, $"header\n{LauncherMarker}：\n", utf8);
        var emptyTail = TextLogReader.ReadLinesAfterLastMarker(lastLinePath, LauncherMarker);
        Assert.IsNotNull(emptyTail);
        Assert.IsEmpty(emptyTail);

        // MaxTailBytes caps output and aligns cleanly to line boundary.
        var hugeTailPath = TempFile("marker-huge-tail.log");
        using (var writer = new StreamWriter(hugeTailPath, false, utf8))
        {
            writer.WriteLine($"INFO {LauncherMarker}：");
            for (var i = 0; i < 500; i++)
                writer.WriteLine($"LINE_{i:D4}_中文内容测试");
        }
        var capped = TextLogReader.ReadLinesAfterLastMarker(hugeTailPath, LauncherMarker, maxTailBytes: 1024);
        Assert.IsNotNull(capped);
        Assert.IsNotEmpty(capped);
        Assert.IsLessThan(500, capped.Length);
        StringAssert.StartsWith(capped[0], "LINE_");
        Assert.AreEqual("LINE_0499_中文内容测试", capped[^1]);
    }

    [TestMethod]
    public void ReadLinesAfterLastMarker_Gb18030()
    {
        var gb18030 = Encoding.GetEncoding("GB18030");
        var path = TempFile("marker-gb18030.log");
        var content = $"启动器日志头\r\n[INFO] {LauncherMarker}：\r\n第一行游戏输出\r\n第二行崩溃堆栈\r\n";
        File.WriteAllBytes(path, gb18030.GetBytes(content));

        Assert.IsTrue(TextLogReader.ContainsTextStreaming(path, LauncherMarker));
        var extracted = TextLogReader.ReadLinesAfterLastMarker(path, LauncherMarker);
        Assert.IsNotNull(extracted);
        CollectionAssert.AreEqual(new[] { "第一行游戏输出", "第二行崩溃堆栈" }, extracted);
    }

    [TestMethod]
    public void ReadHeadTailLines_WorksWhileWriterHoldsReadWriteShare()
    {
        var path = TempFile("locked.log");
        using var writerStream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        using var writer = new StreamWriter(writerStream, new UTF8Encoding(false)) { AutoFlush = true };
        writer.WriteLine("FIRST");
        writer.WriteLine("SECOND");

        var lines = TextLogReader.ReadHeadTailLines(path, 5, 5);
        CollectionAssert.AreEqual(new[] { "FIRST", "SECOND" }, lines);
    }
}
