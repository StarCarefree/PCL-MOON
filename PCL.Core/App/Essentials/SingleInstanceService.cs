using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PCL.Core.App.IoC;
using PCL.Core.IO;
using PCL.Core.Utils;

namespace PCL.Core.App.Essentials;

[LifecycleService(LifecycleState.BeforeLoading, Priority = -2134567890)]
[LifecycleScope("single-instance", "单例", false)]
public sealed partial class SingleInstanceService
{
    private static FileStream? _lockStream;
    private static readonly string _LockFilePath = Path.Combine(Paths.SharedLocalData, "instance.lock");

    internal readonly record struct LockInfo(
        string Pid,
        string? Directory,
        string? ExecutablePath,
        string? ProcessExecutablePath = null,
        string? VersionName = null);

    internal static LockInfo? ParseLockInfo(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return null;
        var lines = content.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var pid = lines[0].Trim();
        if (pid.Length == 0) return null;
        var dir = lines.Length > 1 ? lines[1].Trim() : null;
        if (string.IsNullOrEmpty(dir)) dir = null;
        var exePath = lines.Length > 2 ? lines[2].Trim() : null;
        if (string.IsNullOrEmpty(exePath)) exePath = null;
        var processExePath = lines.Length > 3 ? lines[3].Trim() : null;
        if (string.IsNullOrEmpty(processExePath)) processExePath = null;
        var versionName = lines.Length > 4 ? lines[4].Trim() : null;
        if (string.IsNullOrEmpty(versionName)) versionName = null;
        return new LockInfo(pid, dir, exePath, processExePath, versionName);
    }

