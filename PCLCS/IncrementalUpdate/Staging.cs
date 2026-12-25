#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;

namespace PCLCS.IncrementalUpdate;

/// <summary>校验并按需读取更新包内容到暂存目录。下载（index URL）由 PCL 的 LoaderDownload 负责，不在本类中。</summary>
public static class UpdateStager {
    /// <summary>
    /// 有签名时在写实例前完成完整性校验；v2 校验要求读取所有逻辑条目，但只有计划选中的包内条目会写入暂存。
    /// 无签名时仅读取选中条目。任何失败都会清理暂存。
    /// </summary>
    public static void VerifyAndStage(UpdatePackage package, UpdatePlan plan, Action<double> progress = null, CancellationToken cancellation = default) {
        if (package == null) throw new ArgumentNullException(nameof(package));
        if (plan == null) throw new ArgumentNullException(nameof(plan));
        if (!plan.CanApply) throw new InvalidOperationException("更新计划包含错误：" + string.Join("；", plan.Errors.Take(3)));
        Dictionary<string, PlanEntry> selected = new(StringComparer.Ordinal);
        package.ResetDecompressionBudget();
        foreach (PlanEntry entry in plan.Entries) {
            if (!entry.NeedsSource || entry.Target == null || entry.Target.Source != UpdateSourceKind.Package || entry.PackageEntry == null) continue;
            if (selected.ContainsKey(entry.PackageEntry.RawName)) throw new InvalidDataException("多个目标共用同一个包内条目：" + entry.PackageEntry.RawName);
            selected.Add(entry.PackageEntry.RawName, entry);
        }
        EnsureStageRoot(plan);
        long totalBytes = 0;
        List<PackageEntry> readEntries = new();
        if (package.HasSignature && package.SignatureVersion >= 2) {
            foreach (PackageEntry entry in package.Entries) {
                if (entry.RawName == "ea_manifest.json") continue;
                if (package.Format == UpdatePackageFormat.Eapk2 && entry.IsDirectory) continue;
                readEntries.Add(entry);
                totalBytes += Math.Max(0, entry.LogicalSize);
            }
        } else {
            foreach (PlanEntry entry in selected.Values) {
                readEntries.Add(entry.PackageEntry);
                totalBytes += Math.Max(0, entry.PackageEntry.LogicalSize);
            }
        }
        long processed = 0;
        try {
            if (package.HasSignature && package.SignatureVersion >= 2) {
                VerifyAndStageV2(package, plan, selected, readEntries, ref processed, totalBytes, progress, cancellation);
            } else if (package.HasSignature) {
                VerifyV1(package, plan, progress, cancellation);
                StageSelected(package, plan, selected, readEntries, ref processed, totalBytes, progress, cancellation);
            } else {
                package.SetSignatureResult(null, "未签名");
                StageSelected(package, plan, selected, readEntries, ref processed, totalBytes, progress, cancellation);
            }
            VerifyStaged(plan, cancellation, onlyPackage: true);
        } catch {
            ClearStage(plan);
            throw;
        }
        progress?.Invoke(1.0);
    }

