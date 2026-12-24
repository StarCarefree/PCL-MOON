using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using PCL.Core.Minecraft.Launcher;

namespace PCL;

internal static class StartupAgentLaunch
{
    private static readonly object ExtractLock = new();
    private static (string Path, long Length)? _cachedAgent;

    internal static void Prepare(ProcessStartInfo process, int javaMajor, bool is64Bit,
        bool hasForgeLike, bool hasFabricLike = false)
    {
        var decision = StartupAccelerationPolicy.Evaluate(
            javaMajor, is64Bit, process.Arguments, hasForgeLike, hasFabricLike);
        if (!decision.ShouldInject) return;
        try
        {
            var path = EnsureExtracted();
            var prefix = "-javaagent:\"" + path + "\" ";
            if (!string.IsNullOrEmpty(decision.ExtraJvmArguments))
                prefix += decision.ExtraJvmArguments + " ";
            process.Arguments = prefix + process.Arguments;
            ModBase.Log(string.IsNullOrEmpty(decision.ExtraJvmArguments)
                ? "[Startup] 已启用实验性启动索引/Forge 类读取优化及 Windows MMCSS Games 渲染线程调度；不缓存转换结果，保留 Mod 转换与校验，实际收益以实例测试为准"
                : $"[Startup] 已启用启动加速 Agent（附加分流参数：{decision.ExtraJvmArguments}）");
        }
        catch (Exception error)
        {
            // Optional extraction failures must not turn a working instance into a failed launch.
            ModBase.Log("[Startup] 实验 Agent 不可用，使用原始启动流程：" + error.GetType().Name);
        }
    }

    private static string EnsureExtracted()
    {
        lock (ExtractLock)
        {
            if (_cachedAgent is { } cached)
            {
                try
                {
                    var info = new FileInfo(cached.Path);
                    if (info.Exists && info.Length == cached.Length)
                        return cached.Path;
                }
                catch (Exception) { }
            }

            using var resource = ModBase.GetResourceStream("Resources/pcl-moon-startup-agent.jar");
            using var buffer = new MemoryStream();
            resource.CopyTo(buffer);
            var bytes = buffer.ToArray();
            var digest = SHA256.HashData(bytes);
            var hash = Convert.ToHexStringLower(digest);
            var directory = Path.Combine(ModBase.pathPure, "startup-agent");
            var path = Path.Combine(directory, "pcl-moon-startup-agent-" + hash + ".jar");
            Directory.CreateDirectory(directory);
            if (!File.Exists(path) || !SHA256.HashData(File.ReadAllBytes(path)).AsSpan().SequenceEqual(digest))
            {
                var pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllBytes(pending, bytes);
                    File.Move(pending, path, overwrite: true);
                }
                finally { if (File.Exists(pending)) File.Delete(pending); }
            }
            _cachedAgent = (path, bytes.LongLength);
            return path;
        }
    }
}
