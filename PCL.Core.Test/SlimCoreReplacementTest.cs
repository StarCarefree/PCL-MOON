using System;
using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using System.Windows.Media;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.App.Localization;
using PCL.Core.IO.Net;
using PCL.Core.UI.Theme;

namespace PCL.Core.Test;

[TestClass]
public sealed class SlimCoreReplacementTest
{
    [TestMethod]
    public void OklabAndOklchRoundTripAccuracy()
    {
        (byte R, byte G, byte B)[] samples =
        [
            (0, 0, 0),
            (255, 255, 255),
            (255, 0, 0),
            (0, 255, 0),
            (0, 0, 255),
            (255, 185, 66),
            (64, 128, 224),
            (128, 128, 128)
        ];

        foreach (var (r, g, b) in samples)
        {
            var lr = OklabColorMath.SrgbToLinear(r / 255.0);
            var lg = OklabColorMath.SrgbToLinear(g / 255.0);
            var lb = OklabColorMath.SrgbToLinear(b / 255.0);

            var (l, a, okb) = OklabColorMath.LinearSrgbToOklab(lr, lg, lb);
            var (rtR, rtG, rtB) = OklabColorMath.OklabToLinearSrgb(l, a, okb);

            Assert.IsLessThan(1e-5, Math.Abs(lr - rtR), $"R mismatch for ({r},{g},{b})");
            Assert.IsLessThan(1e-5, Math.Abs(lg - rtG), $"G mismatch for ({r},{g},{b})");
            Assert.IsLessThan(1e-5, Math.Abs(lb - rtB), $"B mismatch for ({r},{g},{b})");

            var (lc, c, h) = OklabColorMath.OklabToOklch(l, a, okb);
            var (l2, a2, b2) = OklabColorMath.OklchToOklab(lc, c, h);
            Assert.IsLessThan(1e-5, Math.Abs(l - l2));
            Assert.IsLessThan(1e-5, Math.Abs(a - a2));
            Assert.IsLessThan(1e-5, Math.Abs(okb - b2));

            var lab = LabColor.FromRgb(r, g, b);
            var (_, scR, scG, scB) = lab.ToScRgb();
            Assert.IsLessThan(1e-4, Math.Abs(lr - scR));
            Assert.IsLessThan(1e-4, Math.Abs(lg - scG));
            Assert.IsLessThan(1e-4, Math.Abs(lb - scB));
        }

        var grayOklch = OklabColorMath.Rgb255ToOklch(128, 128, 128);
        Assert.AreEqual(0.0, grayOklch.C, 1e-6);
        Assert.IsTrue(double.IsNaN(grayOklch.H));
    }

    [TestMethod]
    public void LabColorGamutMappingModesKeepMappedChannelsInUnitRange()
    {
        var previousMode = LabColor.ScRgbMapping;
        try
        {
            var outOfGamut = LabColor.FromLch(0.75, 0.38, 145.0, 0.8);

            LabColor.ScRgbMapping = LabColor.ScRgbMappingMode.Disable;
            var raw = outOfGamut.ToScRgb();
            Assert.IsTrue(raw.Red < 0 || raw.Green > 1 || raw.Blue < 0);

            foreach (var mode in new[]
                     {
                         LabColor.ScRgbMappingMode.Clip,
                         LabColor.ScRgbMappingMode.ReduceChroma,
                         LabColor.ScRgbMappingMode.ReducePurity
                     })
            {
                LabColor.ScRgbMapping = mode;
                var mapped = outOfGamut.ToScRgb();
                Assert.AreEqual(0.8f, mapped.Alpha, 1e-5f);
                Assert.IsTrue(mapped.Red is >= 0f and <= 1f, $"{mode} R={mapped.Red}");
                Assert.IsTrue(mapped.Green is >= 0f and <= 1f, $"{mode} G={mapped.Green}");
                Assert.IsTrue(mapped.Blue is >= 0f and <= 1f, $"{mode} B={mapped.Blue}");
            }

            LabColor.ScRgbMapping = LabColor.ScRgbMappingMode.ReducePurity;
            var purityMapped = outOfGamut.ToScRgb();
            var rawLuma = Math.Clamp(0.2126 * raw.Red + 0.7152 * raw.Green + 0.0722 * raw.Blue, 0.0, 1.0);
            var mappedLuma = 0.2126 * purityMapped.Red + 0.7152 * purityMapped.Green + 0.0722 * purityMapped.Blue;
            Assert.IsLessThan(1e-4, Math.Abs(rawLuma - mappedLuma));
        }
        finally
        {
            LabColor.ScRgbMapping = previousMode;
        }
    }

