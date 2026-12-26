# Easier × PCL 改版说明

## 基线与身份

- 基于 PCL 官方开源主线 **2.99.2.0**（`7076393`）移植本项目全部功能：整合包增量更新、更新页进度与详细日志、PCL/Minecraft 日志页、可回退的 `PCLPatcher`。
- 改版分支：`easier-x-pcl`。`VersionBranchMain` 使用 `EasierX` 标记，不冒充官方 PCL 构建。

## 恢复 Minecraft 下载通道

- PCL 2.99.1.0 起，公开源代码默认用 `HasDeveloperKey = False` 关闭了 MC 下载：下载页会直接提示“PCL 不再提供 MC 下载功能”，版本修改隐藏 Minecraft 组件，资源页和拖拽安装整合包也被禁用。
- 本改版将 `ModSecret.HasDeveloperKey` 恢复为 `True`。该常量不含任何密钥，只控制下载入口；启用后恢复正常下载通道：
  - “下载 → 原版游戏”的版本列表、正式版/快照/远古版本选择、版本安装与下载；
  - 设置中的“文件下载源”和“版本列表源”（Mojang 官方源、BMCLAPI 镜像源）；
  - Forge、NeoForge、Fabric、Fabric API、OptiFine、LiteLoader 等组件的下载与安装；
  - “版本设置 → 修改”中的 Minecraft 组件；
  - 从资源详情页或拖入 `.zip` / `.mrpack` 整合包安装并下载所需文件。
- 构建出的 PCL 提供诊断命令 `--download-smoke <输出.json>`：实际调用下载页使用的版本列表加载器，并获取最新正式版的版本 JSON 与客户端下载地址；Windows CI 的 Release 构建会执行该检查。

## 账号存储与原版共用

- 注册表路径与官方 PCL 共用 `HKCU\Software\PCL`，不再使用由开源版自带的 `PCLDebug` 命名空间。
- 设备识别码改为与官方一致的算法：以 `HKLM\SYSTEM\HardwareConfig\LastConfig` 与 PCL 的 `Identify` 种子计算，从而使 `"PCL" & Identify` 的 DES 密钥与原版一致，可直接解密官方 PCL 保存的账号列表与缓存。
- 官方 PCL 的账号、游戏设置与缓存会直接出现在本改版的账号下拉框中。当前 Minecraft AccessToken 未过期时，主页自动登录与启动游戏会直接复用缓存，不需要重新走微软登录；已缓存账号页会在令牌过期时显示提示。

### 为什么不内置微软登录 Client ID

- 微软 OAuth 登录需要一个已注册 Microsoft 应用的 **Client ID**。官方 PCL 发布包内置的是官方自己的应用标识，不能拿来放进第三方开源分支。
- 本改版不内置、不读取也不接受 CI Secret 注入任何微软 Client ID；`.github/workflows/build.yml` 已移除对应替换行。
- 因此：
  - 缓存的 AccessToken 有效时，可以直接快捷登录并启动游戏。
  - AccessToken 过期后无法在改版内刷新、强制重登或添加新微软账号；需要在**原版 PCL** 中登录并启动一次以刷新缓存，再回到改版使用。改版会给出明确提示，不会用空 Client ID 去请求微软，也不会在 401 后反复复用旧令牌。
- 改版不读写官方 PCL 的 `SystemLastVersionReg`/`SystemHighest*VersionReg` 版本迁移状态，也不执行官方版本升级/降级迁移，避免切换运行后改写官方版本记录。
- 若这台电脑此前只运行过 2.99 之前的官方 PCL，请先启动一次官方 PCL 2.99.2.0，让它完成旧 `CacheMs*` 到 `CacheMsV2*` 的迁移；本改版不会代为执行官方迁移。
- 检测到原版共享注册表已有数据但读不到识别码时，改版不会生成新种子回写，以免破坏原版加密数据；此时请先运行官方 PCL 完成初始化。
- 无 Client ID 时，“刷新披风列表”只能读取已保存的账号资料，无法在线刷新；需要时请先在原版 PCL 中刷新。
- 旧版 2.14 改版遗留的 `HKCU\Software\PCLDebug` 数据不会删除，也不会被导入到原版注册表；改版现在只读写原版注册表。

