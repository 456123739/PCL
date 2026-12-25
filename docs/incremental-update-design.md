# PCL 实例增量更新设计

## 基线与目标

- 基线：官方 `2.14.0.0`（tag `ade6e04c`），即关闭 MC 下载前的最后一版。
- 不使用 `2.99.x`：官方发布说明为“不再提供 MC 下载功能”。
- 在“版本设置”增加“更新”页；支持在线 Modrinth/CurseForge 整合包版本，以及本地 `.eapack`、`.mrpack`、`.zip`。
- 不重新安装一个实例，不整包覆盖；只下载/解压需要新增或变化的文件，再按策略更新当前实例。

## 数据流

1. 在线入口沿用 PCL 的资源搜索、版本列表、镜像与 `ResourceVersion.ToNetFile`；本地下载到暂存包。
2. `PCLCS/IncrementalUpdate` 只读包索引：
   - Modrinth：`modrinth.index.json`、`overrides/`、`client-overrides/`；
   - CurseForge：`manifest.json`、`overrides/`；CF 文件 ID 先换成下载元数据；
   - Easier：`ea_manifest.json`、`ea_settings.json`、`ea_hashes.json`、`changelog.md`；
   - EAPK2：读取尾部索引与块表，按块访问内容。
3. 差异计划：
   - 本地缺失 → 新增；本地存在且声明哈希不同 → 修改；哈希相同 → 不动；
   - 仅“完全匹配”目录删除新版已移除文件；PCL 自身配置、实例 JSON/JAR、更新暂存区不参与删除；
   - “替换重名”只覆盖新增/变化；“跳过重名”只新增；`options.txt` 支持保留键位。
4. 内容准备：
   - 有 URL 的差异文件 → 构造 `NetFile`，交给 PCL `LoaderDownload`；不请求未变化文件；
   - 包内差异文件 → 只解压对应 ZIP 条目或 EAPK2 数据块；不整包解压；
   - 全部进入实例外的暂存目录。PCL 下载器可按哈希复用其他实例已有文件。
5. 应用：
   - 下载、包内读取和签名验证全部通过后才写实例；
   - 每份被覆盖/删除内容先备份，写入采用同目录临时文件 + `File.Replace`/原子替换；
   - 写日志/检查点，失败回滚；成功复核后清理暂存与备份。
6. 取消/失败：取消下载不写实例；应用失败不留下无记录半更新；下一次进入更新页可检测并恢复中断记录。

## 完整性约束

- 有 v1/v2 签名时必须验签；未签名明确标注，不冒充来源认证。
- ZIP 的 v2 口径含目录项；EAPK2 不含目录项；EAPK2 的 jar/mca 变换按逻辑内容计算 SHA1。
- 验签需要读取全部内容，但不需要全量写盘；不能为节省这一步而放行。
- 所有包路径均拒绝绝对路径、盘符、`..`、重复分隔符与实例根逃逸。
- EAPK2 索引长度、块长度、条目数、还原后尺寸均设上限。

## 在线兼容

- 在线包仍然是“某个版本的完整整合包”，不是专门增量包。PCL 先解析新包目标清单，再与当前实例比较，因而只下载变化内容。
- CurseForge 的 `projectID/fileID` 先批量换取文件名、哈希和 URL；不要求先下载全部 Mod 才能比对。
- 游戏本体/加载器版本若与当前实例不同，必须明确提示，不得静默改写实例版本；首版只做内容增量，不自动迁移 MC 本体。

## 主要新增模块

- `PCLCS/IncrementalUpdate/`：包模型、ZIP/EAPK2 reader、签名、计划、应用与检查点。
- `Plain Craft Launcher 2/Modules/Minecraft/ModPackUpdate.vb`：PCL 任务与下载器适配。
- `Plain Craft Launcher 2/Pages/PageInstance/PageInstanceUpdate.xaml(.vb)`：更新页。
- `Plain Craft Launcher 2/Modules/Resource/` 的现有搜索与详情页仅增加“更新到当前实例”分支。
