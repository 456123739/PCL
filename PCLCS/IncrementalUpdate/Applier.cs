#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Newtonsoft.Json;

namespace PCLCS.IncrementalUpdate;

/// <summary>日志中的一个文件操作。</summary>
public sealed class UpdateJournalOperation {
    public string RelativePath { get; set; } = "";
    /// <summary>Add / Modify / Delete / MergeKeys</summary>
    public string Kind { get; set; } = "";
    public bool OriginalExisted { get; set; }
    public string State { get; set; } = "Pending";
    public string BackupRelative { get; set; } = "";
    /// <summary>本操作独有的目标同目录临时文件，由日志登记，禁止使用固定共享名称。</summary>
    public string TemporaryRelative { get; set; } = "";
    /// <summary>回滚时使用的本操作独有恢复临时文件。</summary>
    public string RestoreRelative { get; set; } = "";
    /// <summary>开始备份前记录的本地文件 SHA1；执行前再次核对，防止计划期间或等待期间被改写。</summary>
    public string OriginalSha1 { get; set; } = "";
    /// <summary>MapExtract：地图缓存（相对实例）与压缩包内条目名。</summary>
    public string ArchiveSource { get; set; } = "";
    public string ArchiveEntryName { get; set; } = "";
    public long LogicalSize { get; set; }
    /// <summary>Pending / BackupReady / Installing / Installed / Deleting / Deleted / Restoring / Restored</summary>
}

/// <summary>一次应用事务的完整日志。</summary>
public sealed class UpdateJournal {
    public string Session { get; set; } = "";
    public string InstanceRoot { get; set; } = "";
    public string Phase { get; set; } = "installing";
    public string StageDirectory { get; set; } = "";
    public string ManifestTemp { get; set; } = "";
    public List<UpdateJournalOperation> Operations { get; set; } = new();
}

/// <summary>
/// 更新应用器。所有内容先进入暂存并完成校验；这里负责备份、原子替换、失败回滚与清单提交。
/// 这是唯一写实例内容的类。
/// </summary>
public static class UpdateApplier {
    private const string UpdateDirectory = ".pcl-update";
    private const string ManifestFileName = "manifest.json";
    private const string JournalFileName = "journal.json";
    private static readonly Encoding Latin1 = Encoding.GetEncoding(28591);

    public static ApplyReport Apply(UpdatePlan plan, Action<double> progress = null, CancellationToken cancellation = default) {
        if (plan == null) throw new ArgumentNullException(nameof(plan));
        if (!plan.CanApply) throw new InvalidOperationException("更新计划包含错误：" + string.Join("；", plan.Errors.Take(3)));
        string root = Path.GetFullPath(plan.InstanceRoot);
        using UpdateProcessLock processLock = UpdateProcessLock.Acquire(root);
        using ArchivePool archives = new();
        List<string> recoveryWarnings = UpdateApplier.Recover(root).ToList();
        UpdateStager.VerifyStaged(plan, cancellation);
        List<UpdateJournalOperation> operations = BuildOperations(plan, root, archives, out int mapSkipped);
        EnsureFreeSpace(plan, root, operations);
        string session = Guid.NewGuid().ToString("N");
        string workDir = Path.Combine(root, UpdateDirectory, "work", session);
        EnsureSafePathUnder(root, Path.Combine(UpdateDirectory, "work", session), true);
        Directory.CreateDirectory(workDir);
        UpdateJournal journal = new() {
            Session = session,
            InstanceRoot = root,
            Phase = "installing",
            StageDirectory = plan.StageDirectory,
            ManifestTemp = Path.Combine(workDir, "manifest.json"),
            Operations = operations
        };
        string journalPath = Path.Combine(workDir, JournalFileName);
        SaveJournal(journalPath, journal);
        bool committed = false;
        try {
            int index = 0;
            foreach (UpdateJournalOperation op in operations) {
                cancellation.ThrowIfCancellationRequested();
                ExecuteOperation(op, plan, root, workDir, journalPath, journal, archives, progress, operations.Count, index);
                index++;
                cancellation.ThrowIfCancellationRequested();
            }
            // 最终复核并生成清单（也顺便计算每个目标文件的 SHA1）。
            VerifyAppliedPlan(plan, root, operations);
            AppliedManifest manifest = BuildManifest(plan, root, operations);
            byte[] manifestBytes = SerializeManifest(manifest);
            WriteAtomic(journal.ManifestTemp, manifestBytes);
            // 在进入不可回滚的提交阶段前最后响应一次取消；一旦提交开始，取消请求不能再把状态改成已取消。
            cancellation.ThrowIfCancellationRequested();
            // 从这里开始属于“已安装”：一旦日志的 installed 阶段落盘，崩溃恢复只能向前完成。
            // 在写入该阶段之前就把 committed 置位，避免 installed 已落盘却进入回滚的中间态。
            committed = true;
            journal.Phase = "installed";
            SaveJournal(journalPath, journal);
            InstallManifest(root, journal.ManifestTemp);
            journal.Phase = "committed";
            SaveJournal(journalPath, journal);
            archives.Dispose();
            progress?.Invoke(1.0);
            CleanupWorkDirectory(root, workDir);
            try { if (!string.IsNullOrEmpty(journal.StageDirectory)) SafeDeleteDirectory(root, journal.StageDirectory, "stage"); } catch { }
            return new ApplyReport {
                Added = plan.AddCount,
                Modified = plan.ModifyCount,
                Deleted = plan.DeleteCount,
                Skipped = plan.SkipCount,
                Message = "更新完成",
                Warnings = recoveryWarnings,
                MapExtracted = operations.Count(o => o.Kind == "MapExtract"),
                MapSkipped = mapSkipped
            };
        } catch (OperationCanceledException) {
            RollbackOrThrow(root, workDir, journal, journalPath);
            throw;
        } catch (ThreadInterruptedException) {
            RollbackOrThrow(root, workDir, journal, journalPath);
            throw;
        } catch (Exception ex) {
            if (committed) throw;
            RollbackOrThrow(root, workDir, journal, journalPath);
            throw new InvalidOperationException("应用更新失败，已尝试回滚：" + ex.Message, ex);
        }
    }

