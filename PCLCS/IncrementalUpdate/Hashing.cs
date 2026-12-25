#nullable disable
using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace PCLCS.IncrementalUpdate;

/// <summary>文件内容哈希与校验工具。</summary>
public static class UpdateHashing {
    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable() {
        uint[] table = new uint[256];
        for (uint i = 0; i < 256; i++) {
            uint c = i;
            for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320U ^ (c >> 1) : c >> 1;
            table[i] = c;
        }
        return table;
    }

    public static uint Crc32(byte[] data, int offset, int count) {
        uint crc = 0xFFFFFFFFU;
        for (int i = offset; i < offset + count; i++) crc = CrcTable[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFU;
    }

    public static uint Crc32(byte[] data) => Crc32(data, 0, data.Length);

    public static uint Crc32File(string path, long maxBytes = long.MaxValue) {
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        uint crc = 0xFFFFFFFFU;
        byte[] buffer = new byte[1 << 20];
        long left = maxBytes;
        while (left > 0) {
            int read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, left));
            if (read <= 0) break;
            for (int i = 0; i < read; i++) crc = CrcTable[(crc ^ buffer[i]) & 0xFF] ^ (crc >> 8);
            left -= read;
        }
        return crc ^ 0xFFFFFFFFU;
    }

    public static string ParseAlgorithmAlias(string algorithm) {
        if (string.IsNullOrWhiteSpace(algorithm)) return "sha1";
        switch (algorithm.Trim().ToLowerInvariant()) {
            case "sha1":
            case "sha-1":
                return "sha1";
            case "sha256":
            case "sha-256":
                return "sha256";
            case "sha512":
            case "sha-512":
                return "sha512";
            case "blake2b":
            case "blake2b128":
            case "blake2b-128":
                return "blake2b";
            case "md5":
                return "md5";
            default:
                return algorithm.Trim().ToLowerInvariant();
        }
    }

    public static int GetHashHexLength(string algorithm) {
        switch (ParseAlgorithmAlias(algorithm)) {
            case "sha1": return 40;
            case "sha256": return 64;
            case "sha512": return 128;
            case "blake2b": return 32;
            case "md5": return 32;
            default: return 40;
        }
    }

    public static string ComputeHash(byte[] data, string algorithm) {
        switch (ParseAlgorithmAlias(algorithm)) {
            case "sha1":
                using (SHA1 sha = SHA1.Create()) return Hex(sha.ComputeHash(data));
            case "sha256":
                using (SHA256 sha = SHA256.Create()) return Hex(sha.ComputeHash(data));
            case "sha512":
                using (SHA512 sha = SHA512.Create()) return Hex(sha.ComputeHash(data));
            case "blake2b":
                return Hex(Blake2b128.Compute(data));
            case "md5":
                using (MD5 md5 = MD5.Create()) return Hex(md5.ComputeHash(data));
            default:
                throw new NotSupportedException($"不支持的哈希算法：{algorithm}");
        }
    }

    public static string ComputeFileHash(string path, string algorithm) {
        string algo = ParseAlgorithmAlias(algorithm);
        if (algo == "blake2b") {
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
            return Hex(Blake2b128.Compute(stream));
        }
        using FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        if (algo == "sha1") {
            using SHA1 sha = SHA1.Create();
            byte[] buffer = new byte[1 << 20];
            int n;
            while ((n = file.Read(buffer, 0, buffer.Length)) > 0) sha.TransformBlock(buffer, 0, n, null, 0);
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return Hex(sha.Hash);
        }
        if (algo == "sha256") {
            using SHA256 sha = SHA256.Create();
            byte[] buffer = new byte[1 << 20];
            int n;
            while ((n = file.Read(buffer, 0, buffer.Length)) > 0) sha.TransformBlock(buffer, 0, n, null, 0);
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return Hex(sha.Hash);
        }
        if (algo == "sha512") {
            using SHA512 sha = SHA512.Create();
            byte[] buffer = new byte[1 << 20];
            int n;
            while ((n = file.Read(buffer, 0, buffer.Length)) > 0) sha.TransformBlock(buffer, 0, n, null, 0);
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return Hex(sha.Hash);
        }
        if (algo == "md5") {
            using MD5 md5 = MD5.Create();
            byte[] buffer = new byte[1 << 20];
            int n;
            while ((n = file.Read(buffer, 0, buffer.Length)) > 0) md5.TransformBlock(buffer, 0, n, null, 0);
            md5.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            return Hex(md5.Hash);
        }
        throw new NotSupportedException($"不支持的哈希算法：{algorithm}");
    }

    public static string ComputeStreamHash(Stream stream, string algorithm, out long size, byte[] buffer = null) {
        string algo = ParseAlgorithmAlias(algorithm);
        buffer ??= new byte[1 << 20];
        size = 0;
        if (algo == "blake2b") {
            using Blake2b128 hasher = new();
            int n;
            while ((n = stream.Read(buffer, 0, buffer.Length)) > 0) {
                hasher.Update(buffer, 0, n);
                size += n;
            }
            return Hex(hasher.Finish());
        }
        using HashAlgorithm hasher2 = algo switch {
            "sha1" => SHA1.Create(),
            "sha256" => SHA256.Create(),
            "sha512" => SHA512.Create(),
            "md5" => MD5.Create(),
            _ => throw new NotSupportedException($"不支持的哈希算法：{algorithm}")
        };
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0) {
            hasher2.TransformBlock(buffer, 0, read, null, 0);
            size += read;
        }
        hasher2.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Hex(hasher2.Hash);
    }

    public static string Hex(byte[] bytes) {
        StringBuilder builder = new(bytes.Length * 2);
        foreach (byte b in bytes) builder.Append(b.ToString("x2"));
        return builder.ToString();
    }

    public static bool EqualsHex(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    public static bool IsHex(string value) {
        if (string.IsNullOrEmpty(value)) return false;
        foreach (char c in value) {
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'))) return false;
        }
        return true;
    }
}

