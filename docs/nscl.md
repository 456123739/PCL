# NS Craft Launcher（NSCL）说明

## 基线与身份

- 基于 PCL 官方开源主线 **2.99.2.0**（`7076393`）继续开发，保留整合包增量更新、日志页与 `PCLPatcher` 等项目功能。
- 用户可见产品名为 **NS Craft Launcher（NSCL）**；新构建的可执行文件为 `NS Craft Launcher.exe`，窗口图标、应用图标、标题栏图标、关于页与水墨青默认主题均为 NSCL 自己的品牌资产。
- `VersionBranchMain` 仍为 `EasierX`，用于内部兼容判断，不冒充官方 PCL 构建。
- 当前 NSCL 内部版本序号为 **3**（`ForkUpdateVersionStamp = "EasierX.3"`）。

## 从原版 PCL 自动接手

NSCL 首次启动时，若尚未生成接手标记 `NSCL\PCL-Takeover.ini`，会自动寻找本机原版 PCL 并导入本地数据。账号缓存无需导入，因为仍共用注册表；游戏数据也不会复制。

### 定位方式

1. 当前 NSCL 目录旁存在 `PCL\` 数据文件夹：最常见，直接接手；
2. 父目录存在 `PCL\` 数据文件夹；
3. 正在运行的 `Plain Craft Launcher 2.exe` / `PCL.exe`；
4. `HKCU\Software\Classes\Local Settings\...\MuiCache` 或旧式 `MuiCache` 中记录的 PCL 程序路径；
5. 桌面、公共桌面、开始菜单和任务栏固定项中的 `.lnk` 快捷方式目标；
6. 以上都未找到时，在桌面、文档、下载、OneDrive 桌面/文档及非系统固定磁盘中做有时间/数量上限的有界扫描。

定位只接受本机真实存在且其程序目录下有 `PCL\` 数据文件夹的候选；在多个候选中优先最近修改过的原 PCL 数据。

### 手动入口

- **把原 PCL 快捷方式拖进 NSCL 主窗口**即可；也可以拖入 `Plain Craft Launcher 2.exe`、旧 PCL 程序或它的数据文件夹。
- 设置 → 个性化 → 基础 → **从原 PCL 接手…** 可以选择快捷方式或程序。
- 手动接手会要求确认，并且可以重新指定来源；覆盖当前 NSCL 同名文件前，会把旧文件备份到 `NSCL\PCL-Takeover-Backup-<时间>\`。
- 正在运行的 NSCL 会立刻刷新游戏文件夹并结合新设置；部分界面设置与窗口设置需要重启 NSCL 后完全生效。

### 接手范围

- `PCL\Setup.ini` → `NSCL\Setup.ini`
- `PCL\Pictures\`、`PCL\Musics\`、`PCL\Help\`
- `PCL\Custom.xaml`、`PCL\Logo.png`、`PCL\hints.txt`
- `%APPDATA%\PCL\`（自定义皮肤 `CustomSkin.png`、EasyTier 等）→ `%APPDATA%\NSCL\`
- 自动接手只补缺，不覆盖 NSCL 已有文件；手动重新接手在确认后覆盖并先备份。

### 游戏文件夹

- 读取旧 `Setup.ini` 的 `LaunchFolderSelect`，把 `$` 展开为原 PCL 根目录并验证路径存在。
- 未设置或路径失效时，参考旧 PCL 的扫描规则补充原根目录、`.minecraft` 与直属游戏目录。
- 写入 NSCL `Setup.ini` 的 `LaunchFolderSelect`（绝对路径；若位于当前 NSCL 根下则存为 `$` 记法）。
- 额外发现的原版（Vanilla）游戏目录写入新本地设置 **`NSCLImportFolders`**，加载游戏文件夹列表时并入，而不改写原 PCL 共用的 `HKCU\Software\PCL\LaunchFolders`。
- **不复制 `.minecraft`、`versions`、Mod、存档或 Java**；NSCL 直接引用原路径。

### 账号

- `RegFolder` 仍为 `PCL`，NSCL 与官方 PCL 共用 `HKCU\Software\PCL`；设备识别码算法与官方一致，DES 解密使用 `"PCL" & Identify`。
- 原 PCL 的账号列表、正版登录缓存、部分设置会直接出现。
- NSCL 不读取、不生成也不接收 CI 注入的微软 OAuth Client ID；不修改旧 PCL 的版本迁移状态记录。
- 令牌过期或需要新增/切换微软账号时，需要先在原版 PCL 中登录并启动一次，再回到 NSCL 使用缓存登录。旧 2.14 `PCLDebug` 数据不会删除或导入。

## 主题与界面

- 默认主题“水墨青”：墨色正文 `#31393A`、低饱和深青主色 `#2A6068`、宣纸浅青背景（`#E8F4F5` / `#F1F8F9`），初始资源色阶已同步到 Application.xaml，启动首帧不再闪 PCL 蓝。
- 解锁原版锁定的全部预设主题（含玄素黑、滑稽彩、欧皇彩等原隐藏主题）以及“自定义”主题。
- 自定义主题可以分别调整色调、饱和度、亮度与顶部渐变幅度。
- 通用主题生成仍沿用原主题函数：同一主题 ID 会驱动文字、按钮、标签、顶栏和背景渐变。
- “滑稽彩”按 250ms 定时器流动色相；“欧皇彩”每次刷新随机取色。其余主题使用固定配色映射。
- 顶栏渐变在生成时会按白色标题文字的 WCAG 对比度自动限制亮度（所有色标至少 4.5:1），所以少数浅色主题或自定义高亮设置下的实际顶栏会比色调节点略深。