    [TestMethod]
    public void LabColorMixOperatorsAndWallpaperAnalyzerWork()
    {
        var c1 = LabColor.FromRgb((byte)255, (byte)0, (byte)0, 1.0);
        var c2 = LabColor.FromRgb((byte)0, (byte)0, (byte)255, 0.0);

        var mixFullC1 = LabColor.Mix(c1, c2, 1.0);
        Assert.AreEqual(c1.L, mixFullC1.L, 1e-6);
        Assert.AreEqual(c1.A, mixFullC1.A, 1e-6);
        Assert.AreEqual(c1.B, mixFullC1.B, 1e-6);
        Assert.AreEqual(1.0, mixFullC1.Alpha, 1e-6);

        var mixFullC2 = LabColor.Mix(c1, c2, 0.0);
        Assert.AreEqual(c2.L, mixFullC2.L, 1e-6);
        Assert.AreEqual(c2.A, mixFullC2.A, 1e-6);
        Assert.AreEqual(c2.B, mixFullC2.B, 1e-6);
        Assert.AreEqual(0.0, mixFullC2.Alpha, 1e-6);

        var mid = c1 + c2;
        Assert.AreEqual((c1.L + c2.L) * 0.5, mid.L, 1e-6);
        Assert.AreEqual((c1.A + c2.A) * 0.5, mid.A, 1e-6);
        Assert.AreEqual((c1.B + c2.B) * 0.5, mid.B, 1e-6);
        Assert.AreEqual(0.5, mid.Alpha, 1e-6);

        var same = LabColor.Create(c1.L, c1.A, c1.B, c1.Alpha);
        Assert.AreEqual(c1, same);
        Assert.AreEqual(c1.GetHashCode(), same.GetHashCode());

        var wpf = Color.FromRgb(40, 120, 220);
        LabColor fromWpf = wpf;
        var backWpf = fromWpf.ToWpfColor();
        Assert.IsTrue(Math.Abs(wpf.R - backWpf.R) <= 1);
        Assert.IsTrue(Math.Abs(wpf.G - backWpf.G) <= 1);
        Assert.IsTrue(Math.Abs(wpf.B - backWpf.B) <= 1);

        var cat = fromWpf.ToCatColor("Accent");
        Assert.AreEqual("Accent", cat.Suffix);

        var bgra = new byte[16 * 16 * 4];
        for (var i = 0; i < bgra.Length; i += 4)
        {
            bgra[i] = 200;
            bgra[i + 1] = 80;
            bgra[i + 2] = 20;
            bgra[i + 3] = 255;
        }
        var analysis = WallpaperThemeAnalyzer.AnalyzeBgra32(bgra, 16, 16);
        Assert.IsTrue(analysis.PreferDarkMode);
        Assert.IsTrue(analysis.HasAccentHue);
        Assert.IsTrue(analysis.AccentChroma is >= 0.08 and <= 0.16);
        Assert.IsTrue(analysis.AccentHue is >= 220 and <= 290, $"Unexpected hue {analysis.AccentHue}");
    }

    [TestMethod]
    public void UdpStunClientBuildsRequestsAndParsesResponses()
    {
        byte[] txId = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12];