/// <summary>BLAKE2b-128（无密钥，16 字节输出），与 Pulses Easier 的 hashing.py 口径一致。</summary>
public sealed class Blake2b128 : IDisposable {
    private static readonly ulong[] Iv = {
        0x6a09e667f3bcc908UL, 0xbb67ae8584caa73bUL, 0x3c6ef372fe94f82bUL, 0xa54ff53a5f1d36f1UL,
        0x510e527fade682d1UL, 0x9b05688c2b3e6c1fUL, 0x1f83d9abfb41bd6bUL, 0x5be0cd19137e2179UL
    };
    private static readonly byte[] Sigma = {
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15,
        14, 10, 4, 8, 9, 15, 13, 6, 1, 12, 0, 2, 11, 7, 5, 3,
        11, 8, 12, 0, 5, 2, 15, 13, 10, 14, 3, 6, 7, 1, 9, 4,
        7, 9, 3, 1, 13, 12, 11, 14, 2, 6, 5, 10, 4, 0, 15, 8,
        9, 0, 5, 7, 2, 4, 10, 15, 14, 1, 11, 12, 6, 8, 3, 13,
        2, 12, 6, 10, 0, 11, 8, 3, 4, 13, 7, 5, 15, 14, 1, 9,
        12, 5, 1, 15, 14, 13, 4, 10, 0, 7, 6, 3, 9, 2, 8, 11,
        13, 11, 7, 14, 12, 1, 3, 9, 5, 0, 15, 4, 8, 6, 2, 10,
        6, 15, 14, 9, 11, 3, 0, 8, 12, 2, 13, 7, 1, 4, 10, 5,
        10, 2, 8, 4, 7, 6, 1, 5, 15, 11, 9, 14, 3, 12, 13, 0,
        0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15,
        14, 10, 4, 8, 9, 15, 13, 6, 1, 12, 0, 2, 11, 7, 5, 3
    };

    private readonly ulong[] _h = new ulong[8];
    private readonly byte[] _buffer = new byte[128];
    private int _bufferLength;
    private ulong _t0;
    private ulong _t1;
    private readonly int _outputLength;
    private bool _finished;

