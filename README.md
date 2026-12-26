<p align="center"><img src="docs/nscl-logo.png" width="260" alt="NS Craft Launcher"></p>

# NS Craft Launcher（NSCL）

NS Craft Launcher 是基于 **Plain Craft Launcher 2.99.2.0** 开源代码继续开发的 Minecraft 桌面启动器，与官方 PCL 的发行版、品牌和界面风格保持区分。NSCL 保留对原版 PCL 用户数据、账号缓存、游戏目录与整合包格式的兼容，同时加入自己的水墨青主题、完整主题选择和自动接手功能。

> 本项目不是 Meloong-Git/PCL 的官方发行版。PCL 的原始代码与社区贡献仍然归功于其原作者；项目基础与许可见 [LICENCE](LICENCE) 以及 [上游项目](https://github.com/Meloong-Git/PCL)。

## 主要特性

- **首次启动自动接手原 PCL**：自动查找本机已安装或使用过的原版 PCL，把手动设置、主页、背景图片、音乐、日志帮助、自定义皮肤等本地数据接手到 NSCL，并让原 PCL 的游戏文件夹与已选版本直接出现在 NSCL 中。
  - 自动定位方式：同目录 `PCL\` 数据、运行中的 PCL 进程、Windows MuiCache、桌面/开始菜单快捷方式，以及常见用户目录与固定磁盘上的有界扫描。
  - 也可以直接把原 PCL 的快捷方式（`.lnk`）、`Plain Craft Launcher 2.exe` 或所在文件夹拖入 NSCL 窗口；设置 → 个性化 → 基础中也提供“从原 PCL 接手…”按钮。
  - **账号与正版登录缓存不会复制或导出**：NSCL 继续与官方 PCL 共用 `HKCU\Software\PCL`，设备识别码与解密方式保持一致，因此原 PCL 已保存的账号会直接可用。NSCL 不内置微软 OAuth Client ID；令牌过期后仍需先在原版 PCL 登录/刷新。
  - 游戏数据不会被复制：只记录原 PCL 的 `LaunchFolderSelect` 及其对应的游戏目录与常见原版游戏目录，并加入 NSCL 的导入目录；原有实例、Mod、存档留在原位置。接管结果会写入 NSCL 数据目录的 `PCL-Takeover.ini`，之后不会重复覆盖。
  - 只接手本地文件；修改、删除原 PCL 的文件不会发生。需要回退时，旧 PCL 仍在原目录。
- **水墨青默认主题与完整主题系统**：默认主题从 PCL 蓝改为 NSCL 的“水墨青”（墨色文字、低饱和深青主色、宣纸感浅青背景），并开放原版锁定的全部预设主题（包括原隐藏主题）及自定义主题。可在 设置 → 个性化 → 基础 中自定义色调、饱和度、亮度和顶栏渐变。
- **整合包增量更新**：支持 `.zip` / `.mrpack` / `.eapack` 的增量更新、事务回滚、执行进度与详细日志，详见 [增量更新设计](docs/incremental-update-design.md)。
- **日志页**：在“更多 → 日志”查看 NSCL 日志、Minecraft `latest.log` / `debug.log`、崩溃报告与本次启动输出。启动器日志现在位于 `NSCL\Log1.txt`～`Log5.txt`，整合包更新日志位于 `NSCL\UpdateLogs`。
- **恢复 Minecraft 下载通道**：2.99 公开源码默认关闭的原版游戏下载、版本/组件下载、版本修改与整合包安装均已恢复。
- **双更新通道**：默认检查本仓库的 NSCL 发行版更新，也可以手动切换并下载 Meloong-Git/PCL 的官方最新正式版。详见 [NSCL 说明](docs/nscl.md)。
- **可回退的 PCLPatcher**：`Tools/PCLPatcher` 可将 NSCL 构建覆盖到现有官方 PCL 程序中，覆盖前完整备份并支持一键还原；详见 [PCLPatcher 说明](docs/PCLPatcher.md)。

## 兼容标识

为保证旧版自动更新、PCL 账号缓存和历史整合包/实例能无缝延续，以下**内部兼容标识**刻意保留，不属于用户可见品牌：

| 位置 | 保留值 | 原因 |
| --- | --- | --- |
| 共享注册表 | `HKCU\Software\PCL` | 直接共享原 PCL 的账号、登录缓存与部分设置 |
| GitHub 发布标签 | `easier-x-pcl-<序号>` | 旧版更新器只能识别这个前缀 |
| GitHub 发布资产 | `PCL-Easier.zip` | 旧版更新器会按此资产名寻找发行包 |
| 程序集信息版本 | `EasierX.<序号>` | 旧版更新器的版本标记校验 |
| 程序集 `ProductName` | `Plain Craft Launcher` | 旧版更新器校验产品名；NSCL 的窗口标题、图标与显示名均为 NS Craft Launcher |
| 实例/整合包内部 | `versions\<版本>\PCL\`、`PCL.ini` | Minecraft 实例与整合包格式兼容标识 |

正常的新发行包可执行文件名为 `NS Craft Launcher.exe`；从旧版自动更新平滑升级时，原文件名可能保持不变，但启动后仍是 NSCL。

## 构建与验证

- 完整构建与发布前验证由 GitHub Actions 的 [Build 工作流](.github/workflows/build.yml) 在 Windows 上完成：Release/Debug 构建、C# 增量更新测试、版本标记检查、MC 下载通道自检、接手流程自检（`--takeover-smoke` / `--takeover-locate-smoke`）、PCLPatcher 自测。
- 接手自检会构造一个带 `PCL\Setup.ini`、图片、音乐、自定义主页和 `%APPDATA%\PCL\CustomSkin.png` 的旧 PCL 环境，验证导入后 `LaunchFolderSelect` 被正确改写为绝对路径、游戏目录只建立引用而不复制 `.minecraft`、实例配置与个性化资源可用。
- 本地 C# 测试：
  ```bash
  dotnet run --project tests/IncrementalUpdate/IncrementalUpdate.Tests.csproj -- tests/IncrementalUpdate/fixtures
  ```
- Windows 上如只需构建启动器：
  ```powershell
  msbuild "Plain Craft Launcher 2\Plain Craft Launcher 2.vbproj" -p:Configuration=Release
  # 产物：Plain Craft Launcher 2\obj\Release\NS Craft Launcher.exe
  ```

更完整的设计、兼容约束与更新流程见 [docs/nscl.md](docs/nscl.md)。

## 相关资源

- [NSCL 发行版](https://github.com/456123739/PCL/releases)
- [PCL 官方项目](https://github.com/Meloong-Git/PCL)
- [PCL 帮助文档库](https://github.com/LTCatt/PCL2Help)
- [原始 PCL 社区与支持渠道](https://meloong.com/pcl)
