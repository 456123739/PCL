#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Newtonsoft.Json.Linq;

namespace PCLCS.IncrementalUpdate;

/// <summary>Pulses Easier 的 EAPK2 分块容器读取器。</summary>
public sealed class Eapk2PackageReader : IDisposable {
    private static readonly byte[] Magic = { 0x45, 0x41, 0x50, 0x4B, 0x32, 0x0D, 0x0A, 0x1A, 0x0A };
    private const int FixedHead = 25;
    private const int MaxHeaderComp = 32 << 20;
    private const int MaxHeaderRaw = 64 << 20;
    private const int MaxBlockRaw = 512 << 20;
    private const int MaxBlockComp = 512 << 20;
    private const int MaxBlocks = 200000;
    private const int MaxEntries = 500000;
    private const long MaxLogicalSize = 2L << 30;
    private const long MaxTotalLogical = 32L << 30;
    private const long MaxTotalBlockRaw = 4L << 30;
    private const int MaxInlineTotal = 16 << 20;
    private const int MinBlockSize = 64 << 10;
    private const int MaxBlockSize = 512 << 20;
    private readonly IRandomAccessSource _source;
    private readonly List<PackageEntry> _entries = new();
    private readonly List<(int Comp, int Raw)> _blocks = new();
    private readonly List<long> _blockOffsets = new();
    private readonly Dictionary<string, string> _inline = new();
    private readonly long _dataStart = FixedHead;
    private int _blockSize = 64 << 20;
    private int _cacheIndex = -1;
    private byte[] _cache;
    private long _decompressedBytes;

    public Eapk2PackageReader(IRandomAccessSource source, bool ownsSource = true) {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        OwnsSource = ownsSource;
        try {
            ReadHeader();
        } catch {
            if (ownsSource) source.Dispose();
            throw;
        }
    }

    public bool OwnsSource { get; private set; }
    public string FormatVersion { get; private set; } = "";
    public IReadOnlyList<PackageEntry> Entries => _entries;
    public byte[] HeaderBytes { get; private set; }

    public void Dispose() {
        if (OwnsSource) _source.Dispose();
        OwnsSource = false;
    }

    public static bool IsEapk2(IRandomAccessSource source) {
        if (source.Length < FixedHead) return false;
        byte[] head = new byte[Magic.Length];
        source.Read(0, head, 0, head.Length);
        for (int i = 0; i < Magic.Length; i++) if (head[i] != Magic[i]) return false;
        return true;
    }

    /// <summary>每次暂存/验签开始前重置运行预算；重试不会继承上一次已完成的读取量。</summary>
    internal void ResetDecompressionBudget() {
        _decompressedBytes = 0;
    }

