# Plain Craft Launcher

[![Stars](https://img.shields.io/github/stars/Meloong-Git/PCL?style=flat&logo=data:image/svg%2bxml;base64,PHN2ZyB4bWxucz0iaHR0cDovL3d3dy53My5vcmcvMjAwMC9zdmciIHZlcnNpb249IjEiIHdpZHRoPSIxNiIgaGVpZ2h0PSIxNiI+PHBhdGggZD0iTTggLjI1YS43NS43NSAwIDAgMSAuNjczLjQxOGwxLjg4MiAzLjgxNSA0LjIxLjYxMmEuNzUuNzUgMCAwIDEgLjQxNiAxLjI3OWwtMy4wNDYgMi45Ny43MTkgNC4xOTJhLjc1MS43NTEgMCAwIDEtMS4wODguNzkxTDggMTIuMzQ3bC0zLjc2NiAxLjk4YS43NS43NSAwIDAgMS0xLjA4OC0uNzlsLjcyLTQuMTk0TC44MTggNi4zNzRhLjc1Ljc1IDAgMCAxIC40MTYtMS4yOGw0LjIxLS42MTFMNy4zMjcuNjY4QS43NS43NSAwIDAgMSA4IC4yNVoiIGZpbGw9IiNlYWM1NGYiLz48L3N2Zz4=&logoSize=auto&label=Stars&labelColor=444444&color=eac54f)](https://github.com/Meloong-Git/PCL/)
[![Issues](https://img.shields.io/github/issues/Meloong-Git/PCL?style=flat&label=Issues&labelColor=444444&color=1F883D)](https://github.com/Meloong-Git/PCL/issues)
[![哔哩哔哩](https://img.shields.io/badge/动态-BiliBili-00A4DB?style=flat&labelColor=444444&logoSize=auto)](https://space.bilibili.com/11343203/dynamic)
[![爱发电](https://img.shields.io/badge/赞助-爱发电-946ce6?style=flat&labelColor=444444&logoSize=auto)](https://meloong.com/afd/a/LTCat)

包含 PCL 的大部分源代码，包括 UI 库、动画模块、下载模块、Minecraft 启动模块等！<br/>
代码并不是实时更新的，它会在每次 PCL 发布更新时同步一次。<br/>
非常感谢社区的大力支持！

### 本分支附加内容

- 整合包增量更新的可靠性、事务回滚和回归测试增强（见 `docs/incremental-update-design.md`）。
- 在 PCL 内新增“更多 → 日志”页，可查看 PCL 日志与 Minecraft 的 `latest.log` / `debug.log` / 崩溃报告 / 本次启动输出。
- 整合包更新页显示执行进度和详细日志，完整日志写入 `PCL\UpdateLogs`。
- `Tools/PCLPatcher`：带简易 UI 的 PCL 覆盖改装工具，支持拖入快捷方式、自动备份和一键还原（见 `docs/PCLPatcher.md`）。
- 改版基于 PCL 2.99.2.0；与原版 PCL 共用 `HKCU\Software\PCL` 注册表，可直接复用原版已保存的正版账号和未过期登录缓存，但不内置微软 OAuth Client ID（见 `docs/easier-x-pcl.md`）。
- 设置中新增“更新通道”：可选择检查并更新本仓库的 Easier × PCL 改版，或下载并切换为 Meloong-Git/PCL 的官方最新正式版。
- 恢复 PCL 2.99 公开源代码默认关闭的 Minecraft 下载通道：原版游戏下载页、版本/组件下载、版本修改与整合包安装均可用。

<br/>

### 相关资源
- [PCL 下载](https://meloong.com/pcl)：下载可免费使用的正式版 PCL！
- [PCL 功能投票](https://github.com/Meloong-Git/PCL/discussions/2)：来参加投票吧，开发者会优先处理票数较高的项目！
- [帮助文档库](https://github.com/LTCatt/PCL2Help)：PCL 内置帮助文档的存储库
