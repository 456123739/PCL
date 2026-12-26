#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading;

namespace PCLCS.IncrementalUpdate;

/// <summary>
/// 以 HTTP Range 读取远程 ZIP/EAPK2 的字节源。服务器不支持 Range 时整包下载到临时文件作为回退（并校验哈希）。
/// 这是“在线更新只按需取变更文件”的关键：元数据和本次需要的内容分别按区间取。
/// </summary>
public sealed class HttpRangeSource : IRandomAccessSource {
    private static readonly HttpClient Client = CreateClient();

    private static HttpClient CreateClient() {
        HttpClient client = new(new HttpClientHandler {
            AllowAutoRedirect = true,
            AutomaticDecompression = System.Net.DecompressionMethods.None,
            UseCookies = false
        }) { Timeout = TimeSpan.FromMinutes(30) };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "PCL2/2.14.0.0 IncrementalUpdate");
        return client;
    }
    private readonly IReadOnlyList<string> _urls;
    private readonly CancellationToken _cancellation;
    private bool _rangeMode;
    private readonly long _length;
    private FileRandomAccessSource _fullSource;
    private string _tempPath;
    private readonly string _expectedSha1;
    private readonly Action<long, long> _progress;
    private readonly object _cacheLock = new();
    private long _cacheStart = -1;
    private byte[] _cache;
    private const int ReadAheadSize = 2 << 20;

    private HttpRangeSource(IReadOnlyList<string> urls, string expectedSha1, long expectedSize, Action<long, long> progress, CancellationToken cancellation) {
        _urls = urls;
        _expectedSha1 = expectedSha1;
        _cancellation = cancellation;
        _progress = progress;
        DownloadResult result = Probe(urls, expectedSize, expectedSha1, progress, cancellation);
        _rangeMode = result.RangeMode;
        _length = result.Length;
        _tempPath = result.TempPath;
        _fullSource = result.FullSource;
        ComputedSha1 = result.ComputedSha1;
    }

    public static string CurseForgeApiKey { get; set; } = "";
    public long Length => _length;
    public bool UsedFullDownload => !_rangeMode;
    public string ComputedSha1 { get; private set; }

    public static HttpRangeSource Open(IReadOnlyList<string> urls, string expectedSha1, long expectedSize,
        Action<long, long> progress = null, CancellationToken cancellation = default) {
        if (urls == null || urls.Count == 0) throw new ArgumentException("没有下载地址", nameof(urls));
        List<string> clean = new();
        foreach (string url in urls) if (!string.IsNullOrWhiteSpace(url) && !clean.Contains(url)) clean.Add(url);
        if (clean.Count == 0) throw new ArgumentException("没有有效的下载地址", nameof(urls));
        return new HttpRangeSource(clean, expectedSha1, expectedSize, progress, cancellation);
    }

    public void Read(long offset, byte[] buffer, int bufferOffset, int count) {
        if (offset < 0 || count < 0 || offset + count > _length) throw new EndOfStreamException("远程读取范围超出文件");
        if (count == 0) return;
        if (!_rangeMode) {
            _fullSource.Read(offset, buffer, bufferOffset, count);
            return;
        }
        lock (_cacheLock) {
            while (count > 0) {
                if (_cache == null || offset < _cacheStart || offset >= _cacheStart + _cache.Length) {
                    long blockStart = offset / ReadAheadSize * ReadAheadSize;
                    int blockLength = (int)Math.Min(ReadAheadSize, _length - blockStart);
                    byte[] block = new byte[blockLength];
                    ReadCachedRange(blockStart, block, 0, blockLength);
                    _cacheStart = blockStart;
                    _cache = block;
                }
                int cacheOffset = (int)(offset - _cacheStart);
                int take = Math.Min(count, _cache.Length - cacheOffset);
                Buffer.BlockCopy(_cache, cacheOffset, buffer, bufferOffset, take);
                offset += take;
                bufferOffset += take;
                count -= take;
            }
        }
    }

    private void ReadCachedRange(long offset, byte[] buffer, int bufferOffset, int count) {
        Exception last = null;
        for (int attempt = 0; attempt < 3; attempt++) {
            foreach (string url in _urls) {
                try {
                    ReadRange(url, offset, buffer, bufferOffset, count);
                    return;
                } catch (OperationCanceledException) {
                    throw;
                } catch (ThreadInterruptedException) {
                    throw;
                } catch (Exception ex) {
                    last = ex;
                }
            }
        }
        // Range 源可能在探针后失效，或后续镜像只支持完整 GET；逐个尝试整包并校验。
        foreach (string url in _urls) {
            DownloadResult fallback = null;
            try {
                fallback = DownloadFull(url, _length, _expectedSha1, _progress, _cancellation);
                if (fallback.Length != _length) throw new InvalidDataException("整包回退后的更新包大小与 Range 记录不符");
                fallback.FullSource.Read(offset, buffer, bufferOffset, count);
                _fullSource = fallback.FullSource;
                _tempPath = fallback.TempPath;
                _rangeMode = false;
                ComputedSha1 = fallback.ComputedSha1;
                fallback = null; // 文件所有权已移交给当前源
                return;
            } catch (OperationCanceledException) {
                throw;
            } catch (ThreadInterruptedException) {
                throw;
            } catch (Exception ex) {
                last = ex;
            } finally {
                if (fallback != null) {
                    fallback.FullSource?.Dispose();
                    try { if (!string.IsNullOrEmpty(fallback.TempPath)) File.Delete(fallback.TempPath); } catch { }
                }
            }
        }
        throw new InvalidDataException("读取远程更新包失败：" + (last?.Message ?? "未知网络错误"), last);
    }

    private void ReadRange(string url, long offset, byte[] buffer, int bufferOffset, int count) {
        using HttpRequestMessage request = new(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(offset, offset + count - 1);
        request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
        AddApiKey(request, url);
        using HttpResponseMessage response = Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, _cancellation).GetAwaiter().GetResult();
        if ((int)response.StatusCode != 206) {
            throw new InvalidDataException($"更新包服务器未按 Range 返回 206（状态 {(int)response.StatusCode}）：{url}");
        }
        ContentRangeHeaderValue contentRange = response.Content.Headers.ContentRange;
        if (contentRange == null || !contentRange.From.HasValue || contentRange.From.Value != offset ||
            !contentRange.HasLength || !contentRange.Length.HasValue || contentRange.Length.Value != _length)
            throw new InvalidDataException("更新包服务器返回了错误的 Range 区间：" + url);
        using Stream stream = response.Content.ReadAsStreamAsync().GetAwaiter().GetResult();
        int read = 0;
        while (read < count) {
            int n = stream.Read(buffer, bufferOffset + read, count - read);
            if (n <= 0) break;
            read += n;
        }
        if (read != count) throw new InvalidDataException("远程 Range 返回的字节数不足");
    }

    private static DownloadResult Probe(IReadOnlyList<string> urls, long expectedSize, string expectedSha1, Action<long, long> progress, CancellationToken cancellation) {
        Exception last = null;
        List<string> fullCandidates = new();
        DownloadResult rangeResult = null;
        foreach (string url in urls) {
            try {
                using HttpRequestMessage request = new(HttpMethod.Get, url);
                request.Headers.Range = new RangeHeaderValue(0, 0);
                request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
                AddApiKey(request, url);
                using HttpResponseMessage response = Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation).GetAwaiter().GetResult();
                int status = (int)response.StatusCode;
                if (status == 206) {
                    long total = ParseContentRangeTotal(response.Content.Headers.ContentRange);
                    if (expectedSize > 0 && expectedSize != total) throw new InvalidDataException($"更新包大小与资源记录不符：预期 {expectedSize}，实际 {total}");
                    if (rangeResult == null) rangeResult = new DownloadResult { RangeMode = true, Length = total };
                    continue;
                }
                if (status == 200) {
                    // 先记下这个源，继续尝试其余镜像是否支持 Range；全部不支持时才整包回退。
                    if (!fullCandidates.Contains(url)) fullCandidates.Add(url);
                    continue;
                }
                last = new InvalidDataException($"更新包服务器返回状态 {status}：{url}");
            } catch (OperationCanceledException) {
                throw;
            } catch (ThreadInterruptedException) {
                throw;
            } catch (Exception ex) {
                last = ex;
            }
        }
        if (rangeResult != null) return rangeResult;
        foreach (string fullCandidate in fullCandidates) {
            try {
                return DownloadFull(fullCandidate, expectedSize, expectedSha1, progress, cancellation);
            } catch (OperationCanceledException) {
                throw;
            } catch (ThreadInterruptedException) {
                throw;
            } catch (Exception ex) {
                last = ex;
            }
        }
        throw new InvalidDataException("无法访问在线更新包：" + (last?.Message ?? "未知网络错误"), last);
    }

    private static DownloadResult DownloadFull(string url, long expectedSize, string expectedSha1, Action<long, long> progress, CancellationToken cancellation) {
        // 整包落到独立临时文件；失败时清理，随后可继续尝试其他镜像。
        string temp = Path.Combine(Path.GetTempPath(), "pcl-update-" + Guid.NewGuid().ToString("N") + ".part");
        try {
            using HttpRequestMessage request = new(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
            AddApiKey(request, url);
            using HttpResponseMessage response = Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation).GetAwaiter().GetResult();
            int status = (int)response.StatusCode;
            if (status != 200) throw new InvalidDataException($"更新包服务器返回状态 {status}：{url}");
            long length = SaveFull(response, temp, expectedSize, expectedSha1, progress, cancellation, out string computedSha1);
            return new DownloadResult { RangeMode = false, Length = length, TempPath = temp, FullSource = new FileRandomAccessSource(temp), ComputedSha1 = computedSha1 };
        } catch {
            try { File.Delete(temp); } catch { }
            throw;
        }
    }

    private static void AddApiKey(HttpRequestMessage request, string url) {
        if (string.IsNullOrEmpty(CurseForgeApiKey)) return;
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri uri)) return;
        string host = uri.Host.TrimEnd('.');
        bool isCurseForgeHost = host.Equals("api.curseforge.com", StringComparison.OrdinalIgnoreCase) ||
                                host.Equals("forgecdn.net", StringComparison.OrdinalIgnoreCase) ||
                                host.EndsWith(".forgecdn.net", StringComparison.OrdinalIgnoreCase);
        if (isCurseForgeHost) request.Headers.TryAddWithoutValidation("x-api-key", CurseForgeApiKey);
    }

    private static long ParseContentRangeTotal(ContentRangeHeaderValue range) {
        if (range == null || !range.HasLength || !range.Length.HasValue) throw new InvalidDataException("服务器返回的 Content-Range 不完整");
        return range.Length.Value;
    }

    private static long SaveFull(HttpResponseMessage response, string temp, long expectedSize, string expectedSha1, Action<long, long> progress, CancellationToken cancellation, out string computedSha1) {
        long total = 0;
        string hash;
        using (FileStream file = new(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.SequentialScan)) {
            using Stream stream = response.Content.ReadAsStreamAsync().GetAwaiter().GetResult();
            using SHA1 sha1 = SHA1.Create();
            byte[] buffer = new byte[1 << 20];
            long totalLength = response.Content.Headers.ContentLength ?? -1;
            while (true) {
                cancellation.ThrowIfCancellationRequested();
                int read = stream.Read(buffer, 0, buffer.Length);
                if (read <= 0) break;
                total += read;
                if (expectedSize > 0 && total > expectedSize) throw new InvalidDataException("更新包大小超过资源记录");
                file.Write(buffer, 0, read);
                sha1.TransformBlock(buffer, 0, read, null, 0);
                progress?.Invoke(total, totalLength);
            }
            file.Flush(true);
            sha1.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            hash = UpdateHashing.Hex(sha1.Hash);
        }
        computedSha1 = hash;
        if (expectedSize > 0 && total != expectedSize) throw new InvalidDataException($"更新包大小不符：预期 {expectedSize}，实际 {total}");
        if (!string.IsNullOrEmpty(expectedSha1)) {
            string expectedAlgorithm = AlgorithmFromHash(expectedSha1);
            string actual = expectedAlgorithm == "sha1" ? hash : UpdateHashing.ComputeFileHash(temp, expectedAlgorithm);
            if (!UpdateHashing.EqualsHex(expectedSha1, actual)) throw new InvalidDataException($"更新包 {expectedAlgorithm} 校验失败");
        }
        return total;
    }

    private static string AlgorithmFromHash(string hash) {
        switch ((hash ?? "").Trim().Length) {
            case 32: return "md5";
            case 40: return "sha1";
            case 64: return "sha256";
            case 128: return "sha512";
            default: throw new InvalidDataException("更新包平台的哈希长度不受支持：" + (hash ?? "").Length);
        }
    }

    public void Dispose() {
        if (_fullSource != null) {
            _fullSource.Dispose();
            if (!string.IsNullOrEmpty(_tempPath)) {
                try { File.Delete(_tempPath); } catch { }
            }
        }
    }

    private sealed class DownloadResult {
        public bool RangeMode { get; set; }
        public long Length { get; set; }
        public string TempPath { get; set; }
        public FileRandomAccessSource FullSource { get; set; }
        public string ComputedSha1 { get; set; }
    }
}
