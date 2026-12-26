#nullable disable
using System;
using System.IO;
using System.Runtime.InteropServices;

namespace PCLCS.IncrementalUpdate;

/// <summary>
/// 原生压缩库加载与调用。
/// <para>PCL 本身没有 zstd；Easier 的 EAPK2 使用 zstd，JAR/MCA 变换还需要与 Python zlib 一致的压缩字节。
/// PCL 发行时会从内嵌资源释放 libzstd 与 zlib 到缓存目录，然后调用这里。</para>
/// </summary>
public static class NativeCodecs {
    public static string ZstdPath { get; private set; }
    public static string ZlibPath { get; private set; }
    private static readonly object Sync = new();
    private static bool _configured;
    private static IntPtr _zstdHandle;
    private static IntPtr _zlibHandle;
    private static ZstdCodec _zstd;
    private static ZlibCodec _zlib;

    public static void Configure(string zstdPath, string zlibPath) {
        lock (Sync) {
            ZstdPath = string.IsNullOrWhiteSpace(zstdPath) ? null : zstdPath;
            ZlibPath = string.IsNullOrWhiteSpace(zlibPath) ? null : zlibPath;
            _zstd = null;
            _zlib = null;
            _zstdHandle = IntPtr.Zero;
            _zlibHandle = IntPtr.Zero;
            _configured = true;
        }
    }

    public static void EnsureConfigured() {
        if (!_configured) Configure(null, null);
    }

    public static bool IsWindows => Environment.OSVersion.Platform == PlatformID.Win32NT;

    private static IntPtr LoadLibrary(string fileName) {
        if (string.IsNullOrEmpty(fileName)) return IntPtr.Zero;
        lock (Sync) {
            if (IsWindows) return LoadLibraryWindows(fileName);
            return Dlopen(fileName, 2);
        }
    }

    private static IntPtr Resolve(IntPtr library, string name) {
        if (library == IntPtr.Zero) return IntPtr.Zero;
        if (IsWindows) {
            IntPtr result = GetProcAddress(library, name);
            if (result == IntPtr.Zero) throw new EntryPointNotFoundException($"动态库缺少符号：{name}");
            return result;
        }
        IntPtr sym = Dlsym(library, name);
        if (sym == IntPtr.Zero) throw new EntryPointNotFoundException($"动态库缺少符号：{name}");
        return sym;
    }

