using System.Buffers;
using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PCL.Core.UI.Media;
using PixelFormat = System.Drawing.Imaging.PixelFormat;

// 一个万能的自动图片类型转换工具类

namespace PCL;

public class MyBitmap
{
    // 内置资源缓存
    private static readonly ConcurrentDictionary<string, BitmapSource> _BuiltinSources = new();

    // 本地缩略图有界 LRU 缓存（24 MB 预算，单张仅缓存 <= 2 MB 裸像素图标）
    private const long LocalCacheBudgetBytes = 24L * 1024 * 1024;
    private const long LocalCacheMaxEntryBytes = 2L * 1024 * 1024;
    private const int ArrayPoolMaxFileBytes = 4 * 1024 * 1024;

    private readonly record struct LocalCacheKey(string Path, long LastWriteUtcTicks, long FileLength, int DecodePixelWidth);
    private sealed class LocalCacheEntry(LocalCacheKey key, BitmapSource source, long bytes)
    {
        public LocalCacheKey Key { get; } = key;
        public BitmapSource Source { get; } = source;
        public long Bytes { get; } = bytes;
    }

    private static readonly object _LocalCacheLock = new();
    private static readonly Dictionary<LocalCacheKey, LinkedListNode<LocalCacheEntry>> _LocalCacheMap = new();
    private static readonly LinkedList<LocalCacheEntry> _LocalCacheList = new();
    private static long _localCacheBytes;

    public static bool TryGetCachedBuiltin(string filePathOrResourceName, out BitmapSource? source)
    {
        var key = filePathOrResourceName.Replace("pack://application:,,,/images/", ModBase.pathImage, StringComparison.OrdinalIgnoreCase);
        if (key.StartsWithF(ModBase.pathImage) && _BuiltinSources.TryGetValue(key, out var cached))
        {
            source = cached;
            return true;
        }
        source = null;
        return false;
    }

    private static bool TryBuildLocalCacheKey(string filePath, int decodePixelWidth, out LocalCacheKey key)
    {
        key = default;
        if (string.IsNullOrWhiteSpace(filePath) || filePath.StartsWithF(ModBase.pathImage) || filePath.StartsWithF("http", true))
            return false;
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists) return false;
            key = new LocalCacheKey(Path.GetFullPath(filePath).ToUpperInvariant(), info.LastWriteTimeUtc.Ticks, info.Length, decodePixelWidth);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryGetCachedLocal(in LocalCacheKey key, out BitmapSource? source)
    {
        source = null;
        lock (_LocalCacheLock)
        {
            if (_LocalCacheMap.TryGetValue(key, out var node))
            {
                _LocalCacheList.Remove(node);
                _LocalCacheList.AddFirst(node);
                source = node.Value.Source;
                return true;
            }
        }
        return false;
    }

    public static bool TryGetCachedLocal(string filePath, int decodePixelWidth, out BitmapSource? source)
    {
        source = null;
        if (!TryBuildLocalCacheKey(filePath, decodePixelWidth, out var key)) return false;
        return TryGetCachedLocal(in key, out source);
    }

    private static void PutCachedLocal(LocalCacheKey key, BitmapSource source)
    {
        var bytes = (long)source.PixelWidth * source.PixelHeight * 4;
        if (bytes <= 0 || bytes > LocalCacheMaxEntryBytes) return;
        lock (_LocalCacheLock)
        {
            if (_LocalCacheMap.TryGetValue(key, out var existing))
            {
                _LocalCacheList.Remove(existing);
                _LocalCacheList.AddFirst(existing);
                return;
            }
            var node = _LocalCacheList.AddFirst(new LocalCacheEntry(key, source, bytes));
            _LocalCacheMap[key] = node;
            _localCacheBytes += bytes;
            while (_localCacheBytes > LocalCacheBudgetBytes && _LocalCacheList.Last is { } tail)
            {
                _LocalCacheList.RemoveLast();
                _LocalCacheMap.Remove(tail.Value.Key);
                _localCacheBytes -= tail.Value.Bytes;
            }
        }
    }

    public static void TrimLocalCache()
    {
        lock (_LocalCacheLock)
        {
            _LocalCacheMap.Clear();
            _LocalCacheList.Clear();
            _localCacheBytes = 0;
        }
    }
    private BitmapSource? _imageSource;
    private Bitmap? _pic;

    /// <summary>
    ///     存储的图片
    /// </summary>
    public Bitmap pic
    {
        get
        {
            if (_pic is null && _imageSource is not null)
                _pic = new MyBitmap((ImageSource)_imageSource).pic;
            return _pic!;
        }
        set
        {
            _pic = value;
            _imageSource = null;
        }
    }

