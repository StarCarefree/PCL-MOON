using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Threading;
#if WINDOWS
using System.Windows;
#endif
using PCL.Core.Logging;
using PCL.Core.Utils;

namespace PCL.Core.App;

/// <summary>
/// 基础工具集。
/// </summary>
public static class Basics
{
    #region 基本信息

    /// <summary>
    /// 启动器元数据。
    /// </summary>
    public static MetadataModel Metadata { get; } = _LoadMetadata();

    private static MetadataModel _LoadMetadata()
    {
        try
        {
            using var stream =
                Assembly.GetEntryAssembly()?.GetManifestResourceStream("PCL.metadata.json") ??
                typeof(Basics).Assembly.GetManifestResourceStream("PCL.metadata.json");
            if (stream is not null)
            {
                var model = JsonSerializer.Deserialize<MetadataModel>(stream, JsonCompat.SerializerOptions);
                if (model is not null) return model;
            }
        }
        catch
        {
            // 测试宿主或无打包元数据的纯库调用回退默认值
        }
        return new MetadataModel(
            "PCL-MOON",
            new LauncherVersionModel("0.0.0", "dev", 0, "0.0.0"),
            []);
    }

    /// <summary>
    /// 版本名称。
    /// </summary>
    public static string VersionName => Metadata.Version.BaseName;

    /// <summary>
    /// 版本内部代号。
    /// </summary>
    public static int VersionCode => Metadata.Version.Code;

    /// <summary>
    /// 版本分支名。
    /// </summary>
    public static string VersionBranch => Metadata.Version.BranchName;

    /// <summary>
    /// 当前日期是否为愚人节。
    /// </summary>
    public static bool IsAprilFool => DateTime.Now is { Month: 4, Day: 1 };

    #endregion

    #region 程序路径信息

    /// <summary>
    /// 当前进程实例。
    /// </summary>
    public static Process CurrentProcess { get; } = Process.GetCurrentProcess();

    /// <summary>
    /// 当前进程 ID。
    /// </summary>
    public static int CurrentProcessId { get; } = CurrentProcess.Id;

    /// <summary>
    /// 实际进程可执行文件路径（经单 exe 外壳启动时为解压目录中的内层程序）。
    /// </summary>
    public static string ProcessExecutablePath { get; } = Environment.ProcessPath!;

    /// <summary>
    /// 当前进程可执行文件的绝对路径；经单 exe 外壳启动时为外壳 exe。
    /// </summary>
    public static string ExecutablePath { get; } = ResolveHostExecutable(
        Environment.GetEnvironmentVariable("PCL_MOON_HOST_EXE"),
        Environment.GetEnvironmentVariable("PCL_MOON_HOST_PAYLOAD"),
        ProcessExecutablePath) ?? ProcessExecutablePath;

    /// <summary>
    /// 当前进程可执行文件所在的目录。若有需求，请使用 <see cref="Path.Combine(string[])"/> 而不是自行拼接路径。
    /// </summary>
    public static string ExecutableDirectory { get; } = GetParentPath(ExecutablePath) ?? CurrentDirectory;

    /// <summary>
    /// 当前进程可执行文件的名称，含扩展名。
    /// </summary>
    public static string ExecutableName { get; } = Path.GetFileName(ExecutablePath);

    /// <summary>
    /// 当前进程可执行文件的名称，不含扩展名。
    /// </summary>
    public static string ExecutableNameWithoutExtension { get; } = Path.GetFileNameWithoutExtension(ExecutablePath);

