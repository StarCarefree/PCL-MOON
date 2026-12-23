using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace PCL.Core.Utils.OS;

public static unsafe partial class WindowShellHelper
{
    private const ushort VtLpwstr = 31;
    private static readonly Guid AppUserModelFmtId = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
    private static readonly Guid PropertyStoreIid = new("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");

    private static readonly PropertyKey PkeyAppUserModelRelaunchCommand = new(AppUserModelFmtId, 2);
    private static readonly PropertyKey PkeyAppUserModelRelaunchIconResource = new(AppUserModelFmtId, 3);
    private static readonly PropertyKey PkeyAppUserModelRelaunchDisplayNameResource = new(AppUserModelFmtId, 4);
    private static readonly PropertyKey PkeyAppUserModelId = new(AppUserModelFmtId, 5);

    /// <summary>
    /// 为经单 exe 外壳启动的窗口绑定外壳重启动命令，避免固定到任务栏后指向解压缓存目录。
    /// </summary>
    public static void ConfigureSingleExeRelaunch(nint hwnd, string executablePath, string processExecutablePath)
    {
        if (hwnd == 0 || string.IsNullOrWhiteSpace(executablePath) || string.IsNullOrWhiteSpace(processExecutablePath))
            return;
        if (string.Equals(executablePath, processExecutablePath, StringComparison.OrdinalIgnoreCase))
            return;

        nint store = 0;
        try
        {
            var iid = PropertyStoreIid;
            if (SHGetPropertyStoreForWindow(hwnd, &iid, &store) != 0 || store == 0)
                return;

            var appId = BuildAppUserModelId(executablePath);
            SetStringProperty(store, PkeyAppUserModelId, appId);
            SetStringProperty(store, PkeyAppUserModelRelaunchCommand, $"\"{executablePath}\"");
            SetStringProperty(store, PkeyAppUserModelRelaunchDisplayNameResource, "PCL-MOON");
            SetStringProperty(store, PkeyAppUserModelRelaunchIconResource, $"{executablePath},0");

            var vtable = *(nint**)store;
            var commit = (delegate* unmanaged[Stdcall]<nint, int>)vtable[7];
            _ = commit(store);
        }
        catch
        {
        }
        finally
        {
            if (store != 0)
            {
                var vtable = *(nint**)store;
                var release = (delegate* unmanaged[Stdcall]<nint, uint>)vtable[2];
                _ = release(store);
            }
        }
    }

    private static string BuildAppUserModelId(string executablePath)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(executablePath.ToLowerInvariant()));
        return $"PCLMoon.Launcher.{Convert.ToHexString(hash, 0, 4)}";
    }

    private static void SetStringProperty(nint store, PropertyKey key, string value)
    {
        var pv = PropVariant.FromString(value);
        try
        {
            var vtable = *(nint**)store;
            var setValue = (delegate* unmanaged[Stdcall]<nint, PropertyKey*, PropVariant*, int>)vtable[6];
            _ = setValue(store, &key, &pv);
        }
        finally
        {
            _ = PropVariantClear(&pv);
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private readonly struct PropertyKey(Guid fmtid, uint pid)
    {
        public readonly Guid FmtId = fmtid;
        public readonly uint Pid = pid;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)]
        public ushort Vt;

        [FieldOffset(8)]
        public nint Ptr;

        public static PropVariant FromString(string value) => new()
        {
            Vt = VtLpwstr,
            Ptr = Marshal.StringToCoTaskMemUni(value)
        };
    }

    [LibraryImport("shell32.dll")]
    private static partial int SHGetPropertyStoreForWindow(nint hwnd, Guid* riid, nint* ppv);

    [LibraryImport("ole32.dll")]
    private static partial int PropVariantClear(PropVariant* pvar);
}
