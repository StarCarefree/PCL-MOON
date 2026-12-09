using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using PCL.Core.App.IoC;
using PCL.Core.App.Localization;
#if WINDOWS
using PCL.Core.UI;
using PCL.Core.UI.Media;
#endif
using PCL.Core.Utils;

namespace PCL.Core.App.Tools;

[LifecycleScope("dependency-check", "依赖检查")]
[LifecycleService(LifecycleState.Running)]
public sealed partial class DependencyCheckService
{
    [LifecycleStart]
    private static async Task _StartAsync()
    {
#if WINDOWS
        Context.Info(Lang.Text("Tools.Test.Dependency.Checking"));

        if (RuntimeInformation.OSArchitecture.Equals(Architecture.Arm64))
            await _CheckAndAskAsync("Microsoft.D3DMappingLayers", "OpenGL 兼容包", "9nqpsl29bfff")
                .ConfigureAwait(false);

        if (!await Task.Run(_CanDecodeWebp).ConfigureAwait(false))
            _AskToInstall("WebP 组件包", "9pg2dk419drg");
#else
        await Task.CompletedTask;
#endif
    }

#if WINDOWS

    private static bool _CanDecodeWebp()
    {
        try
        {
            // 内嵌 1×1 红色 WebP，沿用实际图片加载的转换流程，确保像素能完整解码。
            using var input = new MemoryStream(Convert.FromBase64String(
                "UklGRhwAAABXRUJQVlA4TA8AAAAvAAAAAAcQ/Y/+ByKi/wEA"));
            using var output = input.FromWebpToPng();
            return output.Length > 0;
        }
        catch (Exception ex)
        {
            Context.Warn("WebP 实际解码检查失败", ex);
            return false;
        }
    }

    private static async Task _CheckAndAskAsync(string packageId, string packageName, string storeId)
    {
        if (!await _CheckPackageAsync(packageId))
        {
            Context.Info($"检测到依赖缺失 (package-id = {packageId})");
            _AskToInstall(packageName, storeId);
        }
    }

    private static void _AskToInstall(string packageName, string storeId)
    {
        var selection = MsgBoxWrapper.Show(
            Lang.Text("Tools.Test.Dependency.MissingMessage", packageName),
            buttons: [Lang.Text("Common.Action.Confirm"), Lang.Text("Tools.Test.Dependency.Later")]);
        if (selection == 1) _OpenStoreWebPage(storeId);
    }

    // 精简系统常缺少微软商店，改为在浏览器中打开微软官网应用页面
    private static void _OpenStoreWebPage(string id)
    {
        Context.Info($"正在打开微软官网下载页面 (id = {id})");
        var psi = new ProcessStartInfo()
        {
            FileName = $"https://apps.microsoft.com/detail/{id}",
            UseShellExecute = true
        };
        using var ps = new Process() { StartInfo = psi };
        ps.Start();
    }

    private static async Task<bool> _CheckPackageAsync(string id)
    {
        var command = $"Get-AppxPackage -Name *{id}* | ConvertTo-Json";

        var psi = new ProcessStartInfo()
        {
            FileName = "powershell.exe",
            Arguments = $"-NoProfile -Command \"{command}\"",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        using var ps = new Process() { StartInfo = psi };
        ps.Start();

        JsonNode? jnode;
        try
        {
            // ConvertTo-Json 结构不一定可靠，不太能 Serialize
            jnode = await JsonNode.ParseAsync(ps.StandardOutput.BaseStream, JsonCompat.NodeOptions, JsonCompat.DocumentOptions);
        }
        catch
        {
            return false;
        }

        if (jnode is null) return false;
        if (jnode.GetValueKind().Equals(JsonValueKind.Array))
        {
            var hasPack = false;
            foreach (var node in jnode.AsArray())
            {
                if (node is not null && CheckPackSuit(node, id))
                {
                    hasPack = true;
                    break;
                }

            }

            return hasPack;
        }
        else
        {
            return CheckPackSuit(jnode, id);
        }

        // 检查当前的 JsonNode 下是否是符合的包
        static bool CheckPackSuit(JsonNode jnode, string id)
        {
            var findedPackName = JsonCompat.ToObject<string>(jnode["Name"]);
            return findedPackName is not null && findedPackName.Contains(id);
        }
    }
#endif
}
