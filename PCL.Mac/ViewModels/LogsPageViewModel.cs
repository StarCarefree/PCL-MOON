using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PCL.Mac.Models;
using PCL.Mac.Services;

namespace PCL.Mac.ViewModels;

public sealed record LogDisplayRow(
    string FormattedTime,
    string LevelTag,
    string Message,
    IBrush LevelBrush)
{
    public static LogDisplayRow From(GameLogLine line)
    {
        var color = line.Level switch
        {
            GameLogLevel.Error or GameLogLevel.Stderr => Color.Parse("#E55353"),
            GameLogLevel.Warn => Color.Parse("#FFB942"),
            GameLogLevel.Info => Color.Parse("#60A5FA"),
            _ => Color.Parse("#9299A3")
        };
        return new LogDisplayRow(line.FormattedTime, line.LevelTag, line.Message, new SolidColorBrush(color));
    }
}

public sealed partial class LogsPageViewModel : ViewModelBase
{
    private const int MaxRetainedLines = 2000;
    private readonly ILauncherBackend _backend;
    private readonly List<GameLogLine> _allLines = [];

    public Func<string, Task>? CopyToClipboardAsync { get; set; }

    public ObservableCollection<LogDisplayRow> FilteredLogs { get; } = [];

    [ObservableProperty]
    private string _filterKeyword = string.Empty;

    [ObservableProperty]
    private bool _isGameRunning;

    [ObservableProperty]
    private string _statusText = "尚无运行中的游戏进程";

    public LogsPageViewModel(ILauncherBackend backend)
    {
        _backend = backend;
        _backend.LogReceived += OnBackendLogReceived;
        _backend.RunningStateChanged += (running, message) =>
        {
            void Update()
            {
                IsGameRunning = running;
                StatusText = message;
            }

            if (Dispatcher.UIThread.CheckAccess()) Update();
            else Dispatcher.UIThread.Post(Update);
        };
    }

    partial void OnFilterKeywordChanged(string value) => RebuildFiltered();

    public void AppendLog(GameLogLine line)
    {
        _allLines.Add(line);
        if (_allLines.Count > MaxRetainedLines)
            _allLines.RemoveAt(0);

        if (MatchesFilter(line))
        {
            FilteredLogs.Add(LogDisplayRow.From(line));
            if (FilteredLogs.Count > MaxRetainedLines)
                FilteredLogs.RemoveAt(0);
        }
    }

    private void OnBackendLogReceived(GameLogLine line)
    {
        if (Dispatcher.UIThread.CheckAccess()) AppendLog(line);
        else Dispatcher.UIThread.Post(() => AppendLog(line));
    }

    private bool MatchesFilter(GameLogLine line)
    {
        var kw = FilterKeyword?.Trim();
        if (string.IsNullOrEmpty(kw)) return true;
        return line.Message.Contains(kw, StringComparison.OrdinalIgnoreCase) ||
               line.LevelTag.Contains(kw, StringComparison.OrdinalIgnoreCase);
    }

    private void RebuildFiltered()
    {
        FilteredLogs.Clear();
        foreach (var line in _allLines.Where(MatchesFilter))
            FilteredLogs.Add(LogDisplayRow.From(line));
    }

    [RelayCommand]
    private async Task CopyLogsAsync()
    {
        if (CopyToClipboardAsync is null) return;
        var sb = new StringBuilder();
        foreach (var row in FilteredLogs)
            sb.Append('[').Append(row.FormattedTime).Append("] [").Append(row.LevelTag).Append("] ").AppendLine(row.Message);
        await CopyToClipboardAsync(sb.ToString());
        StatusText = $"已复制 {FilteredLogs.Count} 行日志到剪贴板";
    }

    [RelayCommand]
    private void ClearLogs()
    {
        _allLines.Clear();
        FilteredLogs.Clear();
        StatusText = "日志已清空";
    }

    [RelayCommand]
    private void ForceKill()
    {
        _backend.ForceKillGame();
        StatusText = "已发送强制结束进程信号";
    }
}