    private static int TryReadImageWidth(ReadOnlySpan<byte> data)
    {
        // PNG IHDR: 8-byte sig + 4-byte length + "IHDR" + 4-byte BE width
        if (data.Length >= 24 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47
            && data[12] == (byte)'I' && data[13] == (byte)'H' && data[14] == (byte)'D' && data[15] == (byte)'R')
        {
            return (data[16] << 24) | (data[17] << 16) | (data[18] << 8) | data[19];
        }
        // WebP RIFF container (VP8 / VP8L / VP8X)
        if (data.Length >= 30 && data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F'
            && data[8] == 'W' && data[9] == 'E' && data[10] == 'B' && data[11] == 'P')
        {
            if (data[12] == 'V' && data[13] == 'P' && data[14] == '8' && data[15] == 'X')
                return 1 + (data[24] | (data[25] << 8) | (data[26] << 16));
            if (data[12] == 'V' && data[13] == 'P' && data[14] == '8' && data[15] == 'L' && data[20] == 0x2F)
                return 1 + (data[21] | ((data[22] & 0x3F) << 8));
            if (data[12] == 'V' && data[13] == 'P' && data[14] == '8' && data[15] == ' '
                && data[23] == 0x9D && data[24] == 0x01 && data[25] == 0x2A)
                return (data[26] | (data[27] << 8)) & 0x3FFF;
        }
        // JPEG SOF0/SOF1/SOF2
        if (data.Length >= 4 && data[0] == 0xFF && data[1] == 0xD8)
        {
            var i = 2;
            while (i + 3 < data.Length)
            {
                if (data[i] != 0xFF) break;
                while (i < data.Length && data[i] == 0xFF) i++;
                if (i >= data.Length) break;
                var marker = data[i++];
                if (marker == 0xD9 || marker == 0xDA) break;
                if (marker is 0x01 or (>= 0xD0 and <= 0xD7)) continue;
                if (i + 1 >= data.Length) break;
                var segLen = (data[i] << 8) | data[i + 1];
                if (segLen < 2) break;
                if (marker is 0xC0 or 0xC1 or 0xC2 && i + 6 < data.Length)
                    return (data[i + 5] << 8) | data[i + 6];
                i += segLen;
            }
        }
        return 0;
    }

    // Dispose 时显式置空 _buffer，防止 BitmapImage.StreamSource 长期强引用已归还 ArrayPool 的数组
    private sealed class PooledBufferStream(byte[] buffer, int length) : Stream
    {
        private byte[]? _buffer = buffer;
        private int _length = length;
        private int _position;

