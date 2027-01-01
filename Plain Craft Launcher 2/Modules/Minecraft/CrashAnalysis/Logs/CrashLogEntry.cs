using System.IO;

namespace PCL;

internal sealed class CrashLogEntry
{
    private readonly IReadOnlyList<string>? _inMemoryLines;

    public CrashLogEntry(string fullPath)
    {
        FullPath = fullPath;
    }

    public CrashLogEntry(string fullPath, IReadOnlyList<string> lines)
    {
        FullPath = fullPath;
        _inMemoryLines = lines;
    }

    public string FullPath { get; }

    public IReadOnlyList<string>? InMemoryLines => _inMemoryLines;

    public IReadOnlyList<string> Lines =>
        _inMemoryLines ?? (File.Exists(FullPath) ? CrashFileIo.ReadHeadTailLines(FullPath, 1500, 500) : []);

    public bool HasContent
    {
        get
        {
            if (_inMemoryLines is not null)
                return _inMemoryLines.Count > 0;

            try
            {
                var info = new FileInfo(FullPath);
                return info.Exists && info.Length > 0;
            }
            catch
            {
                return false;
            }
        }
    }

    public string FileName => Path.GetFileName(FullPath);
}