    private static void VerifyV1(UpdatePackage package, UpdatePlan plan, Action<double> progress, CancellationToken cancellation) {
        if (package.Format == UpdatePackageFormat.Eapk2) throw new InvalidDataException("EAPK2 不支持 v1 签名，拒绝继续");
        List<(string Name, long Size, uint Crc)> entries = new();
        long total = 0;
        foreach (PackageEntry entry in package.Entries) {
            if (entry.RawName == "ea_manifest.json") continue;
            entries.Add((entry.RawName, entry.LogicalSize, entry.Crc32));
            total += Math.Max(0, entry.LogicalSize);
        }
        // v1 签名载荷只信任中央目录的 CRC/大小；先逐条读出逻辑内容并重算 CRC，防止“改内容但不改中央目录字段”。
        long processed = 0;
        try {
            foreach (PackageEntry entry in package.Entries) {
                if (entry.RawName == "ea_manifest.json") continue;
                cancellation.ThrowIfCancellationRequested();
                ReadEntry(package, entry, null, null, ref processed, total, progress, cancellation);
            }
        } catch (Exception ex) when (ex is InvalidDataException || ex is IOException) {
            package.SetSignatureResult(false, "完整性校验不通过（包内容与签名不符）");
            throw;
        }
        string payload = CanonicalJson.SignaturePayloadV1(package.Settings, package.Manifest, entries);
        string actual = UpdateHashing.ComputeHash(System.Text.Encoding.UTF8.GetBytes(payload), "sha256");
        if (!UpdateHashing.EqualsHex(actual, package.SignatureExpected)) {
            package.SetSignatureResult(false, "完整性校验不通过（包内容与签名不符）");
            throw new InvalidDataException(package.SignatureReason);
        }
        package.SetSignatureResult(true, "");
    }

    private static void VerifyAndStageV2(UpdatePackage package, UpdatePlan plan, Dictionary<string, PlanEntry> selected,
            List<PackageEntry> readEntries, ref long processed, long totalBytes, Action<double> progress, CancellationToken cancellation) {
        List<(string Name, long Size, string Hash)> signatures = new();
        foreach (PackageEntry entry in readEntries) {
            cancellation.ThrowIfCancellationRequested();
            string extraAlgorithm = null;
            PlanEntry selectedEntry = null;
            if (selected.TryGetValue(entry.RawName, out selectedEntry)) extraAlgorithm = ExpectedHashAlgorithm(selectedEntry);
            string stagePath = null;
            Stream output = null;
            try {
                if (selectedEntry != null && !entry.IsDirectory) {
                    stagePath = StagePath(plan, selectedEntry.RelativePath);
                    output = OpenStageOutput(stagePath, plan.StageDirectory, selectedEntry.RelativePath);
                }
                EntryDigest digest = ReadEntry(package, entry, output, extraAlgorithm, ref processed, totalBytes, progress, cancellation);
                if (selectedEntry != null && !entry.IsDirectory) VerifyDigest(entry, selectedEntry, digest);
                if (entry.IsDirectory && entry.LogicalSize != 0) throw new InvalidDataException("ZIP 目录条目长度非零：" + entry.RawName);
                signatures.Add((entry.RawName, digest.Size, digest.Sha1));
            } finally {
                output?.Dispose();
                if (stagePath != null && !File.Exists(stagePath)) { }
            }
            cancellation.ThrowIfCancellationRequested();
        }
        string payload = CanonicalJson.SignaturePayload(package.Settings, package.Manifest, signatures, true);
        string actual = UpdateHashing.ComputeHash(System.Text.Encoding.UTF8.GetBytes(payload), "sha256");
        if (!UpdateHashing.EqualsHex(actual, package.SignatureExpected)) {
            package.SetSignatureResult(false, "完整性校验不通过（包内容与签名不符）");
            throw new InvalidDataException(package.SignatureReason);
        }
        package.SetSignatureResult(true, "");
    }

    private static void StageSelected(UpdatePackage package, UpdatePlan plan, Dictionary<string, PlanEntry> selected,
            List<PackageEntry> readEntries, ref long processed, long totalBytes, Action<double> progress, CancellationToken cancellation) {
        foreach (PlanEntry planEntry in selected.Values) {
            cancellation.ThrowIfCancellationRequested();
            PackageEntry entry = planEntry.PackageEntry;
            if (entry.IsDirectory) throw new InvalidDataException("目标条目是目录：" + planEntry.RelativePath);
            string stagePath = StagePath(plan, planEntry.RelativePath);
            using FileStream output = OpenStageOutput(stagePath, plan.StageDirectory, planEntry.RelativePath);
            EntryDigest digest = ReadEntry(package, entry, output, ExpectedHashAlgorithm(planEntry), ref processed, totalBytes, progress, cancellation);
            VerifyDigest(entry, planEntry, digest);
        }
    }

