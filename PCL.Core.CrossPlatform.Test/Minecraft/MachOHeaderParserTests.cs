using System;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using PCL.Core.CrossPlatform.Test.Fixtures;
using PCL.Core.Minecraft.Java;
using PCL.Core.Minecraft.Java.Parser;
using PCL.Core.Utils;

namespace PCL.Core.CrossPlatform.Test.Minecraft;

[TestClass]
public class MachOHeaderParserTests
{
    [TestMethod]
    public void ParseBytes_MachO64Arm64LittleEndian_ShouldDetectAppleSilicon()
    {
        var bytes = MachOFixtures.CreateMachO64LittleEndian(MachOFixtures.CpuTypeArm64);
        var info = MachOHeaderParser.ParseBytes(bytes);

        Assert.IsTrue(info.IsValid);
        Assert.IsFalse(info.IsFatBinary);
        Assert.IsTrue(info.Is64Bit);
        Assert.IsTrue(info.SupportsArm64);
        Assert.IsFalse(info.SupportsX86_64);
        Assert.IsTrue(info.SupportsNativeAppleSilicon);
        Assert.IsFalse(info.RequiresRosettaOnAppleSilicon);
        Assert.AreEqual(MachOCpuType.Arm64, info.PrimaryCpuType);
        Assert.AreEqual(MachineType.ARM64, info.GetPreferredMachineType());
    }

    [TestMethod]
    public void ParseBytes_MachO64X64LittleEndian_ShouldRequireRosettaOnAppleSilicon()
    {
        var bytes = MachOFixtures.CreateMachO64LittleEndian(MachOFixtures.CpuTypeX86_64, 3);
        var info = MachOHeaderParser.ParseBytes(bytes);

        Assert.IsTrue(info.IsValid);
        Assert.IsFalse(info.IsFatBinary);
        Assert.IsTrue(info.Is64Bit);
        Assert.IsFalse(info.SupportsArm64);
        Assert.IsTrue(info.SupportsX86_64);
        Assert.IsFalse(info.SupportsNativeAppleSilicon);
        Assert.IsTrue(info.RequiresRosettaOnAppleSilicon);
        Assert.AreEqual(MachOCpuType.X86_64, info.PrimaryCpuType);
        Assert.AreEqual(MachineType.AMD64, info.GetPreferredMachineType());
    }

    [TestMethod]
    public void ParseBytes_MachO32X86AndBigEndian64_ShouldParseCorrectly()
    {
        var x86Bytes = MachOFixtures.CreateMachO32LittleEndian(MachOFixtures.CpuTypeX86);
        var x86Info = MachOHeaderParser.ParseBytes(x86Bytes);

        Assert.IsTrue(x86Info.IsValid);
        Assert.IsFalse(x86Info.Is64Bit);
        Assert.IsTrue(x86Info.SupportsX86);
        Assert.AreEqual(MachineType.I386, x86Info.GetPreferredMachineType());

        var beBytes = MachOFixtures.CreateMachO64BigEndian(MachOFixtures.CpuTypeArm64);
        var beInfo = MachOHeaderParser.ParseBytes(beBytes);
        Assert.IsTrue(beInfo.IsValid);
        Assert.IsTrue(beInfo.Is64Bit);
        Assert.AreEqual(MachOCpuType.Arm64, beInfo.PrimaryCpuType);
    }

