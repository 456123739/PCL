#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Newtonsoft.Json.Linq;

namespace PCLCS.IncrementalUpdate;

/// <summary>已打开的更新包：持有容器、元数据与目标文件目录，是计划与暂存的唯一来源。</summary>
public sealed class UpdatePackage : IDisposable {
    private readonly IRandomAccessSource _source;
    private readonly ZipPackageReader _zip;
    private readonly Eapk2PackageReader _eapk;
    private readonly List<PackageEntry> _entries = new();
    private readonly Dictionary<string, PackageEntry> _entryMap = new(StringComparer.Ordinal);
    private readonly List<PackageFile> _files = new();
    private JObject _settings = new();
    private JObject _manifest = new();
    private JObject _hashes = new();
    private bool _disposed;

    private UpdatePackage(IRandomAccessSource source, ZipPackageReader zip, Eapk2PackageReader eapk, bool remote, string sourcePath, string sourceName = null) {
        _source = source;
        _zip = zip;
        _eapk = eapk;
        IsRemote = remote;
        SourcePath = sourcePath;
        Format = eapk != null ? UpdatePackageFormat.Eapk2 : UpdatePackageFormat.Zip;
        Info = new UpdatePackageInfo {
            Remote = remote,
            SourceFileName = sourceName ?? (string.IsNullOrEmpty(sourcePath) ? "" : Path.GetFileName(sourcePath))
        };
        if (eapk != null) _entries.AddRange(eapk.Entries);
        else _entries.AddRange(zip.Entries);
    }

    public bool IsRemote { get; }
    public string SourcePath { get; }
    public UpdatePackageFormat Format { get; }
    public UpdatePackageKind Kind { get; private set; }
    public UpdatePackageInfo Info { get; }
    public IReadOnlyList<PackageEntry> Entries => _entries;
    public IReadOnlyList<PackageFile> Files => _files;
    public JObject Settings => _settings;
    public JObject Manifest => _manifest;
    public JObject Hashes => _hashes;
    public IReadOnlyList<string> Whitelist => Info.Whitelist;
    public IReadOnlyList<string> PartialTops => Info.PartialTops;
    public IReadOnlyDictionary<string, string> RecommendedStrategies => Info.RecommendedStrategies;
    public bool HasSignature { get; private set; }
    public int SignatureVersion { get; private set; } = 1;
    public string SignatureExpected { get; private set; } = "";
    public bool? SignatureVerified { get; private set; }
    public string SignatureReason { get; private set; } = "";

    public static UpdatePackage OpenLocal(string path, CurseForgeFileResolver resolver = null) {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("更新包路径为空", nameof(path));
        FileRandomAccessSource source = new(path);
        try {
            UpdatePackage package = OpenSource(source, false, path, Path.GetFileName(path), resolver);
            package.Info.PackageSize = source.Length;
            package.Info.PackageSha256 = UpdateHashing.ComputeFileHash(path, "sha256");
            package.Info.SourceFileName = Path.GetFileName(path);
            return package;
        } catch {
            source.Dispose();
            throw;
        }
    }

    public static UpdatePackage OpenRemote(IReadOnlyList<string> urls, string expectedSha1, long expectedSize,
            CurseForgeFileResolver resolver = null, Action<long, long> progress = null, System.Threading.CancellationToken cancellation = default) {
        HttpRangeSource source = HttpRangeSource.Open(urls, expectedSha1, expectedSize, progress, cancellation);
        try {
            string name = "";
            if (urls != null && urls.Count > 0) {
                try { name = Path.GetFileName(new Uri(urls[0]).AbsolutePath); } catch { }
            }
            UpdatePackage package = OpenSource(source, true, urls != null && urls.Count > 0 ? urls[0] : "", name, resolver);
            package.Info.PackageSize = source.Length;
            package.Info.UsedRangeReads = !source.UsedFullDownload;
            if (!string.IsNullOrEmpty(expectedSha1)) {
                package.Info.ExpectedPackageHash = expectedSha1;
                package.Info.ExpectedPackageHashAlgorithm = ExpectedHashAlgorithm(expectedSha1);
            }
            package.Info.PackageHashVerified = source.UsedFullDownload && !string.IsNullOrEmpty(expectedSha1);
            package.Info.PackageSha1 = source.UsedFullDownload
                ? (string.IsNullOrEmpty(expectedSha1) ? source.ComputedSha1 : (expectedSha1.Length == 40 ? expectedSha1 : source.ComputedSha1))
                : "";
            if (source.UsedFullDownload) package.Info.Warnings.Add("更新包服务器不支持分段读取，已下载完整更新包后再比较。");
            else if (!string.IsNullOrEmpty(expectedSha1))
                package.Info.Warnings.Add("在线更新包通过 HTTP Range 分段读取，未校验平台记录的整包哈希；只校验包内声明的文件哈希与签名，请确认来源可信。");
            return package;
        } catch {
            source.Dispose();
            throw;
        }
    }

