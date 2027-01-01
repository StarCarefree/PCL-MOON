using System;
using System.IO;

namespace PCL.Core.Utils.Diff;

/// <summary>
/// 纯托管只读 BZip2 解码流，供 ARM64 与 PCL_DISABLE_NATIVE=1 回退使用。
/// </summary>
public sealed class ManagedBZip2Decoder : Stream
{
    private const long BlockMagic = 0x314159265359L;
    private const long StreamEndMagic = 0x177245385090L;
    private const int GroupSize = 50;
    private const int MaxAlphaSize = 258;
    private const int MaxCodeLen = 20;
    private const int MaxGroups = 6;
    private const int MaxSelectors = 2 + 900000 / GroupSize;

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private static readonly int[] RandomNums =
    [
        619, 720, 127, 481, 931, 816, 813, 233, 566, 247, 985, 724, 205, 454, 863, 491,
        741, 242, 949, 214, 733, 859, 335, 708, 621, 574, 73, 654, 730, 472, 419, 436,
        278, 496, 867, 210, 399, 680, 480, 51, 878, 465, 811, 169, 869, 675, 611, 697,
        867, 561, 862, 687, 507, 283, 482, 129, 807, 591, 733, 623, 150, 238, 59, 379,
        684, 877, 625, 169, 643, 105, 170, 607, 520, 932, 727, 476, 693, 425, 174, 647,
        73, 122, 335, 530, 442, 853, 695, 249, 445, 515, 909, 545, 703, 919, 874, 474,
        882, 500, 594, 612, 641, 801, 220, 162, 819, 984, 589, 513, 495, 799, 161, 604,
        958, 533, 221, 400, 386, 867, 600, 782, 382, 596, 414, 171, 516, 375, 682, 485,
        911, 276, 98, 553, 163, 354, 666, 933, 424, 341, 533, 870, 227, 730, 475, 186,
        263, 647, 537, 686, 600, 224, 469, 68, 770, 919, 190, 373, 294, 822, 808, 206,
        184, 943, 795, 384, 383, 461, 404, 758, 839, 887, 715, 67, 618, 276, 204, 918,
        873, 777, 604, 560, 951, 160, 578, 722, 79, 804, 96, 409, 713, 940, 652, 934,
        970, 447, 318, 353, 859, 672, 112, 785, 645, 863, 803, 350, 139, 93, 354, 99,
        820, 908, 609, 772, 154, 274, 580, 184, 79, 626, 630, 742, 653, 282, 762, 623,
        680, 81, 927, 626, 789, 125, 411, 521, 938, 300, 821, 78, 343, 175, 128, 250,
        170, 774, 972, 275, 999, 639, 495, 78, 352, 126, 857, 956, 358, 619, 580, 124,
        737, 594, 701, 612, 669, 112, 134, 694, 363, 992, 809, 743, 168, 974, 944, 375,
        748, 52, 600, 747, 642, 182, 862, 81, 344, 805, 988, 739, 511, 655, 814, 334,
        249, 515, 897, 955, 664, 981, 649, 113, 974, 459, 893, 228, 433, 837, 553, 268,
        926, 240, 102, 654, 459, 51, 686, 754, 806, 760, 493, 403, 415, 394, 687, 700,
        946, 670, 656, 610, 738, 392, 760, 799, 887, 653, 978, 321, 576, 617, 626, 502,
        894, 679, 243, 440, 680, 879, 194, 572, 640, 724, 926, 56, 204, 700, 707, 151,
        457, 449, 797, 195, 791, 558, 945, 679, 297, 59, 87, 824, 713, 663, 412, 693,
        342, 606, 134, 108, 571, 364, 631, 212, 174, 643, 304, 329, 343, 97, 430, 751,
        497, 314, 983, 374, 822, 928, 140, 206, 73, 263, 980, 736, 876, 478, 430, 305,
        170, 514, 364, 692, 829, 82, 855, 953, 676, 246, 369, 970, 294, 750, 807, 827,
        150, 790, 288, 923, 804, 378, 215, 828, 592, 281, 565, 555, 710, 82, 896, 831,
        547, 261, 524, 462, 293, 465, 502, 56, 661, 821, 976, 991, 658, 869, 905, 758,
        745, 193, 768, 550, 608, 933, 378, 286, 215, 979, 792, 961, 61, 688, 793, 644,
        986, 403, 106, 366, 905, 644, 372, 567, 466, 434, 645, 210, 389, 550, 919, 135,
        780, 773, 635, 389, 707, 100, 626, 958, 165, 504, 920, 176, 193, 713, 857, 265,
        203, 50, 668, 108, 645, 990, 626, 197, 510, 357, 358, 850, 858, 364, 936, 638
    ];

