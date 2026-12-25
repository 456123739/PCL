#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Newtonsoft.Json.Linq;

namespace PCLCS.IncrementalUpdate;

/// <summary>根据更新包目录与当前实例生成唯一的文件级计划。计划阶段不写实例、不联网。</summary>
public static class UpdatePlanner {
    private static readonly Encoding Latin1 = Encoding.GetEncoding(28591);
    public const string RootGroup = "#root";
    public const string ManifestRelativePath = ".pcl-update/manifest.json";

    public static UpdatePolicySet CreateDefaultPolicies(UpdatePackage package) {
        UpdatePolicySet policies = new() {
            Groups = new Dictionary<string, PolicyGroup>(StringComparer.OrdinalIgnoreCase),
            PathStrategies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        };
        foreach (PackageFile file in package.Files) {
            string group = PathSafety.GetGroupKey(file.RelativePath);
            if (policies.Groups.ContainsKey(group)) continue;
            UpdateStrategy strategy = DefaultStrategyForGroup(group);
            policies.Groups[group] = new PolicyGroup {
                Key = group,
                DisplayName = group == RootGroup ? "根目录文件" : group,
                Enabled = true,
                Strategy = strategy
            };
        }
        // 地图压缩包会解压到 saves，即使包内没有 saves 文件也显示存档策略组，按该策略决定是否覆盖地图。
        if (package.Files.Any(f => f.MapArchive) && !policies.Groups.ContainsKey("saves")) {
            policies.Groups["saves"] = new PolicyGroup {
                Key = "saves",
                DisplayName = "saves",
                Enabled = true,
                Strategy = DefaultStrategyForGroup("saves")
            };
        }
        // 根目录 options.txt 沿用 Easier 的“保留键位”；其他根文件按“替换重名”。
        if (package.Files.Any(f => f.RelativePath.Equals("options.txt", StringComparison.OrdinalIgnoreCase))) {
            policies.PathStrategies["options.txt"] = UpdateStrategy.MergeKeys.ToString();
        }
        foreach (KeyValuePair<string, string> pair in package.Info.RecommendedStrategies) {
            string key = pair.Key;
            if (string.IsNullOrWhiteSpace(key)) continue;
            if (!TryParseStrategy(pair.Value, out UpdateStrategy strategy)) {
                throw new InvalidDataException($"更新包使用了当前版本不认识的更新策略：{key} = {pair.Value}");
            }
            if (!key.Contains("/") && (key.Equals(RootGroup, StringComparison.OrdinalIgnoreCase) || !key.StartsWith("#root", StringComparison.OrdinalIgnoreCase))) {
                if (policies.Groups.TryGetValue(key, out PolicyGroup group)) {
                    group.Strategy = strategy;
                } else if (package.Files.Any(f => f.RelativePath.Equals(key, StringComparison.OrdinalIgnoreCase))) {
                    policies.PathStrategies[PathSafety.NormalizeRelative(key)] = strategy.ToString();
                }
            } else {
                string normalized;
                try { normalized = PathSafety.NormalizeRelative(key); }
                catch (InvalidDataException) { throw new InvalidDataException("更新包推荐了非法策略路径：" + key); }
                policies.PathStrategies[normalized] = strategy.ToString();
            }
        }
        return policies;
    }

    public static bool TryParseStrategy(string value, out UpdateStrategy strategy) {
        string text = (value ?? "").Trim();
        switch (text.ToLowerInvariant()) {
            case "完全匹配": case "full_match": case "fullmatch": case "full-match":
                strategy = UpdateStrategy.FullMatch; return true;
            case "替换重名": case "replace_same": case "replacesame": case "replace-same":
                strategy = UpdateStrategy.ReplaceSame; return true;
            case "跳过重名": case "skip_same": case "skipsame": case "skip-same":
                strategy = UpdateStrategy.SkipSame; return true;
            case "保留键位": case "merge_keys": case "mergekeys": case "merge-keys":
                strategy = UpdateStrategy.MergeKeys; return true;
            case "智能剔除": case "smart_exclude": case "smartexclude": case "smart-exclude":
                strategy = UpdateStrategy.SmartExclude; return true;
            default:
                strategy = UpdateStrategy.FullMatch; return false;
        }
    }

