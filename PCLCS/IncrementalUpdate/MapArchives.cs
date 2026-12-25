#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace PCLCS.IncrementalUpdate;

/// <summary>
/// CurseForge 地图压缩包解压。目标目录固定为 saves；仍做与包内文件相同的路径逃逸和符号链接检查。
/// </summary>
public static class MapArchives {
    public static void ExtractToDirectory(string archivePath, string outputDirectory, CancellationToken cancellation = default) {
        if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath)) throw new FileNotFoundException("地图压缩包不存在", archivePath);
        if (string.IsNullOrWhiteSpace(outputDirectory)) throw new ArgumentException("地图输出目录为空", nameof(outputDirectory));
        string root = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(root);
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("地图输出目录是符号链接：" + root);
        using FileRandomAccessSource source = new(archivePath);
        using ZipPackageReader zip = new(source, ownsSource: false);
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (PackageEntry entry in zip.Entries) {
            cancellation.ThrowIfCancellationRequested();
            if (entry.IsDirectory) continue;
            string relative = PathSafety.NormalizeRelative(entry.RawName);
            if (!seen.Add(relative)) throw new InvalidDataException("地图压缩包包含重复路径：" + relative);
            string target = PathSafety.CombineWithin(root, relative);
            PathSafety.EnsureNoReparsePoint(root, relative);
            string parent = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            using Stream input = zip.OpenLogical(entry);
            using FileStream output = new(target, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.SequentialScan);
            input.CopyTo(output, 1 << 20);
            output.Flush(true);
        }
    }
}
