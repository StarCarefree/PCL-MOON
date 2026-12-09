using System;
using System.IO;

namespace PCL.Core.CrossPlatform.Test.Fixtures;

internal sealed class MacOsJdkTreeFixture : IDisposable
{
    public string RootDir { get; }
    public string SystemJvmDir { get; }
    public string UserJvmDir { get; }
    public string HomebrewOptDir { get; }
    public string IntelHomebrewOptDir { get; }
    public string SdkmanDir { get; }
    public string AsdfDir { get; }
    public string MiseDir { get; }
    public string PathDir { get; }

    public string Zulu21JavaPath { get; }
    public string Temurin17JavaPath { get; }
    public string HomebrewOpenJdk21JavaPath { get; }
    public string IntelHomebrewOpenJdk17JavaPath { get; }
    public string SdkmanJavaPath { get; }
    public string AsdfJavaPath { get; }
    public string MiseJavaPath { get; }
    public string PathJavaPath { get; }

    public MacOsJdkTreeFixture()
    {
        RootDir = Path.Combine(Path.GetTempPath(), "pcl-mac-jdk-fixture-" + Guid.NewGuid().ToString("N"));
        SystemJvmDir = Path.Combine(RootDir, "Library", "Java", "JavaVirtualMachines");
        UserJvmDir = Path.Combine(RootDir, "Users", "tester", "Library", "Java", "JavaVirtualMachines");
        HomebrewOptDir = Path.Combine(RootDir, "opt", "homebrew", "opt");
        IntelHomebrewOptDir = Path.Combine(RootDir, "usr", "local", "opt");
        SdkmanDir = Path.Combine(RootDir, "Users", "tester", ".sdkman", "candidates", "java");
        AsdfDir = Path.Combine(RootDir, "Users", "tester", ".asdf", "installs", "java");
        MiseDir = Path.Combine(RootDir, "Users", "tester", ".local", "share", "mise", "installs", "java");
        PathDir = Path.Combine(RootDir, "usr", "custom", "bin");

        Zulu21JavaPath = CreateBundleJdk(
            Path.Combine(SystemJvmDir, "zulu-21.jdk", "Contents", "Home"),
            MachOFixtures.CreateMachO64LittleEndian(MachOFixtures.CpuTypeArm64),
            "21.0.5",
            "Azul Systems, Inc.");

        Temurin17JavaPath = CreateBundleJdk(
            Path.Combine(UserJvmDir, "temurin-17.jdk", "Contents", "Home"),
            MachOFixtures.CreateUniversalFat32(
                (MachOFixtures.CpuTypeArm64, 0, MachOFixtures.CreateMachO64LittleEndian(MachOFixtures.CpuTypeArm64)),
                (MachOFixtures.CpuTypeX86_64, 3, MachOFixtures.CreateMachO64LittleEndian(MachOFixtures.CpuTypeX86_64))),
            "17.0.13",
            "Eclipse Adoptium");

        HomebrewOpenJdk21JavaPath = CreateBundleJdk(
            Path.Combine(HomebrewOptDir, "openjdk@21", "libexec", "openjdk.jdk", "Contents", "Home"),
            MachOFixtures.CreateMachO64LittleEndian(MachOFixtures.CpuTypeArm64),
            "21.0.5",
            "Homebrew");

        IntelHomebrewOpenJdk17JavaPath = CreateBundleJdk(
            Path.Combine(IntelHomebrewOptDir, "openjdk@17", "libexec", "openjdk.jdk", "Contents", "Home"),
            MachOFixtures.CreateMachO64LittleEndian(MachOFixtures.CpuTypeX86_64),
            "17.0.13",
            "Homebrew");

        SdkmanJavaPath = CreateBundleJdk(
            Path.Combine(SdkmanDir, "21.0.5-tem"),
            MachOFixtures.CreateMachO64LittleEndian(MachOFixtures.CpuTypeArm64),
            "21.0.5",
            "Eclipse Adoptium");

        AsdfJavaPath = CreateBundleJdk(
            Path.Combine(AsdfDir, "temurin-21.0.5"),
            MachOFixtures.CreateMachO64LittleEndian(MachOFixtures.CpuTypeArm64),
            "21.0.5",
            "Eclipse Adoptium");

        MiseJavaPath = CreateBundleJdk(
            Path.Combine(MiseDir, "21"),
            MachOFixtures.CreateMachO64LittleEndian(MachOFixtures.CpuTypeArm64),
            "21.0.5",
            "Oracle Corporation");

        PathJavaPath = CreateBundleJdk(
            Path.GetDirectoryName(PathDir)!,
            MachOFixtures.CreateMachO64LittleEndian(MachOFixtures.CpuTypeX86_64),
            "1.8.0_432",
            "Azul Systems, Inc.");
    }

    private static string CreateBundleJdk(string homeDir, byte[] javaBinaryBytes, string javaVersion, string vendor)
    {
        var binDir = Path.Combine(homeDir, "bin");
        var libDir = Path.Combine(homeDir, "lib");
        Directory.CreateDirectory(binDir);
        Directory.CreateDirectory(libDir);

        var javaPath = Path.Combine(binDir, "java");
        var javacPath = Path.Combine(binDir, "javac");
        File.WriteAllBytes(javaPath, javaBinaryBytes);
        File.WriteAllBytes(javacPath, javaBinaryBytes);
        File.WriteAllText(Path.Combine(homeDir, "release"),
            $"JAVA_VERSION=\"{javaVersion}\"\nIMPLEMENTOR=\"{vendor}\"\n");
        return javaPath;
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(RootDir))
                Directory.Delete(RootDir, recursive: true);
        }
        catch
        {
        }
    }
}
