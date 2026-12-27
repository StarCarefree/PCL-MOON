using System.Diagnostics;
using System.IO;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using PCL;

namespace NetdiskDownloadSmoke;

internal static class SmokeHelpers
{
    private static int _checks;

    internal static int ChecksPassed => Volatile.Read(ref _checks);

    internal static void Check(bool condition, string message)
    {
        Interlocked.Increment(ref _checks);
        if (!condition) throw new InvalidOperationException("CHECK FAILED: " + message);
    }

    internal static void InitializeHeadlessLauncher(string scratch)
    {
        if (Directory.Exists(scratch)) Directory.Delete(scratch, true);
        Directory.CreateDirectory(scratch);
        foreach (var key in new[] { "PCL_PATH", "PCL_PATH_SHARED", "PCL_PATH_LOCAL", "PCL_PATH_TEMP" })
            Environment.SetEnvironmentVariable(key, Path.Combine(scratch, key));

        InitializeDefaults();
        ModMain.frmMain = (FormMain)RuntimeHelpers.GetUninitializedObject(typeof(FormMain));
        typeof(FormMain).GetField("BtnExtraDownload", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
            .SetValue(ModMain.frmMain, RuntimeHelpers.GetUninitializedObject(typeof(MyExtraButton)));
        typeof(PCL.Core.IO.Net.NetworkService).GetMethod("_Start", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, null);
    }

    private static void InitializeDefaults()
    {
        var service = typeof(PCL.Core.App.Configuration.ConfigService);
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        service.GetMethod("_InitializeConfigItems", flags)!.Invoke(null, null);
        service.GetField("_isConfigItemsInitialized", flags)!.SetValue(null, true);
        var items = (System.Collections.IDictionary)service.GetField("_Items", flags)!.GetValue(null)!;
        foreach (var item in items.Values)
        {
            var type = item!.GetType();
            type.GetProperty("EnableCache")!.SetValue(item, true);
            var value = type.GetProperty("DefaultValueNoType")!.GetValue(item);
            var cache = type.GetField("_valueCache", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(item)!;
            cache.GetType().GetMethod("Write")!.Invoke(cache, [value, null]);
            type.GetField("_valueCache", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(item, cache);
        }
    }

    internal static byte ExpectedByte(long offset, ulong seed = 0x9E3779B97F4A7C15UL)
    {
        unchecked
        {
            var x = (ulong)offset + seed;
            x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
            x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
            return (byte)(x ^ (x >> 31));
        }
    }

    internal static void FillDeterministic(Span<byte> dest, long startOffset, ulong seed = 0x9E3779B97F4A7C15UL)
    {
        for (var i = 0; i < dest.Length; i++)
            dest[i] = ExpectedByte(startOffset + i, seed);
    }

    internal static string ComputeDeterministicMd5Hex(long size, ulong seed = 0x9E3779B97F4A7C15UL)
    {
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        var buf = new byte[64 * 1024];
        long offset = 0;
        while (offset < size)
        {
            var n = (int)Math.Min(buf.Length, size - offset);
            FillDeterministic(buf.AsSpan(0, n), offset, seed);
            md5.AppendData(buf, 0, n);
            offset += n;
        }
        return Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant();
    }

    internal static void VerifyFileDeterministic(string path, long expectedSize, string label, ulong seed = 0x9E3779B97F4A7C15UL)
    {
        Check(File.Exists(path), $"{label}: file missing at {path}");
        var info = new FileInfo(path);
        Check(info.Length == expectedSize, $"{label}: size mismatch actual={info.Length} expected={expectedSize}");

        using var actualHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var expectedHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var buf = new byte[64 * 1024];
        var exp = new byte[64 * 1024];
        long offset = 0;
        while (offset < expectedSize)
        {
            var read = fs.Read(buf, 0, (int)Math.Min(buf.Length, expectedSize - offset));
            if (read <= 0) throw new InvalidOperationException($"{label}: unexpected EOF at offset {offset}");
            FillDeterministic(exp.AsSpan(0, read), offset, seed);
            actualHash.AppendData(buf, 0, read);
            expectedHash.AppendData(exp, 0, read);
            for (var i = 0; i < read; i++)
            {
                if (buf[i] != exp[i])
                    throw new InvalidOperationException($"{label}: byte mismatch at offset {offset + i} (actual=0x{buf[i]:X2}, expected=0x{exp[i]:X2})");
            }
            offset += read;
        }
        var hActual = Convert.ToHexString(actualHash.GetHashAndReset());
        var hExpected = Convert.ToHexString(expectedHash.GetHashAndReset());
        Check(hActual == hExpected, $"{label}: SHA-256 mismatch actual={hActual} expected={hExpected}");
    }

    internal static (long Start, long End, bool IsRange) ParseRange(HttpListenerContext ctx, long totalSize)
    {
        var rangeHeader = ctx.Request.Headers["Range"];
        if (!string.IsNullOrEmpty(rangeHeader) && rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            var spec = rangeHeader["bytes=".Length..].Split('-');
            if (spec.Length == 2 && long.TryParse(spec[0], out var parsedStart) && parsedStart >= 0 && parsedStart < totalSize)
            {
                var parsedEnd = totalSize - 1;
                if (spec[1].Length > 0 && long.TryParse(spec[1], out var explicitEnd))
                    parsedEnd = Math.Min(totalSize - 1, explicitEnd);
                if (parsedEnd >= parsedStart)
                    return (parsedStart, parsedEnd, true);
            }
        }
        return (0, totalSize - 1, false);
    }

    internal static async Task ServeRangePacedAsync(
        HttpListenerContext ctx,
        LocalHttpServer state,
        long totalSize,
        int bytesPerSecond,
        CancellationToken ct,
        ulong seed = 0x9E3779B97F4A7C15UL,
        long corruptOffset = -1)
    {
        var (start, end, isRange) = ParseRange(ctx, totalSize);
        if (isRange)
        {
            ctx.Response.StatusCode = 206;
            ctx.Response.AddHeader("Content-Range", $"bytes {start}-{end}/{totalSize}");
        }
        var remaining = end - start + 1;
        ctx.Response.ContentLength64 = remaining;

        var chunkBytes = bytesPerSecond > 0 ? Math.Clamp(bytesPerSecond / 16, 1024, 16384) : 64 * 1024;
        var buf = new byte[chunkBytes];
        var connStart = Stopwatch.GetTimestamp();
        long sentOnConn = 0;
        long offset = start;

        while (remaining > 0)
        {
            var n = (int)Math.Min(buf.Length, remaining);
            FillDeterministic(buf.AsSpan(0, n), offset, seed);
            if (corruptOffset >= offset && corruptOffset < offset + n)
                buf[corruptOffset - offset] ^= 0xFF;

            await ctx.Response.OutputStream.WriteAsync(buf.AsMemory(0, n), ct);
            state.AddBytesSent(n);
            offset += n;
            remaining -= n;
            sentOnConn += n;

            if (bytesPerSecond > 0 && remaining > 0)
            {
                await ctx.Response.OutputStream.FlushAsync(ct);
                var targetSec = sentOnConn / (double)bytesPerSecond;
                var actualSec = (double)(Stopwatch.GetTimestamp() - connStart) / Stopwatch.Frequency;
                var sleepMs = (int)((targetSec - actualSec) * 1000);
                if (sleepMs >= 10) await Task.Delay(sleepMs, ct);
            }
        }
    }

    internal static void UpdateMax(ref int target, int candidate)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < candidate)
        {
            if (Interlocked.CompareExchange(ref target, candidate, current) == current)
                break;
        }
    }

    internal static async Task Until(Func<bool> condition, string error, int timeoutSeconds = 15)
    {
        var until = DateTime.UtcNow.AddSeconds(timeoutSeconds);
        while (!condition())
        {
            if (DateTime.UtcNow >= until) throw new TimeoutException(error);
            await Task.Delay(20);
        }
    }

    internal static string Crc32Hex(string value)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (var b in Encoding.UTF8.GetBytes(value))
        {
            crc ^= b;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1u) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return (crc ^ 0xFFFFFFFFu).ToString("x");
    }