    internal static bool ShouldSwitchInstance(
        LockInfo info,
        string currentDirectory,
        string currentExecutablePath,
        string? currentProcessExecutablePath = null,
        string? currentVersionName = null,
        bool forceSwitchOnSameTarget = false)
    {
        if (string.IsNullOrEmpty(info.Directory)) return forceSwitchOnSameTarget;
        if (!string.Equals(info.Directory, currentDirectory, StringComparison.OrdinalIgnoreCase))
            return true;
        if (!string.IsNullOrEmpty(info.ExecutablePath)
            && !string.Equals(info.ExecutablePath, currentExecutablePath, StringComparison.OrdinalIgnoreCase))
            return true;
        if (forceSwitchOnSameTarget)
            return true;
        if (!string.IsNullOrEmpty(info.ProcessExecutablePath)
            && !string.IsNullOrEmpty(currentProcessExecutablePath)
            && !string.Equals(info.ProcessExecutablePath, currentProcessExecutablePath, StringComparison.OrdinalIgnoreCase))
            return true;
        return !string.IsNullOrEmpty(info.VersionName)
            && !string.IsNullOrEmpty(currentVersionName)
            && !string.Equals(info.VersionName, currentVersionName, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsRpcSuccessResponse(string? responseHeader)
    {
        if (string.IsNullOrWhiteSpace(responseHeader)) return false;
        var trimmed = responseHeader.TrimStart();
        return string.Equals(trimmed, "SUCCESS", StringComparison.OrdinalIgnoreCase)
            || (trimmed.StartsWith("SUCCESS", StringComparison.OrdinalIgnoreCase) && trimmed.Length > 7 && char.IsWhiteSpace(trimmed[7]));
    }

    private static bool _TryRpc(string processId, string content, int timeoutMs = 1500)
    {
        var pipeName = $"{RpcService.PipePrefix}@{processId}";
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        pipe.Connect(timeoutMs);
        using (var sw = new StreamWriter(pipe, PipeComm.PipeEncoding, 1024, leaveOpen: true))
        {
            sw.WriteLine(content);
            sw.Write(PipeComm.PipeEndingChar);
            sw.Flush();
        }
        // 读取到终止符后退出 using 让 pipe 立即释放，服务端 reader.Read() 才能收到 EOF 断开。
        using var sr = new StreamReader(pipe, PipeComm.PipeEncoding, false, 1024, leaveOpen: true);
        using var cts = new CancellationTokenSource(timeoutMs);
        var readTask = _ReadRpcHeaderAsync(sr, cts.Token);
        var header = readTask.GetAwaiter().GetResult();
        return IsRpcSuccessResponse(header);
    }

    private static async Task<string?> _ReadRpcHeaderAsync(StreamReader reader, CancellationToken ct)
    {
        var sb = new StringBuilder(64);
        var buffer = new char[64];
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
            if (read <= 0) break;
            var hitEnd = false;
            for (var i = 0; i < read; i++)
            {
                var ch = buffer[i];
                if (ch == PipeComm.PipeEndingChar)
                {
                    hitEnd = true;
                    break;
                }
                sb.Append(ch);
            }
            if (hitEnd) break;
        }
        var text = sb.ToString();
        if (text.Length == 0) return null;
        var newline = text.IndexOfAny(['\r', '\n']);
        return newline >= 0 ? text[..newline] : text;
    }

    [LifecycleStart]
    private static void _Start()
    {
        if (_TryLockWithRetry(6, 50)) return;
        try
        {
            string raw;
            using (var stream = File.Open(_LockFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var reader = new StreamReader(stream))
                raw = reader.ReadToEnd();
            var info = ParseLockInfo(raw);
            if (info is null)
            {
                if (_TryLockWithRetry(6, 50)) return;
                Context.Error("单例锁内容无效，无法确认已有实例");
                Context.RequestExit(1);
                return;
            }
            var pid = info.Value.Pid;
            var shouldSwitch = ShouldSwitchInstance(
                info.Value,
                Basics.ExecutableDirectory,
                Basics.ExecutablePath,
                Basics.ProcessExecutablePath,
                Basics.VersionName,
                UpdateService.IsRestartedAfterUpdate);
            // 从其他目录或同目录不同版本/更新后重启打开时尝试关闭已有实例并切换
            if (shouldSwitch && _CloseOther(pid, allowWindowCloseFallback: true) && _TryLockWithRetry(10, 50))
                return;
            if (shouldSwitch)
                Context.Warn($"无法切换或关闭已有实例 {pid}（可能为不支持 exit RPC 的旧版本），改为拉起现有窗口");
            Context.Info($"发现重复实例 {pid}，尝试传递参数并拉起主窗口");
            try
            {
                _TryRpc(pid, "REQ cli\n" + JsonSerializer.Serialize(StartupService.UnhandledCommands, JsonCompat.SerializerOptions));
                _TryRpc(pid, "REQ activate");
            }
            catch (Exception ex) { Context.Warn("RPC 通信失败", ex); }
        }
        catch (Exception ex) { Context.Error("读取单例锁出错", ex); }
        Context.RequestExit(1);
    }

    private static bool _TryLockWithRetry(int attempts, int delayMs)
    {
        for (var i = 0; i < attempts; i++)
        {
            if (_TryLock()) return true;
            if (i + 1 < attempts) Thread.Sleep(delayMs);
        }
        return false;
    }

    private static bool _TryLock()
    {
        try
        {
            var stream = File.Open(_LockFilePath, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
            Context.Debug("未发现重复实例，正在向单例锁写入信息");
            using var sw = new StreamWriter(stream, Encoding.UTF8, 256, true);
            sw.Write($"{Basics.CurrentProcessId}\n{Basics.ExecutableDirectory}\n{Basics.ExecutablePath}\n{Basics.ProcessExecutablePath}\n{Basics.VersionName}");
            sw.Flush();
            _lockStream = stream;
            return true;
        }
        catch (Exception) { return false; }
    }

    private static bool _CloseOther(string pid, bool allowWindowCloseFallback = false)
    {
        if (!int.TryParse(pid, out var pidNum)) return false;
        try
        {
            using var process = Process.GetProcessById(pidNum);
            if (process.HasExited) return true;
            Context.Info($"发现其他版本或目录的实例 {pid}，正在关闭");
            var rpcAccepted = false;
            try
            {
                rpcAccepted = _TryRpc(pid, "REQ exit", 1500);
            }
            catch (Exception ex)
            {
                Context.Warn($"向实例 {pid} 发送 exit RPC 失败", ex);
            }

            if (rpcAccepted)
            {
                if (!process.WaitForExit(5000))
                {
                    Context.Warn($"等待实例 {pid} 退出超时");
                    return false;
                }
                return true;
            }

            if (!allowWindowCloseFallback)
            {
                Context.Warn($"实例 {pid} 未接受 exit RPC（可能为旧版本或繁忙），放弃等待退出");
                return false;
            }

            if (process.HasExited) return true;
            Context.Warn($"实例 {pid} 未接受 exit RPC，尝试请求关闭主窗口");
            if (!process.CloseMainWindow())
            {
                Context.Warn($"无法向实例 {pid} 发送窗口关闭消息");
                return false;
            }
            if (!process.WaitForExit(5000))
            {
                Context.Warn($"等待实例 {pid} 响应窗口关闭超时");
                return false;
            }
            return true;
        }
        catch (ArgumentException)
        {
            // 目标进程在读取锁文件后已退出，可直接重试拿锁。
            return true;
        }
        catch (Exception ex)
        {
            Context.Warn("关闭其他实例失败", ex);
            return false;
        }
    }

    [LifecycleStop]
    private static void _Stop()
    {
        if (_lockStream is null) return;
        Context.Debug("正在删除单例锁");
        _lockStream.Dispose();
        _lockStream = null;
        try { File.Delete(_LockFilePath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
