using System;
using System.Runtime.InteropServices;

namespace PCL.Core.Minecraft.CrossPlatform;

public enum McOsType
{
    Windows,
    Osx,
    Linux
}

public enum McArchType
{
    X64,
    Arm64,
    X86
}

public sealed record McPlatformTarget(McOsType Os, McArchType Arch, string OsVersion = "")
{
    public string OsName => Os switch
    {
        McOsType.Windows => "windows",
        McOsType.Osx => "osx",
        McOsType.Linux => "linux",
        _ => "unknown"
    };

    public string ArchName => Arch switch
    {
        McArchType.X64 => "x64",
        McArchType.Arm64 => "arm64",
        McArchType.X86 => "x86",
        _ => "x64"
    };

    public string MojangArchName => Arch switch
    {
        McArchType.X86 => "x86",
        McArchType.Arm64 => "arm64",
        _ => "x86_64"
    };

    public string Bitness => Arch == McArchType.X86 ? "32" : "64";
    public char ClasspathSeparator => Os == McOsType.Windows ? ';' : ':';
    public char PathSeparatorChar => Os == McOsType.Windows ? '\\' : '/';
    public bool IsWindows => Os == McOsType.Windows;
    public bool IsMacOs => Os == McOsType.Osx;
    public bool IsLinux => Os == McOsType.Linux;
    public bool IsAppleSilicon => Os == McOsType.Osx && Arch == McArchType.Arm64;

    public McPlatformTarget AsRosettaX64() => this with { Arch = McArchType.X64 };

    public static McPlatformTarget Current()
    {
        var os = OperatingSystem.IsMacOS()
            ? McOsType.Osx
            : OperatingSystem.IsLinux()
                ? McOsType.Linux
                : McOsType.Windows;

        var arch = RuntimeInformation.OSArchitecture switch
        {
            Architecture.Arm64 => McArchType.Arm64,
            Architecture.X86 => McArchType.X86,
            _ => McArchType.X64
        };

        return new McPlatformTarget(os, arch, Environment.OSVersion.Version.ToString());
    }

    public static McPlatformTarget WindowsX64(string osVersion = "10.0") =>
        new(McOsType.Windows, McArchType.X64, osVersion);

    public static McPlatformTarget WindowsArm64(string osVersion = "10.0") =>
        new(McOsType.Windows, McArchType.Arm64, osVersion);

    public static McPlatformTarget MacOsArm64(string osVersion = "14.0") =>
        new(McOsType.Osx, McArchType.Arm64, osVersion);

    public static McPlatformTarget MacOsX64(string osVersion = "14.0") =>
        new(McOsType.Osx, McArchType.X64, osVersion);

    public static McPlatformTarget LinuxX64(string osVersion = "6.0") =>
        new(McOsType.Linux, McArchType.X64, osVersion);

    public static McPlatformTarget LinuxArm64(string osVersion = "6.0") =>
        new(McOsType.Linux, McArchType.Arm64, osVersion);

    public static McOsType ParseOs(string osName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(osName);
        return osName.Trim().ToLowerInvariant() switch
        {
            "windows" or "win" or "win32" or "win64" => McOsType.Windows,
            "osx" or "macos" or "darwin" or "mac" => McOsType.Osx,
            "linux" => McOsType.Linux,
            _ => throw new ArgumentException($"Unsupported OS name: {osName}", nameof(osName))
        };
    }

    public static McArchType ParseArch(string archName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archName);
        return archName.Trim().ToLowerInvariant() switch
        {
            "x64" or "x86_64" or "amd64" => McArchType.X64,
            "arm64" or "aarch64" => McArchType.Arm64,
            "x86" or "i386" or "i686" or "32" => McArchType.X86,
            _ => throw new ArgumentException($"Unsupported architecture name: {archName}", nameof(archName))
        };
    }
}
