using System.Windows;
using PCL.Core.UI.Theme;

namespace PCL;

/// <summary>向各页面合并的 Hybrid 语义调色板，随 ThemeService 明暗切换实时同步。</summary>
public sealed class HybridPaletteDictionary : ResourceDictionary
{
    public HybridPaletteDictionary()
    {
        UnifiedDesktopPalette.RegisterHybridDictionary(this);
    }
}