    public static string GetStrategyLabel(UpdateStrategy strategy) {
        return strategy switch {
            UpdateStrategy.FullMatch => "完全匹配",
            UpdateStrategy.ReplaceSame => "替换重名",
            UpdateStrategy.SkipSame => "跳过重名",
            UpdateStrategy.MergeKeys => "保留键位",
            UpdateStrategy.SmartExclude => "智能剔除",
            _ => strategy.ToString()
        };
    }

    public static IReadOnlyList<UpdateStrategy> GetStrategyList(string group) {
        if (group.StartsWith("#root", StringComparison.OrdinalIgnoreCase))
            return new[] { UpdateStrategy.ReplaceSame, UpdateStrategy.SkipSame, UpdateStrategy.MergeKeys };
        if (group.Equals("config", StringComparison.OrdinalIgnoreCase))
            return new[] { UpdateStrategy.SmartExclude, UpdateStrategy.FullMatch, UpdateStrategy.ReplaceSame, UpdateStrategy.SkipSame };
        return new[] { UpdateStrategy.FullMatch, UpdateStrategy.ReplaceSame, UpdateStrategy.SkipSame };
    }

    public static UpdateStrategy DefaultStrategyForGroup(string group) {
        if (group.StartsWith("#root", StringComparison.OrdinalIgnoreCase)) return UpdateStrategy.ReplaceSame;
        switch (group.ToLowerInvariant()) {
            case "mods": case "resourcepacks": case "shaderpacks": case "tacz":
                return UpdateStrategy.FullMatch;
            case "config":
                return UpdateStrategy.SmartExclude;
            case "saves":
                return UpdateStrategy.SkipSame;
            default:
                return UpdateStrategy.ReplaceSame;
        }
    }