    public static void EnsureStage(UpdatePlan plan) {
        if (plan == null) throw new ArgumentNullException(nameof(plan));
        EnsureStageRoot(plan);
    }

    /// <summary>下载前清理已损坏/过期的暂存文件，使 PCL 的断点续传与本地复用仍然安全。</summary>
    public static int PrepareDownloadStage(UpdatePlan plan) {
        if (plan == null) throw new ArgumentNullException(nameof(plan));
        EnsureStageRoot(plan);
        int removed = 0;
        foreach (PlanEntry entry in plan.Entries) {
            if (!entry.NeedsSource || entry.Target == null || entry.Target.Source != UpdateSourceKind.Download) continue;
            string path = StagePath(plan, entry.RelativePath);
            if (!File.Exists(path)) continue;
            if (StageEntryValid(entry, path)) continue;
            try { File.Delete(path); removed++; } catch { }
        }
        return removed;
    }

    private static bool StageEntryValid(PlanEntry entry, string path) {
        try {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
            if (entry.ExpectedSize >= 0 && new FileInfo(path).Length != entry.ExpectedSize) return false;
            if (string.IsNullOrEmpty(entry.ExpectedHash)) return true;
            string actual;
            switch (entry.ExpectedAlgorithm) {
                case "crc32": actual = UpdateHashing.Crc32File(path).ToString("x8"); break;
                case "sha1": actual = UpdateHashing.ComputeFileHash(path, "sha1"); break;
                case "sha256": actual = UpdateHashing.ComputeFileHash(path, "sha256"); break;
                case "sha512": actual = UpdateHashing.ComputeFileHash(path, "sha512"); break;
                case "blake2b": actual = UpdateHashing.ComputeFileHash(path, "blake2b"); break;
                case "md5": actual = UpdateHashing.ComputeFileHash(path, "md5"); break;
                default: return false;
            }
            return UpdateHashing.EqualsHex(actual, entry.ExpectedHash);
        } catch { return false; }
    }

    public static void VerifyStaged(UpdatePlan plan, CancellationToken cancellation = default, bool onlyPackage = false) {
        foreach (PlanEntry entry in plan.Entries) {
            cancellation.ThrowIfCancellationRequested();
            if (!entry.NeedsSource) continue;
            if (onlyPackage && entry.Target != null && entry.Target.Source != UpdateSourceKind.Package) continue;
            if (entry.Target == null) throw new InvalidDataException("计划条目缺少来源：" + entry.RelativePath);
            PathSafety.EnsureNoReparsePoint(plan.StageDirectory, entry.RelativePath);
            string stagePath = StagePath(plan, entry.RelativePath);
            if (!File.Exists(stagePath)) throw new FileNotFoundException("暂存文件不存在，可能下载未完成：" + entry.RelativePath, stagePath);
            if (entry.ExpectedSize >= 0) {
                long size = new FileInfo(stagePath).Length;
                if (size != entry.ExpectedSize) throw new InvalidDataException($"暂存文件大小不符：{entry.RelativePath}（预期 {entry.ExpectedSize}，实际 {size}）");
            }
            if (!string.IsNullOrEmpty(entry.ExpectedHash)) {
                string actual;
                if (entry.ExpectedAlgorithm == "crc32") actual = UpdateHashing.Crc32File(stagePath).ToString("x8");
                else if (entry.ExpectedAlgorithm == "sha1") actual = UpdateHashing.ComputeFileHash(stagePath, "sha1");
                else if (entry.ExpectedAlgorithm == "sha256") actual = UpdateHashing.ComputeFileHash(stagePath, "sha256");
                else if (entry.ExpectedAlgorithm == "sha512") actual = UpdateHashing.ComputeFileHash(stagePath, "sha512");
                else if (entry.ExpectedAlgorithm == "blake2b") actual = UpdateHashing.ComputeFileHash(stagePath, "blake2b");
                else if (entry.ExpectedAlgorithm == "md5") actual = UpdateHashing.ComputeFileHash(stagePath, "md5");
                else throw new InvalidDataException("未知的校验算法：" + entry.ExpectedAlgorithm);
                if (!UpdateHashing.EqualsHex(actual, entry.ExpectedHash))
                    throw new InvalidDataException($"暂存文件哈希不符：{entry.RelativePath}");
            }
        }
    }

