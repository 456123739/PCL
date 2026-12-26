# PCL 实例增量更新设计

## 基线与目标

- 基线：官方 `2.14.0.0`（tag `ade6e04c`），即关闭 MC 下载前的最后一版。
- 不使用 `2.99.x`：官方发布说明为“不再提供 MC 下载功能”。
- 在“版本设置”增加“更新”页；支持在线 Modrinth/CurseForge 整合包版本，以及本地 `.eapack`、`.mrpack`、`.zip`。
- 不重新安装一个实例，不整包覆盖；只下载/解压需要新增或变化的文件，再按策略更新当前实例。

## 数据流

1. 在线入口沿用 PCL 的资源搜索、版本列表、镜像与下载信息；更新包本身优先用 HTTP Range 按需读取（服务器不支持 Range 时回退为整包暂存并校验）。只有真正变化的文件才进入 PCL 的 `LoaderDownload`。
2. `PCLCS/IncrementalUpdate` 只读包索引：
   - Modrinth：`modrinth.index.json`、`overrides/`、`client-overrides/`；
   - CurseForge：`manifest.json`、`overrides/`；CF 文件 ID 先换成下载元数据；
   - Easier：`ea_manifest.json`、`ea_settings.json`、`ea_hashes.json`、`changelog.md`；
   - EAPK2：读取尾部索引与块表，按块访问内容。
3. 差异计划：
   - 本地缺失 → 新增；本地存在且声明哈希不同 → 修改；哈希相同 → 不动；
   - 首次更新（没有上次清单）默认不删除任何本地文件，避免误删自装 Mod/资源包；仅当用户明确勾选允许首次清理，且新包仍包含该顶层目录时，才按“完全匹配”删除；
   - 后续更新只删除上次清单记录过、且新版已移除的受管文件；用户自装文件不会动；PCL 自身配置、实例 JSON/JAR、更新暂存区不参与删除；
   - “替换重名”只覆盖新增/变化；“跳过重名”只新增；`options.txt` 支持保留键位，已合并结果在下次比较时不会被当成变化；
   - 计划会记录涉及文件的本地 SHA1，应用前复核本地文件未被修改；切回更新页或刷新时会按当前文件重新比较但保留用户策略。
4. 内容准备：
   - 有 URL 的差异文件 → 构造 `NetFile`，交给 PCL `LoaderDownload`；不请求未变化文件；
   - 包内差异文件 → 只解压对应 ZIP 条目或 EAPK2 数据块；不整包解压；
   - 全部进入实例外的暂存目录。PCL 下载器可按哈希复用其他实例已有文件。
5. 应用：
   - 下载、包内读取和签名验证全部通过后才写实例；
   - CurseForge 地图文件先写入 `.pclmaps/<名字>.pclmap` 缓存；默认按「存档」策略解压到 `saves`（默认「跳过重名」，只新增缺失地图文件，不覆盖已有存档），可在更新页单独关闭地图解压；允许覆盖地图时会在计划阶段记录现有存档 SHA1，计划后新增、修改或删除的同名存档会阻止应用；解压的每个文件与普通更新文件处于同一事务：逐项备份、临时文件写入、CRC 校验、原子替换，失败一并回滚；以后用缓存哈希判断是否需要重新下载；
   - 每份被覆盖/删除内容先备份，写入采用同目录随机独立临时文件 + `File.Replace`/原子替换；临时路径逐项登记到事务日志，恢复只清理属于本事务的文件，不删除用户已有的 `.pcl_new` / `.pcl_restore` 同名文件；
   - 写日志/检查点，失败回滚；成功复核后清理暂存与备份。
6. 取消/失败：取消下载不写实例；应用阶段取消要等回滚完成、任务状态真正终止后才释放实例锁，任务卡在等待期间保留并显示取消中状态，回滚失败会上报而不是只显示“已取消”；应用失败不留下无记录半更新；启动游戏前也会恢复中断记录，恢复失败会阻止启动而不是运行半更新实例。
7. 并发：`UpdateApplier.Apply` 持有 `.pcl-update/update.lock`（跨进程独占）；`UpdatePlanner.Build` 只在确实存在中断工作目录时短暂持锁执行恢复，因此正在进行的只读差异分析不会与另一个分析互相阻塞。每个计划使用唯一暂存目录，两个 PCL 不会清理对方正在写入的暂存文件。PCL 侧同时锁定版本目录与实际内容目录，非版本隔离实例共享目录时也不会与正在修改的实例互踩。
8. 恢复：中断日志恢复失败（日志损坏、备份缺失、未知阶段等）会成为阻塞错误，Planner 不能应用、Apply 不会再写入，必须修复或回滚该日志后才能继续。

