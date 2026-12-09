using PCL.Core.Utils;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace PCL.Core.Minecraft.Java.Parser;

public enum MachOCpuType : uint
{
    Unknown = 0,
    X86 = 0x00000007,
    X86_64 = 0x01000007,
    Arm = 0x0000000C,
    Arm64 = 0x0100000C,
    Arm64_32 = 0x0200000C,
    PowerPc = 0x00000012,
    PowerPc64 = 0x01000012
}

public sealed record MachOArchSlice(
    MachOCpuType CpuType,
    uint CpuSubType,
    ulong Offset,
    ulong Size,
    uint Align,
    bool Is64Bit);

public sealed record MachOHeaderInfo(
    bool IsValid,
    uint Magic,
    bool IsFatBinary,
    bool Is64Bit,
    IReadOnlyList<MachOArchSlice> Slices,
    string? ErrorMessage = null)
{
    public bool SupportsArm64 => Slices.Any(static s => s.CpuType == MachOCpuType.Arm64);
    public bool SupportsX86_64 => Slices.Any(static s => s.CpuType == MachOCpuType.X86_64);
    public bool SupportsX86 => Slices.Any(static s => s.CpuType == MachOCpuType.X86);
    public bool SupportsNativeAppleSilicon => SupportsArm64;
    public bool RequiresRosettaOnAppleSilicon => !SupportsArm64 && SupportsX86_64;
    public MachOCpuType PrimaryCpuType => Slices.Count > 0 ? Slices[0].CpuType : MachOCpuType.Unknown;

    public MachineType GetPreferredMachineType(bool preferArm64 = true)
    {
        if (preferArm64 && SupportsArm64) return MachineType.ARM64;
        if (SupportsX86_64) return MachineType.AMD64;
        if (SupportsArm64) return MachineType.ARM64;
        if (SupportsX86) return MachineType.I386;
        return MachineType.Unknown;
    }
}

public sealed class MachOHeaderParser : IJavaParser
{
    public const uint Magic32 = 0xFEEDFACE;
    public const uint Cigam32 = 0xCEFAEDFE;
    public const uint Magic64 = 0xFEEDFACF;
    public const uint Cigam64 = 0xCFFAEDFE;
    public const uint FatMagic = 0xCAFEBABE;
    public const uint FatCigam = 0xBEBAFECA;
    public const uint FatMagic64 = 0xCAFEBABF;
    public const uint FatCigam64 = 0xBFBAFECA;

    // Java .class 魔数同为 0xCAFEBABE，偏移 4 字节处为 minor(2B)+major(2B)（JDK 1.1+ major >= 45），借此限制 nfat_arch 上限防误判。
    private const uint MaxFatArchCount = 32;

