using System;
using System.Buffers.Binary;

namespace PCL.Core.CrossPlatform.Test.Fixtures;

internal static class MachOFixtures
{
    public const uint Magic32 = 0xFEEDFACE;
    public const uint Cigam32 = 0xCEFAEDFE;
    public const uint Magic64 = 0xFEEDFACF;
    public const uint Cigam64 = 0xCFFAEDFE;
    public const uint FatMagic = 0xCAFEBABE;
    public const uint FatCigam = 0xBEBAFECA;
    public const uint FatMagic64 = 0xCAFEBABF;
    public const uint FatCigam64 = 0xBFBAFECA;

    public const uint CpuTypeX86 = 0x00000007;
    public const uint CpuTypeX86_64 = 0x01000007;
    public const uint CpuTypeArm64 = 0x0100000C;

    public static byte[] CreateMachO64LittleEndian(uint cpuType, uint cpuSubType = 0, uint fileType = 2)
    {
        var buffer = new byte[32];
        // 小端序 Mach-O 64 位在文件中的魔数为 CF FA ED FE，按大端读取对应 0xCFFAEDFE
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(0, 4), Magic64);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(4, 4), cpuType);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(8, 4), cpuSubType);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(12, 4), fileType);
        return buffer;
    }

    public static byte[] CreateMachO32LittleEndian(uint cpuType, uint cpuSubType = 3, uint fileType = 2)
    {
        var buffer = new byte[28];
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(0, 4), Magic32);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(4, 4), cpuType);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(8, 4), cpuSubType);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(12, 4), fileType);
        return buffer;
    }

    public static byte[] CreateMachO64BigEndian(uint cpuType, uint cpuSubType = 0, uint fileType = 2)
    {
        var buffer = new byte[32];
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(0, 4), Magic64);
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(4, 4), cpuType);
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(8, 4), cpuSubType);
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(12, 4), fileType);
        return buffer;
    }

    public static byte[] CreateUniversalFat32(params (uint CpuType, uint CpuSubType, byte[] Slice)[] slices)
    {
        var headerSize = 8 + slices.Length * 20;
        var totalSize = headerSize;
        foreach (var (_, _, slice) in slices) totalSize += slice.Length;

        var buffer = new byte[totalSize];
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(0, 4), FatMagic);
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(4, 4), (uint)slices.Length);

        var offset = headerSize;
        for (var i = 0; i < slices.Length; i++)
        {
            var entryOffset = 8 + i * 20;
            var (cpuType, cpuSubType, slice) = slices[i];
            BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(entryOffset, 4), cpuType);
            BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(entryOffset + 4, 4), cpuSubType);
            BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(entryOffset + 8, 4), (uint)offset);
            BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(entryOffset + 12, 4), (uint)slice.Length);
            BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(entryOffset + 16, 4), 14);
            slice.CopyTo(buffer.AsSpan(offset));
            offset += slice.Length;
        }

        return buffer;
    }

    public static byte[] CreateUniversalFat64(params (uint CpuType, uint CpuSubType, byte[] Slice)[] slices)
    {
        var headerSize = 8 + slices.Length * 32;
        var totalSize = headerSize;
        foreach (var (_, _, slice) in slices) totalSize += slice.Length;

        var buffer = new byte[totalSize];
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(0, 4), FatMagic64);
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(4, 4), (uint)slices.Length);

        var offset = headerSize;
        for (var i = 0; i < slices.Length; i++)
        {
            var entryOffset = 8 + i * 32;
            var (cpuType, cpuSubType, slice) = slices[i];
            BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(entryOffset, 4), cpuType);
            BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(entryOffset + 4, 4), cpuSubType);
            BinaryPrimitives.WriteUInt64BigEndian(buffer.AsSpan(entryOffset + 8, 8), (ulong)offset);
            BinaryPrimitives.WriteUInt64BigEndian(buffer.AsSpan(entryOffset + 16, 8), (ulong)slice.Length);
            BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(entryOffset + 24, 4), 14);
            slice.CopyTo(buffer.AsSpan(offset));
            offset += slice.Length;
        }

        return buffer;
    }

    public static byte[] CreateJavaClassFile(ushort majorVersion = 65, ushort minorVersion = 0)
    {
        // Java .class 与 32 位 Fat Binary 共享 0xCAFEBABE 魔数，第 4..8 字节为 minor/major 版本（通常 >= 45）
        var buffer = new byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(0, 4), FatMagic);
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(4, 2), minorVersion);
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(6, 2), majorVersion);
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(8, 2), 1);
        return buffer;
    }
}
