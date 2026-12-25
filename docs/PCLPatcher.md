# PCL 改装工具（可回退覆盖）

本工具不是另一个启动器，而是一个覆盖安装器：它把本项目构建出的 PCL（在 PCL 2.14.0.0 源码基础上直接加入功能）覆盖到用户现有的 PCL 程序上。用户不需要重新配置实例，也不会改动 `.minecraft`。

## 使用

1. 运行 `PCLPatcher.exe`（需要 .NET Framework 4.8，Windows 10/11 默认满足）。
2. 把用户的 **PCL 快捷方式（.lnk）** 拖到窗口里，或点击“选择 PCL 快捷方式…”。
3. 工具会解析快捷方式，确认目标是 PCL，先把目标 exe 完整备份，再原子覆盖为本工具内置的 PCL 构建。
4. 升级完成后，从原来的 PCL 快捷方式启动即可看到新增的“更多 → 日志”页，以及更新页中的进度和详细执行日志。
5. 如需回退，点击“还原上次升级”。工具只还原 PCL 程序文件，不还原 `PCL\Setup.ini` 等配置、日志或存档。

## 回退与备份

- 每次升级在 `%LOCALAPPDATA%\PCLPatcher\Backups\<事务号>\` 下保存原 exe 和清单。
- 点击“还原上次升级”选择最近一次已应用的备份；若同一目录连续升级多次，可以逐次回退。
- 如果目标文件在升级后被其他程序修改，工具会拒绝还原并显示冲突，不会静默覆盖。
- 备份目录可以在工具内直接打开；工具日志位于 `%LOCALAPPDATA%\PCLPatcher\logs\patcher.log`。

## 安全边界

- 只替换快捷方式指向的 PCL exe；不会递归修改目录，不会触碰 `PCL\`、`.minecraft\`、`%APPDATA%\PCL\` 或其它用户文件。
- 目标正在运行、被占用、只读或没有写入权限时，会停止并提示。
- 覆盖前再次校验目标文件未发生变化；写入使用目标同目录临时文件和原子替换，失败时自动尝试还原。
- 本工具不等同于代码签名。正式分发时建议对 exe 发布 SHA256 校验值；内置 payload 也会在运行时校验 SHA256。
- 如果 PCL 所在目录需要管理员权限：请以管理员身份运行本工具并使用“选择 PCL 快捷方式…”按钮；Windows 的 UIPI 可能阻止从普通资源管理器向提升权限的窗口拖放。
- 工具不会自动启动升级后的 PCL，以免在提升权限状态下启动目标程序。

## 构建

在仓库根目录的 Windows 环境执行：

```powershell
msbuild "Plain Craft Launcher 2\Plain Craft Launcher 2.vbproj" -p:Configuration=Release
# 将构建出的 PCL exe 复制到 Tools\PCLPatcher\payload\PCL.payload，并生成 payload.info
dotnet build Tools\PCLPatcher\PCLPatcher.csproj -c Release
```

`.github/workflows/build.yml` 的 Release 任务会完成以下步骤：

1. 构建 PCL；
2. 把当前 Release 的 `Plain Craft Launcher 2.exe` 作为 payload，生成 `payload.info`（版本、commit、SHA256、大小）；
3. 构建 `PCLPatcher.exe`（payload 以嵌入资源的形式打进单个 exe）；
4. 使用仓库自带的 `最新正式版.zip` 解压出 PCL，创建真实 `.lnk`，运行 `PCLPatcher.exe --self-test <lnk> <report>`，验证“快捷方式解析 → 备份 → 覆盖 → 校验 → 还原”全流程；
5. 上传单文件 `PCLPatcher.exe` 产物。

`payload/` 是构建期生成物，不提交到仓库。