    private readonly Stream _inner;
    private readonly bool _leaveOpen;
    private bool _disposed;

    private ulong _bitBuf;
    private int _bitCount;

    private bool _eof;
    private bool _inStream;
    private int _maxBlockSize;
    private uint _computedCombinedCrc;

    private int[] _tt = [];
    private int _nBlock;
    private int _tPos;
    private int _bwtOutCount;
    private uint _blockCrc;
    private uint _storedBlockCrc;
    private bool _blockRandomised;
    private int _rNToGo;
    private int _rTPos;

    private int _rleRepeatLeft;
    private int _rlePrevByte = -1;
    private int _rleSameCount;
    private bool _blockActive;

    private readonly byte[] _seqToUnseq = new byte[256];
    private readonly int[] _unzftab = new int[256];
    private readonly int[] _cftab = new int[257];
    private readonly byte[] _selector = new byte[MaxSelectors];
    private readonly int[] _minLens = new int[MaxGroups];
    private readonly int[][] _limits = Create2D(MaxGroups, MaxCodeLen + 2);
    private readonly int[][] _bases = Create2D(MaxGroups, MaxCodeLen + 2);
    private readonly int[][] _perms = Create2D(MaxGroups, MaxAlphaSize);
    private readonly byte[][] _lengths = Create2DBytes(MaxGroups, MaxAlphaSize);

    public ManagedBZip2Decoder(Stream stream, bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        _inner = stream;
        _leaveOpen = leaveOpen;
    }