## 更新通道

“设置 → 启动器 → 更新通道”有两个选项：

### Easier × PCL 改版（默认）

- “检查更新”读取 `456123739/PCL` 的 GitHub Releases，排除草稿与预发布，在标签以 `easier-x-pcl-` 开头的发布中取序号最大者。
- 当前源码中的 `ModLauncherUpdate.ForkUpdateVersionStamp`（此版为 `EasierX.2`）同时写入程序集信息 `AssemblyInformationalVersion`；发布标签必须为 `easier-x-pcl-<序号>`，并附上只包含 `Plain Craft Launcher 2.exe` 的 `PCL-Easier.zip`。下载后要求解压出的 exe 带有对应 `EasierX.<序号>` 标记。
- GitHub API 返回资产大小时校验 zip 大小；若返回 `sha256` 摘要则校验 zip SHA256。API 不可用时会回退到发布页重定向，仍校验下载产物。
- 标签序号大于当前序号时提示下载；下载后显示“立即重启/稍后”。选择“稍后”时，在退出 PCL 时由 `--update` 子进程替换当前可执行文件。
- 更新暂存放在 PCL 可执行文件同目录的 `.pcl-update-<32位十六进制>.exe/.zip`，不以普通用户可写的 `%TEMP%` 承载等待管理员替换的文件；启动时清理遗留更新文件。
- 公开更新只使用 GitHub HTTPS 地址，不经过第三方镜像代理；解压只接受名称精确为 `Plain Craft Launcher 2.exe`（或其它非 `PCLPatcher` 的 `.exe`）的条目，并限制更新包与解压后大小。
- 发布新改版的步骤：同时递增 `ForkUpdateVersionStamp` 的序号（写入程序集），完成构建与自测，创建对应标签 `easier-x-pcl-<序号>` 与 Release，上传名为 `PCL-Easier.zip` 的资产。

### 原版 PCL 官方正式版

- “检查更新”读取 `Meloong-Git/PCL` 的最新正式版标签，并按该标签下载上游仓库根目录的官方 `最新正式版.zip`（固定 tag，不读会随 main 移动的地址）；解压后要求 exe 的 `FileVersion` 等于 tag，否则拒绝替换。
- 确认后会下载官方二进制并覆盖当前改版程序。切换后日志页、增量更新与更新通道属于被替换掉的改版程序，不再可用；要回到改版需要重新运行 `PCLPatcher` 或下载改版包。
- 为避免静默丢失改版，原版通道不会在启动时自动切换，只能通过“检查更新”手动确认。确认下载原版后会把 `SystemUpdateChannel` 恢复为 0，以便之后重新改装回改版时默认从改版通道检查。
- 更新替换完成后保留旧文件 `Plain Craft Launcher 2.exe.update-backup`，需要手动回退时可将其改名覆盖回来。

### 更新触发与安全

- 启动时自动检查只针对“Easier × PCL 改版”通道；原设置“自动下载/仅提示”分别自动下载或弹窗确认，“仅重大漏洞/关闭”不自动检查改版（可手动检查）。原版通道始终手动切换。
- 更新前先检测当前 PCL 所在目录是否可写；`--update` 子进程校验旧路径必须是当前运行的 PCL、新文件位于同目录且文件名符合 `.pcl-update-<32位十六进制>.exe`，等待旧进程退出后重新核对更新文件 SHA256（与下载完成时记录的一致）再先备份旧文件、原子移入新文件，失败会尝试恢复旧文件。
- 解压时只选取名称精确为 `Plain Craft Launcher 2.exe` 的条目（缺失时选其他非 `PCLPatcher` 的 exe），并检查其产品名以 `Plain Craft Launcher` 开头。
- 更新本身不会修改 `HKCU\Software\PCL`、实例、Mod、存档或 PCL 配置；唯一例外是确认下载原版后把 `SystemUpdateChannel` 写回 0，以便之后重新改装回改版时默认检查改版通道。

## 原版功能边界

本改版仍然使用开源代码，不包含官方闭源版本内嵌的 CurseForge API Key、赞助解锁主题等专有配置；这些不属于账号文件或用户配置。官方原版通道可以切换回完整官方版。