    public static UpdatePlan Build(UpdatePackage package, string instanceRoot, string instanceName,
            UpdatePolicySet policies = null, Action<double> progress = null, CancellationToken cancellation = default) {
        if (package == null) throw new ArgumentNullException(nameof(package));
        if (string.IsNullOrWhiteSpace(instanceRoot)) throw new ArgumentException("实例目录为空", nameof(instanceRoot));
        string root = Path.GetFullPath(instanceRoot);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("实例目录不存在：" + root);
        cancellation.ThrowIfCancellationRequested();

        UpdatePlan plan = new() {
            InstanceRoot = root,
            InstanceName = instanceName ?? "",
            Package = package.Info,
            Policies = NormalizePolicies(package, policies)
        };
        foreach (string warning in package.Info.Warnings) AddWarning(plan, warning);
        foreach (string blocker in package.Info.BlockingErrors) if (!string.IsNullOrEmpty(blocker) && !plan.Errors.Contains(blocker)) plan.Errors.Add(blocker);
        try {
            // 规划本身只读实例；只有确实存在中断日志时才短暂持有进程锁并恢复。
            string pendingWork = Path.Combine(root, ".pcl-update", "work");
            if (Directory.Exists(pendingWork)) {
                using (UpdateProcessLock processLock = UpdateProcessLock.Acquire(root, 2000)) {
                    foreach (string recoveryWarning in UpdateApplier.Recover(root)) AddWarning(plan, recoveryWarning);
                }
            }
        } catch (Exception ex) {
            plan.Errors.Add("恢复上次未完成的更新失败：" + ex.Message);
        }

        bool previousExists;
        Dictionary<string, string> previousFiles;
        string previousWarning;
        LoadPreviousManifest(root, out previousExists, out previousFiles, out previousWarning);
        plan.HasPreviousManifest = previousExists;
        if (!string.IsNullOrEmpty(previousWarning)) AddWarning(plan, previousWarning);

        Dictionary<string, long> localFiles = EnumerateLocalFiles(root, instanceName);
        HashSet<string> targetPaths = new(package.Files.Select(f => f.RelativePath), StringComparer.OrdinalIgnoreCase);
        HashSet<string> targetGroups = new(targetPaths.Select(PathSafety.GetGroupKey), StringComparer.OrdinalIgnoreCase);
        HashSet<string> partialTops = new(package.PartialTops, StringComparer.OrdinalIgnoreCase);
        int userModifiedCount = 0;

        bool snapshotMapOverwrites = package.Files.Any(f => f.MapArchive) && plan.Policies.MapExtract &&
            plan.Policies.Groups.TryGetValue("saves", out PolicyGroup mapSavesPolicy) && mapSavesPolicy.Enabled &&
            mapSavesPolicy.Strategy != UpdateStrategy.SkipSame && mapSavesPolicy.Strategy != UpdateStrategy.MergeKeys;
        string[] mapSnapshotFiles = snapshotMapOverwrites
            ? localFiles.Keys.Where(p => p.StartsWith("saves/", StringComparison.OrdinalIgnoreCase)).OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToArray()
            : Array.Empty<string>();
        int total = package.Files.Count + localFiles.Count + mapSnapshotFiles.Length;
        int done = 0;
        foreach (string path in mapSnapshotFiles) {
            cancellation.ThrowIfCancellationRequested();
            try {
                plan.MapLocalSha1[path] = UpdateHashing.ComputeFileHash(PathSafety.CombineWithin(root, path), "sha1");
            } catch (Exception ex) {
                plan.Errors.Add($"{path}：无法记录地图文件快照：{ex.Message}");
            }
            done++;
            if (progress != null && total > 0) progress(Math.Min(0.25, done / (double)total * 0.25));
        }
        foreach (PackageFile file in package.Files) {
            cancellation.ThrowIfCancellationRequested();
            ProcessTarget(file, package, root, instanceName, previousExists, previousFiles, targetPaths, plan, ref userModifiedCount);
            done++;
            if (progress != null && total > 0) progress(Math.Min(0.95, done / (double)total));
        }
        foreach (string path in localFiles.Keys.OrderBy(p => p, StringComparer.OrdinalIgnoreCase)) {
            cancellation.ThrowIfCancellationRequested();
            if (targetPaths.Contains(path)) continue;
            string group = PathSafety.GetGroupKey(path);
            if (group == RootGroup) continue;
            bool policyKnown = plan.Policies.Groups.TryGetValue(group, out PolicyGroup policy);
            if (policyKnown && !policy.Enabled) continue;
            if (!previousExists) {
                // 首次没有旧清单：默认不删除任何本地额外文件；只有显式允许且该目录出现在新包中时才清理。
                if (!plan.Policies.AllowInitialDelete || !targetGroups.Contains(group)) continue;
            } else if (!previousFiles.ContainsKey(path)) {
                // 有旧清单后只删除上次由本功能管理过的文件，保留用户自装文件。
                continue;
            }
            UpdateStrategy strategy = ResolveStrategy(plan.Policies, path);
            if (strategy != UpdateStrategy.FullMatch) continue;
            if (partialTops.Contains(group)) continue;
            if (PathSafety.IsProtectedDeletion(path) || PathSafety.IsProtected(path, instanceName)) continue;
            bool userModified = false;
            if (previousExists && previousFiles.TryGetValue(path, out string previousHash) && !string.IsNullOrEmpty(previousHash)) {
                try {
                    string localSha1 = UpdateHashing.ComputeFileHash(PathSafety.CombineWithin(root, path), "sha1");
                    userModified = !UpdateHashing.EqualsHex(localSha1, previousHash);
                } catch { }
            }
            if (userModified) userModifiedCount++;
            string snapshotSha1;
            try { snapshotSha1 = UpdateHashing.ComputeFileHash(PathSafety.CombineWithin(root, path), "sha1"); }
            catch (Exception ex) { plan.Errors.Add($"{path}：无法读取待删除文件：{ex.Message}"); continue; }
            string reason;
            if (!previousExists) reason = "完全匹配：首次更新显式允许删除本地未管理文件";
            else if (!policyKnown) reason = "完全匹配：新版本已不再包含该目录，删除上次受管文件";
            else reason = userModified ? "完全匹配：删除（本地文件与上次更新清单不一致）" : "完全匹配：新版本已移除";
            PlanEntry entry = new() {
                RelativePath = path,
                Change = UpdateChange.Delete,
                Strategy = strategy,
                PolicyGroup = group,
                ExpectedSize = localFiles[path],
                NeedsSource = false,
                UserModified = userModified,
                DeletionAllowed = true,
                LocalSha1 = snapshotSha1,
                Reason = reason
            };
            plan.Entries.Add(entry);
            plan.DeleteCount++;
            plan.DeleteBytes += localFiles[path];
            done++;
            if (progress != null && total > 0) progress(Math.Min(1.0, done / (double)total));
        }
        if (userModifiedCount > 0) AddWarning(plan, $"有 {userModifiedCount} 个受管文件在本地被修改，按当前策略仍会更新或删除。");
        if (!previousExists) {
            if (plan.DeleteCount > 0) AddWarning(plan, "首次更新未找到旧版本清单：已按你的明确选择删除完全匹配目录中的本地额外文件。");
            else AddWarning(plan, "首次更新未找到旧版本清单：为避免误删用户文件，本次不会删除本地额外文件；如需清理请在更新策略中显式允许。");
        }

        plan.PlanId = ComputePlanId(package);
        plan.StageDirectory = Path.Combine(root, ".pcl-update", "stage", plan.PlanId + "-" + Guid.NewGuid().ToString("N"));
        if (plan.Entries.Any(e => e.NeedsSource && e.Target != null && e.Target.MapArchive)) AddMapWarnings(plan);
        progress?.Invoke(1.0);
        return plan;
    }

