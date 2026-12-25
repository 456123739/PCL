using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace PCLPatcher
{
    internal sealed class PatcherException : Exception
    {
        public PatcherException(string message, Exception inner = null) : base(message, inner) { }
    }

    internal sealed class PayloadInfo
    {
        public string Version { get; set; }
        public string Commit { get; set; }
        public string Sha256 { get; set; }
        public long Size { get; set; }
        public byte[] Data { get; set; }
    }

    internal sealed class TargetInfo
    {
        public string ExePath { get; set; }
        public string Directory { get; set; }
        public string ProductName { get; set; }
        public string FileDescription { get; set; }
        public string Version { get; set; }
        public long Size { get; set; }
        public string Sha256 { get; set; }

        public static TargetInfo Inspect(string exePath)
        {
            string fullPath = Path.GetFullPath(exePath);
            if (!File.Exists(fullPath)) throw new PatcherException("目标 PCL 文件不存在：" + fullPath);
            FileVersionInfo info;
            try
            {
                info = FileVersionInfo.GetVersionInfo(fullPath);
            }
            catch (Exception ex)
            {
                throw new PatcherException("无法读取目标 PCL 的版本信息：" + ex.Message, ex);
            }
            string product = info.ProductName ?? "";
            string description = info.FileDescription ?? "";
            string fileName = Path.GetFileNameWithoutExtension(fullPath);
            bool productMatch = product.IndexOf("Plain Craft Launcher", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                description.IndexOf("Plain Craft Launcher", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                product.Equals("PCL", StringComparison.OrdinalIgnoreCase) ||
                                product.StartsWith("PCL ", StringComparison.OrdinalIgnoreCase);
            bool nameMatch = fileName.IndexOf("Plain Craft Launcher", StringComparison.OrdinalIgnoreCase) >= 0 ||
                             fileName.Equals("PCL", StringComparison.OrdinalIgnoreCase) ||
                             fileName.Equals("PCL2", StringComparison.OrdinalIgnoreCase);
            if (!productMatch && !nameMatch)
                throw new PatcherException("这不是可识别的 PCL 程序：\r\n" + fullPath + "\r\n请拖入 PCL 快捷方式（.lnk）或 Plain Craft Launcher 2.exe。");
            return new TargetInfo
            {
                ExePath = fullPath,
                Directory = Path.GetDirectoryName(fullPath),
                ProductName = product,
                FileDescription = description,
                Version = VersionUtil.Normalize(info.FileVersion ?? ""),
                Size = new FileInfo(fullPath).Length,
                Sha256 = HashUtil.Sha256File(fullPath)
            };
        }
    }

    internal static class VersionUtil
    {
        public static string Normalize(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            Match match = Regex.Match(raw, @"\d+(?:\.\d+){1,3}");
            return match.Success ? match.Value : raw.Trim();
        }

        public static Version Parse(string raw)
        {
            string normalized = Normalize(raw);
            Version version;
            return Version.TryParse(normalized, out version) ? version : null;
        }
    }

    internal static class HashUtil
    {
        public static string Sha256File(string path)
        {
            using (SHA256 sha = SHA256.Create())
            using (FileStream stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                return ToHex(sha.ComputeHash(stream));
            }
        }

        public static string Sha256Bytes(byte[] data)
        {
            using (SHA256 sha = SHA256.Create())
            {
                return ToHex(sha.ComputeHash(data));
            }
        }

        private static string ToHex(byte[] data)
        {
            StringBuilder builder = new StringBuilder(data.Length * 2);
            foreach (byte value in data) builder.Append(value.ToString("x2"));
            return builder.ToString();
        }
    }

    internal static class PayloadStore
    {
        private const string DataResource = "PCLPatcher.Payload.bin";
        private const string InfoResource = "PCLPatcher.Payload.info";

        public static PayloadInfo Load()
        {
            Assembly assembly = Assembly.GetExecutingAssembly();
            using (Stream dataStream = assembly.GetManifestResourceStream(DataResource))
            {
                if (dataStream == null)
                    throw new PatcherException("当前程序未内置 PCL 文件，请使用包含 payload 的正式构建。" );
                byte[] data;
                using (MemoryStream memory = new MemoryStream())
                {
                    dataStream.CopyTo(memory);
                    data = memory.ToArray();
                }
                Dictionary<string, string> info = ReadInfo(assembly);
                string version = Get(info, "version");
                string commit = Get(info, "commit");
                string expectedHash = Get(info, "sha256").ToLowerInvariant();
                long expectedSize;
                long.TryParse(Get(info, "size"), out expectedSize);
                if (string.IsNullOrEmpty(version)) throw new PatcherException("内置 payload 清单缺少版本信息。");
                if (string.IsNullOrEmpty(expectedHash)) throw new PatcherException("内置 payload 清单缺少 SHA256。");
                if (expectedSize > 0 && data.LongLength != expectedSize)
                    throw new PatcherException("内置 payload 大小与清单不一致。");
                string actualHash = HashUtil.Sha256Bytes(data);
                if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                    throw new PatcherException("内置 payload 的 SHA256 校验失败，安装包可能已损坏。");
                return new PayloadInfo
                {
                    Version = VersionUtil.Normalize(version),
                    Commit = commit,
                    Sha256 = actualHash,
                    Size = data.LongLength,
                    Data = data
                };
            }
        }

        private static Dictionary<string, string> ReadInfo(Assembly assembly)
        {
            using (Stream stream = assembly.GetManifestResourceStream(InfoResource))
            {
                if (stream == null) throw new PatcherException("当前程序缺少内置 payload 清单。");
                using (StreamReader reader = new StreamReader(stream, Encoding.UTF8, true))
                {
                    Dictionary<string, string> result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith("#")) continue;
                        int index = line.IndexOf('=');
                        if (index <= 0) continue;
                        result[line.Substring(0, index).Trim()] = line.Substring(index + 1).Trim();
                    }
                    return result;
                }
            }
        }

        private static string Get(Dictionary<string, string> info, string key)
        {
            string value;
            return info.TryGetValue(key, out value) ? value : "";
        }
    }

    internal static class ShortcutResolver
    {
        public static string Resolve(string shortcutPath)
        {
            Type shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) throw new PatcherException("系统缺少 WScript.Shell，无法解析快捷方式。");
            object shell = null;
            object shortcut = null;
            try
            {
                shell = Activator.CreateInstance(shellType);
                shortcut = shellType.InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { shortcutPath });
                string target = shortcut == null ? null : shortcut.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, shortcut, null) as string;
                if (string.IsNullOrWhiteSpace(target))
                    throw new PatcherException("快捷方式没有可解析的目标程序：" + shortcutPath);
                return target;
            }
            catch (PatcherException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new PatcherException("解析快捷方式失败：" + ex.Message, ex);
            }
            finally
            {
                if (shortcut != null)
                {
                    try { System.Runtime.InteropServices.Marshal.ReleaseComObject(shortcut); } catch { }
                }
                if (shell != null)
                {
                    try { System.Runtime.InteropServices.Marshal.ReleaseComObject(shell); } catch { }
                }
            }
        }
    }

    internal static class TargetResolver
    {
        public static TargetInfo Resolve(string input, Action<string> log)
        {
            string path = (input ?? "").Trim().Trim('"');
            if (path.Length == 0) throw new PatcherException("请拖入 PCL 快捷方式、PCL.exe 或其所在文件夹。");
            path = Environment.ExpandEnvironmentVariables(path);
            if (!Path.IsPathRooted(path)) path = Path.GetFullPath(path);

            if (Directory.Exists(path))
            {
                string direct = Path.Combine(path, "Plain Craft Launcher 2.exe");
                if (File.Exists(direct)) path = direct;
                else
                {
                    List<string> matches = Directory.GetFiles(path, "*.exe", SearchOption.TopDirectoryOnly)
                        .Where(file => IsPclExecutable(file)).ToList();
                    if (matches.Count == 0)
                        throw new PatcherException("该文件夹中没有找到 PCL（Plain Craft Launcher 2.exe）。");
                    if (matches.Count > 1)
                        throw new PatcherException("该文件夹中有多个可能的 PCL 程序，请直接拖入快捷方式或目标 exe。");
                    path = matches[0];
                }
            }
            else if (File.Exists(path))
            {
                string extension = Path.GetExtension(path).ToLowerInvariant();
                if (extension == ".lnk")
                {
                    log("正在解析快捷方式：" + path);
                    string target = ShortcutResolver.Resolve(path);
                    target = Environment.ExpandEnvironmentVariables(target);
                    if (!Path.IsPathRooted(target)) target = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path), target));
                    if (Directory.Exists(target)) return Resolve(target, log);
                    if (!File.Exists(target)) throw new PatcherException("快捷方式指向的 PCL 程序不存在：" + target);
                    path = target;
                }
                else if (extension != ".exe")
                {
                    throw new PatcherException("请拖入 PCL 快捷方式（.lnk）、PCL 的 exe，或 PCL 所在文件夹。");
                }
            }
            else
            {
                throw new FileNotFoundException("找不到拖入的快捷方式或程序：" + path);
            }

            TargetInfo info = TargetInfo.Inspect(path);
            log("已识别目标 PCL：" + info.ExePath);
            log("目标版本：" + (string.IsNullOrEmpty(info.Version) ? "未知" : info.Version) + "，文件大小 " + info.Size + " 字节");
            return info;
        }

        private static bool IsPclExecutable(string file)
        {
            try
            {
                FileVersionInfo info = FileVersionInfo.GetVersionInfo(file);
                string product = info.ProductName ?? "";
                string description = info.FileDescription ?? "";
                return product.IndexOf("Plain Craft Launcher", StringComparison.OrdinalIgnoreCase) >= 0 ||
                       description.IndexOf("Plain Craft Launcher", StringComparison.OrdinalIgnoreCase) >= 0 ||
                       product.Equals("PCL", StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }
    }

    internal sealed class PatchManifest
    {
        public string Schema { get; set; } = "1";
        public string TransactionId { get; set; }
        public string State { get; set; }
        public string CreatedUtc { get; set; }
        public string TargetDirectory { get; set; }
        public string TargetFileName { get; set; }
        public string PreSha256 { get; set; }
        public string PostSha256 { get; set; }
        public long PreSize { get; set; }
        public long PostSize { get; set; }
        public string PayloadVersion { get; set; }
        public string PayloadCommit { get; set; }
        public string PayloadSha256 { get; set; }
        public string BackupFile { get; set; } = "files\\0000.bin";

        public string DirectoryPath { get; set; }
        public string BackupPath { get { return Path.Combine(DirectoryPath, BackupFile); } }
        public string TargetPath { get { return Path.Combine(TargetDirectory, TargetFileName); } }

        public void Save()
        {
            List<string> lines = new List<string>();
            lines.Add("schema=" + Schema);
            lines.Add("transaction=" + TransactionId);
            lines.Add("state=" + State);
            lines.Add("createdUtc=" + CreatedUtc);
            lines.Add("targetDir=" + Encode(TargetDirectory));
            lines.Add("targetFile=" + Encode(TargetFileName));
            lines.Add("preSha256=" + PreSha256);
            lines.Add("postSha256=" + PostSha256);
            lines.Add("preSize=" + PreSize);
            lines.Add("postSize=" + PostSize);
            lines.Add("payloadVersion=" + PayloadVersion);
            lines.Add("payloadCommit=" + PayloadCommit);
            lines.Add("payloadSha256=" + PayloadSha256);
            lines.Add("backupFile=" + BackupFile);
            string manifestPath = Path.Combine(DirectoryPath, "manifest.txt");
            string tempPath = manifestPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllLines(tempPath, lines, new UTF8Encoding(false));
                if (File.Exists(manifestPath)) File.Replace(tempPath, manifestPath, null, true);
                else File.Move(tempPath, manifestPath);
            }
            finally
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }

        public static PatchManifest Load(string directory)
        {
            string manifestPath = Path.Combine(directory, "manifest.txt");
            if (!File.Exists(manifestPath)) throw new PatcherException("备份清单不存在：" + manifestPath);
            Dictionary<string, string> values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (string line in File.ReadAllLines(manifestPath, Encoding.UTF8))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                int index = line.IndexOf('=');
                if (index > 0) values[line.Substring(0, index)] = line.Substring(index + 1);
            }
            PatchManifest manifest = new PatchManifest
            {
                DirectoryPath = directory,
                Schema = Get(values, "schema"),
                TransactionId = Get(values, "transaction"),
                State = Get(values, "state"),
                CreatedUtc = Get(values, "createdUtc"),
                TargetDirectory = Decode(Get(values, "targetDir")),
                TargetFileName = Decode(Get(values, "targetFile")),
                PreSha256 = Get(values, "preSha256"),
                PostSha256 = Get(values, "postSha256"),
                PayloadVersion = Get(values, "payloadVersion"),
                PayloadCommit = Get(values, "payloadCommit"),
                PayloadSha256 = Get(values, "payloadSha256"),
                BackupFile = Get(values, "backupFile")
            };
            long size;
            if (long.TryParse(Get(values, "preSize"), out size)) manifest.PreSize = size;
            if (long.TryParse(Get(values, "postSize"), out size)) manifest.PostSize = size;
            Validate(manifest);
            return manifest;
        }

        private static void Validate(PatchManifest manifest)
        {
            if (manifest.Schema != "1") throw new PatcherException("不支持的备份清单格式：" + manifest.Schema);
            if (string.IsNullOrEmpty(manifest.TargetDirectory) || !Path.IsPathRooted(manifest.TargetDirectory) ||
                !Directory.Exists(manifest.TargetDirectory))
                throw new PatcherException("备份清单中的目标目录无效。");
            if (string.IsNullOrEmpty(manifest.TargetFileName) || Path.GetFileName(manifest.TargetFileName) != manifest.TargetFileName ||
                manifest.TargetFileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new PatcherException("备份清单中的目标文件名无效。");
            if (string.IsNullOrEmpty(manifest.BackupFile) || Path.IsPathRooted(manifest.BackupFile) ||
                manifest.BackupFile.Contains(".."))
                throw new PatcherException("备份清单中的备份文件路径无效。");
        }

        private static string Get(Dictionary<string, string> values, string key)
        {
            string value;
            return values.TryGetValue(key, out value) ? value : "";
        }

        private static string Encode(string value)
        {
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(value ?? ""));
        }

        private static string Decode(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            try { return Encoding.UTF8.GetString(Convert.FromBase64String(value)); }
            catch { return ""; }
        }
    }

    internal sealed class PatchResult
    {
        public bool AlreadyUpToDate { get; set; }
        public string TargetVersion { get; set; }
        public string TransactionDirectory { get; set; }
        public string TargetSha256 { get; set; }
    }

    internal sealed class PatchService
    {
        private readonly PayloadInfo _payload;
        private readonly string _backupRoot;

        public PayloadInfo Payload { get { return _payload; } }
        public string BackupRoot { get { return _backupRoot; } }

        public PatchService(PayloadInfo payload, string backupRoot = null)
        {
            _payload = payload;
            _backupRoot = string.IsNullOrEmpty(backupRoot)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCLPatcher", "Backups")
                : backupRoot;
        }

        public PatchResult Apply(TargetInfo target, Action<string> log)
        {
            if (target == null) throw new ArgumentNullException("target");
            if (_payload == null) throw new PatcherException("当前程序没有内置 PCL 文件。");
            if (!File.Exists(target.ExePath)) throw new PatcherException("目标 PCL 文件不存在：" + target.ExePath);

            if (string.Equals(target.Sha256, _payload.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                log("目标已经是当前内置版本，无需覆盖。");
                return new PatchResult { AlreadyUpToDate = true, TargetVersion = target.Version, TargetSha256 = target.Sha256 };
            }

            Version targetVersion = VersionUtil.Parse(target.Version);
            Version payloadVersion = VersionUtil.Parse(_payload.Version);
            if (targetVersion != null && payloadVersion != null && targetVersion > payloadVersion)
                throw new PatcherException("目标 PCL 版本（" + target.Version + "）高于本工具内置版本（" + _payload.Version + "），已拒绝降级覆盖。");

            EnsureCanReplace(target.ExePath);
            string transactionId = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + "_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            string transactionDir = Path.Combine(_backupRoot, transactionId);
            string backupDir = Path.Combine(transactionDir, "files");
            string backupPath = Path.Combine(backupDir, "0000.bin");
            System.IO.Directory.CreateDirectory(backupDir);

            log("目标：" + target.ExePath);
            log("目标版本：" + (string.IsNullOrEmpty(target.Version) ? "未知" : target.Version) + "，内置版本：" + _payload.Version);
            log("开始备份原 PCL 到：" + transactionDir);
            File.Copy(target.ExePath, backupPath, false);
            if (!string.Equals(HashUtil.Sha256File(backupPath), target.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new PatcherException("备份文件校验失败，已停止覆盖。");

            PatchManifest manifest = new PatchManifest
            {
                TransactionId = transactionId,
                DirectoryPath = transactionDir,
                State = "ready",
                CreatedUtc = DateTime.UtcNow.ToString("o"),
                TargetDirectory = target.Directory,
                TargetFileName = Path.GetFileName(target.ExePath),
                PreSha256 = target.Sha256,
                PostSha256 = _payload.Sha256,
                PreSize = target.Size,
                PostSize = _payload.Size,
                PayloadVersion = _payload.Version,
                PayloadCommit = _payload.Commit,
                PayloadSha256 = _payload.Sha256
            };
            manifest.Save();
            log("备份完成，记录事务：" + transactionId);

            manifest.State = "applying";
            manifest.Save();
            string tempPath = Path.Combine(target.Directory, ".pclpatcher-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                if (!string.Equals(HashUtil.Sha256File(target.ExePath), target.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new PatcherException("目标文件在备份后发生变化，已中止覆盖。");
                log("正在写入内置 PCL（原子替换）…");
                using (FileStream stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(_payload.Data, 0, _payload.Data.Length);
                    stream.Flush(true);
                }
                if (!string.Equals(HashUtil.Sha256File(tempPath), _payload.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new PatcherException("写入的临时文件 SHA256 与内置 payload 不一致。");
                File.Replace(tempPath, target.ExePath, null, true);
                tempPath = null;
                string afterHash = HashUtil.Sha256File(target.ExePath);
                if (!string.Equals(afterHash, _payload.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new PatcherException("覆盖后目标文件 SHA256 校验失败。");
                manifest.State = "applied";
                manifest.Save();
                log("覆盖完成，新版本：" + _payload.Version + "，SHA256：" + ShortHash(afterHash));
                return new PatchResult
                {
                    TargetVersion = _payload.Version,
                    TransactionDirectory = transactionDir,
                    TargetSha256 = afterHash
                };
            }
            catch (Exception ex)
            {
                try { if (tempPath != null && File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                log("覆盖失败：" + ex.Message);
                bool restored = false;
                try
                {
                    if (File.Exists(target.ExePath) &&
                        string.Equals(HashUtil.Sha256File(target.ExePath), target.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        restored = true;
                        log("目标文件尚未被改变，无需恢复。");
                    }
                    else
                    {
                        log("正在恢复覆盖前的 PCL…");
                        RestoreFile(transactionDir, manifest, log);
                        restored = true;
                    }
                    manifest.State = "rolled_back";
                }
                catch (Exception rollbackError)
                {
                    manifest.State = "rollback_failed";
                    log("恢复失败：" + rollbackError.Message);
                    try { manifest.Save(); } catch { }
                    throw new PatcherException("覆盖失败，且自动恢复失败。备份仍保留在：" + transactionDir + "\r\n" + rollbackError.Message, ex);
                }
                try { manifest.Save(); } catch { }
                if (!restored) log("恢复未完成。");
                throw new PatcherException("覆盖失败，已恢复原 PCL。原因：" + ex.Message, ex);
            }
        }

        public PatchResult RollbackLatest(string targetDirectory, Action<string> log)
        {
            PatchManifest manifest = FindBackups(targetDirectory)
                .Where(m => m.State == "applied")
                .OrderByDescending(m => m.CreatedUtc, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();
            if (manifest == null)
                throw new PatcherException("没有找到可还原的上次升级备份。");
            log("找到备份事务：" + manifest.TransactionId + "（" + manifest.CreatedUtc + "）");
            log("将还原：" + manifest.TargetPath);
            RestoreFile(manifest.DirectoryPath, manifest, log);
            manifest.State = "rolled_back";
            manifest.Save();
            log("还原完成。");
            return new PatchResult { TransactionDirectory = manifest.DirectoryPath, TargetVersion = manifest.PayloadVersion };
        }

        public IEnumerable<PatchManifest> FindBackups(string targetDirectory)
        {
            if (!System.IO.Directory.Exists(_backupRoot)) yield break;
            foreach (string directory in System.IO.Directory.GetDirectories(_backupRoot).OrderByDescending(d => d, StringComparer.OrdinalIgnoreCase))
            {
                PatchManifest manifest;
                try
                {
                    manifest = PatchManifest.Load(directory);
                }
                catch
                {
                    continue;
                }
                if (!string.IsNullOrEmpty(targetDirectory) &&
                    !string.Equals(Path.GetFullPath(manifest.TargetDirectory).TrimEnd('\\'), Path.GetFullPath(targetDirectory).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                    continue;
                yield return manifest;
            }
        }

        public bool HasBackup(string targetDirectory)
        {
            return FindBackups(targetDirectory).Any(m => m.State == "applied");
        }

        private void RestoreFile(string transactionDirectory, PatchManifest manifest, Action<string> log)
        {
            string backupPath = manifest.BackupPath;
            if (!File.Exists(backupPath)) throw new PatcherException("备份文件不存在：" + backupPath);
            if (!string.Equals(HashUtil.Sha256File(backupPath), manifest.PreSha256, StringComparison.OrdinalIgnoreCase))
                throw new PatcherException("备份文件 SHA256 校验失败：" + backupPath);
            string targetPath = manifest.TargetPath;
            string targetDirectory = Path.GetDirectoryName(targetPath);
            if (!Directory.Exists(targetDirectory)) throw new PatcherException("目标目录不存在：" + targetDirectory);
            if (File.Exists(targetPath))
            {
                string currentHash = HashUtil.Sha256File(targetPath);
                if (string.Equals(currentHash, manifest.PreSha256, StringComparison.OrdinalIgnoreCase))
                {
                    log("目标文件已经是备份时的版本，无需再次写入。");
                    return;
                }
                if (!string.Equals(currentHash, manifest.PostSha256, StringComparison.OrdinalIgnoreCase))
                    throw new PatcherException("目标文件已被其它程序修改，无法安全还原（当前 SHA256：" + ShortHash(currentHash) + "）。");
                EnsureCanReplace(targetPath);
            }
            string tempPath = Path.Combine(targetDirectory, ".pclpatcher-restore-" + Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                File.Copy(backupPath, tempPath, false);
                if (!string.Equals(HashUtil.Sha256File(tempPath), manifest.PreSha256, StringComparison.OrdinalIgnoreCase))
                    throw new PatcherException("还原临时文件校验失败。");
                if (File.Exists(targetPath)) File.Replace(tempPath, targetPath, null, true);
                else File.Move(tempPath, targetPath);
                tempPath = null;
                if (!string.Equals(HashUtil.Sha256File(targetPath), manifest.PreSha256, StringComparison.OrdinalIgnoreCase))
                    throw new PatcherException("还原后目标文件校验失败。");
                log("已还原：" + targetPath + "（SHA256：" + ShortHash(manifest.PreSha256) + "）");
            }
            finally
            {
                try { if (tempPath != null && File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            }
        }

        private static void EnsureCanReplace(string targetPath)
        {
            if (!File.Exists(targetPath)) throw new PatcherException("目标 PCL 文件不存在：" + targetPath);
            FileAttributes attributes = File.GetAttributes(targetPath);
            if ((attributes & FileAttributes.ReadOnly) != 0)
                throw new PatcherException("目标 PCL 文件是只读的，请先取消只读属性：" + targetPath);
            try
            {
                using (FileStream stream = new FileStream(targetPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new PatcherException("没有写入目标 PCL 的权限。请以管理员身份运行本工具，或把 PCL 放在可写目录。", ex);
            }
            catch (IOException ex)
            {
                throw new PatcherException("目标 PCL 正在运行或被其它程序占用，请关闭 PCL 后重试。", ex);
            }
        }

        private static string ShortHash(string hash)
        {
            if (string.IsNullOrEmpty(hash)) return "";
            return hash.Length > 12 ? hash.Substring(0, 12) : hash;
        }
    }

    internal static class SelfTest
    {
        public static int Run(string input, string reportPath)
        {
            List<string> report = new List<string>();
            Action<string> log = message => report.Add(DateTime.Now.ToString("HH:mm:ss.fff") + " " + message);
            int exitCode = 1;
            try
            {
                log("开始 PCLPatcher 自测");
                PayloadInfo payload = PayloadStore.Load();
                log("内置 PCL 版本：" + payload.Version + "，SHA256：" + payload.Sha256.Substring(0, 12) + "，大小：" + payload.Size);
                TargetInfo target = TargetResolver.Resolve(input, log);
                if (string.Equals(target.Sha256, payload.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new PatcherException("自测目标已经是内置版本，无法验证覆盖流程。");
                string backupRoot = Path.Combine(Path.GetTempPath(), "PCLPatcherSelfTest", Guid.NewGuid().ToString("N"));
                PatchService service = new PatchService(payload, backupRoot);
                string originalHash = target.Sha256;
                log("开始覆盖自测…");
                PatchResult applied = service.Apply(target, log);
                if (applied.AlreadyUpToDate) throw new PatcherException("自测覆盖意外判定为无需更新。");
                string afterHash = HashUtil.Sha256File(target.ExePath);
                if (!string.Equals(afterHash, payload.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new PatcherException("自测覆盖后的目标文件 SHA256 不等于内置 payload。");
                log("覆盖后校验通过，开始还原自测…");
                service.RollbackLatest(target.Directory, log);
                string restoredHash = HashUtil.Sha256File(target.ExePath);
                if (!string.Equals(restoredHash, originalHash, StringComparison.OrdinalIgnoreCase))
                    throw new PatcherException("自测还原后的目标文件 SHA256 不等于原始文件。");
                log("SELF-TEST PASSED");
                exitCode = 0;
            }
            catch (Exception ex)
            {
                log("SELF-TEST FAILED: " + ex.Message);
                log(ex.ToString());
            }
            if (!string.IsNullOrEmpty(reportPath))
            {
                try { File.WriteAllLines(reportPath, report, new UTF8Encoding(false)); } catch { }
            }
            return exitCode;
        }
    }
}