    private static EntryDigest ReadEntry(UpdatePackage package, PackageEntry entry, Stream output, string extraAlgorithm,
            ref long processed, long totalBytes, Action<double> progress, CancellationToken cancellation) {
        using HashCapture capture = new(extraAlgorithm);
        using Stream input = package.OpenLogical(entry);
        byte[] buffer = new byte[1 << 20];
        long entryRead = 0;
        while (true) {
            cancellation.ThrowIfCancellationRequested();
            int read = input.Read(buffer, 0, buffer.Length);
            if (read <= 0) break;
            entryRead += read;
            if (entry.LogicalSize >= 0 && entryRead > entry.LogicalSize)
                throw new InvalidDataException("更新包条目实际长度超过声明：" + entry.RawName);
            capture.Update(buffer, 0, read);
            if (output != null) output.Write(buffer, 0, read);
            processed += read;
            if (progress != null && totalBytes > 0) progress(Math.Min(0.99, processed / (double)totalBytes));
        }
        if (output != null) output.Flush();
        EntryDigest digest = capture.Finish();
        if (digest.Size != entry.LogicalSize) throw new InvalidDataException($"更新包条目长度与声明不符：{entry.RawName}（声明 {entry.LogicalSize}，实际 {digest.Size}）");
        if (entry.Crc32 != 0 || package.Format == UpdatePackageFormat.Zip) {
            if (package.Format == UpdatePackageFormat.Zip && digest.Crc32 != entry.Crc32)
                throw new InvalidDataException($"ZIP 条目 CRC 校验失败：{entry.RawName}");
        }
        if (!string.IsNullOrEmpty(entry.Sha1) && !UpdateHashing.EqualsHex(digest.Sha1, entry.Sha1))
            throw new InvalidDataException($"包内条目 SHA1 校验失败：{entry.RawName}");
        return digest;
    }

    private static void VerifyDigest(PackageEntry packageEntry, PlanEntry planEntry, EntryDigest digest) {
        if (planEntry.ExpectedSize >= 0 && digest.Size != planEntry.ExpectedSize)
            throw new InvalidDataException($"包内文件大小不符：{planEntry.RelativePath}");
        if (string.IsNullOrEmpty(planEntry.ExpectedHash)) return;
        string actual;
        switch (planEntry.ExpectedAlgorithm) {
            case "crc32": actual = digest.Crc32.ToString("x8"); break;
            case "sha1": actual = digest.Sha1; break;
            case "sha256": actual = digest.Extra; break;
            case "sha512": actual = digest.Extra; break;
            case "blake2b": actual = digest.Extra; break;
            case "md5": actual = digest.Extra; break;
            default: throw new InvalidDataException("未知的校验算法：" + planEntry.ExpectedAlgorithm);
        }
        if (!UpdateHashing.EqualsHex(actual, planEntry.ExpectedHash))
            throw new InvalidDataException($"包内文件哈希不符：{planEntry.RelativePath}");
    }

    private static string ExpectedHashAlgorithm(PlanEntry entry) {
        if (string.IsNullOrEmpty(entry.ExpectedAlgorithm) || entry.ExpectedAlgorithm == "crc32") return null;
        return entry.ExpectedAlgorithm;
    }

    private static string StagePath(UpdatePlan plan, string relativePath) {
        return PathSafety.CombineWithin(plan.StageDirectory, relativePath);
    }