        var req = UdpStunClient.BuildBindingRequest(txId);
        Assert.HasCount(20, req);
        Assert.AreEqual(0x0001, BinaryPrimitives.ReadUInt16BigEndian(req.AsSpan(0, 2)));
        Assert.AreEqual(0, BinaryPrimitives.ReadUInt16BigEndian(req.AsSpan(2, 2)));
        Assert.AreEqual(UdpStunClient.MagicCookie, BinaryPrimitives.ReadUInt32BigEndian(req.AsSpan(4, 4)));
        CollectionAssert.AreEqual(txId, req[8..20]);

        var changeReq = UdpStunClient.BuildBindingRequest(txId, changeIp: true, changePort: true);
        Assert.HasCount(28, changeReq);
        Assert.AreEqual(8, BinaryPrimitives.ReadUInt16BigEndian(changeReq.AsSpan(2, 2)));
        Assert.AreEqual(0x0003, BinaryPrimitives.ReadUInt16BigEndian(changeReq.AsSpan(20, 2)));
        Assert.AreEqual(4, BinaryPrimitives.ReadUInt16BigEndian(changeReq.AsSpan(22, 2)));
        Assert.AreEqual(0x06u, BinaryPrimitives.ReadUInt32BigEndian(changeReq.AsSpan(24, 4)));

        // IPv4 XOR-MAPPED-ADDRESS + OTHER-ADDRESS
        var ipv4Addr = IPAddress.Parse("203.0.113.42");
        var otherAddr = IPAddress.Parse("198.51.100.7");
        var ipv4Resp = BuildTestResponse(txId,
            BuildXorMappedAttr(ipv4Addr, 54321, txId),
            BuildPlainAddressAttr(0x802C, otherAddr, 3479));
        Assert.IsTrue(UdpStunClient.TryParseBindingResponse(ipv4Resp, txId, out var parsedV4));
        Assert.AreEqual(new IPEndPoint(ipv4Addr, 54321), parsedV4.MappedEndPoint);
        Assert.AreEqual(new IPEndPoint(otherAddr, 3479), parsedV4.OtherEndPoint);

        // Wrong transaction ID rejected
        byte[] wrongTxId = [12, 11, 10, 9, 8, 7, 6, 5, 4, 3, 2, 1];
        Assert.IsFalse(UdpStunClient.TryParseBindingResponse(ipv4Resp, wrongTxId, out _));

