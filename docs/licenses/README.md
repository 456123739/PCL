# 第三方原生库

为支持 Pulses Easier 的 EAPK2（zstd）以及与 Python zlib level 6 完全一致的 JAR/MCA 还原，PCL 内嵌以下原生库：

| 文件 | 来源 | 版本 | 许可证 |
| --- | --- | --- | --- |
| `Plain Craft Launcher 2/Resources/libzstd64.dll` | zstd 官方 Windows x64 发布包 `zstd-v1.5.7-win64.zip` | 1.5.7 | BSD 3-Clause（见 `zstd-LICENSE.txt`） |
| `Plain Craft Launcher 2/Resources/libzstd32.dll` | zstd 官方 Windows x86 发布包 `zstd-v1.5.7-win32.zip` | 1.5.7 | BSD 3-Clause（见 `zstd-LICENSE.txt`） |
| `Plain Craft Launcher 2/Resources/zlib1_64.dll` | zlib 1.3.1 官方源码，用 Zig 0.13 `x86_64-windows-gnu` 编译 | 1.3.1 | zlib License（见 `zlib-LICENSE.txt`） |
| `Plain Craft Launcher 2/Resources/zlib1_32.dll` | zlib 1.3.1 官方源码，用 Zig 0.13 `x86-windows-gnu` 编译 | 1.3.1 | zlib License（见 `zlib-LICENSE.txt`） |

校验值：

- `libzstd64.dll` SHA-256：`8f07e1112ed283e5cd2798833e9a3c32d8961381bc36da04af57a1b0ca9bd40b`
- `libzstd32.dll` SHA-256：`85853869cb2567890bf67be6eee8467676b636dd8dfc0f5c050cf984d4bae420`
- `zlib1_64.dll` SHA-256：`2636d37695e1093f9672e2e798af06826711ba9dda64e8784ce63b56a2e1712a`
- `zlib1_32.dll` SHA-256：`d3fef1607c2322ef1fdfdb390721db63c7209059019f11304154110052d5bd44`

zlib DLL 由 PCL 在运行时释放到缓存目录，并在释放前比较资源哈希；zstd DLL 同理。它们仅用于压缩/解压，不参与网络或界面逻辑。