## 完整性约束

- 有 v1/v2 签名时必须验签；未签名明确标注，不冒充来源认证。
- v1 签名载荷只使用中央目录的 CRC/大小，因此在验签前会逐条重读内容并重算 CRC，防止“改内容但保留旧 CRC”的绕过；CRC 不符同样标记验签失败。
- ZIP 的 v2 口径含目录项；EAPK2 不含目录项；EAPK2 的 jar/mca 变换按逻辑内容计算 SHA1。
- 验签需要读取全部内容，但不需要全量写盘；不能为节省这一步而放行。
- 所有包路径均拒绝绝对路径、盘符、`..`、重复分隔符、Windows 设备名、ADS、大小写冲突与实例根逃逸。
- Windows 设备名检查包含 `CONIN$`、`CONOUT$`、`CLOCK$` 与使用上标数字的 COM/LPT 名称。
- 更新只写 `.pcl-update` 暂存区与实例内非受保护文件；`.pcl-update`、PCL 配置、实例 JSON/JAR、日志、截图不会被删除或覆盖；存档目录不会被普通文件更新删除，地图包写入存档文件时遵守上述地图事务和「存档」策略。
- 受管清单只记录实际参与管理/应用的文件；用户取消勾选的目录、Unsupported 项与不安全路径不会被记为受管文件，后续更新不会因此删除它们。
- EAPK2 索引长度、块长度、条目数、还原后尺寸均设上限；ZIP 限制单条目 2 GiB、全包 32 GiB、拒绝异常高压缩比条目，EOCD/中央目录必须与文件边界精确一致，拒绝分卷包。
- 逻辑条目解压时按声明长度流式限流，实际数据超过声明立即失败，不等到读完才比较；地图解压与签名重读同一规则。EAPK2 未变换条目要求 `stored` 与 `size` 一致，并同时限制存储总量；块表要求单块 `raw <= block_size`、压缩比合理，并对块 raw 总量设置绝对上限和相对整个容器的膨胀上限，预算不采用可被未选中/重叠条目伪造的 stored 总量。运行时还会累计实际解压字节，防止通过反复引用不同块绕过静态块表预算。
- EAPK2 条目没有 CRC32 语义；缺少 SHA1 时绝不会回退为伪造的 CRC32。v2 签名可按实际内容验证此类包，未签名且缺少哈希的条目会阻止应用。
- 在线 HTTP Range 模式只读取并校验用到的条目与签名，无法在不整包下载的前提下校验平台提供的整包哈希；界面会明确提示“未校验整包哈希”。服务器不支持 Range 时回退为整包下载，并严格校验整包哈希后才继续；某个 Range 源在读取途失效时，会继续尝试其余已发现镜像的整包回退，并同步更新 Range/整包校验状态。整包哈希支持 MD5/SHA1/SHA256/SHA512（CurseForge 旧文件可能只有 MD5）。

## 在线兼容

- 在线包仍然是“某个版本的完整整合包”，不是专门增量包。PCL 先解析新包目标清单，再与当前实例比较，因而只下载变化内容。
- 未签名在线更新包明确标注“未签名”；EAPACK 的 v1/v2 签名必须验过才写入，验签失败不会改动实例。v2 验签按 Easier 口径读取全部逻辑条目（这是验签要求，但仍然只把选中条目写入暂存）。
- 如果更新包来自 CurseForge，缺少必需文件元数据会直接阻止应用（不会静默少装 Mod）；可选文件缺失仅警告。
- 整包回退会依次尝试所有返回 200 的候选镜像，某个镜像大小或哈希失败后清理临时文件并继续尝试下一个。
- CurseForge 的 `projectID/fileID` 先批量换取文件名、哈希和 URL；不要求先下载全部 Mod 才能比对。
- 游戏本体/加载器版本若与当前实例不同，必须明确提示，不得静默改写实例版本；首版只做内容增量，不自动迁移 MC 本体。加载器与当前实例不一致时会在页面和确认框中明确警告。
- 当前实例未开启版本隔离时会显式警告；不会偷偷修改其他版本的共享目录。