    public Blake2b128(int outputLength = 16) {
        if (outputLength < 1 || outputLength > 64) throw new ArgumentOutOfRangeException(nameof(outputLength));
        _outputLength = outputLength;
        Array.Copy(Iv, _h, 8);
        _h[0] ^= 0x01010000UL ^ (uint)outputLength;
    }

    public void Update(byte[] data, int offset, int count) {
        if (_finished) throw new InvalidOperationException("哈希已结束");
        while (count > 0) {
            if (_bufferLength == 128) {
                AddCounter(128);
                Compress(false);
                _bufferLength = 0;
            }
            int take = Math.Min(128 - _bufferLength, count);
            Buffer.BlockCopy(data, offset, _buffer, _bufferLength, take);
            _bufferLength += take;
            offset += take;
            count -= take;
        }
    }

    public byte[] Finish() {
        if (_finished) throw new InvalidOperationException("哈希已结束");
        _finished = true;
        AddCounter((ulong)_bufferLength);
        for (int i = _bufferLength; i < 128; i++) _buffer[i] = 0;
        Compress(true);
        byte[] result = new byte[_outputLength];
        for (int i = 0; i < _outputLength; i++) result[i] = (byte)(_h[i >> 3] >> ((i & 7) * 8));
        return result;
    }

    public void Dispose() { }

    public static byte[] Compute(byte[] data) {
        using Blake2b128 hasher = new();
        hasher.Update(data, 0, data.Length);
        return hasher.Finish();
    }

    public static byte[] Compute(Stream stream) {
        using Blake2b128 hasher = new();
        byte[] buffer = new byte[1 << 20];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0) hasher.Update(buffer, 0, read);
        return hasher.Finish();
    }

    private void AddCounter(ulong amount) {
        _t0 += amount;
        if (_t0 < amount) _t1++;
    }

    private void Compress(bool last) {
        ulong[] m = new ulong[16];
        ulong[] v = new ulong[16];
        for (int i = 0; i < 16; i++) {
            m[i] = 0;
            for (int j = 0; j < 8; j++) m[i] |= (ulong)_buffer[i * 8 + j] << (j * 8);
        }
        Array.Copy(_h, 0, v, 0, 8);
        Array.Copy(Iv, 0, v, 8, 8);
        v[12] ^= _t0;
        v[13] ^= _t1;
        if (last) v[14] = ~v[14];
        for (int round = 0; round < 12; round++) {
            int s = round * 16;
            G(v, 0, 4, 8, 12, m[Sigma[s + 0]], m[Sigma[s + 1]]);
            G(v, 1, 5, 9, 13, m[Sigma[s + 2]], m[Sigma[s + 3]]);
            G(v, 2, 6, 10, 14, m[Sigma[s + 4]], m[Sigma[s + 5]]);
            G(v, 3, 7, 11, 15, m[Sigma[s + 6]], m[Sigma[s + 7]]);
            G(v, 0, 5, 10, 15, m[Sigma[s + 8]], m[Sigma[s + 9]]);
            G(v, 1, 6, 11, 12, m[Sigma[s + 10]], m[Sigma[s + 11]]);
            G(v, 2, 7, 8, 13, m[Sigma[s + 12]], m[Sigma[s + 13]]);
            G(v, 3, 4, 9, 14, m[Sigma[s + 14]], m[Sigma[s + 15]]);
        }
        for (int i = 0; i < 8; i++) _h[i] ^= v[i] ^ v[i + 8];
    }

    private static void G(ulong[] v, int a, int b, int c, int d, ulong x, ulong y) {
        v[a] = v[a] + v[b] + x;
        v[d] = RotateRight(v[d] ^ v[a], 32);
        v[c] = v[c] + v[d];
        v[b] = RotateRight(v[b] ^ v[c], 24);
        v[a] = v[a] + v[b] + y;
        v[d] = RotateRight(v[d] ^ v[a], 16);
        v[c] = v[c] + v[d];
        v[b] = RotateRight(v[b] ^ v[c], 63);
    }

    private static ulong RotateRight(ulong value, int count) => (value >> count) | (value << (64 - count));
}
