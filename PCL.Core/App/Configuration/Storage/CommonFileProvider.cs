using System;
using System.IO;
using System.Threading;
using PCL.Core.Utils;

namespace PCL.Core.App.Configuration.Storage;

public abstract class CommonFileProvider(string path) : IKeyValueFileProvider
{
    public string FilePath { get; set; } = path;

    public abstract T Get<T>(string key);
    public abstract void Set<T>(string key, T value);
    public abstract bool Exists(string key);
    public abstract void Remove(string key);

    protected abstract void WriteToStream(Stream stream);

    private static readonly int[] _SyncRetryDelaysMs = [30, 60, 120, 200];

    public void Sync()
    {
        if (!File.Exists(FilePath)) Directory.CreateDirectory(Basics.GetParentPath(FilePath)!);
        var tmpFile = $"{FilePath}.tmp{RandomUtils.NextInt(1, 99999):00000}";
        var bakFile = $"{FilePath}.bak";
        try
        {
            using (var stream = new FileStream(tmpFile, FileMode.Create, FileAccess.Write, FileShare.Read))
            {
                WriteToStream(stream);
                stream.Flush(true);
            }

            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    if (File.Exists(FilePath)) File.Replace(tmpFile, FilePath, bakFile);
                    else File.Move(tmpFile, FilePath);
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < _SyncRetryDelaysMs.Length)
                {
                    Thread.Sleep(_SyncRetryDelaysMs[attempt]);
                }
            }
        }
        catch
        {
            try { if (File.Exists(tmpFile)) File.Delete(tmpFile); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }
}