    private void ReadHeader() {
        if (_source.Length < FixedHead) throw new InvalidDataException("不是 EAPK2 容器");
        byte[] head = new byte[FixedHead];
        _source.Read(0, head, 0, head.Length);
        for (int i = 0; i < Magic.Length; i++) if (head[i] != Magic[i]) throw new InvalidDataException("不是 EAPK2 容器");
        long headerOffset = ReadU32(head, 9);
        long compLength = ReadU32(head, 13);
        long rawLength = ReadU32(head, 17);
        uint version = (uint)ReadU32(head, 21);
        if (version > 3) throw new InvalidDataException($"EAPK2 容器版本过新：{version}");
        FormatVersion = version.ToString();
        if (compLength <= 0 || rawLength <= 0) throw new InvalidDataException("EAPK2 索引块长度非正");
        if (compLength > MaxHeaderComp || rawLength > MaxHeaderRaw) throw new InvalidDataException("EAPK2 索引块超出资源上限");
        if (headerOffset < FixedHead || headerOffset + compLength > _source.Length) throw new InvalidDataException("EAPK2 索引块位置/长度越过文件");
        byte[] compressed = new byte[(int)compLength];
        _source.Read(headerOffset, compressed, 0, compressed.Length);
        byte[] raw;
        if (compressed.Length >= 4 && compressed[0] == 0x28 && compressed[1] == 0xB5 && compressed[2] == 0x2F && compressed[3] == 0xFD)
            raw = NativeCodecs.ZstdDecompress(compressed, (int)rawLength);
        else
            raw = compressed.Length == rawLength ? compressed : throw new InvalidDataException("EAPK2 索引块解压长度与声明不符");
        HeaderBytes = raw;
        JObject header;
        try {
            header = JObject.Parse(Encoding.UTF8.GetString(raw));
        } catch (Exception ex) {
            throw new InvalidDataException("EAPK2 索引不是合法 JSON", ex);
        }
        _blockSize = GetInt(header, "block_size", 64 << 20);
        if (_blockSize < MinBlockSize || _blockSize > MaxBlockSize) throw new InvalidDataException($"EAPK2 block_size 超出范围：{_blockSize}");
        JArray blocks = header["blocks"] as JArray ?? throw new InvalidDataException("EAPK2 blocks 不是数组");
        if (blocks.Count > MaxBlocks) throw new InvalidDataException("EAPK2 块数过多");
        long offset = _dataStart;
        long totalBlockRaw = 0;
        foreach (JToken token in blocks) {
            JArray pair = token as JArray;
            if (pair == null || pair.Count != 2) throw new InvalidDataException("EAPK2 块不是 [comp, raw]");
            int comp = ToInt(pair[0], "块压缩长度");
            int rawLen = ToInt(pair[1], "块原始长度");
            if (comp <= 0 || rawLen <= 0) throw new InvalidDataException("EAPK2 块长度非正");
            if (comp > MaxBlockComp || rawLen > MaxBlockRaw) throw new InvalidDataException("EAPK2 块超出上限");
            if (rawLen > _blockSize) throw new InvalidDataException("EAPK2 块原始长度超过 block_size");
            if (rawLen > Math.Max(32L << 20, (long)comp * 32768)) throw new InvalidDataException("EAPK2 块压缩比异常");
            if (offset + comp > _source.Length) throw new InvalidDataException("EAPK2 块越过文件末尾");
            totalBlockRaw += rawLen;
            _blocks.Add((comp, rawLen));
            _blockOffsets.Add(offset);
            offset += comp;
        }
        JObject inline = header["inline"] as JObject;
        int inlineTotal = 0;
        if (inline != null) {
            foreach (JProperty property in inline.Properties()) {
                byte[] data;
                try { data = Convert.FromBase64String(property.Value.ToString()); }
                catch (Exception ex) { throw new InvalidDataException("EAPK2 inline 数据不是 base64", ex); }
                inlineTotal += data.Length;
                if (inlineTotal > MaxInlineTotal) throw new InvalidDataException("EAPK2 内联数据总量超出上限");
                _inline[property.Name] = property.Value.ToString();
            }
        }
        JArray entries = header["entries"] as JArray ?? throw new InvalidDataException("EAPK2 entries 不是数组");
        if (entries.Count > MaxEntries) throw new InvalidDataException("EAPK2 条目过多");
        HashSet<string> seen = new(StringComparer.Ordinal);
        long totalLogical = 0;
        long totalStored = 0;
        for (int i = 0; i < entries.Count; i++) {
            JObject item = entries[i] as JObject ?? throw new InvalidDataException($"EAPK2 条目 {i} 不是对象");
            string name = item["name"]?.ToString();
            if (string.IsNullOrEmpty(name)) throw new InvalidDataException("EAPK2 条目名称非法");
            if (!seen.Add(name)) throw new InvalidDataException("EAPK2 条目重复：" + name);
            long size = ToLong(item["size"] ?? 0, name + " 的逻辑大小");
            long stored = ToLong(item["stored"] ?? 0, name + " 的存储大小");
            if (size < 0 || stored < 0 || size > MaxLogicalSize || stored > MaxLogicalSize) throw new InvalidDataException(name + " 的大小超出上限");
            totalLogical += size;
            if (totalLogical > MaxTotalLogical) throw new InvalidDataException("EAPK2 条目逻辑总大小超出上限");
            totalStored += stored;
            if (totalStored > MaxTotalLogical) throw new InvalidDataException("EAPK2 条目存储总大小超出上限");
            string transform = item["transform"]?.ToString();
            PackageTransform transform2;
            if (string.IsNullOrEmpty(transform)) transform2 = PackageTransform.None;
            else if (transform == "jar") transform2 = PackageTransform.Jar;
            else if (transform == "mca") transform2 = PackageTransform.Mca;
            else throw new InvalidDataException("EAPK2 未知变换：" + transform);
            bool isInline = item["inline"]?.Value<bool>() == true;
            string sha1 = item["sha1"]?.ToString();
            PackageEntry entry = new() {
                Ordinal = i,
                RawName = name,
                IsDirectory = name.EndsWith("/", StringComparison.Ordinal),
                LogicalSize = size,
                StoredSize = stored,
                Transform = transform2,
                Sha1 = sha1,
                Inline = isInline
            };
            if (isInline) {
                if (!_inline.TryGetValue(name, out string b64)) throw new InvalidDataException("EAPK2 内联条目缺数据：" + name);
                entry.InlineBase64 = b64;
                if (Convert.FromBase64String(b64).Length != size) throw new InvalidDataException("EAPK2 内联数据长度与声明不符：" + name);
            } else {
                if (transform2 == PackageTransform.None && stored != size) throw new InvalidDataException("EAPK2 未变换条目存储大小与逻辑大小不符：" + name);
                JArray chunks = item["chunks"] as JArray ?? throw new InvalidDataException("EAPK2 chunks 不是数组：" + name);
                long total = 0;
                foreach (JToken chunkToken in chunks) {
                    JArray chunk = chunkToken as JArray;
                    if (chunk == null || chunk.Count != 3) throw new InvalidDataException("EAPK2 chunk 结构错误：" + name);
                    int block = ToInt(chunk[0], "chunk 块号");
                    int off = ToInt(chunk[1], "chunk 偏移");
                    int length = ToInt(chunk[2], "chunk 长度");
                    if (block < 0 || block >= _blocks.Count) throw new InvalidDataException("EAPK2 chunk 块号越界：" + name);
                    if (off < 0 || length <= 0 || (long)off + length > _blocks[block].Raw) throw new InvalidDataException("EAPK2 chunk 越过块：" + name);
                    total += length;
                    entry.Chunks.Add(new PackageChunk { Block = block, Offset = off, Length = length });
                }
                if (total != stored) throw new InvalidDataException("EAPK2 chunks 总长与 stored 不符：" + name);
            }
            _entries.Add(entry);
        }
        // 条目 stored 可以被未选中或重叠条目任意抬高，不能作为解压预算依据。
        // 同时限制绝对 raw 总量和其相对整个容器的膨胀比，避免小包触发数 GB 解压。
        if (totalBlockRaw > MaxTotalBlockRaw) throw new InvalidDataException("EAPK2 块原始总大小超出上限");
        long allowedExpansion = _source.Length > long.MaxValue / 2048 ? long.MaxValue : _source.Length * 2048;
        if (totalBlockRaw > Math.Max(64L << 20, allowedExpansion))
            throw new InvalidDataException("EAPK2 块原始总大小相对容器大小异常");
    }