    [TestMethod]
    public void ParseBytes_UniversalFat32AndFat64_ShouldEnumerateSlices()
    {
        var arm64Slice = MachOFixtures.CreateMachO64LittleEndian(MachOFixtures.CpuTypeArm64);
        var x64Slice = MachOFixtures.CreateMachO64LittleEndian(MachOFixtures.CpuTypeX86_64);

        var fat32 = MachOFixtures.CreateUniversalFat32(
            (MachOFixtures.CpuTypeX86_64, 3, x64Slice),
            (MachOFixtures.CpuTypeArm64, 0, arm64Slice));
        var info32 = MachOHeaderParser.ParseBytes(fat32);

        Assert.IsTrue(info32.IsValid);
        Assert.IsTrue(info32.IsFatBinary);
        Assert.IsTrue(info32.Is64Bit);
        Assert.HasCount(2, info32.Slices);
        Assert.IsTrue(info32.SupportsArm64);
        Assert.IsTrue(info32.SupportsX86_64);
        Assert.IsTrue(info32.SupportsNativeAppleSilicon);
        Assert.IsFalse(info32.RequiresRosettaOnAppleSilicon);
        Assert.AreEqual(MachineType.ARM64, info32.GetPreferredMachineType(preferArm64: true));
        Assert.AreEqual(MachineType.AMD64, info32.GetPreferredMachineType(preferArm64: false));

        var fat64 = MachOFixtures.CreateUniversalFat64(
            (MachOFixtures.CpuTypeArm64, 0, arm64Slice),
            (MachOFixtures.CpuTypeX86_64, 3, x64Slice));
        var info64 = MachOHeaderParser.ParseBytes(fat64);

        Assert.IsTrue(info64.IsValid);
        Assert.IsTrue(info64.IsFatBinary);
        Assert.HasCount(2, info64.Slices);
        Assert.IsTrue(info64.SupportsArm64 && info64.SupportsX86_64);
    }

    [TestMethod]
    public void ParseBytes_JavaClassMagic_ShouldNotMisidentifyAsFatBinary()
    {
        var java8Class = MachOFixtures.CreateJavaClassFile(majorVersion: 52);
        var java21Class = MachOFixtures.CreateJavaClassFile(majorVersion: 65);

        Assert.IsFalse(MachOHeaderParser.ParseBytes(java8Class).IsValid);
        Assert.IsFalse(MachOHeaderParser.ParseBytes(java21Class).IsValid);

        using var ms = new MemoryStream(java21Class);
        Assert.IsFalse(MachOHeaderParser.ParseStream(ms).IsValid);
    }

    [TestMethod]
    public void ParseBytes_InvalidAndTruncatedInputs_ShouldReturnInvalid()
    {
        Assert.IsFalse(MachOHeaderParser.ParseBytes([]).IsValid);
        Assert.IsFalse(MachOHeaderParser.ParseBytes([0xCF, 0xFA, 0xED, 0xFE]).IsValid);
        Assert.IsFalse(MachOHeaderParser.ParseBytes("MZ\x90\x00\x03\x00\x00\x00"u8).IsValid);

        // nfat_arch = 0 或超过上限 32 应被拒绝
        var zeroFat = new byte[] { 0xCA, 0xFE, 0xBA, 0xBE, 0x00, 0x00, 0x00, 0x00 };
        Assert.IsFalse(MachOHeaderParser.ParseBytes(zeroFat).IsValid);

        var overLimitFat = new byte[] { 0xCA, 0xFE, 0xBA, 0xBE, 0x00, 0x00, 0x00, 33 };
        Assert.IsFalse(MachOHeaderParser.ParseBytes(overLimitFat).IsValid);
    }

    [TestMethod]
    public void Parse_ValidJdkTreeWithReleaseFile_ShouldReturnJavaInstallation()
    {
        using var fixture = new MacOsJdkTreeFixture();
        var parser = new MachOHeaderParser();

        var zulu = parser.Parse(fixture.Zulu21JavaPath);
        Assert.IsNotNull(zulu);
        Assert.AreEqual(21, zulu.MajorVersion);
        Assert.AreEqual(JavaBrandType.Zulu, zulu.Brand);
        Assert.AreEqual(MachineType.ARM64, zulu.Architecture);
        Assert.IsTrue(zulu.Is64Bit);
        Assert.IsFalse(zulu.IsJre);

        var temurin = parser.Parse(fixture.Temurin17JavaPath);
        Assert.IsNotNull(temurin);
        Assert.AreEqual(17, temurin.MajorVersion);
        Assert.AreEqual(JavaBrandType.EclipseTemurin, temurin.Brand);
        Assert.AreEqual(MachineType.ARM64, temurin.Architecture);

        var classFilePath = Path.Combine(fixture.RootDir, "Main.class");
        File.WriteAllBytes(classFilePath, MachOFixtures.CreateJavaClassFile());
        Assert.IsNull(parser.Parse(classFilePath));
    }
}