    private static void ProcessTarget(PackageFile file, UpdatePackage package, string root, string instanceName, bool previousExists,
            Dictionary<string, string> previousFiles, HashSet<string> targetPaths, UpdatePlan plan, ref int userModifiedCount) {
        string path = file.RelativePath;
        string group = PathSafety.GetGroupKey(path);
        if (!plan.Policies.Groups.TryGetValue(group, out PolicyGroup policy)) {
            plan.Errors.Add("缺少目录策略：" + group);
            return;
        }
        UpdateStrategy strategy = ResolveStrategy(plan.Policies, path);
        PlanEntry entry = new() {
            RelativePath = path,
            Target = file,
            Strategy = strategy,
            PolicyGroup = group,
            ExpectedAlgorithm = null,
            ExpectedHash = null,
            ExpectedSize = file.Size
        };
        plan.Entries.Add(entry);

        if (PathSafety.IsProtected(path, instanceName)) {
            MarkSkip(entry, plan, "包内文件属于实例/启动器受保护路径，已跳过");
            return;
        }
        if (!policy.Enabled) {
            MarkSkip(entry, plan, "目录已取消勾选");
            return;
        }
        if (file.Unsupported) {
            MarkSkip(entry, plan, "该项不受当前客户端支持或缺少下载/哈希信息");
            return;
        }
        if (file.Source == UpdateSourceKind.Package && string.IsNullOrEmpty(file.PackageEntryName)) {
            plan.Errors.Add("包内文件缺少条目映射：" + path);
            MarkSkip(entry, plan, "包内条目映射失败");
            return;
        }
        if (file.Source == UpdateSourceKind.Download && !file.HasDownload) {
            MarkSkip(entry, plan, "没有可用的下载地址");
            return;
        }
        if (file.Source == UpdateSourceKind.Package) {
            entry.PackageEntry = package.FindEntry(file.PackageEntryName);
            if (entry.PackageEntry == null) {
                plan.Errors.Add("找不到包内条目：" + file.PackageEntryName);
                MarkSkip(entry, plan, "包内条目缺失");
                return;
            }
        }

        string full;
        try {
            full = PathSafety.CombineWithin(root, path);
            PathSafety.EnsureNoReparsePoint(root, path);
        } catch (Exception ex) {
            plan.Errors.Add($"{path}：{ex.Message}");
            MarkSkip(entry, plan, "路径校验失败");
            return;
        }
        if (Directory.Exists(full)) {
            plan.Errors.Add($"目标路径是目录而不是文件：{path}");
            MarkSkip(entry, plan, "文件/目录冲突");
            return;
        }
        bool exists = File.Exists(full);
        long localSize = -1;
        if (exists) {
            try { localSize = new FileInfo(full).Length; }
            catch (Exception ex) { plan.Errors.Add($"{path}：无法读取本地文件：{ex.Message}"); MarkSkip(entry, plan, "读取失败"); return; }
        }
        if (file.Optional && !exists) {
            entry.Change = UpdateChange.Skip;
            entry.IncludeInManifest = false;
            entry.Reason = "可选文件本地不存在，不主动新增";
            plan.SkipCount++;
            return;
        }

        bool isCrc = false;
        string expectedAlgorithm = null;
        string expectedHash = null;
        if (!string.IsNullOrEmpty(file.HashValue)) {
            expectedAlgorithm = UpdateHashing.ParseAlgorithmAlias(file.HashAlgorithm);
            expectedHash = file.HashValue;
        } else if (!string.IsNullOrEmpty(file.Sha1)) {
            expectedAlgorithm = "sha1";
            expectedHash = file.Sha1;
        } else if (!string.IsNullOrEmpty(file.Sha256)) {
            expectedAlgorithm = "sha256";
            expectedHash = file.Sha256;
        } else if (!string.IsNullOrEmpty(file.Sha512)) {
            expectedAlgorithm = "sha512";
            expectedHash = file.Sha512;
        } else if (file.ZipCrc32.HasValue && file.Size >= 0) {
            isCrc = true;
            expectedAlgorithm = "crc32";
            expectedHash = file.ZipCrc32.Value.ToString("x8");
        }
        if (expectedAlgorithm == "md5") expectedAlgorithm = "md5";
        entry.ExpectedAlgorithm = expectedAlgorithm;
        entry.ExpectedHash = expectedHash;
        if (expectedHash != null && entry.ExpectedSize < 0 && entry.PackageEntry != null) entry.ExpectedSize = entry.PackageEntry.LogicalSize;

        if (!exists) {
            entry.Change = UpdateChange.Add;
        } else if (expectedHash != null) {
            bool same;
            try {
                same = CompareLocal(full, localSize, expectedAlgorithm, expectedHash, isCrc, entry.ExpectedSize);
            } catch (Exception ex) {
                plan.Errors.Add($"{path}：计算本地哈希失败：{ex.Message}");
                MarkSkip(entry, plan, "本地文件读取失败");
                return;
            }
            entry.Change = same ? UpdateChange.Unchanged : UpdateChange.Modify;
            if (!same) {
                bool userModified = false;
                if (previousExists && previousFiles.TryGetValue(path, out string previousHash)) {
                    try {
                        string localSha1 = UpdateHashing.ComputeFileHash(full, "sha1");
                        userModified = !UpdateHashing.EqualsHex(localSha1, previousHash);
                    } catch { }
                }
                if (userModified) { entry.UserModified = true; userModifiedCount++; }
            }
        } else {
            entry.Change = UpdateChange.Modify;
            AddWarning(plan, "缺少可校验的目标哈希，将按变化处理：" + path);
        }

        if (exists && strategy == UpdateStrategy.MergeKeys && entry.Change != UpdateChange.Unchanged) {
            try {
                if (IsMergeKeysCurrent(package, entry, full)) entry.Change = UpdateChange.Unchanged;
            } catch { /* 读不到包内内容时继续按普通覆盖处理 */ }
        }
        if (entry.Change == UpdateChange.Unchanged) {
            plan.UnchangedCount++;
            entry.NeedsSource = false;
            return;
        }
        if (entry.Change == UpdateChange.Modify) {
            if (strategy == UpdateStrategy.SkipSame) {
                MarkSkip(entry, plan, "跳过重名：本地已存在同名文件", includeInManifest: true);
                return;
            }
            if (strategy == UpdateStrategy.SmartExclude && SmartExclude.IsProtected(path)) {
                MarkSkip(entry, plan, "智能剔除：保留本地优化/渲染类配置", includeInManifest: true);
                return;
            }
        }

        entry.Change = entry.Change == UpdateChange.Add ? UpdateChange.Add : UpdateChange.Modify;
        if (exists && entry.Change == UpdateChange.Modify) {
            try { entry.LocalSha1 = UpdateHashing.ComputeFileHash(full, "sha1"); }
            catch (Exception ex) { plan.Errors.Add($"{path}：无法读取本地文件快照：{ex.Message}"); MarkSkip(entry, plan, "本地文件读取失败"); return; }
        }
        entry.NeedsSource = true;
        entry.Reason = entry.Change == UpdateChange.Add ? "新增" : "覆盖更新";
        if (entry.Strategy == UpdateStrategy.MergeKeys) {
            entry.Reason = "新增并保留键位（本地无原文件）";
            if (entry.Change == UpdateChange.Modify) entry.Reason = "覆盖后保留本地 key_* 行";
            plan.MergeKeyCount++;
        }
        if (entry.Change == UpdateChange.Add) plan.AddCount++; else plan.ModifyCount++;
        long size = entry.ExpectedSize > 0 ? entry.ExpectedSize : 0;
        plan.WriteBytes += size;
        if (file.Source == UpdateSourceKind.Download) plan.DownloadBytes += size;
        else { plan.PackageReadBytes += size; plan.ExtractBytes += size; }
    }

