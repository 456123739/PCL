#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace PCLCS.IncrementalUpdate;

/// <summary>更新路径校验。目标平台是 Windows，因此拒绝设备名、ADS、尾随点/空格与大小写冲突。</summary>
public static class PathSafety {
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase) {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "COM¹", "COM²", "COM³", "LPT¹", "LPT²", "LPT³", "CONIN$", "CONOUT$", "CLOCK$"
    };

    public static string NormalizeRelative(string path) {
        if (string.IsNullOrWhiteSpace(path)) throw new InvalidDataException("文件路径为空");
        string normalized = path.Replace('\\', '/');
        if (normalized.StartsWith("/", StringComparison.Ordinal)) throw new InvalidDataException("拒绝绝对路径：" + path);
        if (normalized.Length > 1024) throw new InvalidDataException("文件路径过长：" + path);
        string[] segments = normalized.Split('/');
        StringBuilder builder = new();
        foreach (string segment in segments) {
            if (segment.Length == 0 || segment == "." || segment == "..") throw new InvalidDataException("拒绝非法路径段：" + path);
            if (segment.Length > 255) throw new InvalidDataException("路径段过长：" + path);
            if (segment.EndsWith(".", StringComparison.Ordinal) || segment.EndsWith(" ", StringComparison.Ordinal))
                throw new InvalidDataException("拒绝尾随点/空格的路径：" + path);
            if (segment.IndexOf(':') >= 0) throw new InvalidDataException("拒绝盘符/ADS 路径：" + path);
            foreach (char c in segment) {
                if (c < 0x20 || c == '<' || c == '>' || c == '"' || c == '|' || c == '?' || c == '*')
                    throw new InvalidDataException("拒绝非法字符的路径：" + path);
            }
            string stem = segment;
            int dot = stem.IndexOf('.');
            if (dot >= 0) stem = stem.Substring(0, dot);
            if (ReservedNames.Contains(stem.Trim())) throw new InvalidDataException("拒绝 Windows 保留设备名：" + path);
            if (builder.Length > 0) builder.Append('/');
            builder.Append(segment);
        }
        string result = builder.ToString();
        if (result.Length == 0) throw new InvalidDataException("文件路径为空");
        return result;
    }

    public static string GetGroupKey(string relativePath) {
        int slash = relativePath.IndexOf('/');
        return slash < 0 ? "#root" : relativePath.Substring(0, slash);
    }

    public static bool IsProtected(string relativePath, string instanceName) {
        string path = relativePath.ToLowerInvariant();
        if (path.StartsWith(".pcl-update/", StringComparison.Ordinal) || path.StartsWith(".pulses_easier/", StringComparison.Ordinal)) return true;
        if (path == ".pcl-update" || path == ".pulses_easier") return true;
        string[] tops = { "pcl/", "logs/", "crash-reports/", "natives/", "libraries/", "assets/", "versions/", "screenshots/" };
        foreach (string top in tops) if (path.StartsWith(top, StringComparison.Ordinal)) return true;
        if (path == "pcl.ini") return true;
        if (!string.IsNullOrEmpty(instanceName)) {
            string stem = instanceName.ToLowerInvariant();
            if (path == stem + ".json" || path == stem + ".jar") return true;
        }
        return false;
    }

    public static bool IsProtectedDeletion(string relativePath) {
        string path = relativePath.ToLowerInvariant();
        string top = path.Split('/')[0];
        if (top == "screenshots" || top == "saves" || top == "logs" || top == "crash-reports" || top == "natives" || top == "libraries" || top == "assets" || top == "versions" || top == "pcl") return true;
        return false;
    }

    public static string CombineWithin(string root, string relativePath) {
        string normalizedRoot = Path.GetFullPath(root);
        string full = Path.GetFullPath(Path.Combine(normalizedRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        string prefix = normalizedRoot.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal) ? normalizedRoot : normalizedRoot + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && !string.Equals(full, normalizedRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("路径超出实例目录：" + relativePath);
        return full;
    }

    /// <summary>
    /// 校验目标路径的父目录/目标本身没有 reparse point（junction/symlink），避免写入逃出实例。
    /// 不存在的父目录是允许的（稍后由应用器创建）。
    /// </summary>
    public static void EnsureNoReparsePoint(string root, string relativePath) {
        string[] parts = relativePath.Split('/');
        string current = Path.GetFullPath(root);
        for (int i = 0; i < parts.Length; i++) {
            current = Path.Combine(current, parts[i]);
            bool isLast = i == parts.Length - 1;
            if (Directory.Exists(current)) {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("目标目录包含符号链接/junction：" + relativePath);
                if (isLast) throw new InvalidDataException("目标路径是目录而不是文件：" + relativePath);
            } else if (isLast && File.Exists(current)) {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("目标文件是符号链接：" + relativePath);
            } else {
                break;
            }
        }
    }

    public static void ValidateTargetSet(IEnumerable<string> paths) {
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> directories = new(StringComparer.OrdinalIgnoreCase);
        foreach (string path in paths) {
            if (!seen.Add(path)) throw new InvalidDataException("更新包包含大小写重复的目标路径：" + path);
            string[] parts = path.Split('/');
            string prefix = "";
            for (int i = 0; i < parts.Length - 1; i++) {
                prefix = prefix.Length == 0 ? parts[i] : prefix + "/" + parts[i];
                if (seen.Contains(prefix)) throw new InvalidDataException("更新包中文件与目录路径冲突：" + path);
                directories.Add(prefix);
            }
        }
        foreach (string path in seen) {
            if (directories.Contains(path)) throw new InvalidDataException("更新包中文件与目录路径冲突：" + path);
        }
    }
}