## 恢复 Minecraft 下载通道

- PCL 2.99.1.0 起，公开源码默认用 `HasDeveloperKey = False` 关闭 MC 下载；NSCL 将其恢复为 `True`。
- 该常量不含密钥，只控制入口；恢复后“下载 → 原版游戏”、版本修改、Forge/NeoForge/Fabric/Fabric API/OptiFine/LiteLoader 等组件下载、资源页与整合包拖入安装均可使用。
- `--download-smoke <输出.json>`：实际调用下载页版本列表加载器，并获取最新正式版版本 JSON 与客户端下载地址；Windows CI Release 会执行。

## 更新通道

“设置 → 其他 → 启动器 → 更新通道”有两个选项：

### NS Craft Launcher 发行版（默认）

- 读取 `456123739/PCL` 的 GitHub Releases，排除草稿与预发布，在标签以 `easier-x-pcl-` 开头的发布中取序号最大者。
- 当前 `ModLauncherUpdate.ForkUpdateVersionStamp = "EasierX.3"` 会写入程序集 `AssemblyInformationalVersion`；发布标签为 `easier-x-pcl-3`。
- 发布压缩包资产名仍为 `PCL-Easier.zip`，包内可执行文件为 `NS Craft Launcher.exe`。这是为了让旧版 v2 更新器也能发现并升级到 NSCL：旧更新器找不到精确的 `Plain Craft Launcher 2.exe` 时会选择包内非 `PCLPatcher` 的 `.exe`，并校验 `ProductName` 以 `Plain Craft Launcher` 开头与 `EasierX.3` 版本标记。
- 新 NSCL 更新器同时识别 `NS Craft Launcher.exe` 与旧 `Plain Craft Launcher 2.exe`，并兼容 `Plain Craft Launcher` 与 `NS Craft Launcher` 产品名。
- 更新包下载到可执行文件同目录的 `.pcl-update-<32位十六进制>.exe/.zip`；`--update` 子进程校验路径、文件名与 SHA256 后，先移走旧程序并保留 `.update-backup`，再原子替换。替换后重启仍使用当前 exe 文件名（旧版升级者可能继续叫 `Plain Craft Launcher 2.exe`，但内容已是 NSCL）。
- 公共更新只走 GitHub HTTPS；解压产物有大小限制。公开 API 返回资产大小时校验 zip 大小，有 `sha256` 时校验摘要。

### 原版 PCL 官方正式版

