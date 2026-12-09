using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Interop;
using System.Windows.Media;
using PCL.Core.App;

namespace PCL.Core.UI;

public static class WpfRenderGuard
{
    public const string SoftwareRenderArgument = "--software-render";
    public const int UceErrRenderThreadFailure = unchecked((int)0x88980406);

    public static bool IsSoftwareRenderForcedByArgs => IsSoftwareRenderForced(Basics.CommandLineArguments);

    public static bool IsSoftwareRenderForced(IEnumerable<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return args.Any(arg => string.Equals(arg, SoftwareRenderArgument, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsSoftwareRenderActive => RenderOptions.ProcessRenderMode == RenderMode.SoftwareOnly;

    public static bool ApplyConfiguredRenderMode(bool disableHardwareAcceleration, IEnumerable<string>? args = null)
    {
        var forceSoftware = disableHardwareAcceleration ||
                            (args is null ? IsSoftwareRenderForcedByArgs : IsSoftwareRenderForced(args));
        if (!forceSoftware) return false;
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        return true;
    }

    public static bool IsRenderThreadFailure(Exception? exception)
    {
        if (exception is null) return false;
        var visited = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        var queue = new Queue<Exception>();
        queue.Enqueue(exception);
        visited.Add(exception);

        // 限制遍历上限，防止异常链过深或构造出循环引用
        for (var i = 0; i < 64 && queue.Count > 0; i++)
        {
            var current = queue.Dequeue();
            if (current.HResult == UceErrRenderThreadFailure ||
                current.Message.Contains("UCEERR_RENDERTHREADFAILURE", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    if (inner is not null && visited.Add(inner))
                        queue.Enqueue(inner);
                }
            }
            if (current.InnerException is { } innerEx && visited.Add(innerEx))
            {
                queue.Enqueue(innerEx);
            }
        }
        return false;
    }

    public static bool ShouldOfferSoftwareRenderRestart(Exception? exception, bool isSoftwareRenderActive) =>
        !isSoftwareRenderActive && IsRenderThreadFailure(exception);
}