    public override bool CanRead => !_disposed;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() { }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        return Read(buffer.AsSpan(offset, count));
    }

    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (buffer.IsEmpty || _eof)
            return 0;

        var totalRead = 0;
        while (totalRead < buffer.Length)
        {
            if (!_blockActive)
            {
                if (!LoadNextBlock())
                    break;
            }

            if (_rleRepeatLeft > 0)
            {
                var toEmit = Math.Min(_rleRepeatLeft, buffer.Length - totalRead);
                var b = (byte)_rlePrevByte;
                for (var i = 0; i < toEmit; i++)
                {
                    buffer[totalRead++] = b;
                    UpdateBlockCrc(b);
                }
                _rleRepeatLeft -= toEmit;
                continue;
            }

            if (_bwtOutCount >= _nBlock)
            {
                FinishBlock();
                continue;
            }

            var raw = NextRawBwtByte();
            buffer[totalRead++] = raw;
            UpdateBlockCrc(raw);

            if (raw == _rlePrevByte)
            {
                _rleSameCount++;
                if (_rleSameCount == 4)
                {
                    if (_bwtOutCount >= _nBlock)
                        throw new InvalidDataException("Truncated BZip2 RLE2 run length byte");
                    _rleRepeatLeft = NextRawBwtByte();
                    _rleSameCount = 0;
                }
            }
            else
            {
                _rlePrevByte = raw;
                _rleSameCount = 1;
            }
        }

        return totalRead;
    }

    public override int ReadByte()
    {
        Span<byte> single = stackalloc byte[1];
        return Read(single) == 1 ? single[0] : -1;
    }

    protected override void Dispose(bool disposing)
    {
        if (!_disposed)
        {
            _disposed = true;
            if (disposing && !_leaveOpen)
                _inner.Dispose();
        }
        base.Dispose(disposing);
    }

    private bool LoadNextBlock()
    {
        while (true)
        {
            if (!_inStream)
            {
                // 多流 BZip2 之间可能存在字节边界对齐；尝试读下一流的 'B'。
                if (!TryReadStreamHeader())
                {
                    _eof = true;
                    return false;
                }
                _inStream = true;
                _computedCombinedCrc = 0;
            }

            var magic = ((long)ReadBits(24) << 24) | (uint)ReadBits(24);
            if (magic == StreamEndMagic)
            {
                var storedCombined = ReadUInt32();
                if (storedCombined != _computedCombinedCrc)
                    throw new InvalidDataException("BZip2 combined CRC mismatch");
                _inStream = false;
                // 丢弃当前流尾部未凑满字节的填充位，以对齐潜在的拼接流。
                _bitBuf = 0;
                _bitCount = 0;
                continue;
            }

            if (magic != BlockMagic)
                throw new InvalidDataException($"Invalid BZip2 block header magic: 0x{magic:X12}");

            DecodeBlock();
            return true;
        }
    }

    private bool TryReadStreamHeader()
    {
        var first = ReadRawByteOrEof();
        if (first < 0)
            return false;
        if (first != 'B')
            throw new InvalidDataException("Invalid BZip2 stream magic");
        if (ReadRawByteRequired() != 'Z' || ReadRawByteRequired() != 'h')
            throw new InvalidDataException("Invalid BZip2 stream header");
        var level = ReadRawByteRequired();
        if (level < '1' || level > '9')
            throw new InvalidDataException("Invalid BZip2 block size level");

        var maxSize = (level - '0') * 100_000;
        if (maxSize > _maxBlockSize)
        {
            _maxBlockSize = maxSize;
            _tt = new int[_maxBlockSize];
        }
        else
        {
            _maxBlockSize = maxSize;
        }
        return true;
    }

    private void DecodeBlock()
    {
        _storedBlockCrc = ReadUInt32();
        _blockRandomised = ReadBit() == 1;
        var origPtr = ReadBits(24);

        var inUse16 = ReadBits(16);
        var nInUse = 0;
        for (var i = 0; i < 16; i++)
        {
            if ((inUse16 & (1 << (15 - i))) == 0)
                continue;
            var group = ReadBits(16);
            for (var j = 0; j < 16; j++)
            {
                if ((group & (1 << (15 - j))) != 0)
                    _seqToUnseq[nInUse++] = (byte)(i * 16 + j);
            }
        }

        if (nInUse == 0)
            throw new InvalidDataException("BZip2 block has empty symbol map");

        var alphaSize = nInUse + 2;
        var eob = nInUse + 1;

        var nGroups = ReadBits(3);
        if (nGroups < 2 || nGroups > MaxGroups)
            throw new InvalidDataException("Invalid BZip2 Huffman group count");

        var nSelectors = ReadBits(15);
        if (nSelectors < 1)
            throw new InvalidDataException("Invalid BZip2 selector count");

        Span<byte> mtfGroup = stackalloc byte[MaxGroups];
        for (var i = 0; i < nGroups; i++)
            mtfGroup[i] = (byte)i;

        for (var i = 0; i < nSelectors; i++)
        {
            var j = 0;
            while (ReadBit() == 1)
            {
                j++;
                if (j >= nGroups)
                    throw new InvalidDataException("Invalid BZip2 selector MTF value");
            }
            var tmp = mtfGroup[j];
            for (var k = j; k > 0; k--)
                mtfGroup[k] = mtfGroup[k - 1];
            mtfGroup[0] = tmp;
            if (i < _selector.Length)
                _selector[i] = tmp;
        }

        for (var t = 0; t < nGroups; t++)
        {
            var curr = ReadBits(5);
            var lenRow = _lengths[t];
            for (var i = 0; i < alphaSize; i++)
            {
                while (ReadBit() == 1)
                {
                    if (ReadBit() == 0)
                        curr++;
                    else
                        curr--;
                }
                if (curr < 1 || curr > MaxCodeLen)
                    throw new InvalidDataException("Invalid BZip2 Huffman code length");
                lenRow[i] = (byte)curr;
            }
            BuildDecodeTables(t, alphaSize);
        }

        Array.Clear(_unzftab, 0, 256);
        Span<byte> yy = stackalloc byte[256];
        for (var i = 0; i < 256; i++)
            yy[i] = (byte)i;

        var groupNo = -1;
        var groupPos = 0;
        var gSel = 0;
        _nBlock = 0;

        var nextSym = DecodeHuffman(ref groupNo, ref groupPos, ref gSel, nSelectors);
        while (nextSym != eob)
        {
            if (nextSym == 0 || nextSym == 1)
            {
                var s = -1;
                var n = 1;
                do
                {
                    if (nextSym == 0)
                        s += n;
                    else
                        s += 2 * n;
                    if (n > _maxBlockSize)
                        throw new InvalidDataException("BZip2 RLE1 run overflow");
                    n <<= 1;
                    nextSym = DecodeHuffman(ref groupNo, ref groupPos, ref gSel, nSelectors);
                } while (nextSym == 0 || nextSym == 1);

                s++;
                if (_nBlock + s > _maxBlockSize)
                    throw new InvalidDataException("BZip2 block size overflow");

                var ch = _seqToUnseq[yy[0]];
                _unzftab[ch] += s;
                for (var i = 0; i < s; i++)
                    _tt[_nBlock++] = ch;
            }
            else
            {
                if (_nBlock >= _maxBlockSize)
                    throw new InvalidDataException("BZip2 block size overflow");

                var idx = nextSym - 1;
                if (idx >= nInUse)
                    throw new InvalidDataException("Invalid BZip2 MTF symbol index");

                var tmp = yy[idx];
                for (var k = idx; k > 0; k--)
                    yy[k] = yy[k - 1];
                yy[0] = tmp;

                var ch = _seqToUnseq[tmp];
                _unzftab[ch]++;
                _tt[_nBlock++] = ch;

                nextSym = DecodeHuffman(ref groupNo, ref groupPos, ref gSel, nSelectors);
            }
        }

        if (_nBlock > 0 && (origPtr < 0 || origPtr >= _nBlock))
            throw new InvalidDataException("Invalid BZip2 primary index");

        _cftab[0] = 0;
        for (var i = 1; i <= 256; i++)
            _cftab[i] = _cftab[i - 1] + _unzftab[i - 1];

        for (var i = 0; i < _nBlock; i++)
        {
            var uc = (byte)(_tt[i] & 0xFF);
            _tt[_cftab[uc]] |= i << 8;
            _cftab[uc]++;
        }

        _tPos = _nBlock > 0 ? (_tt[origPtr] >> 8) : 0;
        _bwtOutCount = 0;
        _blockCrc = 0xFFFFFFFFu;
        _rleRepeatLeft = 0;
        _rlePrevByte = -1;
        _rleSameCount = 0;
        _rNToGo = 0;
        _rTPos = 0;
        _blockActive = true;
    }

    private void FinishBlock()
    {
        var finalCrc = ~_blockCrc;
        if (finalCrc != _storedBlockCrc)
            throw new InvalidDataException("BZip2 block CRC mismatch");

        _computedCombinedCrc = ((_computedCombinedCrc << 1) | (_computedCombinedCrc >> 31)) ^ finalCrc;
        _blockActive = false;
    }

    private byte NextRawBwtByte()
    {
        var val = (byte)(_tt[_tPos] & 0xFF);
        _tPos = _tt[_tPos] >> 8;
        _bwtOutCount++;

        if (_blockRandomised)
        {
            if (_rNToGo == 0)
            {
                _rNToGo = RandomNums[_rTPos];
                _rTPos = (_rTPos + 1) & 0x1FF;
            }
            _rNToGo--;
            if (_rNToGo == 1)
                val ^= 1;
        }
        return val;
    }

    private void BuildDecodeTables(int group, int alphaSize)
    {
        var len = _lengths[group];
        var limit = _limits[group];
        var baseTab = _bases[group];
        var perm = _perms[group];

        var minLen = MaxCodeLen + 1;
        var maxLen = 0;
        for (var i = 0; i < alphaSize; i++)
        {
            var l = len[i];
            if (l < minLen) minLen = l;
            if (l > maxLen) maxLen = l;
        }
        _minLens[group] = minLen;

        var pp = 0;
        for (var i = minLen; i <= maxLen; i++)
        {
            for (var j = 0; j < alphaSize; j++)
            {
                if (len[j] == i)
                    perm[pp++] = j;
            }
        }

        Array.Clear(baseTab, 0, baseTab.Length);
        Array.Clear(limit, 0, limit.Length);

        for (var i = 0; i < alphaSize; i++)
            baseTab[len[i] + 1]++;
        for (var i = 1; i < baseTab.Length; i++)
            baseTab[i] += baseTab[i - 1];

        var vec = 0;
        for (var i = minLen; i <= maxLen; i++)
        {
            vec += baseTab[i + 1] - baseTab[i];
            limit[i] = vec - 1;
            vec <<= 1;
        }
        for (var i = minLen + 1; i <= maxLen; i++)
            baseTab[i] = ((limit[i - 1] + 1) << 1) - baseTab[i];
    }

    private int DecodeHuffman(ref int groupNo, ref int groupPos, ref int gSel, int nSelectors)
    {
        if (groupPos == 0)
        {
            groupNo++;
            if (groupNo >= nSelectors)
                throw new InvalidDataException("BZip2 selector index overflow");
            gSel = groupNo < _selector.Length ? _selector[groupNo] : _selector[^1];
            groupPos = GroupSize;
        }
        groupPos--;

        var zn = _minLens[gSel];
        var zvec = ReadBits(zn);
        var limit = _limits[gSel];
        while (zvec > limit[zn])
        {
            zn++;
            if (zn > MaxCodeLen)
                throw new InvalidDataException("Invalid BZip2 Huffman code");
            zvec = (zvec << 1) | ReadBit();
        }

        var idx = zvec - _bases[gSel][zn];
        if ((uint)idx >= MaxAlphaSize)
            throw new InvalidDataException("Invalid BZip2 Huffman symbol index");
        return _perms[gSel][idx];
    }

    private int ReadBit()
    {
        if (_bitCount == 0)
            FillBits(1);
        _bitCount--;
        return (int)((_bitBuf >> _bitCount) & 1UL);
    }

    private int ReadBits(int count)
    {
        if (_bitCount < count)
            FillBits(count);
        _bitCount -= count;
        var mask = count == 32 ? uint.MaxValue : ((1UL << count) - 1UL);
        return (int)((_bitBuf >> _bitCount) & mask);
    }

    private uint ReadUInt32()
    {
        var hi = (uint)ReadBits(16);
        var lo = (uint)ReadBits(16);
        return (hi << 16) | lo;
    }

    private void FillBits(int needed)
    {
        while (_bitCount < needed)
        {
            var b = _inner.ReadByte();
            if (b < 0)
                throw new InvalidDataException("Unexpected end of BZip2 stream");
            _bitBuf = (_bitBuf << 8) | (uint)b;
            _bitCount += 8;
        }
    }

    private int ReadRawByteOrEof()
    {
        if (_bitCount >= 8)
        {
            _bitCount -= 8;
            return (int)((_bitBuf >> _bitCount) & 0xFFUL);
        }
        return _inner.ReadByte();
    }

    private int ReadRawByteRequired()
    {
        var b = ReadRawByteOrEof();
        if (b < 0)
            throw new InvalidDataException("Unexpected end of BZip2 header");
        return b;
    }

    private void UpdateBlockCrc(byte b)
    {
        _blockCrc = (_blockCrc << 8) ^ Crc32Table[((_blockCrc >> 24) ^ b) & 0xFF];
    }

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var r = i << 24;
            for (var j = 0; j < 8; j++)
            {
                r = (r & 0x80000000u) != 0 ? (r << 1) ^ 0x04C11DB7u : r << 1;
            }
            table[i] = r;
        }
        return table;
    }

    private static int[][] Create2D(int rows, int cols)
    {
        var arr = new int[rows][];
        for (var i = 0; i < rows; i++)
            arr[i] = new int[cols];
        return arr;
    }

    private static byte[][] Create2DBytes(int rows, int cols)
    {
        var arr = new byte[rows][];
        for (var i = 0; i < rows; i++)
            arr[i] = new byte[cols];
        return arr;
    }
}
