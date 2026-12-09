using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace PCL.Core.CrossPlatform.Test.Fixtures;

internal static class ArchiveTestFixtures
{
    public static byte[] CreateZipBytes(params (string EntryName, byte[] Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, content) in entries)
            {
                var entry = archive.CreateEntry(name);
                using var stream = entry.Open();
                stream.Write(content);
            }
        }
        return ms.ToArray();
    }

    public static byte[] CreateTarGzBytes(IEnumerable<(string EntryName, byte[] Content, UnixFileMode Mode)> entries)
    {
        using var ms = new MemoryStream();
        using (var gzip = new GZipStream(ms, CompressionMode.Compress, leaveOpen: true))
        using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: false))
        {
            foreach (var (name, content, mode) in entries)
            {
                var entry = new PaxTarEntry(TarEntryType.RegularFile, name)
                {
                    Mode = mode,
                    DataStream = new MemoryStream(content, writable: false)
                };
                tar.WriteEntry(entry);
            }
        }
        return ms.ToArray();
    }

    public static byte[] CreateTarGzWithSymlink(string linkName, string targetName)
    {
        using var ms = new MemoryStream();
        using (var gzip = new GZipStream(ms, CompressionMode.Compress, leaveOpen: true))
        using (var tar = new TarWriter(gzip, TarEntryFormat.Pax, leaveOpen: false))
        {
            var entry = new PaxTarEntry(TarEntryType.SymbolicLink, linkName)
            {
                LinkName = targetName
            };
            tar.WriteEntry(entry);
        }
        return ms.ToArray();
    }

    public static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);
}