    private static void AddMapWarnings(UpdatePlan plan) {
        if (!plan.Policies.MapExtract) {
            AddWarning(plan, "地图压缩包已关闭自动解压：只下载并保留 .pclmap 缓存，不会写入 saves。");
            return;
        }
        if (!plan.Policies.Groups.TryGetValue("saves", out PolicyGroup saves) || !saves.Enabled) {
            AddWarning(plan, "存档目录策略未启用：地图压缩包只下载 .pclmap 缓存，不会解压写入 saves。");
            return;
        }
        switch (saves.Strategy) {
            case UpdateStrategy.SkipSame:
                AddWarning(plan, "地图压缩包将在下载并校验后按存档策略解压：只新增缺失文件，已有同名存档文件不会覆盖。");
                break;
            case UpdateStrategy.MergeKeys:
                AddWarning(plan, "存档策略为「保留键位」，地图压缩包不会覆盖已有存档文件，只新增缺失文件。");
                break;
            default:
                AddWarning(plan, "地图压缩包将在下载并校验后按存档策略解压：会覆盖 saves 中内容不同的同名地图文件，请检查存档目录策略。");
                break;
        }
    }

    private static bool IsMergeKeysCurrent(UpdatePackage package, PlanEntry entry, string localPath) {
        if (entry.PackageEntry == null) return false;
        if (new FileInfo(localPath).Length > 64L << 20) return false;
        byte[] newData;
        try { newData = package.ReadEntry(entry.PackageEntry, 64L << 20); } catch { return false; }
        byte[] localData = File.ReadAllBytes(localPath);
        string newText = Latin1.GetString(newData);
        string localText = Latin1.GetString(localData);
        if (!NonKeyLines(newText).SequenceEqual(NonKeyLines(localText))) return false;
        HashSet<string> localKeys = KeyNames(localText);
        foreach (string key in KeyNames(newText)) if (!localKeys.Contains(key)) return false;
        return true;
    }