    private static List<UpdateJournalOperation> BuildOperations(UpdatePlan plan, string root, ArchivePool archives, out int mapSkipped) {
        List<UpdateJournalOperation> operations = new();
        HashSet<string> seenTargets = new(StringComparer.OrdinalIgnoreCase);
        mapSkipped = 0;
        foreach (PlanEntry entry in plan.Entries) {
            if (entry.Change == UpdateChange.Delete) {
                string full = PathSafety.CombineWithin(root, entry.RelativePath);
                if (!File.Exists(full)) continue;
                VerifyLocalSnapshot(entry, full);
                if (!seenTargets.Add(entry.RelativePath)) throw new IOException("更新目标重复：" + entry.RelativePath);
                operations.Add(new UpdateJournalOperation {
                    RelativePath = entry.RelativePath,
                    Kind = "Delete",
                    OriginalExisted = true,
                    OriginalSha1 = entry.LocalSha1,
                    RestoreRelative = NewTemporaryRelative(entry.RelativePath, ".pcl_restore-")
                });
            } else if (entry.NeedsSource && (entry.Change == UpdateChange.Add || entry.Change == UpdateChange.Modify)) {
                string full = PathSafety.CombineWithin(root, entry.RelativePath);
                bool exists = File.Exists(full);
                if (entry.Change == UpdateChange.Add && exists) throw new IOException("目标文件在计划后出现，已中止：" + entry.RelativePath);
                if (entry.Change == UpdateChange.Modify && !exists) throw new IOException("目标文件在计划后消失，已中止：" + entry.RelativePath);
                if (exists) VerifyLocalSnapshot(entry, full);
                if (!seenTargets.Add(entry.RelativePath)) throw new IOException("更新目标重复：" + entry.RelativePath);
                operations.Add(new UpdateJournalOperation {
                    RelativePath = entry.RelativePath,
                    Kind = entry.Strategy == UpdateStrategy.MergeKeys ? "MergeKeys" : (entry.Change == UpdateChange.Add ? "Add" : "Modify"),
                    OriginalExisted = exists,
                    OriginalSha1 = entry.LocalSha1,
                    TemporaryRelative = NewTemporaryRelative(entry.RelativePath, ".pcl_new-"),
                    RestoreRelative = NewTemporaryRelative(entry.RelativePath, ".pcl_restore-")
                });
            }
        }
        // 地图压缩包属于同一事务：按存档策略枚举解压目标，随后逐文件备份并应用。
        PolicyGroup mapPolicy = null;
        bool extractMaps = plan.Policies.MapExtract &&
                           plan.Policies.Groups.TryGetValue("saves", out mapPolicy) && mapPolicy.Enabled;
        UpdateStrategy mapStrategy = mapPolicy?.Strategy ?? UpdateStrategy.SkipSame;
        bool overwriteMaps = extractMaps && mapStrategy != UpdateStrategy.SkipSame && mapStrategy != UpdateStrategy.MergeKeys;
        foreach (PlanEntry entry in plan.Entries) {
            if (!entry.NeedsSource || entry.Target == null || !entry.Target.MapArchive) continue;
            if (entry.Change != UpdateChange.Add && entry.Change != UpdateChange.Modify) continue;
            if (!extractMaps) continue;
            ZipPackageReader zip = archives.Get(plan, entry.RelativePath);
            foreach (PackageEntry archiveEntry in zip.Entries) {
                if (archiveEntry.IsDirectory) continue;
                string relative = PathSafety.NormalizeRelative(archiveEntry.RawName);
                string extractRelative = "saves/" + relative;
                string full = PathSafety.CombineWithin(root, extractRelative);
                PathSafety.EnsureNoReparsePoint(root, extractRelative);
                if (Directory.Exists(full)) throw new IOException("地图解压目标是目录：" + extractRelative);
                bool exists = File.Exists(full);
                if (overwriteMaps && plan.MapLocalSha1.TryGetValue(extractRelative, out string plannedMissingSha1) && !exists)
                    throw new IOException("地图文件在计划生成后被删除，请重新计算更新计划：" + extractRelative);
                if (exists) {
                    long localSize = new FileInfo(full).Length;
                    if ((mapStrategy == UpdateStrategy.SkipSame || mapStrategy == UpdateStrategy.MergeKeys) ||
                        (localSize == archiveEntry.LogicalSize && UpdateHashing.Crc32File(full) == archiveEntry.Crc32)) {
                        mapSkipped++;
                        continue;
                    }
                    if (overwriteMaps) {
                        if (!plan.MapLocalSha1.TryGetValue(extractRelative, out string plannedMapSha1))
                            throw new IOException("地图文件在计划生成后新增，已中止覆盖：" + extractRelative);
                        string currentMapSha1 = UpdateHashing.ComputeFileHash(full, "sha1");
                        if (!UpdateHashing.EqualsHex(currentMapSha1, plannedMapSha1))
                            throw new IOException("地图文件在计划生成后发生变化，已中止覆盖：" + extractRelative);
                    }
                }
                if (!seenTargets.Add(extractRelative)) throw new IOException("地图条目与更新目标冲突或重复：" + extractRelative);
                operations.Add(new UpdateJournalOperation {
                    RelativePath = extractRelative,
                    Kind = "MapExtract",
                    OriginalExisted = exists,
                    OriginalSha1 = exists ? UpdateHashing.ComputeFileHash(full, "sha1") : "",
                    ArchiveSource = entry.RelativePath,
                    ArchiveEntryName = archiveEntry.RawName,
                    LogicalSize = archiveEntry.LogicalSize,
                    TemporaryRelative = NewTemporaryRelative(extractRelative, ".pcl_new-"),
                    RestoreRelative = NewTemporaryRelative(extractRelative, ".pcl_restore-")
                });
            }
        }
        return operations;
    }