        public override bool CanRead => _buffer is not null;
        public override bool CanSeek => _buffer is not null;
        public override bool CanWrite => false;
        public override long Length => _length;
        public override long Position
        {
            get => _position;
            set
            {
                if (value < 0 || value > _length) throw new ArgumentOutOfRangeException(nameof(value));
                _position = (int)value;
            }
        }
        public override void Flush() { }
        public override int Read(byte[] dest, int offset, int count)
        {
            var buf = _buffer;
            if (buf is null || _position >= _length || count <= 0) return 0;
            var toCopy = Math.Min(count, _length - _position);
            Buffer.BlockCopy(buf, _position, dest, offset, toCopy);
            _position += toCopy;
            return toCopy;
        }
        public override int Read(Span<byte> dest)
        {
            var buf = _buffer;
            if (buf is null || _position >= _length || dest.IsEmpty) return 0;
            var toCopy = Math.Min(dest.Length, _length - _position);
            buf.AsSpan(_position, toCopy).CopyTo(dest);
            _position += toCopy;
            return toCopy;
        }
        public override int ReadByte()
        {
            var buf = _buffer;
            if (buf is null || _position >= _length) return -1;
            return buf[_position++];
        }
        public override long Seek(long offset, SeekOrigin origin)
        {
            var target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => _length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            if (target < 0 || target > _length) throw new IOException("Attempted to seek outside stream bounds.");
            _position = (int)target;
            return _position;
        }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] src, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            _buffer = null;
            _length = 0;
            _position = 0;
            base.Dispose(disposing);
        }
    }

    private static BitmapImage LoadFrozenBitmapImage(Stream stream, int decodePixelWidth = 0)
    {
        byte[]? rented = null;
        Stream decodeStream = stream;
        var shouldDecodeWidth = false;
        try
        {
            if (stream is not MemoryStream && stream.CanSeek && stream.Length is > 0 and <= ArrayPoolMaxFileBytes)
            {
                var len = (int)stream.Length;
                rented = ArrayPool<byte>.Shared.Rent(len);
                stream.Seek(0, SeekOrigin.Begin);
                var read = 0;
                while (read < len)
                {
                    var n = stream.Read(rented, read, len - read);
                    if (n <= 0) break;
                    read += n;
                }
                if (decodePixelWidth > 0)
                    shouldDecodeWidth = TryReadImageWidth(rented.AsSpan(0, read)) > decodePixelWidth;
                decodeStream = new PooledBufferStream(rented, read);
            }
            else if (decodePixelWidth > 0 && decodeStream is MemoryStream ms && ms.TryGetBuffer(out var seg))
            {
                shouldDecodeWidth = TryReadImageWidth(seg.AsSpan()) > decodePixelWidth;
            }
            else if (decodePixelWidth > 0 && decodeStream.CanSeek)
            {
                var probeLen = (int)Math.Min(decodeStream.Length, 65536);
                if (probeLen > 0)
                {
                    var probeBuf = ArrayPool<byte>.Shared.Rent(probeLen);
                    try
                    {
                        var pos = decodeStream.Position;
                        var n = decodeStream.Read(probeBuf, 0, probeLen);
                        decodeStream.Seek(pos, SeekOrigin.Begin);
                        shouldDecodeWidth = TryReadImageWidth(probeBuf.AsSpan(0, n)) > decodePixelWidth;
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(probeBuf);
                    }
                }
            }

            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.StreamSource = decodeStream;
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            if (shouldDecodeWidth) bmp.DecodePixelWidth = decodePixelWidth;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        finally
        {
            if (rented is not null)
            {
                decodeStream.Dispose();
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }

    private static Bitmap BitmapFromSource(BitmapSource source)
    {
        if (source.PixelWidth <= 0 || source.PixelHeight <= 0)
            return new Bitmap(1, 1, PixelFormat.Format32bppArgb);
        // 统一转为非预乘 Bgra32，避免 Pbgra32 半透明像素在 GDI+ 侧发暗
        var bgra = source.Format == PixelFormats.Bgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0);
        var width = bgra.PixelWidth;
        var height = bgra.PixelHeight;
        var bmp = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        if (bgra.DpiX > 0 && bgra.DpiY > 0)
            bmp.SetResolution((float)bgra.DpiX, (float)bgra.DpiY);
        var data = bmp.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            bgra.CopyPixels(Int32Rect.Empty, data.Scan0, checked(data.Stride * height), data.Stride);
        }
        finally
        {
            bmp.UnlockBits(data);
        }
        return bmp;
    }

    // 构造函数
    public MyBitmap()
    {
    }

    public MyBitmap(string filePathOrResourceName) : this(filePathOrResourceName, 0)
    {
    }

    public MyBitmap(string filePathOrResourceName, int decodePixelWidth)
    {
        do
        {
            try
            {
                filePathOrResourceName =
                    filePathOrResourceName.Replace("pack://application:,,,/images/", ModBase.pathImage, StringComparison.OrdinalIgnoreCase);
                if (filePathOrResourceName.StartsWithF(ModBase.pathImage))
                {
                    _imageSource = _BuiltinSources.GetOrAdd(filePathOrResourceName, static key =>
                    {
                        try
                        {
                            var bmp = new BitmapImage();
                            bmp.BeginInit();
                            bmp.UriSource = new Uri(key, UriKind.Absolute);
                            bmp.CacheOption = BitmapCacheOption.OnLoad;
                            bmp.EndInit();
                            bmp.Freeze();
                            return bmp;
                        }
                        catch
                        {
                            var converted = (ImageSource)new ImageSourceConverter().ConvertFromString(key)!;
                            if (converted is BitmapSource bs)
                            {
                                if (!bs.IsFrozen && bs.CanFreeze) bs.Freeze();
                                return bs;
                            }

                            return (BitmapSource)(ImageSource)new MyBitmap(converted);
                        }
                    });
                }
                else
                {
                    var hasCacheKey = TryBuildLocalCacheKey(filePathOrResourceName, decodePixelWidth, out var cacheKey);
                    if (hasCacheKey && TryGetCachedLocal(in cacheKey, out var cachedLocal))
                    {
                        _imageSource = cachedLocal;
                        break;
                    }
                    // 使用这种自己接管 FileStream 的方法加载才能解除文件占用
                    using (var picStream = new FileStream(filePathOrResourceName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    {
                        if (picStream.Length > 2L && picStream.ReadByte() == 82 && picStream.ReadByte() == 73)
                        {
                            picStream.Seek(0L, SeekOrigin.Begin);
                            // 调用 WIC 转换，需要系统内置 WebP 组件，专治各种精简系统
                            using (var ms = picStream.FromWebpToPng())
                            {
                                _imageSource = LoadFrozenBitmapImage(ms, decodePixelWidth);
                            }
                        }
                        else
                        {
                            picStream.Seek(0L, SeekOrigin.Begin);
                            try
                            {
                                _imageSource = LoadFrozenBitmapImage(picStream, decodePixelWidth);
                            }
                            catch
                            {
                                picStream.Seek(0L, SeekOrigin.Begin);
                                pic = new Bitmap(picStream);
                            }
                        }
                    }
                    if (hasCacheKey && _imageSource is { IsFrozen: true } loaded)
                        PutCachedLocal(cacheKey, loaded);
                }
            }
            catch (Exception ex)
            {
                pic = (Bitmap)System.Windows.Application.Current.TryFindResource(filePathOrResourceName);
                if (pic is null)
                {
                    pic = new Bitmap(1, 1);
                    if (ex is ArgumentException) throw new Exception($"图片格式不支持，或图片文件损坏（{filePathOrResourceName}）", ex);

                    throw new Exception($"加载 MyBitmap 意外失败（{filePathOrResourceName}）", ex);
                }

                ModBase.Log(ex, $"指定类型有误的 MyBitmap 加载（{filePathOrResourceName}）", ModBase.LogLevel.Developer);
                break;
            }
        } while (false);
    }

    public MyBitmap(ImageSource image)
    {
        pic = BitmapFromSource((BitmapSource)image);
    }

    public MyBitmap(Image image)
    {
        pic = (Bitmap)image;
    }

    public MyBitmap(Bitmap image)
    {
        pic = image;
    }

    public MyBitmap(ImageBrush image)
    {
        pic = BitmapFromSource((BitmapSource)image.ImageSource);
    }

    // 自动类型转换
    // 支持的类：Image，ImageSource，Bitmap，ImageBrush，BitmapSource
    public static implicit operator MyBitmap(Image image)
    {
        if (image is null)
            return null;
        return new MyBitmap(image);
    }

    public static implicit operator Image(MyBitmap image)
    {
        if (image is null)
            return null;
        return image.pic;
    }

    public static implicit operator MyBitmap(ImageSource image)
    {
        if (image is null)
            return null;
        return new MyBitmap(image);
    }

    public static implicit operator ImageSource(MyBitmap image)
    {
        if (image is null)
            return null;
        if (image._pic is null && image._imageSource is not null)
            return image._imageSource;
        var bitmapPic = image.pic;
        var rect = new Rectangle(0, 0, bitmapPic.Width, bitmapPic.Height);
        var bitmapData = bitmapPic.LockBits(rect, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
        try
        {
            var result = BitmapSource.Create(bitmapPic.Width, bitmapPic.Height, bitmapPic.HorizontalResolution,
                bitmapPic.VerticalResolution, PixelFormats.Bgra32, null, bitmapData.Scan0, rect.Width * rect.Height * 4,
                bitmapData.Stride);
            result.Freeze();
            return result;
        }
        finally
        {
            bitmapPic.UnlockBits(bitmapData);
        }
    }

    public static implicit operator MyBitmap(Bitmap image)
    {
        if (image is null)
            return null;
        return new MyBitmap(image);
    }

    public static implicit operator Bitmap(MyBitmap image)
    {
        if (image is null)
            return null;
        return image.pic;
    }

    public static implicit operator MyBitmap(ImageBrush image)
    {
        if (image is null)
            return null;
        return new MyBitmap(image);
    }

    public static implicit operator ImageBrush(MyBitmap image)
    {
        if (image is null)
            return null;
        return new ImageBrush((ImageSource)image);
    }

    /// <summary>
    ///     获取裁切的图片，这个方法不会导致原对象改变且会返回一个新的对象。
    /// </summary>
    public MyBitmap Clip(int x, int y, int width, int height)
    {
        var bmp = new Bitmap(width, height, pic.PixelFormat);
        bmp.SetResolution(pic.HorizontalResolution, pic.VerticalResolution);
        using (var g = Graphics.FromImage(bmp))
        {
            g.InterpolationMode = InterpolationMode.NearestNeighbor;
            g.TranslateTransform(-x, -y);
            g.DrawImage(pic, new Rectangle(0, 0, pic.Width, pic.Height));
        }

        return bmp;
    }

    /// <summary>
    ///     获取旋转或翻转后的图片，这个方法不会导致原对象改变且会返回一个新的对象。
    /// </summary>
    public MyBitmap RotateFlip(RotateFlipType type)
    {
        var bmp = new Bitmap(pic);
        bmp.SetResolution(pic.HorizontalResolution, pic.VerticalResolution);
        bmp.RotateFlip(type);
        return bmp;
    }

    /// <summary>
    ///     将图像保存到文件。
    /// </summary>
    public void Save(string filePath)
    {
        BitmapEncoder encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create((BitmapSource)this));
        using (var fileStream = new FileStream(filePath, FileMode.Create))
        {
            encoder.Save(fileStream);
        }
    }
}