    private static FileStream OpenStageOutput(string path, string stageRoot, string relativePath) {
        PathSafety.EnsureNoReparsePoint(stageRoot, relativePath);
        string directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        if (Directory.Exists(path)) throw new InvalidDataException("暂存目标是一个目录：" + path);
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("暂存目标是符号链接：" + path);
        return new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.SequentialScan);
    }

    private static void EnsureStageRoot(UpdatePlan plan) {
        string baseDir = Path.Combine(plan.InstanceRoot, ".pcl-update");
        string stageDir = Path.Combine(baseDir, "stage");
        EnsureDirectoryChain(baseDir);
        EnsureDirectoryChain(stageDir);
        EnsureDirectoryChain(plan.StageDirectory);
    }

    private static void EnsureDirectoryChain(string path) {
        if (File.Exists(path)) throw new InvalidDataException("暂存目录被同名文件占用：" + path);
        if (Directory.Exists(path)) {
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("暂存目录是符号链接：" + path);
            return;
        }
        Directory.CreateDirectory(path);
        if (Directory.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("暂存目录是符号链接：" + path);
    }

    public static void ClearStage(UpdatePlan plan) {
        try {
            if (plan != null && !string.IsNullOrEmpty(plan.StageDirectory) && Directory.Exists(plan.StageDirectory)) {
                string full = Path.GetFullPath(plan.StageDirectory);
                string expectedPrefix = Path.GetFullPath(Path.Combine(plan.InstanceRoot, ".pcl-update", "stage", plan.PlanId + "-"));
                if (!full.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase)) return;
                if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0) return;
                Directory.Delete(full, true);
            }
        } catch { }
    }

    private sealed class HashCapture : IDisposable {
        private readonly SHA1 _sha1 = SHA1.Create();
        private readonly HashAlgorithm _extra;
        private readonly Blake2b128 _blake;
        private readonly string _extraAlgorithm;
        private uint _crc = 0xFFFFFFFF;
        private long _size;

        public HashCapture(string extraAlgorithm) {
            _extraAlgorithm = UpdateHashing.ParseAlgorithmAlias(extraAlgorithm);
            if (string.IsNullOrEmpty(extraAlgorithm) || _extraAlgorithm == "sha1" || _extraAlgorithm == "crc32") return;
            switch (_extraAlgorithm) {
                case "sha256": _extra = SHA256.Create(); break;
                case "sha512": _extra = SHA512.Create(); break;
                case "md5": _extra = MD5.Create(); break;
                case "blake2b": _blake = new Blake2b128(); break;
                default: throw new InvalidDataException("未知的校验算法：" + extraAlgorithm);
            }
        }

        public void Update(byte[] buffer, int offset, int count) {
            _sha1.TransformBlock(buffer, offset, count, null, 0);
            _extra?.TransformBlock(buffer, offset, count, null, 0);
            _blake?.Update(buffer, offset, count);
            for (int i = offset; i < offset + count; i++) {
                _crc = CrcTable[(_crc ^ buffer[i]) & 0xFF] ^ (_crc >> 8);
            }
            _size += count;
        }

        public EntryDigest Finish() {
            _sha1.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            _extra?.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            string extra = null;
            if (_extra != null) extra = UpdateHashing.Hex(_extra.Hash);
            else if (_blake != null) extra = UpdateHashing.Hex(_blake.Finish());
            return new EntryDigest {
                Size = _size,
                Sha1 = UpdateHashing.Hex(_sha1.Hash),
                Extra = extra,
                Crc32 = _crc ^ 0xFFFFFFFFU
            };
        }

        public void Dispose() {
            _sha1.Dispose();
            _extra?.Dispose();
            _blake?.Dispose();
        }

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
    }

    private sealed class EntryDigest {
        public long Size { get; set; }
        public string Sha1 { get; set; }
        public string Extra { get; set; }
        public uint Crc32 { get; set; }
    }
}