        // IPv6 XOR-MAPPED-ADDRESS
        var ipv6Addr = IPAddress.Parse("2001:db8::42:1234");
        var ipv6Resp = BuildTestResponse(txId, BuildXorMappedAttr(ipv6Addr, 40001, txId));
        Assert.IsTrue(UdpStunClient.TryParseBindingResponse(ipv6Resp, txId, out var parsedV6));
        Assert.AreEqual(new IPEndPoint(ipv6Addr, 40001), parsedV6.MappedEndPoint);
    }

    [TestMethod]
    public async Task UdpStunClientDegradesSafelyOnTimeout()
    {
        using var dummy = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var unusedPort = ((IPEndPoint)dummy.Client.LocalEndPoint!).Port;
        dummy.Close();

        var result = await UdpStunClient.QueryAsync(
            new IPEndPoint(IPAddress.Loopback, unusedPort),
            new IPEndPoint(IPAddress.Loopback, 0),
            TimeSpan.FromMilliseconds(80));

        Assert.AreEqual(StunMappingBehavior.Unknown, result.MappingBehavior);
        Assert.AreEqual(StunFilteringBehavior.Unknown, result.FilteringBehavior);
    }

    [TestMethod]
    public void TimeSpanFormatterAndLangFormatAcrossCulturesAndUnits()
    {
        var previousCulture = Lang.Culture;
        try
        {
            var span = new TimeSpan(2, 3, 15, 42);

            Assert.AreEqual(
                "2 天 3 小时 15 分钟",
                TimeSpanFormatter.Format(span, 3, TimeUnit.Day, TimeUnit.Second, new CultureInfo("zh-CN")));
            Assert.AreEqual(
                "2 天 3 小時 15 分鐘",
                TimeSpanFormatter.Format(span, 3, TimeUnit.Day, TimeUnit.Second, new CultureInfo("zh-TW")));
            Assert.AreEqual(
                "2 days, 3 hours, 15 minutes",
                TimeSpanFormatter.Format(span, 3, TimeUnit.Day, TimeUnit.Second, new CultureInfo("en-US")));

            Assert.AreEqual(
                "1 hour",
                TimeSpanFormatter.Format(TimeSpan.FromMinutes(90), 1, TimeUnit.Year, TimeUnit.Hour, new CultureInfo("en-US")));
            Assert.AreEqual(
                "0 seconds",
                TimeSpanFormatter.Format(TimeSpan.Zero, 2, TimeUnit.Day, TimeUnit.Second, new CultureInfo("en-US")));
            Assert.AreEqual(
                "0 秒",
                TimeSpanFormatter.Format(TimeSpan.FromMilliseconds(500), 2, TimeUnit.Day, TimeUnit.Second, new CultureInfo("zh-CN")));

            Assert.AreEqual(
                "400 天",
                TimeSpanFormatter.Format(TimeSpan.FromDays(400), 2, TimeUnit.Day, TimeUnit.Second, new CultureInfo("zh-CN")));

            Lang.SyncCulture(new CultureInfo("zh-CN"));
            var withoutAffixes = Lang.TimeSpan(span, 2, addAffixes: false, TimeUnit.Day, TimeUnit.Second);
            Assert.AreEqual("2 天 3 小时", withoutAffixes);
        }
        finally
        {
            Lang.SyncCulture(previousCulture);
        }
    }

    private static byte[] BuildTestResponse(byte[] txId, params byte[][] attributes)
    {
        var attrLen = 0;
        foreach (var attr in attributes)
            attrLen += attr.Length;

        var packet = new byte[UdpStunClient.HeaderLength + attrLen];
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(0, 2), 0x0101);
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2, 2), (ushort)attrLen);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4, 4), UdpStunClient.MagicCookie);
        txId.CopyTo(packet.AsSpan(8, 12));

        var offset = UdpStunClient.HeaderLength;
        foreach (var attr in attributes)
        {
            attr.CopyTo(packet.AsSpan(offset));
            offset += attr.Length;
        }
        return packet;
    }

    private static byte[] BuildXorMappedAttr(IPAddress address, ushort port, byte[] txId)
    {
        var bytes = address.GetAddressBytes();
        var isV6 = bytes.Length == 16;
        var attr = new byte[4 + 4 + bytes.Length];
        BinaryPrimitives.WriteUInt16BigEndian(attr.AsSpan(0, 2), 0x0020);
        BinaryPrimitives.WriteUInt16BigEndian(attr.AsSpan(2, 2), (ushort)(4 + bytes.Length));
        attr[4] = 0;
        attr[5] = isV6 ? (byte)0x02 : (byte)0x01;
        BinaryPrimitives.WriteUInt16BigEndian(attr.AsSpan(6, 2), (ushort)(port ^ (UdpStunClient.MagicCookie >> 16)));

        Span<byte> mask = stackalloc byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(mask[..4], UdpStunClient.MagicCookie);
        txId.CopyTo(mask[4..]);
        for (var i = 0; i < bytes.Length; i++)
            attr[8 + i] = (byte)(bytes[i] ^ mask[i]);

        return attr;
    }

    private static byte[] BuildPlainAddressAttr(ushort attrType, IPAddress address, ushort port)
    {
        var bytes = address.GetAddressBytes();
        var isV6 = bytes.Length == 16;
        var attr = new byte[4 + 4 + bytes.Length];
        BinaryPrimitives.WriteUInt16BigEndian(attr.AsSpan(0, 2), attrType);
        BinaryPrimitives.WriteUInt16BigEndian(attr.AsSpan(2, 2), (ushort)(4 + bytes.Length));
        attr[4] = 0;
        attr[5] = isV6 ? (byte)0x02 : (byte)0x01;
        BinaryPrimitives.WriteUInt16BigEndian(attr.AsSpan(6, 2), port);
        bytes.CopyTo(attr.AsSpan(8));
        return attr;
    }
}