    private static void ExecuteOperation(UpdateJournalOperation op, UpdatePlan plan, string root, string workDir,
            string journalPath, UpdateJournal journal, ArchivePool archives, Action<double> progress, int total, int index) {
        string target = PathSafety.CombineWithin(root, op.RelativePath);
        PathSafety.EnsureNoReparsePoint(root, op.RelativePath);
        if (Directory.Exists(target)) throw new IOException("目标是目录：" + op.RelativePath);
        if (op.OriginalExisted && !File.Exists(target)) throw new IOException("目标文件不存在：" + op.RelativePath);
        if (!op.OriginalExisted && File.Exists(target)) throw new IOException("目标文件已存在：" + op.RelativePath);
        if (op.OriginalExisted && !string.IsNullOrEmpty(op.OriginalSha1)) {
            string actualSha1 = UpdateHashing.ComputeFileHash(target, "sha1");
            if (!UpdateHashing.EqualsHex(actualSha1, op.OriginalSha1))
                throw new IOException("本地文件在计划或等待期间发生变化，已中止：" + op.RelativePath);
        }
        op.BackupRelative = "backup/" + op.RelativePath;
        string backup = PathSafety.CombineWithin(workDir, op.BackupRelative);

        if (op.OriginalExisted) {
            Directory.CreateDirectory(Path.GetDirectoryName(backup) ?? workDir);
            if (File.Exists(backup)) throw new IOException("备份文件已存在：" + op.BackupRelative);
            try {
                File.Copy(target, backup, false);
            } catch {
                try { if (File.Exists(backup)) File.Delete(backup); } catch { }
                throw;
            }
            op.State = "BackupReady";
            SaveJournal(journalPath, journal);
        }

        if (op.Kind == "Delete") {
            op.State = "Deleting";
            SaveJournal(journalPath, journal);
            File.Delete(target);
            op.State = "Deleted";
            SaveJournal(journalPath, journal);
            Report(progress, total, index + 1);
            return;
        }

        if (op.Kind == "MapExtract") {
            ExecuteMapExtract(op, plan, root, archives, journalPath, journal, progress, total, index);
            return;
        }
        PlanEntry planEntry = plan.Entries.FirstOrDefault(e => e.RelativePath.Equals(op.RelativePath, StringComparison.OrdinalIgnoreCase) && e.NeedsSource);
        if (planEntry == null) throw new InvalidOperationException("找不到计划操作：" + op.RelativePath);
        PathSafety.EnsureNoReparsePoint(plan.StageDirectory, op.RelativePath);
        string stage = PathSafety.CombineWithin(plan.StageDirectory, op.RelativePath);
        if (!File.Exists(stage)) throw new FileNotFoundException("暂存文件不存在：" + op.RelativePath, stage);
        if ((File.GetAttributes(stage) & FileAttributes.ReparsePoint) != 0) throw new IOException("暂存文件是符号链接：" + op.RelativePath);
        if (string.IsNullOrEmpty(op.TemporaryRelative)) throw new InvalidDataException("更新操作缺少独立临时路径：" + op.RelativePath);
        string temporary = PathSafety.CombineWithin(root, op.TemporaryRelative);
        PathSafety.EnsureNoReparsePoint(root, op.TemporaryRelative);
        string parent = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

        Dictionary<string, string> savedKeys = null;
        byte[] newBytes = null;
        if (op.Kind == "MergeKeys") {
            if (new FileInfo(stage).Length > 64L << 20 || (File.Exists(target) && new FileInfo(target).Length > 64L << 20))
                throw new IOException("键位合并文件过大：" + op.RelativePath);
            savedKeys = op.OriginalExisted ? ReadKeybindLines(File.ReadAllBytes(target)) : new Dictionary<string, string>(StringComparer.Ordinal);
            newBytes = MergeKeybindBytes(File.ReadAllBytes(stage), savedKeys);
        }
        // 写临时文件；对 MergeKeys 使用合并后的字节。
        using (FileStream output = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.SequentialScan)) {
            if (op.Kind == "MergeKeys") output.Write(newBytes, 0, newBytes.Length);
            else {
                using FileStream input = new(stage, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
                input.CopyTo(output, 1 << 20);
            }
            output.Flush(true);
        }

        op.State = "Installing";
        SaveJournal(journalPath, journal);
        if (File.Exists(target)) File.Replace(temporary, target, null, true);
        else File.Move(temporary, target);
        if (op.Kind == "MergeKeys" && savedKeys != null && savedKeys.Count > 0) {
            Dictionary<string, string> actual = ReadKeybindLines(File.ReadAllBytes(target));
            foreach (KeyValuePair<string, string> pair in savedKeys) {
                if (!actual.TryGetValue(pair.Key, out string value) || value != pair.Value)
                    throw new InvalidDataException("保留键位校验失败：" + pair.Key);
            }
        }
        op.State = "Installed";
        SaveJournal(journalPath, journal);
        Report(progress, total, index + 1);
    }