    private static string LastErrorText() {
        if (IsWindows) return new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()).Message;
        IntPtr message = Dlerror();
        return message == IntPtr.Zero ? "未知动态库错误" : Marshal.PtrToStringAnsi(message);
    }

    private static ZstdCodec GetZstd() {
        EnsureConfigured();
        lock (Sync) {
            if (_zstd != null) return _zstd;
            if (_zstdHandle == IntPtr.Zero) {
                string path = ZstdPath;
                if (string.IsNullOrEmpty(path)) {
                    path = IsWindows ? "libzstd.dll" : "libzstd.so.1";
                    if (!IsWindows && !System.IO.File.Exists(path)) path = "libzstd.so";
                }
                _zstdHandle = LoadLibrary(path);
                if (_zstdHandle == IntPtr.Zero) throw new DllNotFoundException($"无法加载 zstd 动态库（{path}）：{LastErrorText()}");
            }
            _zstd = new ZstdCodec {
                Decompress = Marshal.GetDelegateForFunctionPointer<ZstdDecompressDelegate>(Resolve(_zstdHandle, "ZSTD_decompressDCtx")),
                Create = Marshal.GetDelegateForFunctionPointer<ZstdCreateDelegate>(Resolve(_zstdHandle, "ZSTD_createDCtx")),
                Free = Marshal.GetDelegateForFunctionPointer<ZstdFreeDelegate>(Resolve(_zstdHandle, "ZSTD_freeDCtx")),
                SetParameter = Marshal.GetDelegateForFunctionPointer<ZstdSetParameterDelegate>(Resolve(_zstdHandle, "ZSTD_DCtx_setParameter")),
                IsError = Marshal.GetDelegateForFunctionPointer<ZstdIsErrorDelegate>(Resolve(_zstdHandle, "ZSTD_isError")),
                ErrorName = Marshal.GetDelegateForFunctionPointer<ZstdErrorNameDelegate>(Resolve(_zstdHandle, "ZSTD_getErrorName")),
                FrameSize = Marshal.GetDelegateForFunctionPointer<ZstdFrameSizeDelegate>(Resolve(_zstdHandle, "ZSTD_getFrameContentSize")),
                ErrorCode = Marshal.GetDelegateForFunctionPointer<ZstdIsErrorDelegate>(Resolve(_zstdHandle, "ZSTD_isError"))
            };
            return _zstd;
        }
    }

    private static ZlibCodec GetZlib() {
        EnsureConfigured();
        lock (Sync) {
            if (_zlib != null) return _zlib;
            if (_zlibHandle == IntPtr.Zero) {
                string path = ZlibPath;
                if (string.IsNullOrEmpty(path)) path = IsWindows ? "zlib1.dll" : "libz.so.1";
                _zlibHandle = LoadLibrary(path);
                if (_zlibHandle == IntPtr.Zero) throw new DllNotFoundException($"无法加载 zlib 动态库（{path}）：{LastErrorText()}");
            }
            _zlib = new ZlibCodec {
                Version = Marshal.GetDelegateForFunctionPointer<ZlibVersionDelegate>(Resolve(_zlibHandle, "zlibVersion")),
                DeflateInit2 = Marshal.GetDelegateForFunctionPointer<ZlibDeflateInit2Delegate>(Resolve(_zlibHandle, "deflateInit2_")),
                Deflate = Marshal.GetDelegateForFunctionPointer<ZlibDeflateDelegate>(Resolve(_zlibHandle, "deflate")),
                DeflateEnd = Marshal.GetDelegateForFunctionPointer<ZlibDeflateEndDelegate>(Resolve(_zlibHandle, "deflateEnd")),
                DeflateBound = Marshal.GetDelegateForFunctionPointer<ZlibDeflateBoundDelegate>(Resolve(_zlibHandle, "deflateBound"))
            };
            return _zlib;
        }
    }

    /// <summary>解压一个 zstd frame，输出长度必须与 expectedSize 一致。</summary>
    public static byte[] ZstdDecompress(byte[] compressed, int expectedSize) {
        if (compressed == null) throw new ArgumentNullException(nameof(compressed));
        if (expectedSize < 0) throw new ArgumentOutOfRangeException(nameof(expectedSize));
        ZstdCodec codec = GetZstd();
        byte[] output = new byte[expectedSize];
        GCHandle src = default, dst = default;
        IntPtr context = IntPtr.Zero;
        try {
            src = GCHandle.Alloc(compressed, GCHandleType.Pinned);
            dst = GCHandle.Alloc(output, GCHandleType.Pinned);
            if (codec.FrameSize != null) {
                ulong size = codec.FrameSize(src.AddrOfPinnedObject(), (UIntPtr)(ulong)compressed.Length);
                if (size != ulong.MaxValue && size != ulong.MaxValue - 1 && size > (ulong)expectedSize) {
                    throw new InvalidDataException($"zstd frame 声明长度 {size} 超过限制");
                }
            }
            context = codec.Create();
            if (context == IntPtr.Zero) throw new Exception("无法创建 zstd 解压上下文");
            if (codec.SetParameter != null) {
                // ZSTD_d_windowLogMax=100。32 位 zstd 的窗口上限为 27，设置 29 会直接拒绝解压。
                int code = codec.SetParameter(context, 100, IntPtr.Size == 8 ? 29 : 27);
                if (code > 0) throw new InvalidDataException("zstd 窗口上限设置失败");
            }
            UIntPtr result = codec.Decompress(context, dst.AddrOfPinnedObject(), (UIntPtr)(ulong)expectedSize,
                src.AddrOfPinnedObject(), (UIntPtr)(ulong)compressed.Length);
            ulong got = result.ToUInt64();
            if (codec.IsError(result) != 0) {
                string message = codec.ErrorName == null ? "未知 zstd 错误" :
                    Marshal.PtrToStringAnsi(codec.ErrorName((UIntPtr)got)) ?? "未知 zstd 错误";
                throw new InvalidDataException("zstd 解压失败：" + message);
            }
            if (got != (ulong)expectedSize) throw new InvalidDataException($"zstd 解压长度不符：{got} != {expectedSize}");
            return output;
        } finally {
            if (context != IntPtr.Zero && codec != null && codec.Free != null) codec.Free(context);
            if (src.IsAllocated) src.Free();
            if (dst.IsAllocated) dst.Free();
        }
    }

    /// <summary>
    /// 用 zlib level 6 做 raw deflate（windowBits = -15），与 Pulses Easier 的 JAR 变换还原口径一致。
    /// </summary>
    public static byte[] ZlibDeflateRaw(byte[] data) {
        return ZlibDeflate(data, -15, 6);
    }

    /// <summary>用 zlib level 6 做带 zlib 头的 deflate，用于 MCA 区块还原。</summary>
    public static byte[] ZlibDeflate(byte[] data) {
        return ZlibDeflate(data, 15, 6);
    }

    public static byte[] ZlibDeflateWindow(byte[] data, int windowBits) {
        return ZlibDeflate(data, windowBits, 6);
    }

    private static byte[] ZlibDeflate(byte[] data, int windowBits, int level) {
        if (data == null) throw new ArgumentNullException(nameof(data));
        ZlibCodec codec = GetZlib();
        int streamSize = ZlibLayout.StreamSize;
        IntPtr stream = Marshal.AllocHGlobal(Math.Max(streamSize, 128));
        GCHandle input = default, output = default;
        bool initialized = false;
        try {
            for (int i = 0; i < streamSize; i++) Marshal.WriteByte(stream, i, 0);
            int capacity = Math.Max(256, data.Length + data.Length / 1000 + 1024);
            byte[] compressed = new byte[capacity];
            input = GCHandle.Alloc(data.Length == 0 ? new byte[1] : data, GCHandleType.Pinned);
            output = GCHandle.Alloc(compressed, GCHandleType.Pinned);
            Marshal.WriteIntPtr(stream, ZlibLayout.NextIn, input.AddrOfPinnedObject());
            Marshal.WriteInt32(stream, ZlibLayout.AvailIn, data.Length);
            Marshal.WriteIntPtr(stream, ZlibLayout.NextOut, output.AddrOfPinnedObject());
            Marshal.WriteInt32(stream, ZlibLayout.AvailOut, compressed.Length);
            IntPtr version = codec.Version();
            int code = codec.DeflateInit2(stream, level, 8, windowBits, 8, 0, version, streamSize);
            if (code != 0) throw new InvalidDataException($"zlib 初始化失败：{code}");
            initialized = true;
            code = codec.Deflate(stream, 4); // Z_FINISH
            if (code != 1) throw new InvalidDataException($"zlib 压缩失败：{code}");
            int remaining = Marshal.ReadInt32(stream, ZlibLayout.AvailOut);
            int length = compressed.Length - remaining;
            if (length < 0 || length > compressed.Length) throw new InvalidDataException("zlib 输出长度异常");
            byte[] result = new byte[length];
            Buffer.BlockCopy(compressed, 0, result, 0, length);
            return result;
        } finally {
            if (initialized) codec.DeflateEnd(stream);
            if (input.IsAllocated) input.Free();
            if (output.IsAllocated) output.Free();
            Marshal.FreeHGlobal(stream);
        }
    }

    private static class ZlibLayout {
        private static bool Win => IsWindows;
        private static bool LongIs64 => !Win && IntPtr.Size == 8;
        public static int NextIn => 0;
        public static int AvailIn => IntPtr.Size;
        public static int TotalIn => LongIs64 ? 16 : (IntPtr.Size == 8 ? 12 : 8);
        public static int NextOut => LongIs64 ? 24 : (IntPtr.Size == 8 ? 16 : 12);
        public static int AvailOut => LongIs64 ? 32 : (IntPtr.Size == 8 ? 24 : 16);
        public static int TotalOut => LongIs64 ? 40 : (IntPtr.Size == 8 ? 28 : 20);
        public static int StreamSize => LongIs64 ? 112 : (IntPtr.Size == 8 ? 88 : 56);
    }

    private sealed class ZstdCodec {
        public ZstdDecompressDelegate Decompress;
        public ZstdCreateDelegate Create;
        public ZstdFreeDelegate Free;
        public ZstdSetParameterDelegate SetParameter;
        public ZstdIsErrorDelegate IsError;
        public ZstdErrorNameDelegate ErrorName;
        public ZstdFrameSizeDelegate FrameSize;
        public ZstdIsErrorDelegate ErrorCode;
    }

    private sealed class ZlibCodec {
        public ZlibVersionDelegate Version;
        public ZlibDeflateInit2Delegate DeflateInit2;
        public ZlibDeflateDelegate Deflate;
        public ZlibDeflateEndDelegate DeflateEnd;
        public ZlibDeflateBoundDelegate DeflateBound;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr ZstdCreateDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate UIntPtr ZstdFreeDelegate(IntPtr context);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate UIntPtr ZstdDecompressDelegate(IntPtr context, IntPtr destination, UIntPtr destinationCapacity, IntPtr source, UIntPtr sourceSize);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ZstdSetParameterDelegate(IntPtr context, int parameter, int value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint ZstdIsErrorDelegate(UIntPtr code);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr ZstdErrorNameDelegate(UIntPtr code);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate ulong ZstdFrameSizeDelegate(IntPtr source, UIntPtr sourceSize);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr ZlibVersionDelegate();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ZlibDeflateInit2Delegate(IntPtr stream, int level, int method, int windowBits, int memLevel, int strategy, IntPtr version, int streamSize);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ZlibDeflateDelegate(IntPtr stream, int flush);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ZlibDeflateEndDelegate(IntPtr stream);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate ulong ZlibDeflateBoundDelegate(IntPtr stream, ulong sourceLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadLibraryW(string path);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);
    private static IntPtr LoadLibraryWindows(string path) => LoadLibraryW(path);
    [DllImport("libdl.so.2", EntryPoint = "dlopen")]
    private static extern IntPtr Dlopen(string path, int flags);
    [DllImport("libdl.so.2", EntryPoint = "dlsym")]
    private static extern IntPtr Dlsym(IntPtr handle, string symbol);
    [DllImport("libdl.so.2", EntryPoint = "dlerror")]
    private static extern IntPtr Dlerror();
}
