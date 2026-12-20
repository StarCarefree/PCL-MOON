using System.Windows;
using PCL.Core.UI;

namespace PCL;

public static class HintService
{
    private struct HintMessage
    {
        public string Text;
        public HintType Type;
        public bool Log;
    }

    private static ModBase.SafeList<HintMessage> HintWaiting
    {
        get => field ??= new ModBase.SafeList<HintMessage>();
        set;
    }

    public static void Hint(string? text, HintType type = HintType.Info, bool log = true)
    {
        var normalized = (text ?? "").Replace("\r\n", " ").Replace("\r", " ").Replace("\n", " ");
        if (HintWaiting.Any(h => h.Text == normalized && h.Type == type)) return;
        HintWaiting.Add(new HintMessage { Text = normalized, Type = type, Log = log });
    }

    public static void HintWrapper_OnShow(string message, HintTheme messageTheme)
    {
        var hintType = messageTheme switch
        {
            HintTheme.Success => HintType.Success,
            HintTheme.Error => HintType.Error,
            HintTheme.Warning => HintType.Warning,
            _ => HintType.Info
        };
        Hint(message, hintType);
    }

    internal static void Tick()
    {
        try
        {
            if (ModMain.frmMain is not { } frmMain)
                return;

            var hasWaiting = !HintWaiting.IsEmpty;
            if (!hasWaiting && frmMain.PanHint.Children.Count == 0)
                return;

            if (frmMain.PanHint.HorizontalAlignment != HorizontalAlignment.Right)
                frmMain.PanHint.HorizontalAlignment = HorizontalAlignment.Right;
            if (frmMain.PanHint.VerticalAlignment != VerticalAlignment.Bottom)
                frmMain.PanHint.VerticalAlignment = VerticalAlignment.Bottom;

            var extraHeight = frmMain.PanExtraButtons.ActualHeight;
            var targetBottom = extraHeight > 0 ? extraHeight + 20 : 20;
            if (Math.Abs(frmMain.PanHint.Margin.Bottom - targetBottom) > 0.01)
                frmMain.PanHint.Margin = new Thickness(0, 0, 0, targetBottom);

            if (!hasWaiting)
                return;

            var currentHint = HintWaiting[0];

            MyToast? duplicate = null;
            MyToast? oldest = null;
            var activeCount = 0;
            foreach (var child in frmMain.PanHint.Children)
            {
                if (child is not MyToast item || item.IsDismissing) continue;
                activeCount++;
                oldest ??= item;
                if (duplicate is null && item.Context == currentHint.Text && item.ToastType == currentHint.Type)
                    duplicate = item;
            }
            if (duplicate != null)
            {
                duplicate.Emphasize();
                HintWaiting.RemoveAt(0);
                return;
            }

            if (activeCount >= 5)
            {
                oldest?.Dismiss();
                return;
            }

            var toast = new MyToast
            {
                Context = currentHint.Text,
                ToastType = currentHint.Type,
                Icon = currentHint.Type switch
                {
                    HintType.Success => "lucide/circle-check",
                    HintType.Error => "lucide/circle-minus",
                    HintType.Warning => "lucide/triangle-alert",
                    _ => "lucide/info"
                },
                DisplayDuration = (800d + ModBase.MathClamp(currentHint.Text.Length, 5d, 23d) * 180d) * ModAnimation.aniSpeed
            };

            ModMain.frmMain.PanHint.Children.Add(toast);
            toast.Show();

            if (currentHint.Log)
                ModBase.Log("[UI] 弹出提示：" + currentHint.Text);
            HintWaiting.RemoveAt(0);
        }
        catch (Exception ex)
        {
            ModBase.Log(ex, "显示弹出提示失败", ModBase.LogLevel.Normal);
        }
    }

    public static void HideAll()
    {
        foreach (MyToast toast in ModMain.frmMain!.PanHint.Children.OfType<MyToast>().ToList())
            toast.Dismiss();
    }
}
