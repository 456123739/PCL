#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace PCLCS.IncrementalUpdate;

/// <summary>读取 ZIP（含 PKZIP 传统加密以外的普通 Zip/Zip64）的中央目录，保留签名所需的原始条目顺序、原始名、CRC 与大小。</summary>
public sealed class ZipPackageReader : IDisposable {
    private const uint LocalHeaderSignature = 0x04034b50;
    private const uint CentralHeaderSignature = 0x02014b50;
    private const uint EndOfCentralDirectorySignature = 0x06054b50;
    private const uint Zip64EndOfCentralDirectorySignature = 0x06064b50;
    private const uint Zip64LocatorSignature = 0x07064b50;
    private const long MaxCentralDirectory = 512L << 20;
    private const int MaxEntries = 500000;
    private const long MaxEntryUncompressed = 2L << 30;
    private const long MaxTotalUncompressed = 32L << 30;
    private readonly IRandomAccessSource _source;
    private readonly List<PackageEntry> _entries = new();

    public ZipPackageReader(IRandomAccessSource source, bool ownsSource = true) {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        OwnsSource = ownsSource;
        ParseCentralDirectory();
    }

    public bool OwnsSource { get; private set; }
    public IReadOnlyList<PackageEntry> Entries => _entries;

    public void Dispose() {
        if (OwnsSource) _source.Dispose();
        OwnsSource = false;
    }

    /// <summary>取一个逻辑内容流。目录返回空流；deflate 用 System.IO.Compression 解压。</summary>
    public Stream OpenLogical(PackageEntry entry) {
        if (entry == null) throw new ArgumentNullException(nameof(entry));
        if (entry.IsDirectory) return new MemoryStream(Array.Empty<byte>(), false);
        if (entry.Flags != 0 && ((entry.Flags & 0x1) != 0 || (entry.Flags & 0x40) != 0)) throw new InvalidDataException("不支持加密的 ZIP 条目");
        long dataOffset = GetDataOffset(entry);
        RangeStream compressed = new(_source, dataOffset, entry.CompressedSize);
        Stream raw;
        if (entry.CompressionMethod == 0) raw = compressed;
        else if (entry.CompressionMethod == 8) raw = new DeflateStream(compressed, CompressionMode.Decompress, leaveOpen: false);
        else throw new InvalidDataException($"不支持的 ZIP 压缩方法：{entry.CompressionMethod}（{entry.RawName}）");
        return new BoundedReadStream(raw, entry.LogicalSize, "ZIP 条目 " + entry.RawName + " ");
    }

    public byte[] ReadAll(PackageEntry entry, long maxBytes = 64L << 20) {
        using Stream stream = OpenLogical(entry);
        return StreamLimits.ReadAll(stream, maxBytes, "ZIP 条目 " + entry.RawName + " ");
    }

    private long GetDataOffset(PackageEntry entry) {
        long offset = entry.LocalHeaderOffset;
        if (offset < 0 || offset + 30 > _source.Length) throw new InvalidDataException("ZIP 本地文件头越界");
        byte[] header = new byte[30];
        _source.Read(offset, header, 0, 30);
        uint signature = ReadU32(header, 0);
        if (signature != LocalHeaderSignature) throw new InvalidDataException("ZIP 本地文件头签名无效");
        int nameLength = ReadU16(header, 26);
        int extraLength = ReadU16(header, 28);
        long dataOffset = offset + 30 + nameLength + extraLength;
        if (dataOffset < 0 || dataOffset + entry.CompressedSize > _source.Length) throw new InvalidDataException("ZIP 条目数据越过文件末尾");
        return dataOffset;
    }