## 第三方原生库

- zstd 1.5.7（官方 Windows DLL，BSD 3-Clause）用于 EAPK2 块解压。
- zlib 1.3.1（官方源码用 Zig 编译，zlib License）用于 JAR1/MCAR1 还原时生成与 Python zlib level 6 完全一致的压缩字节。
- 许可证与校验值见 `docs/licenses/README.md`。

## 主要新增模块

- `PCLCS/IncrementalUpdate/`：包模型、ZIP/EAPK2 reader、签名、计划、应用与检查点。
- `Plain Craft Launcher 2/Modules/Minecraft/ModPackUpdate.vb`：PCL 任务与下载器适配。
- `Plain Craft Launcher 2/Modules/Minecraft/UpdateRunLog.vb`：每次整合包更新的执行日志（文件落盘、PCL 主日志摘要、UI 事件）。
- `Plain Craft Launcher 2/Pages/PageInstance/PageInstanceUpdate.xaml(.vb)`：更新页。
- `Plain Craft Launcher 2/Pages/PageOther/PageOtherLog.xaml(.vb)`：运行日志页（PCL / Minecraft 日志）。
- `Plain Craft Launcher 2/Pages/PageDownload/Resource/` 的搜索与详情页，以及 `PageDownloadLeft.xaml.vb`、`ModDownloadLib.vb`，增加在线更新入口、目标实例清理和共享目录锁适配。

## 日志页与更新执行日志

- “更多 → 日志”是独立日志页：PCL 日志读取 `PCL\Log1.txt`～`Log5.txt` 和最近 20 份 `PCL\UpdateLogs\Update-*.log`；Minecraft 日志读取所选实例的 `logs\latest.log`、`logs\debug.log` 和最新 `crash-reports\*.txt`，并在存在本次启动监视器时提供“本次启动捕获（最近 500 行）”，用于查看 Log4j/游戏日志文件出现之前的早期 stdout。
- 日志页只读取文件尾部（默认最近 256 KiB / 2000 行），以 `FileShare.ReadWrite | FileShare.Delete` 短时打开，不持有句柄；页面隐藏、窗口最小化或页面离开时停止定时刷新，恢复可见后重新开始。自动刷新只读取发生变化或轮转的文件，不整文件读、不反复写日志；用户在日志文本中选择/聚焦时跳过自动刷新，避免打断复制。截断提示分别说明按 KiB 还是按行截断。启动监视器的 stdout/error 事件在 `BeginOutputReadLine` 之前挂接，避免丢失最早输出。
- 日志入口对旧版“全部隐藏更多子页”设置做一次性迁移（`UiHiddenOtherLogMigration`）；日志页不再因其它子页隐藏而自动失去“更多”入口。
- 每次整合包更新生成 `PCL\UpdateLogs\Update-<时间>.log`：记录目标实例、包格式/来源/标识、SHA1/SHA256、期望哈希/算法/大小、签名状态与原因、策略、全部变更条目及期望哈希、各阶段开始/完成/失败、应用结果与警告、异常堆栈。关键摘要同时以 `[Update:<RunId>]` 写入 PCL 主日志；逐文件明细只写更新日志和页面，避免刷爆 Log1。更新日志构造/写入失败会降级为无文件日志而不打断更新；页面批量刷新日志控件。更新页提供“更新执行日志”卡片，显示最近日志并可复制/打开完整文件。
- 应用更新时不再跳离更新页：更新页显示阶段、百分比、进度条和已用时，阶段切换与约每 10% 进度写入日志；取消请求会显示“正在取消并等待回滚”，`UpdateApplier` 在不可回滚提交前最后检查一次取消令牌。取消按钮会等待 `UpdateApplier` 完成回滚后才提交取消终态。阶段失败/取消后保留计划与日志，可重新计算或重试。应用期间策略控件和新建计划入口被禁用；切到其他实例不会提前关闭正在运行的会话与日志，也不会在另一个版本的更新页展示该任务的计划或恢复其应用按钮；另一个版本进入更新页时只显示后台应用提示。日志逐文件明细缓冲后按阶段刷新，避免在 UI 线程逐行同步写盘。