    private static string ExpectedHashAlgorithm(string hash) {
        int length = (hash ?? "").Trim().Length;
        if (length == 32) return "md5";
        if (length == 40) return "sha1";
        if (length == 64) return "sha256";
        if (length == 128) return "sha512";
        throw new InvalidDataException("更新包平台哈希长度不受支持：" + length);
    }

    private static UpdatePackage OpenSource(IRandomAccessSource source, bool remote, string path, string name, CurseForgeFileResolver resolver) {
        ZipPackageReader zip = null;
        Eapk2PackageReader eapk = null;
        try {
            bool isEapk2 = Eapk2PackageReader.IsEapk2(source);
            if (isEapk2) eapk = new Eapk2PackageReader(source, ownsSource: false);
            else zip = new ZipPackageReader(source, ownsSource: false);
            UpdatePackage package = new(source, zip, eapk, remote, path, name);
            package.Initialize(resolver);
            return package;
        } catch {
            zip?.Dispose();
            eapk?.Dispose();
            throw;
        }
    }

    private void Initialize(CurseForgeFileResolver resolver) {
        HashSet<string> names = new(StringComparer.Ordinal);
        foreach (PackageEntry entry in _entries) {
            if (!names.Add(entry.RawName)) throw new InvalidDataException("更新包包含重复条目：" + entry.RawName);
            _entryMap[entry.RawName] = entry;
        }
        bool hasSettings = _entryMap.ContainsKey("ea_settings.json");
        bool hasManifest = _entryMap.ContainsKey("ea_manifest.json");
        if (hasSettings && hasManifest) {
            Kind = UpdatePackageKind.Eapack;
            _settings = ReadJson("ea_settings.json", "ea_settings.json");
            _manifest = ReadJson("ea_manifest.json", "ea_manifest.json");
            ReadEapackMetadata();
            BuildEapackOrModrinthCatalog(resolver, true);
        } else {
            string indexName = FindSingle("modrinth.index.json");
            string cfName = FindSingle("manifest.json");
            if (indexName != null) {
                Kind = UpdatePackageKind.Modrinth;
                BuildModrinthCatalog(resolver, indexName);
            } else if (cfName != null) {
                Kind = UpdatePackageKind.CurseForge;
                BuildCurseForgeCatalog(resolver, cfName);
            } else {
                throw new InvalidDataException("不是支持的更新包：缺少 ea_manifest.json / modrinth.index.json / manifest.json");
            }
        }
        if (Kind != UpdatePackageKind.Eapack && !HasSignature) {
            Info.Signed = false;
            SignatureReason = "未签名";
            Info.SignatureReason = SignatureReason;
        }
        if (_files.Count == 0) throw new InvalidDataException("更新包不包含可更新的文件");
        foreach (PackageFile file in _files) {
            if (file.Source == UpdateSourceKind.Download && (file.DownloadUrls.Count == 0 || !HasAnyHash(file))) {
                file.Unsupported = true;
                if (file.ClientUnsupported || file.Optional) AddWarning("可选或仅服务端文件缺少下载地址或哈希，已跳过：" + file.RelativePath);
                else AddBlockingError("必需的下载文件缺少下载地址或哈希，无法安全更新：" + file.RelativePath);
            }
            if (Format == UpdatePackageFormat.Eapk2 && file.Source == UpdateSourceKind.Package && !HasSignature && !HasAnyHash(file)) {
                file.Unsupported = true;
                AddBlockingError("EAPK2 条目缺少 SHA1，且更新包没有可验证的签名：" + file.RelativePath);
            }
        }
        _files.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.RelativePath, b.RelativePath));
        PathSafety.ValidateTargetSet(_files.Select(f => f.RelativePath));
        Info.Warnings = Info.Warnings.Distinct().ToList();
        Info.DisplayName = FirstNonEmpty(Info.DisplayName, Info.Name, Info.SourceFileName, "整合包更新");
        Info.Name = FirstNonEmpty(Info.Name, Info.DisplayName);
    }

    internal void SetSignatureResult(bool? verified, string reason) {
        SignatureVerified = verified;
        SignatureReason = reason ?? "";
        Info.SignatureReason = SignatureReason;
    }

    public void SetSource(string platform, string projectId, string versionId, string displayName, string version) {
        if (!string.IsNullOrEmpty(platform)) Info.SourcePlatform = platform;
        if (!string.IsNullOrEmpty(projectId)) Info.SourceProjectId = projectId;
        if (!string.IsNullOrEmpty(versionId)) Info.SourceVersionId = versionId;
        if (!string.IsNullOrEmpty(displayName)) { Info.DisplayName = displayName; Info.Name = displayName; }
        if (!string.IsNullOrEmpty(version)) Info.Version = version;
        Info.Identifier = FirstNonEmpty(Info.SourcePlatform + ":" + Info.SourceProjectId + ":" + Info.SourceVersionId, Info.Identifier);
    }

    private void ReadEapackMetadata() {
        Info.FormatVersion = _settings["format_version"]?.ToString() ?? "";
        Info.DisplayName = _manifest["pack_name"]?.ToString() ?? "";
        Info.Version = _manifest["pack_version"]?.ToString() ?? "";
        JToken deps = _manifest["dependencies"] ?? _settings["dependencies"];
        ReadDependencies(deps);
        JToken recommended = _settings["recommended_strategies"];
        if (recommended is JObject rec) {
            foreach (JProperty property in rec.Properties()) Info.RecommendedStrategies[property.Name] = property.Value?.ToString() ?? "";
        }
        JToken whitelist = _settings["whitelist"] ?? _manifest["whitelist"];
        if (whitelist is JArray wl) foreach (JToken item in wl) if (!string.IsNullOrEmpty(item.ToString())) Info.Whitelist.Add(item.ToString());
        JToken excluded = _settings["excluded_folders"];
        if (excluded is JArray ex) foreach (JToken item in ex) if (!string.IsNullOrEmpty(item.ToString())) Info.ExcludedFolders.Add(item.ToString());
        string signature = _manifest["signature"]?.ToString() ?? "";
        if (!string.IsNullOrEmpty(signature)) {
            HasSignature = true;
            SignatureExpected = signature;
            SignatureVersion = _manifest["signature_version"]?.Value<int?>() ?? 1;
            if (SignatureVersion != 1 && SignatureVersion != 2)
                throw new InvalidDataException("更新包使用了当前版本不支持的签名版本：" + SignatureVersion);
            Info.Signed = true;
            SignatureReason = "待校验";
        } else {
            HasSignature = false;
            Info.Signed = false;
            SignatureReason = "未签名";
        }
        Info.Signed = HasSignature ? true : false;
    }

    private void ReadDependencies(JToken deps) {
        if (deps is not JObject obj) return;
        foreach (JProperty property in obj.Properties()) {
            if (property.Name.Equals("minecraft", StringComparison.OrdinalIgnoreCase)) Info.GameVersion = property.Value?.ToString() ?? "";
            else if (string.IsNullOrEmpty(Info.Loader)) Info.Loader = property.Name + " " + property.Value;
        }
    }

    private void BuildModrinthCatalog(CurseForgeFileResolver resolver, string indexName) {
        JObject index = ReadJson(indexName, "modrinth.index.json");
        Info.FormatVersion = index["formatVersion"]?.ToString() ?? "";
        Info.SourcePlatform = "Modrinth";
        Info.Name = index["name"]?.ToString() ?? "";
        Info.Version = index["versionId"]?.ToString() ?? "";
        ReadDependencies(index["dependencies"]);
        string prefix = indexName.Substring(0, indexName.Length - "modrinth.index.json".Length);
        Dictionary<string, PackageFile> map = new(StringComparer.OrdinalIgnoreCase);
        ReadIndexFiles(index, map);
        AddOverrides(map, prefix + "overrides/");
        AddOverrides(map, prefix + "client-overrides/");
        ApplyHashes(map);
        AddEapkEntryHashes(map);
        _files.AddRange(map.Values);
        ReadChangelog();
    }

    private void BuildEapackOrModrinthCatalog(CurseForgeFileResolver resolver, bool eapack) {
        string indexName = FindSingle("modrinth.index.json");
        if (indexName == null) throw new InvalidDataException("更新包缺少 modrinth.index.json，无法确定文件变更");
        string prefix = indexName.Substring(0, indexName.Length - "modrinth.index.json".Length);
        _hashes = TryReadJson("ea_hashes.json");
        if (_hashes != null) {
            JToken partial = _hashes["partial_tops"];
            if (partial is JArray partialArray) foreach (JToken item in partialArray) if (!string.IsNullOrEmpty(item.ToString())) Info.PartialTops.Add(item.ToString());
        }
        JObject index = ReadJson(indexName, "modrinth.index.json");
        Info.Name = FirstNonEmpty(Info.Name, index["name"]?.ToString(), "");
        Info.Version = FirstNonEmpty(Info.Version, index["versionId"]?.ToString(), "");
        ReadDependencies(index["dependencies"]);
        Dictionary<string, PackageFile> map = new(StringComparer.OrdinalIgnoreCase);
        ReadIndexFiles(index, map);
        AddOverrides(map, prefix + "overrides/");
        if (!eapack) AddOverrides(map, prefix + "client-overrides/");
        ApplyHashes(map);
        AddEapkEntryHashes(map);
        _files.AddRange(map.Values);
        ReadChangelog();
        if (eapack) {
            Info.FormatVersion = _settings["format_version"]?.ToString() ?? Info.FormatVersion;
            Info.SourcePlatform = "Pulses Easier";
        }
    }

    private void ReadIndexFiles(JObject index, Dictionary<string, PackageFile> map) {
        JArray files = index["files"] as JArray;
        if (files == null) return;
        foreach (JToken token in files) {
            if (token is not JObject item) continue;
            string path = item["path"]?.ToString();
            if (string.IsNullOrEmpty(path)) throw new InvalidDataException("modrinth.index.json 中存在空路径");
            path = PathSafety.NormalizeRelative(path);
            PackageFile file = new() {
                RelativePath = path,
                Source = UpdateSourceKind.Download,
                DisplayName = Path.GetFileName(path)
            };
            JObject hashes = item["hashes"] as JObject;
            if (hashes != null) {
                file.Sha1 = hashes["sha1"]?.ToString();
                file.Sha256 = hashes["sha256"]?.ToString();
                file.Sha512 = hashes["sha512"]?.ToString();
            }
            JArray downloads = item["downloads"] as JArray;
            if (downloads != null) foreach (JToken url in downloads) if (!string.IsNullOrEmpty(url.ToString())) file.DownloadUrls.Add(url.ToString());
            long size = item["fileSize"]?.Value<long?>() ?? -1;
            file.Size = size > 0 ? size : -1;
            JToken env = item["env"]?["client"];
            if (env != null) {
                string client = env.ToString();
                if (client.Equals("optional", StringComparison.OrdinalIgnoreCase)) file.Optional = true;
                else if (client.Equals("unsupported", StringComparison.OrdinalIgnoreCase)) { file.Unsupported = true; file.ClientUnsupported = true; }
            }
            if (map.ContainsKey(path)) throw new InvalidDataException("modrinth.index.json 中存在重复路径：" + path);
            map[path] = file;
        }
    }

    private void AddOverrides(Dictionary<string, PackageFile> map, string prefix, bool skipRootMetadata = false) {
        if (prefix == null) prefix = "";
        Dictionary<string, string> overrideByPath = new(StringComparer.OrdinalIgnoreCase);
        foreach (PackageEntry entry in _entries) {
            if (entry.IsDirectory || !entry.RawName.StartsWith(prefix, StringComparison.Ordinal)) continue;
            string rel = entry.RawName.Substring(prefix.Length);
            if (string.IsNullOrEmpty(rel)) continue;
            if (skipRootMetadata && (rel.Equals("manifest.json", StringComparison.OrdinalIgnoreCase) ||
                                     rel.Equals("modlist.html", StringComparison.OrdinalIgnoreCase) ||
                                     rel.Equals("modrinth.index.json", StringComparison.OrdinalIgnoreCase))) continue;
            string path = PathSafety.NormalizeRelative(rel);
            if (overrideByPath.TryGetValue(path, out string existingName)) {
                if (existingName != entry.RawName) AddWarning("更新包同一路径出现多个 override 条目，按后出现者为准：" + path);
            }
            overrideByPath[path] = entry.RawName;
            if (!map.TryGetValue(path, out PackageFile file)) {
                file = new PackageFile { RelativePath = path, DisplayName = Path.GetFileName(path) };
                map[path] = file;
            }
            file.Source = UpdateSourceKind.Package;
            file.PackageEntryName = entry.RawName;
            // CRC32 只属于 ZIP；EAPK2 的默认值 0 不是有效校验值。
            file.ZipCrc32 = Format == UpdatePackageFormat.Zip ? entry.Crc32 : null;
            file.Size = entry.LogicalSize;
            file.Unsupported = false;
            // override 才是本次实际要写入的内容；index 的哈希只描述下载文件，不能拿来校验 override。
            file.Sha1 = null;
            file.Sha256 = null;
            file.Sha512 = null;
            file.HashAlgorithm = null;
            file.HashValue = null;
        }
    }

    private void ApplyHashes(Dictionary<string, PackageFile> map) {
        if (_hashes == null) return;
        if (_hashes["files"] is not JObject files) return;
        foreach (JProperty property in files.Properties()) {
            string path;
            try { path = PathSafety.NormalizeRelative(property.Name); } catch { continue; }
            if (!map.TryGetValue(path, out PackageFile file)) continue;
            if (property.Value is not JObject item) continue;
            string algorithm = UpdateHashing.ParseAlgorithmAlias(item["algo"]?.ToString());
            string value = item["value"]?.ToString() ?? "";
            if (value.Length == 0) continue;
            if (file.Source == UpdateSourceKind.Package || (string.IsNullOrEmpty(file.Sha1) && string.IsNullOrEmpty(file.Sha256) && string.IsNullOrEmpty(file.Sha512))) {
                file.HashAlgorithm = algorithm;
                file.HashValue = value;
            }
        }
    }

    private void AddEapkEntryHashes(Dictionary<string, PackageFile> map) {
        foreach (PackageFile file in map.Values) {
            if (file.Source != UpdateSourceKind.Package || !string.IsNullOrEmpty(file.HashValue)) continue;
            if (_entryMap.TryGetValue(file.PackageEntryName, out PackageEntry entry) && !string.IsNullOrEmpty(entry.Sha1)) {
                file.HashAlgorithm = "sha1";
                file.HashValue = entry.Sha1;
            }
        }
    }

    private void BuildCurseForgeCatalog(CurseForgeFileResolver resolver, string manifestName) {
        JObject manifest = ReadJson(manifestName, "manifest.json");
        if (manifest["manifestType"] != null && !string.Equals(manifest["manifestType"].ToString(), "minecraftModpack", StringComparison.OrdinalIgnoreCase)) {
            AddWarning("CurseForge 清单类型不是 minecraftModpack：" + manifest["manifestType"]);
        }
        JObject minecraft = manifest["minecraft"] as JObject;
        if (minecraft != null) {
            Info.GameVersion = minecraft["version"]?.ToString() ?? "";
            if (minecraft["modLoaders"] is JArray loaders) {
                JObject primary = loaders.OfType<JObject>().FirstOrDefault(l => l["primary"]?.Value<bool?>() == true) ?? loaders.OfType<JObject>().FirstOrDefault();
                if (primary != null) Info.Loader = primary["id"]?.ToString() ?? "";
            }
        }
        Info.FormatVersion = manifest["manifestVersion"]?.ToString() ?? "";
        Info.SourcePlatform = "CurseForge";
        string prefix = manifestName.Substring(0, manifestName.Length - "manifest.json".Length);
        List<CurseForgeReference> refs = new();
        HashSet<long> seenFiles = new();
        if (manifest["files"] is JArray files) {
            foreach (JToken token in files) {
                if (token is not JObject item) continue;
                long projectId = item["projectID"]?.Value<long?>() ?? 0;
                long fileId = item["fileID"]?.Value<long?>() ?? 0;
                if (fileId <= 0) continue;
                if (!seenFiles.Add(fileId)) continue;
                refs.Add(new CurseForgeReference { ProjectId = projectId, FileId = fileId, Required = item["required"]?.Value<bool?>() ?? true });
            }
        }
        Dictionary<string, PackageFile> map = new(StringComparer.OrdinalIgnoreCase);
        if (refs.Count > 0) {
            if (resolver == null) throw new InvalidDataException("CurseForge 整合包需要在线解析文件信息，当前未提供解析器");
            IReadOnlyList<CurseForgeResolvedFile> resolved = resolver(refs) ?? Array.Empty<CurseForgeResolvedFile>();
            Dictionary<(long, long), CurseForgeResolvedFile> resolvedMap = new();
            foreach (CurseForgeResolvedFile file in resolved) if (file != null) resolvedMap[(file.ProjectId, file.FileId)] = file;
            foreach (CurseForgeReference reference in refs) {
                if (!resolvedMap.TryGetValue((reference.ProjectId, reference.FileId), out CurseForgeResolvedFile file)) {
                    string message = $"无法获取 CurseForge 文件元数据（项目 {reference.ProjectId}，文件 {reference.FileId}）";
                    if (reference.Required) AddBlockingError(message + "，必需的 Mod 无法更新"); else AddWarning(message + "，可选文件已跳过");
                    continue;
                }
                if (string.IsNullOrEmpty(file.TargetPath)) {
                    string message = $"CurseForge 文件没有目标路径（文件 {reference.FileId}）";
                    if (reference.Required) AddBlockingError(message); else AddWarning(message + "，可选文件已跳过");
                    continue;
                }
                if (file.DownloadUrls == null || file.DownloadUrls.Count == 0 || string.IsNullOrEmpty(file.Sha1)) {
                    string message = $"CurseForge 文件缺少下载地址或 SHA1（项目 {reference.ProjectId}，文件 {reference.FileId}）";
                    if (reference.Required) AddBlockingError(message); else AddWarning(message + "，可选文件已跳过");
                    continue;
                }
                string path = PathSafety.NormalizeRelative(file.TargetPath);
                PackageFile target = new() {
                    RelativePath = path,
                    Source = UpdateSourceKind.Download,
                    FileName = file.FileName,
                    DisplayName = file.FileName,
                    Size = file.Size > 0 ? file.Size : -1,
                    Optional = !reference.Required,
                    DownloadUrls = new List<string>(file.DownloadUrls),
                    MapArchive = file.MapArchive
                };
                if (string.Equals(file.HashAlgorithm, "md5", StringComparison.OrdinalIgnoreCase)) {
                    target.HashAlgorithm = "md5";
                    target.HashValue = file.Sha1;
                } else {
                    target.Sha1 = file.Sha1;
                }
                if (map.ContainsKey(path)) {
                    AddWarning("CurseForge 清单映射到重复路径，保留前一个：" + path);
                    continue;
                }
                map[path] = target;
            }
        }
        string overrides = manifest["overrides"]?.ToString() ?? "";
        if (!string.IsNullOrEmpty(overrides)) {
            string trimmed = overrides.TrimEnd('/');
            if (trimmed == "." || trimmed == "./") AddOverrides(map, prefix, skipRootMetadata: true);
            else {
                string normalizedOverrides = PathSafety.NormalizeRelative(trimmed);
                AddOverrides(map, prefix + normalizedOverrides + "/");
            }
        }
        AddOverrides(map, prefix + "client-overrides/");
        _files.AddRange(map.Values);
        ReadChangelog();
    }

    private void ReadChangelog() {
        foreach (string name in new[] { "changelog.md", "CHANGELOG.md" }) {
            if (!_entryMap.TryGetValue(name, out PackageEntry entry)) continue;
            try {
                Info.Changelog = Encoding.UTF8.GetString(StreamLimits.ReadAll(OpenLogical(entry), 256 << 10, "changelog"));
                return;
            } catch { }
        }
        if (!string.IsNullOrEmpty(Info.Changelog)) return;
        JToken legacy = _settings["changelog_markdown"];
        if (legacy != null) Info.Changelog = legacy.ToString();
    }

    private string FindSingle(string fileName) {
        List<string> matches = _entries.Where(e => e.RawName == fileName || e.RawName.EndsWith("/" + fileName, StringComparison.Ordinal)).Select(e => e.RawName).ToList();
        if (matches.Count == 0) return null;
        if (matches.Count > 1) throw new InvalidDataException($"更新包中包含多个 {fileName}");
        return matches[0];
    }

    private JObject ReadJson(string entryName, string what) {
        if (!_entryMap.TryGetValue(entryName, out PackageEntry entry)) throw new InvalidDataException($"更新包缺少 {what}");
        return CanonicalJson.ParseObject(StreamLimits.ReadAll(OpenLogical(entry), 64 << 20, what + " "), what);
    }

    private JObject TryReadJson(string entryName) {
        if (!_entryMap.TryGetValue(entryName, out PackageEntry entry)) return null;
        try { return CanonicalJson.ParseObject(StreamLimits.ReadAll(OpenLogical(entry), 64 << 20, entryName + " "), entryName); }
        catch { return null; }
    }

    internal PackageEntry FindEntry(string rawName) {
        if (string.IsNullOrEmpty(rawName)) return null;
        return _entryMap.TryGetValue(rawName, out PackageEntry entry) ? entry : null;
    }

    internal Stream OpenLogical(PackageEntry entry) {
        SyncRemoteIntegrity();
        if (_eapk != null) return _eapk.OpenLogical(entry);
        return _zip.OpenLogical(entry);
    }

    internal void ResetDecompressionBudget() => _eapk?.ResetDecompressionBudget();

    private void SyncRemoteIntegrity() {
        if (_source is not HttpRangeSource remoteSource) return;
        Info.UsedRangeReads = !remoteSource.UsedFullDownload;
        if (remoteSource.UsedFullDownload && !string.IsNullOrEmpty(Info.ExpectedPackageHash)) {
            Info.PackageHashVerified = true;
            Info.PackageSha1 = Info.ExpectedPackageHash.Length == 40 ? Info.ExpectedPackageHash : remoteSource.ComputedSha1;
            Info.Warnings.RemoveAll(w => w.Contains("HTTP Range 分段读取"));
            if (!Info.Warnings.Any(w => w.Contains("分段读取失败"))) Info.Warnings.Add("在线分段读取失败，已回退完整更新包并校验。");
        }
    }

    internal byte[] ReadEntry(PackageEntry entry, long maxBytes = 64L << 20) {
        return StreamLimits.ReadAll(OpenLogical(entry), maxBytes, entry.RawName + " ");
    }

    private void AddWarning(string message) {
        if (!string.IsNullOrEmpty(message) && !Info.Warnings.Contains(message)) Info.Warnings.Add(message);
    }

    private void AddBlockingError(string message) {
        if (!string.IsNullOrEmpty(message) && !Info.BlockingErrors.Contains(message)) Info.BlockingErrors.Add(message);
    }

    private static bool HasAnyHash(PackageFile file) {
        return !string.IsNullOrEmpty(file.Sha1) || !string.IsNullOrEmpty(file.Sha256) || !string.IsNullOrEmpty(file.Sha512) || !string.IsNullOrEmpty(file.HashValue);
    }

    private static string FirstNonEmpty(params string[] values) {
        foreach (string value in values) if (!string.IsNullOrEmpty(value)) return value;
        return "";
    }

    public void Dispose() {
        if (_disposed) return;
        _disposed = true;
        _zip?.Dispose();
        _eapk?.Dispose();
        _source?.Dispose();
    }
}
