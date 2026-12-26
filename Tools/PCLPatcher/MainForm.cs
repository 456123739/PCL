using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace PCLPatcher
{
    internal sealed class MainForm : Form
    {
        private readonly PatchService _service;
        private readonly string _payloadError;
        private readonly string _logPath;
        private readonly string _lastTargetFile;
        private readonly object _logLock = new object();
        private TargetInfo _target;
        private bool _busy;

        private Label _labPayload;
        private Label _labTarget;
        private Label _labStatus;
        private TextBox _txtLog;
        private ProgressBar _progress;
        private Button _btnChoose;
        private Button _btnRestore;
        private Button _btnOpenBackups;

        public MainForm()
        {
            Text = "NS Craft Launcher 接入工具（PCLPatcher，可回退）";
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(880, 640);
            MinimumSize = new Size(760, 520);
            Font = new Font("Microsoft YaHei UI", 9F);
            AllowDrop = true;

            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            _logPath = Path.Combine(local, "PCLPatcher", "logs", "patcher.log");
            _lastTargetFile = Path.Combine(local, "PCLPatcher", "last_target.txt");
            try
            {
                PayloadInfo payload = PayloadStore.Load();
                _service = new PatchService(payload);
            }
            catch (Exception ex)
            {
                _payloadError = ex.Message;
                _service = new PatchService(null);
            }

            Label title = new Label
            {
                Text = "NS Craft Launcher 接入工具",
                Font = new Font("Microsoft YaHei UI", 18F, FontStyle.Bold),
                Location = new Point(20, 14),
                AutoSize = true
            };
            Label instruction = new Label
            {
                Text = "把原 PCL 快捷方式（.lnk）拖到本窗口，即可把本工具内置的 NS Craft Launcher 覆盖到现有 PCL 程序；原文件会先完整备份，之后可在本窗口一键还原。\r\n不会修改 PCL 的配置、日志或 .minecraft 存档；首次启动 NSCL 会自动接手这些数据。若 PCL 位于受保护目录，请以管理员身份运行；管理员模式下 Windows 可能禁止拖放，请使用下面的“选择”按钮。",
                Location = new Point(20, 58),
                Size = new Size(840, 68),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            };
            _labPayload = new Label
            {
                Location = new Point(20, 132),
                Size = new Size(840, 24),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            };
            _labTarget = new Label
            {
                Text = "目标：尚未选择",
                Location = new Point(20, 161),
                Size = new Size(840, 42),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            };

            _btnChoose = new Button
            {
                Text = "选择原 PCL 快捷方式…",
                Location = new Point(20, 212),
                Size = new Size(170, 32)
            };
            _btnRestore = new Button
            {
                Text = "还原上次升级",
                Location = new Point(200, 212),
                Size = new Size(140, 32)
            };
            _btnOpenBackups = new Button
            {
                Text = "打开备份目录",
                Location = new Point(350, 212),
                Size = new Size(140, 32)
            };

            _labStatus = new Label
            {
                Text = "请将原 PCL 快捷方式拖入窗口。",
                Location = new Point(20, 258),
                Size = new Size(840, 24),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right
            };
            _progress = new ProgressBar
            {
                Location = new Point(20, 286),
                Size = new Size(840, 18),
                Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
                Visible = false
            };
            _txtLog = new TextBox
            {
                Location = new Point(20, 316),
                Size = new Size(840, 304),
                Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right,
                Multiline = true,
                ReadOnly = true,
                ScrollBars = ScrollBars.Both,
                WordWrap = false,
                BackColor = Color.White,
                Font = new Font("Consolas", 9F),
                Text = ""
            };

            Controls.AddRange(new Control[] { title, instruction, _labPayload, _labTarget, _btnChoose, _btnRestore, _btnOpenBackups, _labStatus, _progress, _txtLog });

            _btnChoose.Click += (sender, e) => ChooseShortcut();
            _btnRestore.Click += async (sender, e) => await RestoreLatestAsync();
            _btnOpenBackups.Click += (sender, e) => OpenBackupDirectory();
            FormClosing += (sender, e) =>
            {
                if (_busy)
                {
                    e.Cancel = true;
                    MessageBox.Show(this, "正在处理升级，请等待当前操作结束。", "NSCL 接入工具", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            };

            WireDrop(this);
            RefreshPayloadLabel();
            TryLoadLastTarget();
            RefreshRestoreButton();
        }

        private void WireDrop(Control control)
        {
            control.AllowDrop = true;
            control.DragEnter += DropTarget_DragEnter;
            control.DragDrop += DropTarget_DragDrop;
            foreach (Control child in control.Controls) WireDrop(child);
        }

        private void DropTarget_DragEnter(object sender, DragEventArgs e)
        {
            e.Effect = !_busy && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        }

        private void DropTarget_DragDrop(object sender, DragEventArgs e)
        {
            if (_busy || !e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            string[] files = e.Data.GetData(DataFormats.FileDrop) as string[];
            if (files == null || files.Length == 0) return;
            StartPatch(files[0]);
        }

        private void ChooseShortcut()
        {
            using (OpenFileDialog dialog = new OpenFileDialog())
            {
                dialog.Title = "选择原 PCL 快捷方式或程序";
                dialog.Filter = "原 PCL 快捷方式或程序|*.lnk;*.exe|所有文件|*.*";
                dialog.Multiselect = false;
                dialog.CheckFileExists = true;
                dialog.DereferenceLinks = false;
                if (dialog.ShowDialog(this) == DialogResult.OK) StartPatch(dialog.FileName);
            }
        }

        private async void StartPatch(string input)
        {
            if (_busy) return;
            _busy = true;
            SetBusy(true, "正在检查目标…");
            try
            {
                AppendLog("收到目标：" + input);
                TargetInfo target = TargetResolver.Resolve(input, AppendLog);
                _target = target;
                UpdateTargetLabel(target);
                RefreshRestoreButton();
                if (_service.Payload == null)
                    throw new PatcherException(_payloadError ?? "当前程序未内置 NSCL 文件。");

                // 在覆盖前记住目标：若进程在替换文件后、写回成功状态前中断，重启时仍能校验并还原。
                SaveLastTarget(target);
                _labStatus.Text = "正在备份原 PCL 并替换为 NSCL…";
                PatchResult result = await Task.Run(() => _service.Apply(target, AppendLog));
                if (result.AlreadyUpToDate)
                {
                    _labStatus.Text = "目标已经是当前内置版本，无需覆盖。";
                    AppendLog("升级跳过：目标与内置版本一致。");
                    SaveLastTarget(target);
                }
                else
                {
                    TargetInfo current = TargetInfo.Inspect(target.ExePath);
                    _target = current;
                    UpdateTargetLabel(current);
                    SaveLastTarget(current);
                    _labStatus.Text = "升级完成，原文件已备份，可随时还原。";
                    AppendLog("升级完成。目标路径：" + target.ExePath);
                    AppendLog("备份事务目录：" + result.TransactionDirectory);
                    MessageBox.Show(this,
                        "原 PCL 已替换为 NS Craft Launcher。\r\n\r\n" + target.ExePath + "\r\n版本：" + current.Version +
                        "\r\n\r\n需要恢复时，点击“还原上次升级”即可。",
                        "升级完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
            catch (Exception ex)
            {
                AppendLog("操作失败：" + ex.Message);
                _labStatus.Text = "操作失败：" + ex.Message;
                MessageBox.Show(this, ex.Message, "NSCL 接入工具", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                SetBusy(false, _labStatus.Text);
                RefreshRestoreButton();
            }
        }

        private async Task RestoreLatestAsync()
        {
            if (_busy) return;
            if (_target == null)
            {
                MessageBox.Show(this, "请先拖入该 PCL 的快捷方式，让工具确认目标后再还原。", "NSCL 接入工具", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (_service.Payload == null)
            {
                MessageBox.Show(this, "当前程序未内置 NSCL 文件，无法校验并安全还原。", "NSCL 接入工具", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            List<PatchManifest> candidates = _service.GetRollbackCandidates(_target);
            if (candidates.Count == 0)
            {
                MessageBox.Show(this,
                    "没有找到可安全还原的已应用备份。\r\n\r\n还原要求：目标仍是当前内置的 NSCL，且存在匹配的备份。" +
                    "\r\n如果上次升级以管理员身份完成，请以管理员身份运行本工具后再还原。",
                    "NSCL 接入工具", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            PatchManifest candidate = candidates[0];
            DialogResult answer = MessageBox.Show(this,
                "将把以下 PCL 还原为升级前的文件：\r\n\r\n" + candidate.TargetPath +
                "\r\n备份时间：" + candidate.CreatedUtc +
                "\r\n\r\n只还原 PCL 程序文件，不会还原 PCL 配置、日志或存档。继续吗？",
                "确认还原", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (answer != DialogResult.Yes) return;

            _busy = true;
            SetBusy(true, "正在还原…");
            try
            {
                TargetInfo target = _target;
                PatchResult result = await Task.Run(() => _service.Rollback(target, candidate, AppendLog));
                AppendLog("还原完成，备份事务：" + result.TransactionDirectory);
                try
                {
                    if (File.Exists(target.ExePath))
                    {
                        _target = TargetInfo.Inspect(target.ExePath);
                        UpdateTargetLabel(_target);
                    }
                }
                catch { }
                if (_service.Payload != null) RefreshPayloadLabel();
                _labStatus.Text = "已还原到升级前的 PCL 文件。";
                MessageBox.Show(this, "已还原升级前的 PCL 文件。", "还原完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                AppendLog("还原失败：" + ex.Message);
                _labStatus.Text = "还原失败：" + ex.Message;
                MessageBox.Show(this, ex.Message, "还原失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally
            {
                SetBusy(false, _labStatus.Text);
                RefreshRestoreButton();
            }
        }

        private void OpenBackupDirectory()
        {
            try
            {
                _service.VerifyBackupRoot();
                string root = _service.BackupRoot;
                System.Diagnostics.Process.Start("explorer.exe", "\"" + root + "\"");
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "打开备份目录失败：" + ex.Message, "NSCL 接入工具", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void SetBusy(bool busy, string status)
        {
            _busy = busy;
            _btnChoose.Enabled = !busy;
            _btnRestore.Enabled = !busy;
            _btnOpenBackups.Enabled = !busy;
            _progress.Visible = busy;
            _progress.Style = ProgressBarStyle.Marquee;
            _progress.MarqueeAnimationSpeed = busy ? 30 : 0;
            _labStatus.Text = status;
            UseWaitCursor = busy;
        }

        private void RefreshPayloadLabel()
        {
            if (_service.Payload != null)
            {
                string commit = string.IsNullOrEmpty(_service.Payload.Commit) ? "" : "，commit " + _service.Payload.Commit.Substring(0, Math.Min(8, _service.Payload.Commit.Length));
                _labPayload.Text = "内置 NSCL：" + _service.Payload.Version + commit + "，大小 " + FormatBytes(_service.Payload.Size) + "，SHA256 " + _service.Payload.Sha256.Substring(0, 12) + "…";
            }
            else
            {
                _labPayload.Text = "未内置 NSCL：" + (_payloadError ?? "无 payload");
            }
        }

        private void UpdateTargetLabel(TargetInfo target)
        {
            _labTarget.Text = "目标：" + target.ExePath + "\r\n当前版本：" + (string.IsNullOrEmpty(target.Version) ? "未知" : target.Version) +
                              (_service.Payload == null ? "" : "    内置版本：" + _service.Payload.Version);
        }

        private void TryLoadLastTarget()
        {
            if (_service.Payload == null || !File.Exists(_lastTargetFile)) return;
            try
            {
                string path = File.ReadAllText(_lastTargetFile, Encoding.UTF8).Trim();
                if (string.IsNullOrEmpty(path)) return;
                TargetInfo target = TargetResolver.Resolve(path, message => { });
                if (!string.Equals(target.Sha256, _service.Payload.Sha256, StringComparison.OrdinalIgnoreCase)) return;
                _target = target;
                UpdateTargetLabel(target);
                _labStatus.Text = "已记住上次改装目标；可直接还原上次升级，或再次拖入快捷方式覆盖。";
            }
            catch
            {
                _target = null;
            }
        }

        private void SaveLastTarget(TargetInfo target)
        {
            if (target == null) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_lastTargetFile));
                File.WriteAllText(_lastTargetFile, target.ExePath, new UTF8Encoding(false));
            }
            catch
            {
                // 仅用于下次启动时启用“还原上次升级”，失败不阻断升级。
            }
        }

        private void RefreshRestoreButton()
        {
            if (_busy) return;
            try
            {
                bool canRollback = _service.CanRollback(_target);
                _btnRestore.Enabled = canRollback;
                if (!canRollback && _target != null && _service.Payload != null &&
                    string.Equals(_target.Sha256, _service.Payload.Sha256, StringComparison.OrdinalIgnoreCase))
                    _labStatus.Text = "目标已是当前内置的 NSCL；当前权限下找不到可还原备份。若上次以管理员身份升级，请以管理员身份运行本工具后还原。";
            }
            catch
            {
                _btnRestore.Enabled = false;
            }
        }

        private void AppendLog(string message)
        {
            if (string.IsNullOrEmpty(message)) return;
            if (IsDisposed) return;
            if (InvokeRequired)
            {
                try { BeginInvoke(new Action<string>(AppendLog), message); } catch { }
                return;
            }
            string line = "[" + DateTime.Now.ToString("HH:mm:ss") + "] " + message;
            lock (_logLock)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(_logPath));
                    File.AppendAllText(_logPath, line + Environment.NewLine, new UTF8Encoding(false));
                }
                catch { }
            }
            _txtLog.AppendText(line + Environment.NewLine);
        }

        private static string FormatBytes(long size)
        {
            if (size >= 1024 * 1024) return Math.Round(size / 1024.0 / 1024.0, 2) + " MB";
            if (size >= 1024) return Math.Round(size / 1024.0, 1) + " KB";
            return size + " B";
        }
    }
}
