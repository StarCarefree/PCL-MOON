using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PCL.Core.Minecraft.Server;

namespace PCL;

internal static class ServerUi
{
    internal static readonly ServerManager Manager = new(Path.Combine(AppContext.BaseDirectory, "servers"));
     internal static string SelectedGameDirectory()
     {
         var selected = ModFolder.mcFolderSelected;
         if (string.IsNullOrWhiteSpace(selected)) throw new InvalidOperationException("请先在版本列表选择 Minecraft 文件夹。");
         var root = Path.GetFullPath(selected.TrimEnd('\\', '/'));
         Directory.CreateDirectory(root);
         return root;
     }
 
     internal static void UseSelectedGameDirectory()
     {
         var root = Path.Combine(SelectedGameDirectory(), "servers");
         Directory.CreateDirectory(root);
         Manager.UseRoot(root);
         Manager.JavaTempDirectory = Path.Combine(SelectedGameDirectory(), "tmp");
         Directory.CreateDirectory(Manager.JavaTempDirectory);
     }
    internal static Func<int> DownloadSource = () => 1;
    private static readonly Dictionary<string, ServerControlWindow> Windows = new();

    private static readonly HashSet<ServerSession> Sessions = [];
    [ThreadStatic]
    private static ResourceDictionary? _sharedTheme;

    internal static void ApplyTheme(Control root)
    {
        var theme = _sharedTheme ??= new ResourceDictionary
        {
            Source = new Uri("/Plain Craft Launcher 2;component/Modules/ServerUi/ServerTheme.xaml", UriKind.Relative)
        };
        if (!root.Resources.MergedDictionaries.Contains(theme))
            root.Resources.MergedDictionaries.Add(theme);
        root.SetResourceReference(Control.BackgroundProperty, root is Window ? "Hybrid.Background" : "Hybrid.PageCanvas");
        root.SetResourceReference(Control.ForegroundProperty, "Hybrid.Text");
        root.SetResourceReference(Control.FontFamilyProperty, "LaunchFontFamily");
        void SharePalette()
        {
            var host = root is Window ? System.Windows.Application.Current?.MainWindow : Window.GetWindow(root);
            if (host is not null && !ReferenceEquals(host, root) && !root.Resources.MergedDictionaries.Contains(host.Resources))
                root.Resources.MergedDictionaries.Add(host.Resources);
        }
        SharePalette();
        root.Loaded += (_, _) => SharePalette();
        if (root is Window window)
        {
            window.SetResourceReference(FrameworkElement.StyleProperty, "Server.Window");
            window.CommandBindings.Add(new System.Windows.Input.CommandBinding(SystemCommands.CloseWindowCommand, (_, _) => window.Close()));
            window.SourceInitialized += (_, _) =>
                PCL.Core.Utils.OS.WindowInterop.TrySetRoundedCorners(new System.Windows.Interop.WindowInteropHelper(window).Handle);
        }
    }

    internal static Border Card(UIElement content)
    {
        var card = new Border { Child = content };
        card.SetResourceReference(FrameworkElement.StyleProperty, "Server.Card");
        return card;
    }

    internal static StackPanel Section(string title, string? description = null)
    {
        var body = new StackPanel();
        body.Children.Add(Text(title, 16));
        if (!string.IsNullOrWhiteSpace(description)) body.Children.Add(Text(description, 12, muted: true));
        return body;
    }

    internal static bool CanExit()
    {
        if (!Sessions.Any(s => s.IsRunning || s.IsInstalling)) return true;
        MessageBox.Show("仍有服务端正在运行或安装。请先在服务端控制面板安全停止，或在安装窗口取消任务，再退出启动器。", "服务端仍在运行", MessageBoxButton.OK, MessageBoxImage.Information);
        return false;
    }
    internal static void Refresh(ServerProfile profile)
    {
        if (Windows.TryGetValue(profile.Id, out var window)) window.ReloadProfile();
    }

     internal static ServerControlWindow Open(ServerProfile profile)
     {
         UseSelectedGameDirectory();
         if (Windows.TryGetValue(profile.Id, out var existing)) { existing.Show(); existing.Activate(); return existing; }
         Sessions.Add(Manager.GetSession(profile));
        var window = new ServerControlWindow(profile);
        Windows[profile.Id] = window;
        window.Closed += (_, _) => Windows.Remove(profile.Id);
        window.Show();
        return window;
    }

