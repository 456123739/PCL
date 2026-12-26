#nullable disable
using System.Collections.Generic;

namespace PCLCS.IncrementalUpdate;

/// <summary>更新包中的文件来自哪里。</summary>
public enum UpdateSourceKind {
    /// <summary>直接从更新包内读取（overrides 或 EAPK2 条目）。</summary>
    Package,
    /// <summary>按 index 声明的 URL 下载。</summary>
    Download
}

/// <summary>更新策略，与 Pulses Easier 的策略名称保持对应。</summary>
public enum UpdateStrategy {
    /// <summary>完全匹配：新增/覆盖，并删除包中已移除的文件。</summary>
    FullMatch,
    /// <summary>替换重名：新增与同名覆盖，不删除额外文件。</summary>
    ReplaceSame,
    /// <summary>跳过重名：只补缺失文件。</summary>
    SkipSame,
    /// <summary>保留键位：覆盖后把本地 key_* 行写回。</summary>
    MergeKeys,
    /// <summary>智能剔除：覆盖内容，但保留优化/渲染类模组的本地配置。</summary>
    SmartExclude
}

/// <summary>更新包类型。</summary>
public enum UpdatePackageKind {
    Eapack,
    Modrinth,
    CurseForge
}

/// <summary>更新包容器格式。</summary>
public enum UpdatePackageFormat {
    Zip,
    Eapk2
}

/// <summary>包内文件的逻辑变换。</summary>
public enum PackageTransform {
    None,
    Jar,
    Mca
}

/// <summary>用于比较文件内容的哈希类型。</summary>
public enum HashAlgorithmKind {
    Sha1,
    Sha256,
    Sha512,
    Blake2b128
}

/// <summary>更新签名校验结果。</summary>
public enum SignatureStatus {
    Unsigned,
    Verified,
    Failed
}

/// <summary>一个文件相对于更新包目标的变化。</summary>
public enum UpdateChange {
    /// <summary>目标存在，本地不存在。</summary>
    Add,
    /// <summary>目标存在，本地存在且不同。</summary>
    Modify,
    /// <summary>目标不存在，本地存在，将被删除。</summary>
    Delete,
    /// <summary>目标与本地一致。</summary>
    Unchanged,
    /// <summary>按勾选/策略不应用。</summary>
    Skip
}

/// <summary>文件内容标识；大小未知时为 -1。</summary>
public sealed class FileHash {
    public string Algorithm { get; set; } = "sha1";
    public string Value { get; set; } = "";
    public long Size { get; set; } = -1;
}

/// <summary>EAPK2 条目中的一个数据块区间。</summary>
public sealed class PackageChunk {
    public int Block { get; set; }
    public int Offset { get; set; }
    public int Length { get; set; }
}

/// <summary>更新包中的一个原始条目，保留签名使用的原始顺序与名称。</summary>
public sealed class PackageEntry {
    public int Ordinal { get; set; }
    public string RawName { get; set; } = "";
    public bool IsDirectory { get; set; }
    public long LogicalSize { get; set; }
    public long StoredSize { get; set; }
    public long CompressedSize { get; set; }
    public uint Crc32 { get; set; }
    public int CompressionMethod { get; set; }
    public int Flags { get; set; }
    public long LocalHeaderOffset { get; set; }
    public PackageTransform Transform { get; set; }
    public string Sha1 { get; set; }
    public bool Inline { get; set; }
    public string InlineBase64 { get; set; }
    public List<PackageChunk> Chunks { get; set; } = new();
}

/// <summary>包内声明的目标文件。它可能从包内读取，也可能通过 URL 下载。</summary>
public sealed class PackageFile {
    public string RelativePath { get; set; } = "";
    public string PackageEntryName { get; set; }
    public List<string> DownloadUrls { get; set; } = new();
    public string FileName { get; set; } = "";
    public string Sha1 { get; set; }
    public string Sha256 { get; set; }
    public string Sha512 { get; set; }
    /// <summary>ea_hashes 中声明的算法。</summary>
    public string HashAlgorithm { get; set; }
    /// <summary>ea_hashes 中声明的值。</summary>
    public string HashValue { get; set; }
    public long Size { get; set; } = -1;
    public bool Optional { get; set; }
    public bool Unsupported { get; set; }
    /// <summary>清单明确声明该项不适用于客户端（例如 Modrinth 的 server-only）。</summary>
    public bool ClientUnsupported { get; set; }
    /// <summary>CurseForge 地图压缩包：下载后的 .pclmap 缓存还需解压到 saves。</summary>
    public bool MapArchive { get; set; }
    public string DisplayName { get; set; }
    public uint? ZipCrc32 { get; set; }
    public UpdateSourceKind Source { get; set; }

