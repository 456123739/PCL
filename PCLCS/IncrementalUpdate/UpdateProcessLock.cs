#nullable disable
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace PCLCS.IncrementalUpdate;

/// <summary>
/// 跨进程实例更新锁：.pcl-update/update.lock 独占打开。进程崩溃时由操作系统自动释放。
/// 用于防止两个 PCL 进程（或同进程的并发计划/应用）互相回滚、清理或覆盖同一实例。
/// </summary>
public sealed class UpdateProcessLock : IDisposable {
    private FileStream _stream;
    private UpdateProcessLock(FileStream stream) { _stream = stream; }

    public static UpdateProcessLock Acquire(string instanceRoot, int waitMilliseconds = 0) {
        string root = Path.GetFullPath(instanceRoot);
        UpdateApplier.EnsureSafeUpdateDirectory(root);
        string updateDir = Path.Combine(root, ".pcl-update");
        string lockPath = Path.Combine(updateDir, "update.lock");
        Stopwatch watch = Stopwatch.StartNew();
        while (true) {
            if (File.Exists(lockPath)) {
                if ((File.GetAttributes(lockPath) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("更新锁文件是符号链接：" + lockPath);
            }
            try {
                return new UpdateProcessLock(new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.None));
            } catch (IOException ex) {
                if (waitMilliseconds <= 0 || watch.ElapsedMilliseconds >= waitMilliseconds)
                    throw new InvalidOperationException("另一个 PCL 正在更新该实例，或上一次更新尚未退出，请稍后再试。", ex);
                Thread.Sleep(50);
            }
        }
    }

    public void Dispose() {
        try { _stream?.Dispose(); } finally { _stream = null; }
    }
}