    internal static void Error(Exception ex) => MessageBox.Show(ex.Message, "服务端管理", MessageBoxButton.OK, MessageBoxImage.Warning);
    internal static void Folder(string path)
    {
        Directory.CreateDirectory(path);
        Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { path }, UseShellExecute = true });
    }

    internal static TextBlock Text(string text, double size = 13, bool muted = false)
    {
        var block = new TextBlock { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 8) };
        block.SetResourceReference(TextBlock.ForegroundProperty, muted ? "Hybrid.Muted" : "Hybrid.Text");
        return block;
    }

    internal static Button Button(string title, RoutedEventHandler click, bool primary = false)
    {
        var button = new Button { Content = title, Margin = new Thickness(0, 0, 8, 8) };
        button.SetResourceReference(FrameworkElement.StyleProperty, primary ? "Server.PrimaryButton" : "Server.Button");
        button.Click += click;
        return button;
    }

    internal static TextBox Field(Panel panel, string label, string value, bool multiline = false)
    {
        panel.Children.Add(Text(label, 12, muted: true));
        var field = new TextBox
        {
            Text = value, Padding = new Thickness(11, 8, 11, 8), Margin = new Thickness(0, 0, 0, 10),
            MinHeight = multiline ? 180 : 32, AcceptsReturn = multiline, TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
            VerticalScrollBarVisibility = multiline ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden
        };
        panel.Children.Add(field);
        return field;
    }

    internal static TextBox FileField(Panel panel, string label, string filter)
    {
        panel.Children.Add(Text(label, 12, muted: true));
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var field = new TextBox { Padding = new Thickness(11, 8, 11, 8), ToolTip = label };
        var browse = Button("浏览…", (_, _) =>
        {
            var picker = new Microsoft.Win32.OpenFileDialog { Filter = filter, CheckFileExists = true };
            if (picker.ShowDialog() == true) field.Text = picker.FileName;
        });
        browse.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(browse, Dock.Right); row.Children.Add(browse); row.Children.Add(field);
        panel.Children.Add(row);
        return field;
    }

    internal static FrameworkElement Icon(ServerLoader loader, double size = 44)
    {
        var block = loader switch
        {
            ServerLoader.NeoForge => "pack://application:,,,/Images/Blocks/NeoForge.png",
            ServerLoader.Fabric => "pack://application:,,,/Images/Blocks/Fabric.png",
            ServerLoader.Vanilla => "pack://application:,,,/Images/Blocks/Grass.png",
            ServerLoader.Paper => "pack://application:,,,/Images/Blocks/Anvil.png",
            ServerLoader.Purpur => "pack://application:,,,/Images/Icons/DefaultServer.png",
            _ => "pack://application:,,,/Images/Blocks/Grass.png"
        };
        var grid = new Grid { Width = size, Height = size, Margin = new Thickness(0, 0, 14, 0) };
        grid.Children.Add(new Image { Source = new BitmapImage(new Uri(block)), Stretch = Stretch.Uniform });
        var badge = new Border
        {
            Width = size * .47, Height = size * .47, HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom, CornerRadius = new CornerRadius(4), Padding = new Thickness(2),
            Child = new Image { Source = new BitmapImage(new Uri("pack://application:,,,/Images/Icons/DefaultServer.png")), Stretch = Stretch.Uniform }
        };
        badge.SetResourceReference(Border.BackgroundProperty, "Hybrid.Surface");
        grid.Children.Add(badge);
        return grid;
    }

    internal static ScrollViewer Scroll(UIElement content) => new()
    {
        Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
    };

    internal static bool ConfirmEula(ServerProfile profile)
    {
        if (Manager.IsEulaAccepted(profile)) return true;
        var result = MessageBox.Show("启动 Minecraft 服务端需要你阅读并同意 Minecraft EULA：\nhttps://aka.ms/MinecraftEULA\n\n是否已阅读并同意？选择“是”将为此服务端写入 eula=true。", "Minecraft EULA", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (result != MessageBoxResult.Yes) return false;
        Manager.AcceptEula(profile);
        return true;
    }
}