    public bool HasDownload => DownloadUrls != null && DownloadUrls.Count > 0;
}

/// <summary>更新包解析后的元数据。</summary>
public sealed class UpdatePackageInfo {
    public string DisplayName { get; set; } = "";
    public string Version { get; set; } = "";
    public string Changelog { get; set; } = "";
    public string SourceFileName { get; set; } = "";
    public string PackageSha256 { get; set; } = "";
    public string PackageSha1 { get; set; } = "";
    /// <summary>平台记录的整包哈希与算法；Range 模式下可能未实际校验。</summary>
    public string ExpectedPackageHash { get; set; } = "";
    public string ExpectedPackageHashAlgorithm { get; set; } = "";
    public bool PackageHashVerified { get; set; }
    /// <summary>在线包是否通过 HTTP Range 读取；该模式不下载整包，因而不能校验整包哈希。</summary>
    public bool UsedRangeReads { get; set; }
    public long PackageSize { get; set; }
    public string Name { get; set; } = "";
    public string GameVersion { get; set; } = "";
    public string Loader { get; set; } = "";
    public string FormatVersion { get; set; } = "";
    public bool? Signed { get; set; }
    public string SignatureReason { get; set; } = "";
    public bool Remote { get; set; }
    public string Identifier { get; set; } = "";
    public string SourcePlatform { get; set; } = "";
    public string SourceProjectId { get; set; } = "";
    public string SourceVersionId { get; set; } = "";
    public List<string> Whitelist { get; set; } = new();
    public List<string> ExcludedFolders { get; set; } = new();
    public List<string> PartialTops { get; set; } = new();
    public Dictionary<string, string> RecommendedStrategies { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
    /// <summary>无法安全继续更新包的硬性错误，由计划器复制到计划并阻止应用。</summary>
    public List<string> BlockingErrors { get; set; } = new();
}

/// <summary>用户对某个顶层目录的更新策略。</summary>
public sealed class PolicyGroup {
    public string Key { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public UpdateStrategy Strategy { get; set; }
}

/// <summary>一组目录策略，附带包内逐路径的推荐策略。</summary>
public sealed class UpdatePolicySet {
    public Dictionary<string, PolicyGroup> Groups { get; set; } = new();
    public Dictionary<string, string> PathStrategies { get; set; } = new();
    /// <summary>首次更新没有旧清单时，是否允许“完全匹配”删除本地未管理文件。默认关闭以防误删。</summary>
    public bool AllowInitialDelete { get; set; }
    /// <summary>是否把地图压缩包解压到 saves；关闭则只保留 .pclmap 缓存。默认开启。</summary>
    public bool MapExtract { get; set; } = true;