    /// <summary>
    /// 校验单 exe 外壳注入的环境变量：只有 payload 与进程 exe 的父目录一致（即被外壳拉起的
    /// 内层程序及其自我重启）才采用外壳路径；继承了环境变量的其他进程一律忽略。
    /// </summary>
    internal static string? ResolveHostExecutable(string? host, string? payload, string processPath)
    {
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(payload) || !File.Exists(host))
            return null;
        var processParent = Path.GetDirectoryName(processPath);
        if (string.IsNullOrEmpty(processParent)) return null;
        var payloadDir = Path.GetFullPath(payload)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var processDir = Path.GetFullPath(processParent)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(payloadDir, processDir, StringComparison.OrdinalIgnoreCase)
            ? Path.GetFullPath(host)
            : null;
    }

    /// <summary>
    /// 当前进程包括第一个参数（文件名）的完整命令行参数。
    /// </summary>
    public static string[] FullCommandLineArguments { get; } = Environment.GetCommandLineArgs();

    /// <summary>
    /// 当前进程不包括第一个参数（文件名）的命令行参数。
    /// </summary>
    public static string[] CommandLineArguments { get; } = FullCommandLineArguments[1..];

    /// <summary>
    /// 实时获取的当前目录。若要在可执行文件目录中存放文件等内容，请使用更准确的 <see cref="ExecutableDirectory"/> 而不是这个目录。
    /// </summary>
    public static string CurrentDirectory => Environment.CurrentDirectory;

    #endregion

    #region 线程操作

    /// <summary>
    /// 在新的工作线程运行指定委托。
    /// </summary>
    /// <param name="action">要运行的委托</param>
    /// <param name="name">线程名，默认为 <c>WorkerThread@[ThreadId]</c></param>
    /// <param name="priority">线程优先级</param>
    /// <returns>新创建的线程实例</returns>
    public static Thread RunInNewThread(Action action, string? name = null, ThreadPriority priority = ThreadPriority.Normal)
    {
        var threadName = new AtomicVariable<string>(name);
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (ThreadInterruptedException) { LogWrapper.Trace("Thread", $"{threadName.Value}: 已中止"); }
            catch (Exception ex) { LogWrapper.Error(ex, "Thread", $"{threadName.Value}: 抛出异常"); }
        })
        { Priority = priority };
        threadName.Value ??= $"Worker#{thread.ManagedThreadId}";
        thread.Name = threadName.Value;
        thread.Start();
        return thread;
    }

    #endregion

    #region 路径操作

    /// <summary>
    /// 获取某个路径的父路径/目录。
    /// </summary>
    /// <param name="path">路径文本</param>
    /// <returns>父路径文本，可能为 <c>null</c></returns>
    public static string? GetParentPath(string path) => Path.GetDirectoryName(path) ?? Path.GetPathRoot(path);

    /// <summary>
    /// 获取某个路径的父路径/目录。
    /// </summary>
    /// <param name="path">路径文本</param>
    /// <returns>父路径文本，或空白</returns>
    public static string GetParentPathOrEmpty(string path) => GetParentPath(path) ?? string.Empty;

    /// <summary>
    /// 获取某个路径的父路径/目录。
    /// </summary>
    /// <param name="path">路径文本</param>
    /// <returns>父路径文本，或默认 (<see cref="CurrentDirectory"/>)</returns>
    public static string GetParentPathOrDefault(string path) => GetParentPath(path) ?? CurrentDirectory;

    /// <summary>
    /// 以默认方式打开一个路径 (文件或目录)
    /// </summary>
    /// <param name="path">路径文本</param>
    /// <param name="workingDirectory">执行工作目录</param>
    public static void OpenPath(string path, string? workingDirectory = null)
    {
        var psi = new ProcessStartInfo(path)
        {
            WorkingDirectory = workingDirectory ?? CurrentDirectory,
            UseShellExecute = true,
            CreateNoWindow = true
        };
        try
        {
            Process.Start(psi);
        }
        catch (Win32Exception ex) when (OperatingSystem.IsWindows() && ex.NativeErrorCode == 1155 && File.Exists(path))
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "notepad.exe",
                Arguments = $"\"{path}\"",
                UseShellExecute = false
            });
        }
    }
    #endregion

    #region 应用程序操作

    /// <summary>
    /// 获取程序打包资源的输入流。该资源必须声明为 <c>Resource</c> 类型，否则将会报错，<c>Images</c>
    /// 和 <c>Resources</c> 目录已默认声明该类型。
    /// </summary>
    /// <param name="path">资源路径，例如 "Resources/java-wrapper.jar"</param>
    /// <returns>资源输入流，若资源不存在则为 <c>null</c></returns>
    public static Stream? GetResourceStream(string path)
    {
#if WINDOWS
        var resourceInfo = Application.GetResourceStream(new Uri($"pack://application:,,,/{path}", UriKind.Absolute));
        return resourceInfo?.Stream;
#else
        if (string.IsNullOrWhiteSpace(path)) return null;
        var dotPath = path.TrimStart('/').Replace('/', '.').Replace('\\', '.');
        var candidates = new[] { path, dotPath, $"PCL.{dotPath}", $"PCL.Core.{dotPath}" };
        foreach (var asm in new[] { Assembly.GetEntryAssembly(), typeof(Basics).Assembly })
        {
            if (asm is null) continue;
            foreach (var name in candidates)
            {
                var stream = asm.GetManifestResourceStream(name);
                if (stream is not null) return stream;
            }
        }
        return null;
#endif
    }

    private const string AssemblyImagePath = "pack://application:,,,/Plain Craft Launcher 2;component/Images/";
    public static string GetAppImagePath(string imageName) => AssemblyImagePath + imageName;

    #endregion
}