    private static List<string> NonKeyLines(string text) {
        List<string> result = new();
        foreach (string line in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')) {
            string trimmed = line.Trim();
            int colon = trimmed.IndexOf(':');
            string name = colon > 0 ? trimmed.Substring(0, colon) : "";
            if (!name.StartsWith("key_", StringComparison.Ordinal)) result.Add(line);
        }
        while (result.Count > 0 && result[result.Count - 1].Length == 0) result.RemoveAt(result.Count - 1);
        return result;
    }

    private static HashSet<string> KeyNames(string text) {
        HashSet<string> result = new(StringComparer.Ordinal);
        foreach (string line in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n')) {
            string trimmed = line.Trim();
            int colon = trimmed.IndexOf(':');
            if (colon > 0) {
                string name = trimmed.Substring(0, colon);
                if (name.StartsWith("key_", StringComparison.Ordinal)) result.Add(name);
            }
        }
        return result;
    }

    private static bool CompareLocal(string fullPath, long localSize, string algorithm, string expected, bool isCrc, long expectedSize) {
        if (expectedSize >= 0 && localSize != expectedSize) return false;
        if (isCrc) {
            uint crc = UpdateHashing.Crc32File(fullPath);
            return string.Equals(crc.ToString("x8"), expected, StringComparison.OrdinalIgnoreCase);
        }
        string actual = UpdateHashing.ComputeFileHash(fullPath, algorithm);
        return UpdateHashing.EqualsHex(actual, expected);
    }

    private static void MarkSkip(PlanEntry entry, UpdatePlan plan, string reason, bool includeInManifest = false) {
        entry.Change = UpdateChange.Skip;
        entry.NeedsSource = false;
        entry.IncludeInManifest = includeInManifest;
        entry.Reason = reason;
        plan.SkipCount++;
    }

    private static UpdatePolicySet NormalizePolicies(UpdatePackage package, UpdatePolicySet supplied) {
        UpdatePolicySet defaults = CreateDefaultPolicies(package);
        if (supplied == null) return defaults;
        UpdatePolicySet result = new() {
            Groups = new Dictionary<string, PolicyGroup>(StringComparer.OrdinalIgnoreCase),
            PathStrategies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            AllowInitialDelete = supplied.AllowInitialDelete,
            MapExtract = supplied.MapExtract
        };
        foreach (KeyValuePair<string, PolicyGroup> pair in defaults.Groups) result.Groups[pair.Key] = pair.Value;
        foreach (KeyValuePair<string, string> pair in defaults.PathStrategies) result.PathStrategies[pair.Key] = pair.Value;
        foreach (KeyValuePair<string, PolicyGroup> pair in supplied.Groups) {
            if (result.Groups.TryGetValue(pair.Key, out PolicyGroup group)) {
                group.Enabled = pair.Value.Enabled;
                group.Strategy = pair.Value.Strategy;
            }
        }
        foreach (KeyValuePair<string, string> pair in supplied.PathStrategies) {
            try { result.PathStrategies[PathSafety.NormalizeRelative(pair.Key)] = pair.Value; }
            catch { }
        }
        return result;
    }

