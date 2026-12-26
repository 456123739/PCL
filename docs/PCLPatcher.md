# NS Craft Launcher 接入工具（PCLPatcher，可回退覆盖）

本工具不是另一个启动器，而是一个覆盖安装器：它把本项目构建出的 NS Craft Launcher（NSCL，基于 PCL 2.99.2.0 源码加入功能）覆盖到用户现有的 PCL 程序上。用户不需要重新配置实例，也不会改动 `.minecraft`。覆盖后首次启动 NSCL 时，会自动接手原 `PCL\` 本地数据。

## 使用

1. 运行 `PCLPatcher.exe`（需要 .NET Framework 4.8）。
2. 把用户的 **PCL 快捷方式（.lnk）** 拖到窗口里，或点击“选择 PCL 快捷方式…”。
3. 工具会解析快捷方式，确认目标是官方 PCL，先把目标 exe 完整备份，再原子覆盖为本工具内置的 NSCL 构建。
4. 升级完成后，从原来的 PCL 快捷方式启动即可看到新增的“更多 → 日志”页，以及更新页中的进度和详细执行日志。
5. 如需回退，点击“还原上次升级”。工具只还原 PCL 程序文件，不还原 `PCL\Setup.ini` 等配置、日志或存档。

工具会记住上次成功覆盖的目标。重启工具后，只有目标仍是当前内置 PCL、且存在与目标精确匹配的备份时才启用还原；重启后如未自动识别目标，先拖入一次快捷方式再点击还原。

## 回退与备份

- 普通权限：每次升级在 `%LOCALAPPDATA%\PCLPatcher\Backups\<事务号>\` 下保存原 exe 和清单。
- **以管理员身份运行**：备份改存到 `%ProgramFiles%\PCLPatcher\Backups\`，父目录与备份目录都会拒绝重解析点、收紧为仅 Administrators/SYSTEM 并强制所有者，普通用户无法预先创建或篡改；此时请同样以管理员身份运行工具再还原，避免普通权限进程看不到受保护备份。
- 点击“还原上次升级”只使用当前已确认目标对应的最近备份；如果目标文件已删除、不再是当前内置 PCL，或被其他程序修改，工具会拒绝还原并显示原因。
- 如果覆盖过程中断（例如模拟崩溃后清单停在 `applying`），只要目标已是内置 PCL，仍可通过“还原上次升级”恢复备份。
- 备份目录可在工具内直接打开；工具日志位于 `%LOCALAPPDATA%\PCLPatcher\logs\patcher.log`。

## 安全边界

- 只替换快捷方式指向的 PCL exe；不会递归修改目录，不会触碰 `PCL\`、`.minecraft\`、`%APPDATA%\PCL\` 或其它用户文件。
- 目标正在运行、被占用、只读或没有写入权限时，会停止并提示。
- 覆盖前再次校验目标文件未发生变化；写入使用目标同目录临时文件和原子替换，失败时自动尝试还原。
- 本工具不等同于代码签名。正式分发时建议对 exe 发布 SHA256 校验值；内置 payload 也会在运行时校验 SHA256。
- 还原还要求“当前 UI 已确认的目标 + 当前内置 PCL 哈希 + 精确匹配的备份事务”，不会按备份目录里自报的路径还原任意文件。
- 如果 PCL 所在目录需要管理员权限：请以管理员身份运行本工具并使用“选择 PCL 快捷方式…”按钮；Windows 的 UIPI 可能阻止从普通资源管理器向提升权限的窗口拖放。
- 工具不会自动启动升级后的 PCL，以免在提升权限状态下启动目标程序。

## 构建

`.github/workflows/build.yml` 的 Release 任务会完成以下步骤：

1. 构建 PCL；
2. 把当前 Release 的 `NS Craft Launcher.exe` 作为 payload，生成 `payload.info`（版本、commit、SHA256、大小）；
3. 构建 `PCLPatcher.exe`（payload 以嵌入资源的形式打进单个 exe）；
4. 使用仓库自带的 `最新正式版.zip` 解压出 PCL，创建真实 `.lnk`，运行 `PCLPatcher.exe --self-test <lnk> <report>`，验证“快捷方式解析 → 备份 → 覆盖 → 校验 → 中断状态恢复 → 还原”全流程；
5. 上传单文件 `PCLPatcher.exe` 产物。

手工生成 payload 清单的等价步骤（PowerShell，在仓库根目录执行）：

```powershell
msbuild "Plain Craft Launcher 2\Plain Craft Launcher 2.vbproj" -p:Configuration=Release
$pcl = "Plain Craft Launcher 2\obj\Release\NS Craft Launcher.exe"
$payloadDir = "Tools\PCLPatcher\payload"
New-Item -ItemType Directory -Force $payloadDir | Out-Null
Copy-Item -LiteralPath $pcl -Destination (Join-Path $payloadDir "PCL.payload") -Force
$item = Get-Item -LiteralPath $pcl
@(
  "commit=$(git rev-parse HEAD)",
  "version=$($item.VersionInfo.FileVersion)",
  "sha256=$((Get-FileHash -LiteralPath $pcl -Algorithm SHA256).Hash.ToLowerInvariant())",
  "size=$($item.Length)"
) | Set-Content -LiteralPath (Join-Path $payloadDir "payload.info") -Encoding UTF8
dotnet build Tools\PCLPatcher\PCLPatcher.csproj -c Release
```

`payload/` 是构建期生成物，不提交到仓库。缺少 payload 的 Release 构建不能用于交付；CI 会通过自测强制校验当前构建确实带入了 payload。