    private void ParseCentralDirectory() {
        if (_source.Length < 22) throw new InvalidDataException("不是有效的 ZIP 文件");
        int tailLength = (int)Math.Min(_source.Length, 22 + 0xFFFF);
        byte[] tail = new byte[tailLength];
        _source.Read(_source.Length - tailLength, tail, 0, tailLength);
        long eocdOffset = -1;
        for (int i = tailLength - 22; i >= 0; i--) {
            if (ReadU32(tail, i) != EndOfCentralDirectorySignature) continue;
            int commentLength = ReadU16(tail, i + 20);
            if (i + 22 + commentLength == tailLength) {
                eocdOffset = _source.Length - tailLength + i;
                break;
            }
        }
        if (eocdOffset < 0) throw new InvalidDataException("找不到 ZIP 中央目录结束记录");

        byte[] eocd = new byte[22];
        _source.Read(eocdOffset, eocd, 0, 22);
        uint diskNumber = (uint)ReadU16(eocd, 4);
        uint cdDisk = (uint)ReadU16(eocd, 6);
        uint entriesOnDisk = (uint)ReadU16(eocd, 8);
        uint entriesTotal = (uint)ReadU16(eocd, 10);
        uint cdSize = ReadU32(eocd, 12);
        uint cdOffset = ReadU32(eocd, 16);
        bool zip64 = diskNumber == 0xFFFF || cdDisk == 0xFFFF || entriesOnDisk == 0xFFFF || entriesTotal == 0xFFFF || cdSize == 0xFFFFFFFF || cdOffset == 0xFFFFFFFF;
        if (!zip64 && (diskNumber != 0 || cdDisk != 0 || entriesOnDisk != entriesTotal))
            throw new InvalidDataException("不支持分卷 ZIP");
        if (zip64) {
            if (eocdOffset < 20) throw new InvalidDataException("Zip64 定位器缺失");
            byte[] locator = new byte[20];
            _source.Read(eocdOffset - 20, locator, 0, 20);
            if (ReadU32(locator, 0) != Zip64LocatorSignature) throw new InvalidDataException("Zip64 定位器签名无效");
            ulong zip64Offset = ReadU64(locator, 8);
            if (zip64Offset > (ulong)_source.Length || zip64Offset > long.MaxValue) throw new InvalidDataException("Zip64 中央目录偏移无效");
            if (zip64Offset + 56 > (ulong)_source.Length) throw new InvalidDataException("Zip64 结束记录越界");
            byte[] record = new byte[56];
            _source.Read((long)zip64Offset, record, 0, 56);
            if (ReadU32(record, 0) != Zip64EndOfCentralDirectorySignature) throw new InvalidDataException("Zip64 结束记录签名无效");
            if (ReadU32(record, 16) != 0 || ReadU32(record, 20) != 0) throw new InvalidDataException("不支持分卷 ZIP");
            entriesTotal = ToUInt32(ReadU64(record, 32));
            entriesOnDisk = ToUInt32(ReadU64(record, 24));
            cdSize = ToUInt32(ReadU64(record, 40));
            cdOffset = ToUInt32(ReadU64(record, 48));
        }
        if (entriesTotal > (uint)MaxEntries) throw new InvalidDataException($"ZIP 条目过多：{entriesTotal}");
        if (cdSize > MaxCentralDirectory) throw new InvalidDataException("ZIP 中央目录过大");
        if ((ulong)cdOffset + cdSize > (ulong)_source.Length) throw new InvalidDataException("ZIP 中央目录越过文件末尾");
        byte[] directory = new byte[(int)cdSize];
        _source.Read(cdOffset, directory, 0, directory.Length);
        int pos = 0;
        int ordinal = 0;
        ulong totalUncompressed = 0;
        while (pos < directory.Length && (uint)ordinal < entriesTotal) {
            if (pos + 46 > directory.Length) throw new InvalidDataException("ZIP 中央目录条目截断");
            if (ReadU32(directory, pos) != CentralHeaderSignature) throw new InvalidDataException("ZIP 中央目录条目签名无效");
            int flags = ReadU16(directory, pos + 8);
            int method = ReadU16(directory, pos + 10);
            uint crc = ReadU32(directory, pos + 16);
            ulong compressed = ReadU32(directory, pos + 20);
            ulong uncompressed = ReadU32(directory, pos + 24);
            int nameLength = ReadU16(directory, pos + 28);
            int extraLength = ReadU16(directory, pos + 30);
            int commentLength = ReadU16(directory, pos + 32);
            uint diskStart = (uint)ReadU16(directory, pos + 34);
            uint externalAttributes = ReadU32(directory, pos + 38);
            ulong localOffset = ReadU32(directory, pos + 42);
            int nameStart = pos + 46;
            int extraStart = nameStart + nameLength;
            int next = extraStart + extraLength + commentLength;
            if (next > directory.Length) throw new InvalidDataException("ZIP 中央目录条目长度异常");
            byte[] nameBytes = new byte[nameLength];
            Buffer.BlockCopy(directory, nameStart, nameBytes, 0, nameLength);
            if (uncompressed == 0xFFFFFFFF || compressed == 0xFFFFFFFF || localOffset == 0xFFFFFFFF || diskStart == 0xFFFF) {
                ParseZip64Extra(directory, extraStart, extraLength, ref uncompressed, ref compressed, ref localOffset, ref diskStart);
            }
            if (uncompressed > uint.MaxValue || compressed > uint.MaxValue || localOffset > long.MaxValue) throw new InvalidDataException("Zip64 字段超出支持范围");
            if (uncompressed > (ulong)long.MaxValue || compressed > (ulong)long.MaxValue) throw new InvalidDataException("ZIP 条目长度超出支持范围");
            if (diskStart != 0) throw new InvalidDataException("不支持分卷 ZIP");
            if (uncompressed > (ulong)MaxEntryUncompressed) throw new InvalidDataException($"ZIP 条目解压后过大：{uncompressed} B（{rawNameHint(nameBytes, flags)}）");
            totalUncompressed += uncompressed;
            if (totalUncompressed > (ulong)MaxTotalUncompressed) throw new InvalidDataException("ZIP 解压后总大小超出上限");
            if (uncompressed > (8UL << 20) && compressed > 0 && uncompressed > compressed * 2048UL)
                throw new InvalidDataException("ZIP 条目压缩比异常：" + rawNameHint(nameBytes, flags));
            string rawName = (flags & 0x800) != 0 ? Encoding.UTF8.GetString(nameBytes) : Encoding.GetEncoding(437).GetString(nameBytes);
            bool isDirectory = rawName.EndsWith("/", StringComparison.Ordinal);
            _entries.Add(new PackageEntry {
                Ordinal = ordinal++,
                RawName = rawName,
                IsDirectory = isDirectory,
                LogicalSize = (long)uncompressed,
                StoredSize = (long)compressed,
                CompressedSize = (long)compressed,
                Crc32 = crc,
                CompressionMethod = method,
                Flags = flags,
                LocalHeaderOffset = (long)localOffset,
                Transform = PackageTransform.None
            });
            if ((externalAttributes >> 16 & 0xF000) == 0xA000) throw new InvalidDataException("ZIP 中包含符号链接条目：" + rawName);
            pos = next;
        }
        if ((uint)ordinal < entriesTotal) throw new InvalidDataException("ZIP 中央目录缺少条目");
        if (pos != directory.Length) throw new InvalidDataException("ZIP 中央目录长度与条目声明不符");
    }

