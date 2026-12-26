#nullable disable
using System;
using System.IO;
using System.Text;

namespace PCLCS.IncrementalUpdate;

/// <summary>Pulses Easier 的 JAR 去壳变换还原。JAR1 的输入来自第三方更新包，所有长度都先校验。</summary>
public static class JarTransform {
    private const long MaxJarSize = 2L << 30;
    private const int MaxEntries = 500000;

    public static byte[] Decode(byte[] blob) {
        if (blob == null) throw new ArgumentNullException(nameof(blob));
        if (blob.Length < 8 || blob[0] != (byte)'J' || blob[1] != (byte)'A' || blob[2] != (byte)'R' || blob[3] != (byte)'1')
            throw new InvalidDataException("jar 变换数据损坏");
        int pos = 4;
        uint count = ReadU32(blob, ref pos);
        if (count > MaxEntries) throw new InvalidDataException($"jar 条目过多：{count}");
        using MemoryStream output = new();
        for (uint i = 0; i < count; i++) {
            int gapLength = ReadLength(blob, ref pos, "jar gap");
            if (gapLength > 0) output.Write(blob, pos, gapLength);
            pos += gapLength;
            int headerLength = ReadLength(blob, ref pos, "jar header");
            if (headerLength <= 0) throw new InvalidDataException("jar 本地文件头为空");
            if (pos + headerLength > blob.Length) throw new InvalidDataException("jar header 越界");
            output.Write(blob, pos, headerLength);
            pos += headerLength;
            if (pos + 5 > blob.Length) throw new InvalidDataException("jar 变换数据截断");
            int method = blob[pos++];
            int rawLength = ReadLength(blob, ref pos, "jar raw");
            if (pos + rawLength > blob.Length) throw new InvalidDataException("jar raw 越界");
            if (method == 8) {
                byte[] raw = new byte[rawLength];
                Buffer.BlockCopy(blob, pos, raw, 0, rawLength);
                byte[] compressed = NativeCodecs.ZlibDeflateRaw(raw);
                output.Write(compressed, 0, compressed.Length);
            } else if (method == 0) {
                output.Write(blob, pos, rawLength);
            } else {
                throw new InvalidDataException($"jar 条目方法不支持：{method}");
            }
            pos += rawLength;
            if (output.Length > MaxJarSize) throw new InvalidDataException("jar 还原后超出上限");
        }
        int tailLength = ReadLength(blob, ref pos, "jar tail");
        if (pos + tailLength > blob.Length) throw new InvalidDataException("jar tail 越界");
        output.Write(blob, pos, tailLength);
        if (output.Length > MaxJarSize) throw new InvalidDataException("jar 还原后超出上限");
        return output.ToArray();
    }

    private static uint ReadU32(byte[] data, ref int pos) {
        if (pos + 4 > data.Length) throw new InvalidDataException("jar 变换数据截断");
        uint value = (uint)(data[pos] << 24 | data[pos + 1] << 16 | data[pos + 2] << 8 | data[pos + 3]);
        pos += 4;
        return value;
    }

    private static int ReadLength(byte[] data, ref int pos, string what) {
        uint value = ReadU32(data, ref pos);
        if (value > int.MaxValue) throw new InvalidDataException($"{what} 长度过大");
        return (int)value;
    }
}

/// <summary>Pulses Easier 的 MCA 去壳变换还原，逐字节可逆。</summary>
public static class McaTransform {
    private const int HeaderSize = 8192;
    private const int Sector = 4096;
    private const long MaxFileBytes = 1L << 30;
    private const int MaxRawChunk = 64 << 20;
    private const int MaxBlockCount = 1024;
    private const int MaxGapCount = 65536;

