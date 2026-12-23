using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace PCL.Core.App.Essentials;

public static class UpdateHelper
{
    /// <summary>
    /// 去掉发布页附加的安装包说明和校验值，保留更新日志正文。
    /// </summary>
    public static string CleanChangelog(string? markdown)
    {
        if (string.IsNullOrEmpty(markdown)) return string.Empty;

        var paragraphs = Regex.Split(markdown, @"\r?\n[ \t]*\r?\n");
        var content = paragraphs.Where(paragraph =>
            !Regex.IsMatch(paragraph, @"^\s*下载[ \t]+`pcl-moon-[^`\r\n]+\.exe`[。\s]", RegexOptions.IgnoreCase) &&
            !Regex.IsMatch(paragraph, @"^\s*SHA-256:[ \t]*`?[0-9a-f]{64}`?\s*$", RegexOptions.IgnoreCase))
            .ToArray();
        return content.Length == paragraphs.Length ? markdown : string.Join("\n\n", content).Trim();
    }

    /// <summary>
    /// 从更新日志提取适合设置页展示的简短摘要；优先读取 &lt;summary&gt; 标签，缺失时从正文自动提炼要点。
    /// </summary>
    public static string ExtractSummary(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return string.Empty;

        var cleaned = CleanChangelog(markdown);
        var explicitMatch = Regex.Match(cleaned, @"<summary>\s*(.*?)\s*</summary>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        if (explicitMatch.Success)
        {
            var collapsed = Regex.Replace(explicitMatch.Groups[1].Value, @"\s+", " ").Trim();
            if (!string.IsNullOrEmpty(collapsed))
                return collapsed;
        }

        var plain = Regex.Replace(cleaned, @"<!--[\s\S]*?-->", string.Empty);
        var items = new System.Collections.Generic.List<string>(3);
        foreach (var rawLine in plain.Split('\n'))
        {
            var line = rawLine.Trim('\r').Trim();
            if (string.IsNullOrEmpty(line)) continue;
            if (Regex.IsMatch(line, @"^[-*_]{3,}$")) continue;
            if (Regex.IsMatch(line, @"^#{1,6}\s+")) continue;

            var text = Regex.Replace(line, @"^\s*(?:[-*+]|\d+\.)\s+", string.Empty);
            text = Regex.Replace(text, @"\[([^\]]+)\]\([^)]+\)", "$1");
            text = text.Replace("**", string.Empty).Replace("__", string.Empty).Replace("`", string.Empty);
            text = Regex.Replace(text, @"\s+", " ").Trim();
            if (string.IsNullOrEmpty(text)) continue;

            items.Add($"• {text}");
            if (items.Count >= 3) break;
        }

        if (items.Count == 0) return string.Empty;
        var summary = string.Join("\n", items);
        return summary.Length > 220 ? summary[..219].TrimEnd() + "…" : summary;
    }

    /// <summary>
    /// 去掉发布说明以及内嵌的 &lt;summary&gt; 摘要元数据块，便于弹窗展示整洁的 Markdown 正文。
    /// </summary>
    public static string StripSummaryMetadata(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return string.Empty;

        var text = CleanChangelog(markdown);
        text = Regex.Replace(text, @"<!--\s*<summary>[\s\S]*?</summary>\s*-->", string.Empty,
            RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"<summary>[\s\S]*?</summary>", string.Empty,
            RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"(?:\r?\n){3,}", "\n\n");
        return text.Trim();
    }

    /// <summary>
    /// 判断更新日志首个标题中的版本号是否与指定版本号一致，避免展示旧版本缓存日志。
    /// </summary>
    public static bool MatchesVersion(string? markdown, string? versionName)
    {
        if (string.IsNullOrWhiteSpace(markdown) || string.IsNullOrWhiteSpace(versionName))
            return false;

        var expected = versionName.Trim().TrimStart('v', 'V');
        if (string.IsNullOrEmpty(expected)) return false;

        var withoutComments = Regex.Replace(markdown, @"<!--[\s\S]*?-->", string.Empty);
        var headingMatch = Regex.Match(withoutComments, @"^\s*#{1,3}\s+(.+?)\s*$", RegexOptions.Multiline);
        if (!headingMatch.Success) return false;

        var headingText = headingMatch.Groups[1].Value.Trim();
        var versionMatch = Regex.Match(headingText,
            @"(?<![0-9A-Za-z.-])v?(\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?)");
        return versionMatch.Success &&
               string.Equals(versionMatch.Groups[1].Value, expected, StringComparison.OrdinalIgnoreCase);
    }

    private const string FailureReasonPrefix = "b64:";

    internal static string EncodeFailureReason(string? message)
    {
        var text = string.IsNullOrWhiteSpace(message) ? "未知错误" : message.Trim();
        if (text.Length > 512)
            text = text[..512] + "…";
        return FailureReasonPrefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
    }

    internal static string DecodeFailureReason(string? encodedOrPlain)
    {
        if (string.IsNullOrWhiteSpace(encodedOrPlain))
            return string.Empty;
        if (!encodedOrPlain.StartsWith(FailureReasonPrefix, StringComparison.Ordinal))
            return encodedOrPlain;
        try
        {
            var bytes = Convert.FromBase64String(encodedOrPlain[FailureReasonPrefix.Length..]);
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        }
        catch (Exception ex) when (ex is FormatException or DecoderFallbackException)
        {
            return encodedOrPlain;
        }
    }

    /// <summary>
    /// 更新启动器（替换文件）
    /// </summary>
    /// <param name="source">用于替换的来源文件路径</param>
    /// <param name="target">目标文件路径</param>
    public static Exception? Replace(string source, string target)
        => Replace(source, target, maxAttempts: 15, initialDelayMs: 100);

    internal static Exception? Replace(string source, string target, int maxAttempts, int initialDelayMs)
    {
        if (maxAttempts < 1) maxAttempts = 1;
        if (initialDelayMs < 0) initialDelayMs = 0;

        string? staged = null;
        string? backup = null;
        var targetExisted = false;
        var replaced = false;
        Exception? lastEx = null;
        try
        {
            source = Path.GetFullPath(source);
            target = Path.GetFullPath(target);
            if (!File.Exists(source))
                throw new FileNotFoundException("找不到更新来源文件", source);

            var expectedLength = new FileInfo(source).Length;
            targetExisted = File.Exists(target);
            var id = Guid.NewGuid().ToString("N");
            staged = $"{target}.new.{id}.tmp";
            backup = $"{target}.bak.{id}";

            // 先复制到目标同卷临时文件，避免 File.Replace 跨卷失败或半写入目标文件。
            File.Copy(source, staged, overwrite: true);

            var delayMs = initialDelayMs;
            for (var attempt = 0; attempt < maxAttempts; attempt++)
            {
                try
                {
                    if (File.Exists(target))
                    {
                        try
                        {
                            File.Replace(staged, target, backup, ignoreMetadataErrors: true);
                        }
                        catch (Exception ex) when (ex is PlatformNotSupportedException or NotSupportedException
                            or IOException { HResult: unchecked((int)0x80070032) or unchecked((int)0x80070001) or unchecked((int)0x80070078) })
                        {
                            File.Copy(staged, target, overwrite: true);
                        }
                    }
                    else
                    {
                        File.Copy(staged, target, overwrite: true);
                    }
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    lastEx = ex;
                    if (attempt + 1 >= maxAttempts) throw;
                    if (delayMs > 0) Thread.Sleep(delayMs);
                    delayMs = Math.Min(delayMs + 50, 500);
                }
            }

            if (!File.Exists(target))
                throw new FileNotFoundException("复制到目标文件失败", target);
            var actualLength = new FileInfo(target).Length;
            if (actualLength != expectedLength)
                throw new IOException($"替换后文件大小不一致: 预期 {expectedLength}，实际 {actualLength}");
            replaced = true;
            lastEx = null;
        }
        catch (Exception ex)
        {
            if (!replaced && targetExisted && backup is not null && File.Exists(backup))
            {
                try
                {
                    if (File.Exists(target)) File.Delete(target);
                    File.Move(backup, target);
                }
                catch { }
            }
            lastEx = ex;
        }
        finally
        {
            TryDeleteQuietly(staged);
            // 仅在替换成功、原文件不存在或目标已恢复时才删除备份，避免回滚失败时丢失唯一原版。
            if (replaced || !targetExisted || File.Exists(target))
                TryDeleteQuietly(backup);
        }
        return lastEx;
    }

    private static void TryDeleteQuietly(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
        try { File.Delete(path); }
        catch { }
    }
}