    public Stream OpenLogical(PackageEntry entry) {
        if (entry == null) throw new ArgumentNullException(nameof(entry));
        if (entry.Inline) return new BoundedReadStream(new MemoryStream(Convert.FromBase64String(entry.InlineBase64), false), entry.LogicalSize, "EAPK2 条目 " + entry.RawName + " ");
        if (entry.Transform != PackageTransform.None) {
            byte[] blob = ReadChunks(entry);
            byte[] decoded = entry.Transform == PackageTransform.Jar ? JarTransform.Decode(blob) : McaTransform.Restore(blob);
            if (decoded.LongLength != entry.LogicalSize) throw new InvalidDataException("EAPK2 变换后长度与声明不符：" + entry.RawName);
            return new BoundedReadStream(new MemoryStream(decoded, false), entry.LogicalSize, "EAPK2 条目 " + entry.RawName + " ");
        }
        return new BoundedReadStream(new Eapk2EntryStream(this, entry), entry.LogicalSize, "EAPK2 条目 " + entry.RawName + " ");
    }

    private byte[] ReadChunks(PackageEntry entry) {
        using MemoryStream memory = new();
        foreach (PackageChunk chunk in entry.Chunks) {
            byte[] block = GetBlock(chunk.Block);
            memory.Write(block, chunk.Offset, chunk.Length);
        }
        return memory.ToArray();
    }