    public static UpdateStrategy ResolveStrategy(UpdatePolicySet policies, string path) {
        string normalized = PathSafety.NormalizeRelative(path);
        if (policies.PathStrategies.TryGetValue(normalized, out string exact) && TryParseStrategy(exact, out UpdateStrategy exactStrategy))
            return exactStrategy;
        string[] parts = normalized.Split('/');
        if (parts.Length >= 2) {
            string two = parts[0] + "/" + parts[1];
            if (policies.PathStrategies.TryGetValue(two, out string twoValue) && TryParseStrategy(twoValue, out UpdateStrategy twoStrategy))
                return twoStrategy;
        }
        string group = PathSafety.GetGroupKey(normalized);
        if (policies.Groups.TryGetValue(group, out PolicyGroup policy)) return policy.Strategy;
        return DefaultStrategyForGroup(group);
    }

    private static void LoadPreviousManifest(string root, out bool exists, out Dictionary<string, string> files, out string warning) {
        exists = false;
        files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        warning = "";
        string path = Path.Combine(root, ManifestRelativePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(path)) return;
        exists = true;
        try {
            JObject json = CanonicalJson.ParseObject(File.ReadAllBytes(path), "上一次更新清单");
            JToken filesToken = json["files"] ?? json["Files"];
            if (filesToken is JObject objectFiles) {
                foreach (JProperty property in objectFiles.Properties()) {
                    string rel;
                    try { rel = PathSafety.NormalizeRelative(property.Name); } catch { continue; }
                    string sha1 = property.Value?["sha1"]?.ToString() ?? property.Value?["Sha1"]?.ToString();
                    if (!string.IsNullOrEmpty(sha1)) files[rel] = sha1;
                }
            }
        } catch (Exception ex) {
            warning = "上一次更新清单损坏，已忽略删除范围：" + ex.Message;
            files.Clear();
        }
    }

    private static Dictionary<string, long> EnumerateLocalFiles(string root, string instanceName) {
        Dictionary<string, long> result = new(StringComparer.OrdinalIgnoreCase);
        Stack<string> pending = new();
        pending.Push(root);
        while (pending.Count > 0) {
            string directory = pending.Pop();
            IEnumerable<string> children;
            try { children = Directory.EnumerateFileSystemEntries(directory); }
            catch { continue; }
            foreach (string entry in children) {
                try {
                    string relative = entry.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                        ? entry.Substring(root.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Replace('\\', '/')
                        : "";
                    if (PathSafety.IsProtected(relative, instanceName)) continue;
                    FileAttributes attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
                    else result[relative] = new FileInfo(entry).Length;
                } catch { }
            }
        }
        return result;
    }

    private static string ComputePlanId(UpdatePackage package) {
        StringBuilder builder = new();
        builder.Append(package.Kind).Append('|').Append(package.Format).Append('|');
        builder.Append(package.Info.PackageSha256).Append('|').Append(package.Info.PackageSha1).Append('|');
        builder.Append(package.Info.Identifier).Append('|');
        foreach (PackageFile file in package.Files.OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase)) {
            builder.Append(file.RelativePath).Append('|').Append(file.Source).Append('|').Append(file.PackageEntryName).Append('|');
            builder.Append(file.Sha1).Append('|').Append(file.Sha256).Append('|').Append(file.Sha512).Append('|');
            builder.Append(file.HashAlgorithm).Append('|').Append(file.HashValue).Append('|');
            builder.Append(file.Size).Append('|').Append(file.ZipCrc32).Append('|').Append(file.Optional ? '1' : '0');
            builder.Append('\n');
        }
        return UpdateHashing.ComputeHash(Encoding.UTF8.GetBytes(builder.ToString()), "sha1");
    }

    private static void AddWarning(UpdatePlan plan, string message) {
        if (!string.IsNullOrEmpty(message) && !plan.Warnings.Contains(message)) plan.Warnings.Add(message);
    }
}