- 读取 `Meloong-Git/PCL` 的最新正式版标签，并按固定 tag 下载官方 `最新正式版.zip`，校验 `FileVersion` 与 tag 一致。
- 确认覆盖后 NSCL 的日志页、增量更新、主题解锁与 NSCL 更新通道都将不再可用；原版 PCL 只能通过手动重新下载 NSCL 发行版回到 NSCL。不会在启动时自动切换。
- 确认下载原版后会按原版行为把 `SystemUpdateChannel` 写回 0。

## 测试与构建

- `.github/workflows/build.yml` 在 Windows 上构建 Debug/Release，执行增量更新 C# 测试、版本标记校验、MC 下载自检、NSCL 接手自检（`--takeover-smoke`）与自动定位/快捷方式自检（`--takeover-locate-smoke`），以及 `PCLPatcher` 自测。
- 接手自检会准备一份模拟旧 PCL 目录，验证：
  - `Setup.ini` 与个性化资源被复制；
  - `LaunchFolderSelect` 从 `$\.minecraft` 改写为原路径的绝对路径；
  - `.minecraft` 目录没有被复制到 NSCL；
  - 原游戏目录被写入 `NSCLImportFolders`；
  - `%APPDATA%\NSCL\CustomSkin.png` 被接手；
  - `PCL-Takeover.ini` 标记生成。
- 自动定位自检会创建真实的官方 PCL 文件、`PCL\` 数据、桌面 `.lnk` 快捷方式，再把 NSCL 复制到独立目录运行并确认：快捷方式解析到正确根目录、自动定位选中该目录、写出 `Imported` 标记并把 `LaunchFolderSelect` 改写为原游戏目录的绝对路径。
- 新图片资源已注册为 WPF `Resource`：`Images\TitleLogo.png`、`Images\NSCLMark.png`、`Images\NSCLFullLogo.png`；`Images\icon.ico` 与 `Images\Heads\Logo.png` 换成 NSCL 透明图标。
- 小尺寸图标采用分级方案：`Images\icon.ico` 的 16–40 px 帧使用深墨色圆角底加亮青 N 字标（N 字剪影取自原 Logo 的 N 与心电折线组合，大尺寸帧中折线完整保留），48 px 及以上帧继续使用完整立方体 Logo；`TitleLogo.png` 与 34 px 的关于页头像也使用小尺寸字标，保证桌面、任务栏和顶栏上都清晰可辨。可用 `python3 branding/build_icons.py` 从透明原图重新生成，源文件为 `branding/nscl-logo.png` 与 `branding/nscl-mark.png`。

## 兼容标识表

| 标识 | 保留值 | 用途 |
| --- | --- | --- |
| 用户可见名称 | NS Craft Launcher / NSCL | 窗口标题、关于页、设置、文档、图标 |
| 新可执行文件名 | `NS Craft Launcher.exe` | 发行包产物 |
| 注册表 | `HKCU\Software\PCL` | 与原版 PCL 共享账号/缓存/部分设置 |
| 发布标签前缀 | `easier-x-pcl-` | 旧版更新器兼容 |
| 发布资产名 | `PCL-Easier.zip` | 旧版更新器兼容 |
| 更新版本标记 | `EasierX.<序号>` | 旧版更新器校验 |
| 程序集 `ProductName` | `Plain Craft Launcher` | 旧版更新器/工具校验 |
| 版本实例目录 | `versions\<版本>\PCL\` | 既有 Minecraft 实例配置格式 |
| 游戏根目录 | `PCL.ini`、`PCL2 Skin.zip` | Minecraft/PCL 历史格式 |
| PCLPatcher 目录名 | `PCLPatcher` | 保留工具名、备份路径与发布流程兼容 |

## PCLPatcher

`Tools/PCLPatcher` 仍作为兼容工具存在：它把内置的 NSCL Release 程序覆盖到用户现有的官方 PCL 可执行文件上，使旧快捷方式仍能启动，随后 NSCL 首次启动会自动接手其 `PCL\` 数据。构建与安全说明见 [PCLPatcher.md](PCLPatcher.md)。