    private byte[] GetBlock(int index) {
        if (index < 0 || index >= _blocks.Count) throw new InvalidDataException("EAPK2 块号越界：" + index);
        if (_cacheIndex == index && _cache != null) return _cache;
        (int comp, int raw) = _blocks[index];
        if (comp > MaxBlockComp || raw > MaxBlockRaw) throw new InvalidDataException("EAPK2 块超出上限");
        long nextBytes = _decompressedBytes + raw;
        long allowedExpansion = _source.Length > long.MaxValue / 2048 ? long.MaxValue : _source.Length * 2048;
        if (nextBytes > MaxTotalBlockRaw || nextBytes > Math.Max(64L << 20, allowedExpansion))
            throw new InvalidDataException("EAPK2 实际累计解压量超出预算（可能存在交替重复引用块）");
        _decompressedBytes = nextBytes;
        byte[] input = new byte[comp];
        _source.Read(_blockOffsets[index], input, 0, comp);
        byte[] output = NativeCodecs.ZstdDecompress(input, raw);
        _cacheIndex = index;
        _cache = output;
        return output;
    }

    private sealed class Eapk2EntryStream : Stream {
        private readonly Eapk2PackageReader _reader;
        private readonly PackageEntry _entry;
        private int _chunkIndex;
        private int _chunkOffset;
        private long _position;

        public Eapk2EntryStream(Eapk2PackageReader reader, PackageEntry entry) {
            _reader = reader;
            _entry = entry;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _entry.LogicalSize;
        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) {
            if (count <= 0 || _chunkIndex >= _entry.Chunks.Count) return 0;
            PackageChunk chunk = _entry.Chunks[_chunkIndex];
            byte[] block = _reader.GetBlock(chunk.Block);
            int available = chunk.Length - _chunkOffset;
            int take = Math.Min(count, available);
            Buffer.BlockCopy(block, chunk.Offset + _chunkOffset, buffer, offset, take);
            _chunkOffset += take;
            _position += take;
            if (_chunkOffset >= chunk.Length) {
                _chunkIndex++;
                _chunkOffset = 0;
            }
            return take;
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static int GetInt(JObject obj, string name, int fallback) {
        JToken token = obj[name];
        return token == null ? fallback : ToInt(token, name);
    }

    private static long ToLong(JToken token, string what) {
        if (token == null || token.Type != JTokenType.Integer) throw new InvalidDataException($"EAPK2 {what} 不是整数");
        return token.Value<long>();
    }

    private static int ToInt(JToken token, string what) {
        if (token == null || token.Type != JTokenType.Integer) throw new InvalidDataException($"EAPK2 {what} 不是整数");
        long value = token.Value<long>();
        if (value < int.MinValue || value > int.MaxValue) throw new InvalidDataException($"EAPK2 {what} 超出范围");
        return (int)value;
    }

    private static long ReadU32(byte[] data, int offset) {
        return (uint)(data[offset] << 24 | data[offset + 1] << 16 | data[offset + 2] << 8 | data[offset + 3]);
    }
}
