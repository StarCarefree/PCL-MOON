using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;
using PCL.Core.App;
using PCL.Core.Minecraft.Launcher;
using PCL.Core.Utils.OS;

namespace PCL;

internal static class LaunchPrefetch
{
    /// <summary>
    /// 后台预读实例客户端 jar、libraries、mods 等文件到系统缓存。任何失败只记日志并返回 null，绝不影响启动。
    /// </summary>
    internal static LaunchFilePrefetcher? Start(McInstance instance)
    {
        try
        {
            if (!Config.Launch.PrefetchFiles || instance is null) return null;
            var budget = LaunchFilePrefetcher.ComputeBudget(KernelInterop.GetAvailablePhysicalMemoryBytes());
            if (budget <= 0)
            {
                ModBase.Log("[Prefetch] 可用内存不足，跳过启动前文件预读");
                return null;
            }
            var prefetcher = new LaunchFilePrefetcher(budget, TimeSpan.FromSeconds(120), message => ModBase.Log(message), maxConcurrency: 2);
            EnqueueInstancePriorityFiles(prefetcher, instance);
            var mods = Path.Combine(instance.PathIndie, "mods");
            prefetcher.EnqueueDirectory(mods, "*.jar");
            return prefetcher;
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "[Prefetch] 启动前文件预读不可用，使用原始启动流程");
            return null;
        }
    }

    internal static void EnqueueJavaRuntime(LaunchFilePrefetcher? prefetcher, string? javaFolder)
    {
        if (prefetcher is null || string.IsNullOrWhiteSpace(javaFolder)) return;
        try
        {
            var javaHome = Directory.GetParent(javaFolder.TrimEnd('\\', '/'))?.FullName;
            if (string.IsNullOrWhiteSpace(javaHome)) return;
            prefetcher.EnqueuePriorityFiles(
            [
                Path.Combine(javaHome, "bin", "server", "jvm.dll"),
                Path.Combine(javaHome, "bin", "server", "classes.jsa"),
                Path.Combine(javaHome, "lib", "server", "classes.jsa"),
                Path.Combine(javaHome, "lib", "modules")
            ]);
        }
        catch (Exception) { }
    }

    private static void EnqueueInstancePriorityFiles(LaunchFilePrefetcher prefetcher, McInstance instance)
    {
        try
        {
            var priority = new List<string>();
            if (!string.IsNullOrWhiteSpace(instance.PathInstance) && !string.IsNullOrWhiteSpace(instance.Name))
                priority.Add(Path.Combine(instance.PathInstance, instance.Name + ".jar"));
            if (!string.IsNullOrWhiteSpace(instance.PathInstance) && !string.IsNullOrWhiteSpace(instance.Info?.VanillaName) &&
                !string.Equals(instance.Info.VanillaName, instance.Name, StringComparison.OrdinalIgnoreCase))
                priority.Add(Path.Combine(instance.PathInstance, instance.Info.VanillaName + ".jar"));

            if (instance.JsonObject?["libraries"] is JsonArray libraries)
            {
                foreach (var libNode in libraries)
                {
                    if (libNode is not JsonObject lib) continue;
                    var artifactPath = lib["downloads"]?["artifact"]?["path"]?.ToString();
                    if (!string.IsNullOrWhiteSpace(artifactPath))
                    {
                        priority.Add(Path.Combine(ModFolder.mcFolderSelected, "libraries",
                            artifactPath.Replace('/', Path.DirectorySeparatorChar)));
                        continue;
                    }
                    var name = lib["name"]?.ToString();
                    if (!string.IsNullOrWhiteSpace(name))
                        priority.Add(ModLibrary.McLibGet(name));
                }
            }

            if (priority.Count > 0)
                prefetcher.EnqueuePriorityFiles(priority);
        }
        catch (Exception) { }
    }
}