    private static void ExecuteMapExtract(UpdateJournalOperation op, UpdatePlan plan, string root, ArchivePool archives,
            string journalPath, UpdateJournal journal, Action<double> progress, int total, int index) {
        if (string.IsNullOrEmpty(op.ArchiveSource)) throw new InvalidDataException("地图提取操作缺少压缩包来源：" + op.RelativePath);
        string target = PathSafety.CombineWithin(root, op.RelativePath);
        if (string.IsNullOrEmpty(op.TemporaryRelative)) throw new InvalidDataException("地图提取操作缺少独立临时路径：" + op.RelativePath);
        string temporary = PathSafety.CombineWithin(root, op.TemporaryRelative);
        PathSafety.EnsureNoReparsePoint(root, op.TemporaryRelative);
        string parent = Path.GetDirectoryName(target);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        ZipPackageReader zip = archives.Get(plan, op.ArchiveSource);
        PackageEntry archiveEntry = zip.Entries.FirstOrDefault(e => !e.IsDirectory && e.RawName == op.ArchiveEntryName);
        if (archiveEntry == null) throw new InvalidDataException("地图压缩包中找不到条目：" + op.ArchiveEntryName);
        bool moved = false;
        try {
            using (Stream input = zip.OpenLogical(archiveEntry))
            using (FileStream output = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.SequentialScan)) {
                input.CopyTo(output, 1 << 20);
                output.Flush(true);
            }
            if (new FileInfo(temporary).Length != archiveEntry.LogicalSize)
                throw new InvalidDataException("地图条目解压大小不符：" + op.RelativePath);
            if (UpdateHashing.Crc32File(temporary) != archiveEntry.Crc32)
                throw new InvalidDataException("地图条目 CRC 校验失败：" + op.RelativePath);
            op.State = "Installing";
            SaveJournal(journalPath, journal);
            if (File.Exists(target)) File.Replace(temporary, target, null, true);
            else File.Move(temporary, target);
            moved = true;
            op.State = "Installed";
            SaveJournal(journalPath, journal);
            Report(progress, total, index + 1);
        } finally {
            if (!moved) {
                try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
            }
        }
    }

    private static void Report(Action<double> progress, int total, int done) {
        if (progress != null && total > 0) progress(Math.Min(0.9, done / (double)total * 0.9));
    }

    private static void VerifyAppliedPlan(UpdatePlan plan, string root, List<UpdateJournalOperation> operations) {
        HashSet<string> installed = new(operations.Where(o => o.Kind != "Delete" && o.State == "Installed").Select(o => o.RelativePath), StringComparer.OrdinalIgnoreCase);
        foreach (PlanEntry entry in plan.Entries) {
            if (!entry.NeedsSource || !installed.Contains(entry.RelativePath)) continue;
            string target = PathSafety.CombineWithin(root, entry.RelativePath);
            if (!File.Exists(target)) throw new IOException("应用后文件缺失：" + entry.RelativePath);
            if (entry.Strategy == UpdateStrategy.MergeKeys) continue; // 合并结果必然与源哈希不同，已在写入时核对键位
            if (string.IsNullOrEmpty(entry.ExpectedHash)) continue;
            string actual = entry.ExpectedAlgorithm == "crc32"
                ? UpdateHashing.Crc32File(target).ToString("x8")
                : UpdateHashing.ComputeFileHash(target, entry.ExpectedAlgorithm);
            if (!UpdateHashing.EqualsHex(actual, entry.ExpectedHash)) throw new InvalidDataException("应用后哈希校验失败：" + entry.RelativePath);
            if (entry.ExpectedSize >= 0 && new FileInfo(target).Length != entry.ExpectedSize)
                throw new InvalidDataException("应用后大小校验失败：" + entry.RelativePath);
        }
    }

    private static AppliedManifest BuildManifest(UpdatePlan plan, string root, List<UpdateJournalOperation> operations) {
        AppliedManifest manifest = new() {
            Schema = "1",
            UpdatedAt = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
            Source = plan.Package,
            Files = new Dictionary<string, AppliedManifestFile>(StringComparer.OrdinalIgnoreCase)
        };
        // 只记录“新版本目标中当前确实存在”的文件；被策略跳过但保留的本地文件也记录当前哈希，
        // 以便下次继续识别它；包中已移除的旧文件不会凭空复活。
        foreach (PlanEntry entry in plan.Entries) {
            PackageFile file = entry.Target;
            if (file == null || !entry.IncludeInManifest) continue;
            if (PathSafety.IsProtected(file.RelativePath, plan.InstanceName)) continue;
            string target;
            try {
                target = PathSafety.CombineWithin(root, file.RelativePath);
                if (!File.Exists(target)) continue;
            } catch { continue; }
            try {
                string sha1 = UpdateHashing.ComputeFileHash(target, "sha1");
                manifest.Files[file.RelativePath] = new AppliedManifestFile {
                    Sha1 = sha1,
                    Size = new FileInfo(target).Length
                };
            } catch {
                // 单个文件读取失败不应在写入完成后把整次更新回滚；不把它记为受管文件。
            }
        }
        return manifest;
    }

    private static byte[] SerializeManifest(AppliedManifest manifest) => Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(manifest, Formatting.Indented));

    private static void InstallManifest(string root, string manifestTemp) {
        byte[] bytes = File.ReadAllBytes(manifestTemp);
        string target = Path.Combine(root, UpdateDirectory, ManifestFileName);
        WriteAtomic(target, bytes);
    }

    private static void SaveJournal(string path, UpdateJournal journal) {
        WriteAtomic(path, Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(journal, Formatting.Indented)));
    }

    private static void WriteAtomic(string path, byte[] data) {
        string directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        string temporary = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try {
            using (FileStream stream = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.SequentialScan)) {
                stream.Write(data, 0, data.Length);
                stream.Flush(true);
            }
            if (File.Exists(path)) File.Replace(temporary, path, null, true);
            else File.Move(temporary, path);
        } finally {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch { }
        }
    }

    internal static void EnsureSafeUpdateDirectory(string root) {
        string updateDir = Path.Combine(root, UpdateDirectory);
        if (File.Exists(updateDir)) throw new IOException(".pcl-update 被文件占用");
        if (Directory.Exists(updateDir) && (File.GetAttributes(updateDir) & FileAttributes.ReparsePoint) != 0)
            throw new IOException(".pcl-update 是符号链接");
        Directory.CreateDirectory(updateDir);
    }

    private static void EnsureSafePathUnder(string root, string relative, bool directory) {
        string full = Path.GetFullPath(Path.Combine(root, relative));
        string prefix = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) throw new IOException("路径越过实例：" + relative);
        if (File.Exists(full)) throw new IOException("目标路径被文件占用：" + full);
        if (Directory.Exists(full) && (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0) throw new IOException("路径是符号链接：" + full);
    }

    private static void VerifyLocalSnapshot(PlanEntry entry, string full) {
        if (string.IsNullOrEmpty(entry.LocalSha1)) return;
        string actual = UpdateHashing.ComputeFileHash(full, "sha1");
        if (!UpdateHashing.EqualsHex(actual, entry.LocalSha1))
            throw new IOException("本地文件在计划生成后发生变化，请重新计算更新计划：" + entry.RelativePath);
    }

    private static void EnsureFreeSpace(UpdatePlan plan, string root, List<UpdateJournalOperation> operations) {
        long required = plan.WriteBytes;
        foreach (PlanEntry entry in plan.Entries) {
            if (entry.Change == UpdateChange.Modify || entry.Change == UpdateChange.Delete) {
                string full = PathSafety.CombineWithin(root, entry.RelativePath);
                if (File.Exists(full)) required += new FileInfo(full).Length;
            }
        }
        foreach (UpdateJournalOperation op in operations) {
            if (op.Kind != "MapExtract") continue;
            required += Math.Max(0, op.LogicalSize);
            string full = PathSafety.CombineWithin(root, op.RelativePath);
            if (File.Exists(full)) required += new FileInfo(full).Length;
        }
        required += 16L << 20;
        try {
            string driveRoot = Path.GetPathRoot(root);
            if (string.IsNullOrEmpty(driveRoot)) return;
            DriveInfo drive = new(driveRoot);
            if (!drive.IsReady) return;
            if (drive.AvailableFreeSpace < required)
                throw new IOException($"磁盘空间不足：需要至少 {required / 1048576.0:F1} MB，可用 {drive.AvailableFreeSpace / 1048576.0:F1} MB");
        } catch (IOException) { throw; }
        catch { }
    }

    private static Dictionary<string, string> ReadKeybindLines(byte[] data) {
        Dictionary<string, string> result = new(StringComparer.Ordinal);
        string text = Latin1.GetString(data);
        foreach (string raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')) {
            string line = raw.Trim();
            int colon = line.IndexOf(':');
            if (colon <= 0) continue;
            string name = line.Substring(0, colon);
            if (name.StartsWith("key_", StringComparison.Ordinal)) result[name] = line;
        }
        return result;
    }

    private static byte[] MergeKeybindBytes(byte[] newData, Dictionary<string, string> saved) {
        if (saved == null || saved.Count == 0) return newData;
        string newText = Latin1.GetString(newData);
        string newline = newText.IndexOf("\r\n", StringComparison.Ordinal) >= 0 ? "\r\n" : "\n";
        string normalized = newText.Replace("\r\n", "\n").Replace('\r', '\n');
        List<string> inputLines = normalized.Split('\n').ToList();
        if (inputLines.Count > 0 && inputLines[inputLines.Count - 1].Length == 0) inputLines.RemoveAt(inputLines.Count - 1);
        List<string> output = new();
        HashSet<string> seen = new(StringComparer.Ordinal);
        bool changed = false;
        foreach (string line in inputLines) {
            string trimmed = line.Trim();
            int colon = trimmed.IndexOf(':');
            string name = colon > 0 ? trimmed.Substring(0, colon) : "";
            if (name.StartsWith("key_", StringComparison.Ordinal) && saved.TryGetValue(name, out string want)) {
                output.Add(want);
                seen.Add(name);
                if (!string.Equals(want, trimmed, StringComparison.Ordinal)) changed = true;
            } else {
                output.Add(line);
            }
        }
        foreach (KeyValuePair<string, string> pair in saved) {
            if (seen.Contains(pair.Key)) continue;
            output.Add(pair.Value);
            changed = true;
        }
        if (!changed) return newData;
        return Latin1.GetBytes(string.Join(newline, output) + newline);
    }

    private static void RollbackOrThrow(string root, string workDir, UpdateJournal journal, string journalPath) {
        try {
            Rollback(root, workDir, journal, journalPath);
        } catch (Exception ex) {
            throw new InvalidOperationException("回滚失败，请保留 " + workDir + " 并手动恢复备份：" + ex.Message, ex);
        }
    }

    private static void Rollback(string root, string workDir, UpdateJournal journal, string journalPath) {
        foreach (UpdateJournalOperation op in journal.Operations.AsEnumerable().Reverse()) {
            PathSafety.EnsureNoReparsePoint(root, op.RelativePath);
            string target = PathSafety.CombineWithin(root, op.RelativePath);
            string backup = string.IsNullOrEmpty(op.BackupRelative) ? null : PathSafety.CombineWithin(workDir, op.BackupRelative);
            string temporary = string.IsNullOrEmpty(op.TemporaryRelative) ? null : PathSafety.CombineWithin(root, op.TemporaryRelative);
            if (temporary != null && File.Exists(temporary)) { try { File.Delete(temporary); } catch { } }
            if (backup != null && File.Exists(backup)) {
                if (string.IsNullOrEmpty(op.RestoreRelative)) op.RestoreRelative = NewTemporaryRelative(op.RelativePath, ".pcl_restore-");
                op.State = "Restoring";
                SaveJournal(journalPath, journal);
                string restoreTemp = PathSafety.CombineWithin(root, op.RestoreRelative);
                PathSafety.EnsureNoReparsePoint(root, op.RestoreRelative);
                if (File.Exists(restoreTemp)) File.Delete(restoreTemp);
                string parent = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                File.Copy(backup, restoreTemp, false);
                if (File.Exists(target)) File.Replace(restoreTemp, target, null, true);
                else File.Move(restoreTemp, target);
                op.State = "Restored";
                SaveJournal(journalPath, journal);
            } else if (!op.OriginalExisted && (op.State == "Installing" || op.State == "Installed")) {
                if (File.Exists(target)) File.Delete(target);
                op.State = "Restored";
                SaveJournal(journalPath, journal);
            } else if (op.OriginalExisted && (op.State == "Pending" || op.State == "BackupReady")) {
                // 尚未触碰目标（或备份期间崩溃），保留原目标即可。
                op.State = "Restored";
                SaveJournal(journalPath, journal);
            } else if (op.OriginalExisted && (op.State == "Installing" || op.State == "Installed" || op.State == "Deleting" || op.State == "Deleted")) {
                // 目标已经被改写或删除而备份丢失，不能把新内容误当成原内容保留。
                throw new IOException("找不到备份，无法恢复：" + op.RelativePath);
            } else if (op.State != "Pending" && op.State != "Installed" && op.State != "Restored" && op.State != "Deleted") {
                throw new IOException("无法判断回滚状态：" + op.RelativePath + " (" + op.State + ")");
            }
        }
        journal.Phase = "rolled_back";
        SaveJournal(journalPath, journal);
        CleanupWorkDirectory(root, workDir);
    }

    public static IReadOnlyList<string> Recover(string instanceRoot) {
        List<string> warnings = new();
        List<string> failures = new();
        string root = Path.GetFullPath(instanceRoot);
        string updateDir = Path.Combine(root, UpdateDirectory);
        if (File.Exists(updateDir)) throw new IOException(".pcl-update 被文件占用");
        if (!Directory.Exists(updateDir)) return warnings;
        if ((File.GetAttributes(updateDir) & FileAttributes.ReparsePoint) != 0) throw new IOException(".pcl-update 是符号链接");
        string workRoot = Path.Combine(updateDir, "work");
        if (!Directory.Exists(workRoot)) return warnings;
        if ((File.GetAttributes(workRoot) & FileAttributes.ReparsePoint) != 0) throw new IOException(".pcl-update/work 是符号链接");
        foreach (string directory in Directory.GetDirectories(workRoot)) {
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) {
                failures.Add("更新工作目录是符号链接：" + directory);
                continue;
            }
            string journalPath = Path.Combine(directory, JournalFileName);
            if (!File.Exists(journalPath)) continue;
            UpdateJournal journal;
            try { journal = JsonConvert.DeserializeObject<UpdateJournal>(File.ReadAllText(journalPath)); }
            catch (Exception ex) {
                failures.Add("无法读取未完成的更新日志（" + directory + "）：" + ex.Message);
                continue;
            }
            if (journal == null) {
                failures.Add("更新日志为空：" + directory);
                continue;
            }
            try {
                ValidateJournal(journal, root, directory);
                if (journal.Phase == "installed") {
                    if (!File.Exists(journal.ManifestTemp)) {
                        // 清单临时文件缺失则回滚，宁可回到旧版本也不留下不明状态。
                        Rollback(root, directory, journal, journalPath);
                        warnings.Add("上次更新中断，已回滚未提交的文件。");
                    } else {
                        InstallManifest(root, journal.ManifestTemp);
                        journal.Phase = "committed";
                        SaveJournal(journalPath, journal);
                        CleanupWorkDirectory(root, directory);
                        CleanupJournalStage(root, journal.StageDirectory);
                        warnings.Add("上次更新已完成，已补写并提交清单。");
                    }
                } else if (journal.Phase == "committed") {
                    CleanupWorkDirectory(root, directory);
                    CleanupJournalStage(root, journal.StageDirectory);
                } else if (journal.Phase == "rolled_back") {
                    CleanupWorkDirectory(root, directory);
                } else if (journal.Phase == "installing") {
                    Rollback(root, directory, journal, journalPath);
                    warnings.Add("上次更新中断，已按日志回滚。");
                } else {
                    failures.Add("未知的更新日志状态：" + journal.Phase + "（" + directory + "）");
                }
            } catch (Exception ex) {
                failures.Add("恢复未完成的更新失败（" + directory + "）：" + ex.Message);
            }
        }
        if (failures.Count > 0)
            throw new InvalidOperationException("恢复上次未完成的更新失败：" + string.Join("；", failures));
        return warnings;
    }

    private static void ValidateJournal(UpdateJournal journal, string root, string workDir) {
        if (journal.Operations == null) throw new InvalidDataException("更新日志缺少操作列表");
        string expectedManifest = Path.GetFullPath(Path.Combine(workDir, "manifest.json"));
        if (string.IsNullOrEmpty(journal.ManifestTemp) ||
            !Path.GetFullPath(journal.ManifestTemp).Equals(expectedManifest, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("更新日志的清单临时路径非法");
        foreach (UpdateJournalOperation op in journal.Operations) {
            if (op == null || string.IsNullOrEmpty(op.RelativePath)) throw new InvalidDataException("更新日志包含空操作");
            string normalized = PathSafety.NormalizeRelative(op.RelativePath);
            if (!normalized.Equals(op.RelativePath, StringComparison.Ordinal)) throw new InvalidDataException("更新日志路径未规范化：" + op.RelativePath);
            PathSafety.CombineWithin(root, op.RelativePath);
            if (!string.IsNullOrEmpty(op.BackupRelative)) {
                string backup = PathSafety.NormalizeRelative(op.BackupRelative);
                if (!backup.Equals(op.BackupRelative, StringComparison.Ordinal) || !backup.StartsWith("backup/", StringComparison.Ordinal))
                    throw new InvalidDataException("更新日志的备份路径非法：" + op.BackupRelative);
                PathSafety.CombineWithin(workDir, op.BackupRelative);
            }
            ValidateTemporaryJournalPath(root, op.RelativePath, op.TemporaryRelative, ".pcl_new-");
            ValidateTemporaryJournalPath(root, op.RelativePath, op.RestoreRelative, ".pcl_restore-");
        }
    }

    private static string NewTemporaryRelative(string targetRelative, string marker) {
        int slash = targetRelative.LastIndexOf('/');
        string directory = slash >= 0 ? targetRelative.Substring(0, slash + 1) : "";
        return directory + marker + Guid.NewGuid().ToString("N");
    }

    private static void ValidateTemporaryJournalPath(string root, string targetRelative, string temporaryRelative, string marker) {
        if (string.IsNullOrEmpty(temporaryRelative)) return;
        string normalized = PathSafety.NormalizeRelative(temporaryRelative);
        if (!normalized.Equals(temporaryRelative, StringComparison.Ordinal)) throw new InvalidDataException("更新日志的临时路径未规范化");
        int slash = targetRelative.LastIndexOf('/');
        string directory = slash >= 0 ? targetRelative.Substring(0, slash + 1) : "";
        string name = temporaryRelative.StartsWith(directory, StringComparison.Ordinal) ? temporaryRelative.Substring(directory.Length) : "";
        if (!name.StartsWith(marker, StringComparison.Ordinal) || name.Length != marker.Length + 32 ||
            !name.Substring(marker.Length).All(Uri.IsHexDigit)) throw new InvalidDataException("更新日志的临时路径不属于该操作");
        PathSafety.CombineWithin(root, temporaryRelative);
    }

    private static void CleanupWorkDirectory(string root, string workDir) {
        try {
            string full = Path.GetFullPath(workDir);
            string prefix = Path.GetFullPath(Path.Combine(root, UpdateDirectory, "work")).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return;
            if (Directory.Exists(full) && (File.GetAttributes(full) & FileAttributes.ReparsePoint) == 0) Directory.Delete(full, true);
            TryDeleteEmptyDirectory(Path.GetDirectoryName(full));
        } catch { }
    }

    private static void TryDeleteEmptyDirectory(string directory) {
        try {
            if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return;
            if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory, false);
        } catch { }
    }

    private static void CleanupJournalStage(string root, string stageDirectory) {
        try {
            if (string.IsNullOrEmpty(stageDirectory)) return;
            string full = Path.GetFullPath(stageDirectory);
            string prefix = Path.GetFullPath(Path.Combine(root, UpdateDirectory, "stage")).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return;
            if (Directory.Exists(full) && (File.GetAttributes(full) & FileAttributes.ReparsePoint) == 0) Directory.Delete(full, true);
            TryDeleteEmptyDirectory(Path.GetDirectoryName(full));
        } catch { }
    }

    private static void SafeDeleteDirectory(string root, string directory, string expectedChild) {
        string full = Path.GetFullPath(directory);
        string expected = Path.GetFullPath(Path.Combine(root, UpdateDirectory, expectedChild));
        if (!full.StartsWith(expected, StringComparison.OrdinalIgnoreCase)) return;
        if (Directory.Exists(full)) Directory.Delete(full, true);
    }

    private static void SafeDeleteDirectory(string root, string stageDirectory) {
        CleanupJournalStage(root, stageDirectory);
    }
    private sealed class ArchivePool : IDisposable {
        private readonly Dictionary<string, Archive> _items = new(StringComparer.OrdinalIgnoreCase);
        public ZipPackageReader Get(UpdatePlan plan, string relative) {
            PathSafety.EnsureNoReparsePoint(plan.StageDirectory, relative);
            string path = PathSafety.CombineWithin(plan.StageDirectory, relative);
            if (!File.Exists(path)) throw new FileNotFoundException("地图暂存文件不存在：" + relative, path);
            if (!_items.TryGetValue(path, out Archive item)) {
                FileRandomAccessSource source = new(path);
                try {
                    item = new Archive { Source = source, Zip = new ZipPackageReader(source, ownsSource: false) };
                } catch {
                    source.Dispose();
                    throw;
                }
                _items[path] = item;
            }
            return item.Zip;
        }
        public void Dispose() {
            foreach (Archive item in _items.Values) {
                try { item.Zip.Dispose(); } catch { }
                try { item.Source.Dispose(); } catch { }
            }
            _items.Clear();
        }
        private sealed class Archive { public FileRandomAccessSource Source; public ZipPackageReader Zip; }
    }

}