    public static MachOHeaderInfo ParseFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return Invalid("File does not exist.");

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return ParseStream(fs);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Invalid($"Failed to read file: {ex.Message}");
        }
    }

    public static MachOHeaderInfo ParseStream(Stream stream)
    {
        ArgumentNullException.ThrowIfNull(stream);

        Span<byte> header = stackalloc byte[32];
        var read = ReadExactAtLeast(stream, header[..8]);
        if (read < 8)
            return Invalid("File is too small to be a Mach-O binary.");

        var beMagic = BinaryPrimitives.ReadUInt32BigEndian(header[..4]);
        var leMagic = BinaryPrimitives.ReadUInt32LittleEndian(header[..4]);
        if (beMagic is FatMagic or FatMagic64 || leMagic is FatMagic or FatMagic64)
        {
            var bigEndian = beMagic is FatMagic or FatMagic64;
            var isFat64 = (bigEndian ? beMagic : leMagic) == FatMagic64;
            var nfatArch = bigEndian
                ? BinaryPrimitives.ReadUInt32BigEndian(header.Slice(4, 4))
                : BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(4, 4));
            if (nfatArch == 0 || nfatArch > MaxFatArchCount)
                return Invalid("Invalid Mach-O fat binary architecture count.");

            var entrySize = isFat64 ? 32 : 20;
            var tableBytes = checked((int)nfatArch * entrySize);
            var buffer = new byte[8 + tableBytes];
            header[..8].CopyTo(buffer);
            var tableRead = ReadExactAtLeast(stream, buffer.AsSpan(8, tableBytes));
            if (tableRead < tableBytes)
                return Invalid("Truncated Mach-O fat binary architecture table.");

            return ParseBytes(buffer);
        }

        var remaining = ReadExactAtLeast(stream, header[8..]);
        return ParseBytes(header[..(8 + remaining)]);
    }

    public static MachOHeaderInfo ParseBytes(ReadOnlySpan<byte> data)
    {
        if (data.Length < 8)
            return Invalid("Buffer is too small to contain a Mach-O header.");

        var beMagic = BinaryPrimitives.ReadUInt32BigEndian(data[..4]);
        var leMagic = BinaryPrimitives.ReadUInt32LittleEndian(data[..4]);

        if (beMagic is FatMagic or FatMagic64)
            return ParseFatBinary(data, beMagic, isFat64: beMagic == FatMagic64, bigEndian: true);

        if (leMagic is FatMagic or FatMagic64)
            return ParseFatBinary(data, leMagic, isFat64: leMagic == FatMagic64, bigEndian: false);

        if (beMagic is Magic32 or Magic64)
            return ParseSingleArch(data, beMagic, is64Bit: beMagic == Magic64, littleEndian: false);

        if (leMagic is Magic32 or Magic64)
            return ParseSingleArch(data, leMagic, is64Bit: leMagic == Magic64, littleEndian: true);

        return Invalid($"Unrecognized Mach-O magic: 0x{beMagic:X8}.");
    }

    public JavaInstallation? Parse(string javaPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(javaPath) || !File.Exists(javaPath))
                return null;

            var header = ParseFile(javaPath);
            if (!header.IsValid)
                return null;

            var javaFolder = Path.GetDirectoryName(javaPath);
            if (string.IsNullOrEmpty(javaFolder))
                return null;

            var isJre = !File.Exists(Path.Combine(javaFolder, "javac"));
            var homeDir = Directory.GetParent(javaFolder)?.FullName;
            var (version, brand) = ReadReleaseMetadata(homeDir);
            var machine = header.GetPreferredMachineType(preferArm64: OperatingSystem.IsMacOS() || header.SupportsArm64);
            var is64Bit = header.Is64Bit || machine is MachineType.ARM64 or MachineType.AMD64;

            return new JavaInstallation(javaFolder, version, brand, machine, is64Bit, isJre);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static MachOHeaderInfo ParseSingleArch(ReadOnlySpan<byte> data, uint magic, bool is64Bit, bool littleEndian)
    {
        if (data.Length < 12)
            return Invalid("Truncated Mach-O header.");

        var cpuType = (MachOCpuType)ReadUInt32(data.Slice(4, 4), littleEndian);
        var cpuSubType = ReadUInt32(data.Slice(8, 4), littleEndian);
        if (cpuType == MachOCpuType.Unknown)
            return Invalid("Invalid Mach-O CPU type.");

        var slice = new MachOArchSlice(cpuType, cpuSubType, 0, (ulong)data.Length, 0, is64Bit);
        return new MachOHeaderInfo(true, magic, false, is64Bit, [slice]);
    }

    private static MachOHeaderInfo ParseFatBinary(ReadOnlySpan<byte> data, uint magic, bool isFat64, bool bigEndian)
    {
        var nfatArch = ReadUInt32(data.Slice(4, 4), !bigEndian);
        if (nfatArch == 0 || nfatArch > MaxFatArchCount)
            return Invalid("Invalid Mach-O fat binary architecture count.");

        var entrySize = isFat64 ? 32 : 20;
        var requiredLength = 8L + (long)nfatArch * entrySize;
        if (data.Length < requiredLength)
            return Invalid("Truncated Mach-O fat binary architecture table.");

        var slices = new List<MachOArchSlice>((int)nfatArch);
        var has64BitSlice = isFat64;
        var offset = 8;

        for (var i = 0; i < nfatArch; i++)
        {
            var entry = data.Slice(offset, entrySize);
            var rawCpu = ReadUInt32(entry[..4], !bigEndian);
            var cpuType = (MachOCpuType)rawCpu;
            if ((rawCpu & 0x00FFFFFF) == 0)
                return Invalid("Invalid CPU type inside Mach-O fat binary entry.");

            var cpuSubType = ReadUInt32(entry.Slice(4, 4), !bigEndian);
            ulong sliceOffset;
            ulong sliceSize;
            uint align;

            if (isFat64)
            {
                sliceOffset = ReadUInt64(entry.Slice(8, 8), !bigEndian);
                sliceSize = ReadUInt64(entry.Slice(16, 8), !bigEndian);
                align = ReadUInt32(entry.Slice(24, 4), !bigEndian);
            }
            else
            {
                sliceOffset = ReadUInt32(entry.Slice(8, 4), !bigEndian);
                sliceSize = ReadUInt32(entry.Slice(12, 4), !bigEndian);
                align = ReadUInt32(entry.Slice(16, 4), !bigEndian);
            }

            var sliceIs64 = (rawCpu & 0x01000000) != 0;
            has64BitSlice |= sliceIs64;
            slices.Add(new MachOArchSlice(cpuType, cpuSubType, sliceOffset, sliceSize, align, sliceIs64));
            offset += entrySize;
        }

        return new MachOHeaderInfo(true, magic, true, has64BitSlice, slices);
    }

    private static (Version Version, JavaBrandType Brand) ReadReleaseMetadata(string? homeDir)
    {
        var version = new Version(0, 0);
        var brand = JavaBrandType.Unknown;
        if (string.IsNullOrEmpty(homeDir))
            return (version, brand);

        var releaseFile = Path.Combine(homeDir, "release");
        if (!File.Exists(releaseFile))
            return (version, brand);

        foreach (var line in File.ReadLines(releaseFile))
        {
            if (line.StartsWith("JAVA_VERSION=", StringComparison.Ordinal))
            {
                var raw = line["JAVA_VERSION=".Length..].Trim().Trim('"');
                var cleaned = raw.Split(['_', '-', '+'], 2)[0];
                if (Version.TryParse(cleaned, out var parsed))
                    version = parsed;
            }
            else if (line.StartsWith("IMPLEMENTOR=", StringComparison.Ordinal))
            {
                var impl = line["IMPLEMENTOR=".Length..].Trim().Trim('"');
                brand = MapBrand(impl);
            }
        }

        return (version, brand);
    }

    private static JavaBrandType MapBrand(string implementor)
    {
        if (implementor.Contains("Eclipse", StringComparison.OrdinalIgnoreCase) ||
            implementor.Contains("Temurin", StringComparison.OrdinalIgnoreCase)) return JavaBrandType.EclipseTemurin;
        if (implementor.Contains("Azul", StringComparison.OrdinalIgnoreCase)) return JavaBrandType.Zulu;
        if (implementor.Contains("Amazon", StringComparison.OrdinalIgnoreCase)) return JavaBrandType.Corretto;
        if (implementor.Contains("Microsoft", StringComparison.OrdinalIgnoreCase)) return JavaBrandType.Microsoft;
        if (implementor.Contains("BellSoft", StringComparison.OrdinalIgnoreCase)) return JavaBrandType.Liberica;
        if (implementor.Contains("IBM", StringComparison.OrdinalIgnoreCase)) return JavaBrandType.IBMSemeru;
        if (implementor.Contains("Oracle", StringComparison.OrdinalIgnoreCase)) return JavaBrandType.Oracle;
        if (implementor.Contains("JetBrains", StringComparison.OrdinalIgnoreCase)) return JavaBrandType.JetBrains;
        if (implementor.Contains("Alibaba", StringComparison.OrdinalIgnoreCase)) return JavaBrandType.Dragonwell;
        if (implementor.Contains("Tencent", StringComparison.OrdinalIgnoreCase)) return JavaBrandType.TencentKona;
        if (implementor.Contains("Graal", StringComparison.OrdinalIgnoreCase)) return JavaBrandType.GraalVmCommunity;
        if (implementor.Contains("OpenJDK", StringComparison.OrdinalIgnoreCase)) return JavaBrandType.OpenJDK;
        return JavaBrandType.Unknown;
    }

    private static uint ReadUInt32(ReadOnlySpan<byte> bytes, bool littleEndian) =>
        littleEndian
            ? BinaryPrimitives.ReadUInt32LittleEndian(bytes)
            : BinaryPrimitives.ReadUInt32BigEndian(bytes);

    private static ulong ReadUInt64(ReadOnlySpan<byte> bytes, bool littleEndian) =>
        littleEndian
            ? BinaryPrimitives.ReadUInt64LittleEndian(bytes)
            : BinaryPrimitives.ReadUInt64BigEndian(bytes);

    private static int ReadExactAtLeast(Stream stream, Span<byte> buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var n = stream.Read(buffer[total..]);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    private static MachOHeaderInfo Invalid(string message) =>
        new(false, 0, false, false, [], message);
}