    private static string rawNameHint(byte[] nameBytes, int flags) {
        try { return (flags & 0x800) != 0 ? Encoding.UTF8.GetString(nameBytes) : Encoding.GetEncoding(437).GetString(nameBytes); }
        catch { return "?"; }
    }

    private static void ParseZip64Extra(byte[] directory, int start, int length, ref ulong uncompressed, ref ulong compressed, ref ulong localOffset, ref uint diskStart) {
        int pos = start;
        int end = start + length;
        while (pos + 4 <= end) {
            int id = ReadU16(directory, pos);
            int size = ReadU16(directory, pos + 2);
            pos += 4;
            if (pos + size > end) throw new InvalidDataException("ZIP 额外字段越界");
            if (id == 0x0001) {
                int cursor = pos;
                if (uncompressed == 0xFFFFFFFF) { uncompressed = ReadU64(directory, cursor); cursor += 8; }
                if (compressed == 0xFFFFFFFF) { compressed = ReadU64(directory, cursor); cursor += 8; }
                if (localOffset == 0xFFFFFFFF) { localOffset = ReadU64(directory, cursor); cursor += 8; }
                if (diskStart == 0xFFFF) { diskStart = ReadU32(directory, cursor); cursor += 4; }
                if (cursor > pos + size) throw new InvalidDataException("ZIP Zip64 额外字段不足");
                return;
            }
            pos += size;
        }
        throw new InvalidDataException("缺少 Zip64 额外字段");
    }

    private static uint ToUInt32(ulong value) {
        if (value > uint.MaxValue) throw new InvalidDataException("ZIP 数量超出支持范围");
        return (uint)value;
    }

    private static int ReadU16(byte[] data, int offset) {
        if (offset < 0 || offset + 2 > data.Length) throw new InvalidDataException("ZIP 数据截断");
        return data[offset] | data[offset + 1] << 8;
    }

    private static uint ReadU32(byte[] data, int offset) {
        if (offset < 0 || offset + 4 > data.Length) throw new InvalidDataException("ZIP 数据截断");
        return (uint)(data[offset] | data[offset + 1] << 8 | data[offset + 2] << 16 | data[offset + 3] << 24);
    }

    private static ulong ReadU64(byte[] data, int offset) {
        if (offset < 0 || offset + 8 > data.Length) throw new InvalidDataException("ZIP 数据截断");
        return (ulong)ReadU32(data, offset) | ((ulong)ReadU32(data, offset + 4) << 32);
    }
}
