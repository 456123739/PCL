#nullable disable
using System;
using System.IO;
using System.Threading;

namespace PCLCS.IncrementalUpdate;

/// <summary>支持随机读取的字节源：本地文件、内存、或 HTTP Range。</summary>
public interface IRandomAccessSource : IDisposable {
    long Length { get; }
    void Read(long offset, byte[] buffer, int bufferOffset, int count);
}

public sealed class FileRandomAccessSource : IRandomAccessSource {
    private readonly FileStream _stream;
    private readonly object _sync = new();

    public FileRandomAccessSource(string path) {
        _stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.RandomAccess);
        Length = _stream.Length;
    }

    public long Length { get; }

    public void Read(long offset, byte[] buffer, int bufferOffset, int count) {
        if (offset < 0 || count < 0 || offset + count > Length) throw new EndOfStreamException("读取范围超出文件");
        lock (_sync) {
            _stream.Seek(offset, SeekOrigin.Begin);
            int read = 0;
            while (read < count) {
                int n = _stream.Read(buffer, bufferOffset + read, count - read);
                if (n <= 0) throw new EndOfStreamException("文件被截断");
                read += n;
            }
        }
    }

    public void Dispose() => _stream.Dispose();
}

public sealed class MemoryRandomAccessSource : IRandomAccessSource {
    private readonly byte[] _data;
    public MemoryRandomAccessSource(byte[] data) { _data = data ?? throw new ArgumentNullException(nameof(data)); }
    public long Length => _data.LongLength;
    public void Read(long offset, byte[] buffer, int bufferOffset, int count) {
        if (offset < 0 || count < 0 || offset + count > _data.Length) throw new EndOfStreamException("读取范围超出内存数据");
        Buffer.BlockCopy(_data, (int)offset, buffer, bufferOffset, count);
    }
    public void Dispose() { }
}

/// <summary>从随机源截取的连续区间流，不拥有底层源。</summary>
public sealed class RangeStream : Stream {
    private readonly IRandomAccessSource _source;
    private readonly long _start;
    private readonly long _length;
    private long _position;

    public RangeStream(IRandomAccessSource source, long start, long length) {
        if (start < 0 || length < 0 || start + length > source.Length) throw new ArgumentOutOfRangeException(nameof(length));
        _source = source;
        _start = start;
        _length = length;
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _length;
    public override long Position { get => _position; set => _position = value; }

    public override int Read(byte[] buffer, int offset, int count) {
        if (_position >= _length) return 0;
        int take = (int)Math.Min(count, _length - _position);
        _source.Read(_start + _position, buffer, offset, take);
        _position += take;
        return take;
    }

    public override long Seek(long offset, SeekOrigin origin) {
        long target = origin switch {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => _length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        if (target < 0 || target > _length) throw new IOException("流定位超出范围");
        _position = target;
        return _position;
    }

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    protected override void Dispose(bool disposing) { base.Dispose(disposing); }
}


/// <summary>把逻辑条目流限制在其声明长度内；实际解压超出声明值时立即失败，避免压缩炸弹。</summary>
internal sealed class BoundedReadStream : Stream {
    private readonly Stream _inner;
    private readonly long _limit;
    private readonly string _name;
    private long _read;

    public BoundedReadStream(Stream inner, long limit, string name) {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _limit = Math.Max(0, limit);
        _name = name ?? "数据";
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => _limit;
    public override long Position { get => _read; set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count) {
        if (count <= 0) return 0;
        if (_read >= _limit) {
            if (_inner.ReadByte() >= 0) throw new InvalidDataException(_name + "实际解压长度超过声明长度");
            return 0;
        }
        int allowed = (int)Math.Min((long)count, _limit - _read);
        int read = _inner.Read(buffer, offset, allowed);
        if (read > 0) _read += read;
        return read;
    }

    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing) {
        if (disposing) _inner.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>把流完整读出，带长度上限，避免压缩炸弹或损坏索引导致巨量分配。</summary>
public static class StreamLimits {
    public static byte[] ReadAll(Stream stream, long maxBytes, string what = "数据") {
        using MemoryStream memory = new();
        byte[] buffer = new byte[1 << 20];
        long total = 0;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0) {
            total += read;
            if (total > maxBytes) throw new InvalidDataException($"{what}超过大小上限（{maxBytes} B）");
            memory.Write(buffer, 0, read);
        }
        return memory.ToArray();
    }
}