    public static byte[] Restore(byte[] blob) {
        if (blob == null || blob.Length < 5 || blob[0] != (byte)'M' || blob[1] != (byte)'C' || blob[2] != (byte)'A' || blob[3] != (byte)'R' || blob[4] != (byte)'1')
            throw new InvalidDataException("不是 mca 变换流");
        int pos = 5;
        if (blob.Length < pos + 8 + HeaderSize) throw new InvalidDataException("mca 变换流头部不完整");
        long fileLength = ReadU32(blob, ref pos);
        int count = (int)ReadU32(blob, ref pos);
        if (fileLength < HeaderSize || fileLength > MaxFileBytes) throw new InvalidDataException("mca 声明长度不合法");
        if (fileLength > Math.Max(1 << 20, (long)blob.Length * 64)) throw new InvalidDataException("mca 声明长度与数据量不符");
        if (count < 0 || count > MaxBlockCount) throw new InvalidDataException("mca 区块数过多");
        byte[] header = new byte[HeaderSize];
        Buffer.BlockCopy(blob, pos, header, 0, HeaderSize);
        pos += HeaderSize;
        var slots = new System.Collections.Generic.List<(int Index, int Start, int Sectors)>();
        for (int i = 0; i < 1024; i++) {
            uint off = (uint)(header[i * 4] << 24 | header[i * 4 + 1] << 16 | header[i * 4 + 2] << 8 | header[i * 4 + 3]);
            if (off == 0) continue;
            slots.Add((i, (int)(off >> 8) * Sector, (int)(off & 0xFF)));
        }
        if (slots.Count != count) throw new InvalidDataException($"mca 区块数不符：头部 {slots.Count} / 流 {count}");
        var spans = new (int Start, int Sectors, int Span)[slots.Count];
        for (int i = 0; i < slots.Count; i++) {
            (int _, int start, int sectors) = slots[i];
            long span = (long)(sectors == 0 ? 1 : sectors) * Sector;
            if (start < HeaderSize || span <= 0 || start + span > fileLength) throw new InvalidDataException("mca 扇区越界");
            spans[i] = (start, sectors, (int)span);
        }
        byte[] output = new byte[fileLength];
        Buffer.BlockCopy(header, 0, output, 0, HeaderSize);
        for (int i = 0; i < spans.Length; i++) {
            if (pos >= blob.Length) throw new InvalidDataException("mca 数据不完整");
            int ctype = blob[pos++];
            if (ctype != 1 && ctype != 2 && ctype != 3) throw new InvalidDataException("mca 压缩类型不支持");
            int rawLength = ReadVarint(blob, ref pos);
            if (rawLength < 0 || rawLength > MaxRawChunk || pos + rawLength > blob.Length) throw new InvalidDataException("mca 区块裸数据越界");
            byte[] raw = new byte[rawLength];
            Buffer.BlockCopy(blob, pos, raw, 0, rawLength);
            pos += rawLength;
            int tailLength = ReadVarint(blob, ref pos);
            if (tailLength < 0 || pos + tailLength > blob.Length || tailLength > spans[i].Span) throw new InvalidDataException("mca 扇区尾巴越界");
            byte[] payload;
            if (ctype == 1) payload = NativeCodecs.ZlibDeflateWindow(raw, 16 + 15);
            else if (ctype == 2) payload = NativeCodecs.ZlibDeflateWindow(raw, 15);
            else payload = raw;
            int recordLength = 1 + payload.Length; // length 包含类型字节
            if (4 + recordLength > spans[i].Span) throw new InvalidDataException("mca 区块超出扇区跨度（数据损坏）");
            int start = spans[i].Start;
            WriteU32(output, start, (uint)recordLength);
            output[start + 4] = (byte)ctype;
            Buffer.BlockCopy(payload, 0, output, start + 5, payload.Length);
            int used = 5 + payload.Length;
            if (tailLength > spans[i].Span - used) throw new InvalidDataException("mca 扇区尾巴超出跨度");
            if (tailLength > 0) Buffer.BlockCopy(blob, pos, output, start + used, tailLength);
            pos += tailLength;
        }
        int gapCount = ReadVarint(blob, ref pos);
        if (gapCount < 0 || gapCount > MaxGapCount) throw new InvalidDataException("mca 空洞数量过多");
        for (int i = 0; i < gapCount; i++) {
            int start = ReadVarint(blob, ref pos);
            int length = ReadVarint(blob, ref pos);
            if (start < 0 || length < 0 || (long)start + length > fileLength || pos + length > blob.Length) throw new InvalidDataException("mca 空洞越界");
            Buffer.BlockCopy(blob, pos, output, start, length);
            pos += length;
        }
        return output;
    }

    private static int ReadVarint(byte[] data, ref int pos) {
        ulong value = 0;
        int shift = 0;
        while (true) {
            if (pos >= data.Length) throw new InvalidDataException("mca 变长整数截断");
            byte b = data[pos++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) break;
            shift += 7;
            if (shift > 63) throw new InvalidDataException("mca 变长整数溢出");
        }
        if (value > int.MaxValue) throw new InvalidDataException("mca 长度过大");
        return (int)value;
    }

    private static uint ReadU32(byte[] data, ref int pos) {
        if (pos + 4 > data.Length) throw new InvalidDataException("mca 数据截断");
        uint value = (uint)(data[pos] << 24 | data[pos + 1] << 16 | data[pos + 2] << 8 | data[pos + 3]);
        pos += 4;
        return value;
    }

    private static void WriteU32(byte[] data, int pos, uint value) {
        data[pos] = (byte)(value >> 24);
        data[pos + 1] = (byte)(value >> 16);
        data[pos + 2] = (byte)(value >> 8);
        data[pos + 3] = (byte)value;
    }
}