    internal static byte[] Rc4Transform(byte[] key, byte[] input)
    {
        var s = new byte[256];
        for (var i = 0; i < 256; i++) s[i] = (byte)i;
        var j = 0;
        for (var i = 0; i < 256; i++)
        {
            j = (j + s[i] + key[i % key.Length]) & 0xFF;
            (s[i], s[j]) = (s[j], s[i]);
        }
        var output = new byte[input.Length];
        int x = 0, y = 0;
        for (var k = 0; k < input.Length; k++)
        {
            x = (x + 1) & 0xFF;
            y = (y + s[x]) & 0xFF;
            (s[x], s[y]) = (s[y], s[x]);
            output[k] = (byte)(input[k] ^ s[(s[x] + s[y]) & 0xFF]);
        }
        return output;
    }

    internal static string CreateJwt(long expUnixSeconds, string subject = "mock-pan123-user")
    {
        var header = Base64UrlEncode(Encoding.UTF8.GetBytes("""{"alg":"HS256","typ":"JWT"}"""));
        var payload = Base64UrlEncode(Encoding.UTF8.GetBytes($"{{\"sub\":\"{subject}\",\"exp\":{expUnixSeconds}}}"));
        var sig = Base64UrlEncode(Encoding.UTF8.GetBytes("mock-signature-" + expUnixSeconds));
        return $"{header}.{payload}.{sig}";
    }

    internal static string Base64UrlEncode(byte[] data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal static string Sha1Hex(string value) =>
        Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    internal static string Md5Hex(string value) =>
        Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