    public PolicyGroup GetGroup(string key) {
        return Groups.TryGetValue(key, out PolicyGroup group) ? group : null;
    }
}

/// <summary>CurseForge manifest 中的文件引用。</summary>
public sealed class CurseForgeReference {
    public long ProjectId { get; set; }
    public long FileId { get; set; }
    public bool Required { get; set; } = true;
}

/// <summary>PCL 侧解析出的 CurseForge 文件下载信息。</summary>
public sealed class CurseForgeResolvedFile {
    public long ProjectId { get; set; }
    public long FileId { get; set; }
    public string TargetPath { get; set; } = "";
    public string FileName { get; set; } = "";
    public string Sha1 { get; set; } = "";
    /// <summary>Sha1 字段实际使用的算法；CurseForge 旧文件可能只有 MD5。</summary>
    public string HashAlgorithm { get; set; } = "sha1";
    public long Size { get; set; } = -1;
    public List<string> DownloadUrls { get; set; } = new();
    public bool Required { get; set; } = true;
    /// <summary>该文件是 CurseForge 地图压缩包，需要解压到 saves。</summary>
    public bool MapArchive { get; set; }
}

/// <summary>由 PCL 提供 CurseForge fileID → 下载元数据；PCLCS 不内嵌 CurseForge API Key。</summary>
public delegate IReadOnlyList<CurseForgeResolvedFile> CurseForgeFileResolver(IReadOnlyList<CurseForgeReference> files);

/// <summary>计划中的一个条目。</summary>
public sealed class PlanEntry {
    public string RelativePath { get; set; } = "";
    public UpdateChange Change { get; set; }
    public UpdateStrategy Strategy { get; set; }
    public string PolicyGroup { get; set; } = "";
    public PackageFile Target { get; set; }
    public PackageEntry PackageEntry { get; set; }
    public string ExpectedAlgorithm { get; set; }
    public string ExpectedHash { get; set; }
    public long ExpectedSize { get; set; } = -1;
    /// <summary>计划生成时本地文件的 SHA1；应用前复核本地未被修改。</summary>
    public string LocalSha1 { get; set; }
    public bool NeedsSource { get; set; }
    /// <summary>该条目是否属于本次受管文件；用户禁用目录、Unsupported 或不安全项不得写入清单。</summary>
    public bool IncludeInManifest { get; set; } = true;
    public bool UserModified { get; set; }
    public bool DeletionAllowed { get; set; }
    public string Reason { get; set; } = "";
    public bool IsMergeKeys => Strategy == UpdateStrategy.MergeKeys;
}

/// <summary>一次与当前实例比较后生成的完整更新计划。</summary>
public sealed class UpdatePlan {
    public string InstanceRoot { get; set; } = "";
    public string InstanceName { get; set; } = "";
    public string PlanId { get; set; } = "";
    public string StageDirectory { get; set; } = "";
    public UpdatePackageInfo Package { get; set; } = new();
    public UpdatePolicySet Policies { get; set; } = new();
    public List<PlanEntry> Entries { get; set; } = new();
    public List<string> Warnings { get; set; } = new();
    public List<string> Errors { get; set; } = new();
    public bool HasPreviousManifest { get; set; }
    public bool CanApply => Errors.Count == 0;
    public long DownloadBytes { get; set; }
    public long ExtractBytes { get; set; }
    public long PackageReadBytes { get; set; }
    public long DeleteBytes { get; set; }
    public long WriteBytes { get; set; }
    public int AddCount { get; set; }
    public int ModifyCount { get; set; }
    public int DeleteCount { get; set; }
    public int UnchangedCount { get; set; }
    public int SkipCount { get; set; }
    public int MergeKeyCount { get; set; }
    public int UserModifiedCount { get; set; }
    public List<string> PackageEntryNames { get; set; } = new();
    /// <summary>允许地图覆盖时，计划阶段现有 saves 文件的 SHA1；用于拒绝覆盖计划后新增或修改的存档。</summary>
    public Dictionary<string, string> MapLocalSha1 { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>完成更新后保存到实例的清单。</summary>
public sealed class AppliedManifest {
    public string Schema { get; set; } = "1";
    public string UpdatedAt { get; set; } = "";
    public UpdatePackageInfo Source { get; set; } = new();
    public Dictionary<string, AppliedManifestFile> Files { get; set; } = new();
}

/// <summary>清单中的单个文件。</summary>
public sealed class AppliedManifestFile {
    public string Sha1 { get; set; } = "";
    public long Size { get; set; }
}

/// <summary>应用结果。</summary>
public sealed class ApplyReport {
    public int Added { get; set; }
    public int Modified { get; set; }
    public int Deleted { get; set; }
    public int Skipped { get; set; }
    public bool RolledBack { get; set; }
    public string Message { get; set; } = "";
    public List<string> Warnings { get; set; } = new();
    /// <summary>本次应用实际解压的地图文件数。</summary>
    public int MapExtracted { get; set; }
    /// <summary>按存档策略跳过或内容相同而未写入的地图文件数。</summary>
    public int MapSkipped { get; set; }
}
