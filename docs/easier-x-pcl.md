# Easier × PCL 改版说明

## 基线与身份

- 基于 PCL 官方开源主线 **2.99.2.0**（`7076393`）移植本项目全部功能：整合包增量更新、更新页进度与详细日志、PCL/Minecraft 日志页、可回退的 `PCLPatcher`。
- 改版分支：`easier-x-pcl`。`VersionBranchMain` 使用 `EasierX` 标记，不冒充官方 PCL 构建。

## 账号存储与原版共用

- 注册表路径与官方 PCL 共用 `HKCU\Software\PCL`，不再使用由开源版自带的 `PCLDebug` 命名空间。
- 设备识别码改为与官方一致的算法：以 `HKLM\SYSTEM\HardwareConfig\LastConfig` 与 PCL 的 `Identify` 种子计算，从而使 `"PCL" & Identify` 的 DES 密钥与原版一致，可直接解密官方 PCL 保存的账号列表与缓存。
- 官方 PCL 的账号、游戏设置与缓存会直接出现在本改版的账号下拉框中。当前 Minecraft AccessToken 未过期时，从登录页选择该账号点击“登录”，或主页自动登录，都可以直接复用缓存，不需要重新走微软登录。

### 为什么不内置微软登录 Client ID

- 微软 OAuth 登录需要一个已注册 Microsoft 应用的 **Client ID**。官方 PCL 发布包内置的是官方自己的应用标识，不能拿来放进第三方开源分支。
- 本改版不内置任何 Client ID，`.github/workflows/build.yml` 也不再从 Secret 注入它。只保留运行时环境变量 `PCL_MS_CLIENT_ID` 供局部调试。
- 因此：
  - 缓存的 AccessToken 有效时，可以直接快捷登录并启动游戏。
  - AccessToken 过期后无法在改版内刷新或添加新微软账号；需要在**原版 PCL** 中登录并启动一次以刷新缓存，再回到改版使用。改版会给出明确提示，不会用空 Client ID 去请求微软。
- 旧版 2.14 改版遗留的 `HKCU\Software\PCLDebug` 数据不会删除，也不会被导入到原版注册表；改版现在只读写原版注册表。

## 更新通道

“设置 → 启动器 → 更新通道”有两个选项：

### Easier × PCL 改版（默认）

- “检查更新”读取 `456123739/PCL` 的 GitHub Releases，筛选标签以 `easier-x-pcl-` 开头的最新发布。
- 当前源码中的 `ModLauncherUpdate.ForkUpdateVersion` 为改版序号；某次发布使用标签 `easier-x-pcl-<序号>`，并附上只包含 `Plain Craft Launcher 2.exe` 的 `PCL-Easier.zip`。
- 标签序号大于当前序号时提示下载；下载后显示“立即重启/稍后”。选择“稍后”时，在退出 PCL 时由 `--update` 子进程替换当前可执行文件。
- 公开更新只使用 GitHub HTTPS 地址，不经过第三方镜像代理，避免中间人篡改可执行文件。
- 发布新改版的步骤：递增 `ModLauncherUpdate.ForkUpdateVersion`，完成构建与自测，创建对应标签与 Release 并上传 `PCL-Easier.zip`，资产名必须保持不变。

### 原版 PCL 官方正式版

- “检查更新”读取 `Meloong-Git/PCL` 的最新正式版标签，并下载上游仓库根目录的官方 `最新正式版.zip`。
- 确认后会下载官方二进制并覆盖当前改版程序。切换后日志页、增量更新与更新通道属于被替换掉的改版程序，不再可用；要回到改版需要重新运行 `PCLPatcher` 或下载改版包。
- 为避免静默丢失改版，原版通道不会在启动时自动切换，只能通过“检查更新”手动确认。
- 更新替换完成后保留旧文件 `Plain Craft Launcher 2.exe.update-backup`，需要手动回退时可将其改名覆盖回来。

### 更新触发与安全

- 启动时自动检查只针对“Easier × PCL 改版”通道，并遵循原设置“启动器更新”（自动下载/仅提示/仅重大漏洞/关闭）。原版通道始终手动切换。
- 更新前先检测当前 PCL 所在目录是否可写；替换时等待旧进程退出，移开旧文件、复制新文件，复制失败会尝试恢复旧文件。
- 解压时只选取名称精确为 `Plain Craft Launcher 2.exe` 的条目（缺失时选其他非 `PCLPatcher` 的 exe），并检查其产品名以 `Plain Craft Launcher` 开头。
- 更新不会修改 `HKCU\Software\PCL`、实例、Mod、存档或 PCL 配置。

## 原版功能边界

本改版仍然使用开源代码，不包含官方闭源版本内嵌的 CurseForge API Key、赞助解锁主题等专有配置；这些不属于账号文件或用户配置。官方原版通道可以切换回完整官方版。