## 使用

1. 打开 PCL「版本设置 → 更新」，点击“选择更新包”或把 `.eapack`、`.mrpack` 或整合包 `.zip` 拖入窗口；在线选择则点击“在线选择整合包”，在下载页选择 Modrinth / CurseForge 整合包的具体版本。
2. 等待分析完成，查看新增、覆盖、删除、跳过和下载体积；按目录调整策略。默认 `mods`/`resourcepacks`/`shaderpacks` 只覆盖重名，`config` 智能保留本地优化项，`saves` 跳过重名，其余目录替换重名。「CurseForge 地图压缩包」会新增「存档」策略组并默认只新增缺失地图文件；可取消“将地图压缩包解压到存档目录”而只保留 `.pclmap` 缓存。
3. 首次更新默认不删除本地多余文件；确认要清理时再勾选“首次更新时删除未管理文件”。点击“应用更新”后会再次校验签名/哈希、备份并原子写入，失败或取消会回滚或保持原位。长下载结束后、实际写入前还会再次检查游戏占用；更新持锁期间拖入安装 Mod 会被拒绝。
4. “复制完整诊断”可复制全部错误、警告和未截断的变更明细。页面按钮与复选框支持 Tab、Enter、Space；按钮与复选框向辅助技术暴露 Button/CheckBox 角色、Invoke/Toggle 模式及启用/勾选状态，下拉获得键盘焦点时有可见高亮。策略下拉在关闭或离开焦点后才重算；每次策略修改立即递增版本号，在途旧版本的计算结果会被丢弃，不覆盖新策略并按最新策略重算。重算期间点击“应用更新”会排队，最新计划完成后再继续确认；重建策略行后会恢复原先的键盘焦点。
5. 完成后会重新加载实例；页面会保留上次成功提示。返回更新页或切换实例后，已选更新包会按当前文件重新比较，避免用旧计划覆盖新改动。

## 验证

核心测试位于 `tests/IncrementalUpdate`，覆盖包格式/签名/篡改、BLAKE2b 与校验向量、路径安全、ZIP/EAPK2 限制与伪报尺寸、交替重复引用块的累计解压预算、计划策略、首次删除 opt-in、地图事务/策略/回滚、受管清单、本地快照复核、跨进程锁、HTTP Range/整包回退（含 MD5/SHA256/SHA512、镜像切换与 Range 途中失效回退）和中断恢复失败阻塞。Windows CI 还会运行 `PCLPatcher --self-test`，覆盖快捷方式解析、完整备份、原子覆盖、已是最新时重复覆盖、校验和“applying 中断状态”还原。改装工具的还原仅接受当前目标且要求目标仍是内置 PCL 哈希，备份清单和备份文件路径会严格校验。

测试需要 **.NET 9 SDK** 和 zstd/zlib 原生库，必须从源码仓库根目录执行；可用 `PCL_ZSTD_LIB`、`PCL_ZLIB_LIB` 指定动态库。Linux 示例：

```bash
PCL_ZSTD_LIB=/usr/lib/x86_64-linux-gnu/libzstd.so.1 \
PCL_ZLIB_LIB=/usr/lib/x86_64-linux-gnu/libz.so.1 \
dotnet run --project tests/IncrementalUpdate/IncrementalUpdate.Tests.csproj -- tests/IncrementalUpdate/fixtures
```

Windows PowerShell 可直接使用仓库内嵌的 x64 库：

```powershell
$env:PCL_ZSTD_LIB = "$PWD\Plain Craft Launcher 2\Resources\libzstd64.dll"
$env:PCL_ZLIB_LIB = "$PWD\Plain Craft Launcher 2\Resources\zlib1_64.dll"
dotnet run --project tests\IncrementalUpdate\IncrementalUpdate.Tests.csproj -- tests\IncrementalUpdate\fixtures
```

Windows Debug/Release 通过 GitHub Actions 工作流 `build.yml` 构建；Release 任务会先运行同一套核心测试。工作流监听主程序、`PCLCS` 和核心测试目录的变更。
