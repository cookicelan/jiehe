using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;

namespace BRCDAQdemo.Core.Motion
{
    public static class MotionIoMap
    {
        public const int SensorCylinderHome = 1;
        public const int SensorCylinderWork = 2;
        public const int PowerPressHome = 3;
        public const int PowerPressWork = 4;
        public const int PowerSlideHome = 5;
        public const int PowerSlideWork = 6;
        public const int MotorPresent = 7;

        public const int SensorValve = 1;
        public const int PowerPressValve = 2;
        public const int PowerSlideValve = 3;
    }

    public sealed class MotionIoSnapshot
    {
        public bool SensorCylinderHome { get; set; }
        public bool SensorCylinderWork { get; set; }
        public bool PowerPressHome { get; set; }
        public bool PowerPressWork { get; set; }
        public bool PowerSlideHome { get; set; }
        public bool PowerSlideWork { get; set; }
        public bool MotorPresent { get; set; }
        public bool SensorValve { get; set; }
        public bool PowerPressValve { get; set; }
        public bool PowerSlideValve { get; set; }
        public DateTime Timestamp { get; set; }
    }

    public interface IMotionController : IDisposable
    {
        string IpAddress { get; }
        bool ReadInput(int ioNumber);
        bool ReadOutput(int ioNumber);
        void WriteOutput(int ioNumber, bool enabled);
        MotionIoSnapshot ReadSnapshot();
    }

    public sealed class ZMotionController : IMotionController
    {
        private readonly object _syncRoot = new object();
        private IntPtr _handle;

        private ZMotionController(IntPtr handle, string ipAddress)
        {
            _handle = handle;
            IpAddress = ipAddress;
        }

        public string IpAddress { get; }

        public static ZMotionController Connect(string ipAddress)
        {
            if (string.IsNullOrWhiteSpace(ipAddress))
                throw new ArgumentException("运动控制卡 IP 不能为空。", nameof(ipAddress));

            NativeMotionLibrary.EnsureLoaded();

            IntPtr handle;
            int result;
            try
            {
                result = NativeMethods.ZAux_OpenEth(ipAddress.Trim(), out handle);
            }
            catch (DllNotFoundException ex)
            {
                throw new InvalidOperationException("运动控制DLL加载失败，请确认 zauxdll.dll 和 zmotion.dll 与 exe 在同一目录，或已安装厂家运行库。", ex);
            }
            catch (BadImageFormatException ex)
            {
                throw new InvalidOperationException("运动控制DLL位数不匹配：当前程序必须使用 x64 版本 zauxdll.dll/zmotion.dll。", ex);
            }

            ThrowIfFailed(result, "连接运动控制卡 " + ipAddress);
            if (handle == IntPtr.Zero)
                throw new InvalidOperationException("厂家函数返回成功，但运动控制卡句柄为空。");

            return new ZMotionController(handle, ipAddress.Trim());
        }

        public bool ReadInput(int ioNumber)
        {
            lock (_syncRoot)
            {
                EnsureConnected();
                uint value = 0;
                ThrowIfFailed(NativeMethods.ZAux_Direct_GetIn(_handle, ioNumber, ref value), "读取 IN" + ioNumber);
                return value != 0;
            }
        }

        public bool ReadOutput(int ioNumber)
        {
            lock (_syncRoot)
            {
                EnsureConnected();
                uint value = 0;
                ThrowIfFailed(NativeMethods.ZAux_Direct_GetOp(_handle, ioNumber, ref value), "读取 OUT" + ioNumber);
                return value != 0;
            }
        }

        public void WriteOutput(int ioNumber, bool enabled)
        {
            lock (_syncRoot)
            {
                EnsureConnected();
                ThrowIfFailed(
                    NativeMethods.ZAux_Direct_SetOp(_handle, ioNumber, enabled ? 1u : 0u),
                    "设置 OUT" + ioNumber + "=" + (enabled ? "1" : "0"));
            }
        }

        public MotionIoSnapshot ReadSnapshot()
        {
            lock (_syncRoot)
            {
                EnsureConnected();
                return new MotionIoSnapshot
                {
                    SensorCylinderHome = ReadInputUnsafe(MotionIoMap.SensorCylinderHome),
                    SensorCylinderWork = ReadInputUnsafe(MotionIoMap.SensorCylinderWork),
                    PowerPressHome = ReadInputUnsafe(MotionIoMap.PowerPressHome),
                    PowerPressWork = ReadInputUnsafe(MotionIoMap.PowerPressWork),
                    PowerSlideHome = ReadInputUnsafe(MotionIoMap.PowerSlideHome),
                    PowerSlideWork = ReadInputUnsafe(MotionIoMap.PowerSlideWork),
                    MotorPresent = ReadInputUnsafe(MotionIoMap.MotorPresent),
                    SensorValve = ReadOutputUnsafe(MotionIoMap.SensorValve),
                    PowerPressValve = ReadOutputUnsafe(MotionIoMap.PowerPressValve),
                    PowerSlideValve = ReadOutputUnsafe(MotionIoMap.PowerSlideValve),
                    Timestamp = DateTime.Now
                };
            }
        }

        public void Dispose()
        {
            lock (_syncRoot)
            {
                if (_handle == IntPtr.Zero)
                    return;

                NativeMethods.ZAux_Close(_handle);
                _handle = IntPtr.Zero;
            }
        }

        private bool ReadInputUnsafe(int ioNumber)
        {
            uint value = 0;
            ThrowIfFailed(NativeMethods.ZAux_Direct_GetIn(_handle, ioNumber, ref value), "读取 IN" + ioNumber);
            return value != 0;
        }

        private bool ReadOutputUnsafe(int ioNumber)
        {
            uint value = 0;
            ThrowIfFailed(NativeMethods.ZAux_Direct_GetOp(_handle, ioNumber, ref value), "读取 OUT" + ioNumber);
            return value != 0;
        }

        private void EnsureConnected()
        {
            if (_handle == IntPtr.Zero)
                throw new ObjectDisposedException(nameof(ZMotionController), "运动控制卡连接已经关闭。");
        }

        private static void ThrowIfFailed(int result, string operation)
        {
            if (result != 0)
                throw new ZMotionException(operation, result);
        }

        private static class NativeMethods
        {
            [DllImport("zauxdll.dll", EntryPoint = "ZAux_OpenEth", CharSet = CharSet.Ansi, CallingConvention = CallingConvention.StdCall)]
            public static extern int ZAux_OpenEth(string ipAddress, out IntPtr handle);

            [DllImport("zauxdll.dll", EntryPoint = "ZAux_Close", CallingConvention = CallingConvention.StdCall)]
            public static extern int ZAux_Close(IntPtr handle);

            [DllImport("zauxdll.dll", EntryPoint = "ZAux_Direct_GetIn", CallingConvention = CallingConvention.StdCall)]
            public static extern int ZAux_Direct_GetIn(IntPtr handle, int ioNumber, ref uint value);

            [DllImport("zauxdll.dll", EntryPoint = "ZAux_Direct_SetOp", CallingConvention = CallingConvention.StdCall)]
            public static extern int ZAux_Direct_SetOp(IntPtr handle, int ioNumber, uint value);

            [DllImport("zauxdll.dll", EntryPoint = "ZAux_Direct_GetOp", CallingConvention = CallingConvention.StdCall)]
            public static extern int ZAux_Direct_GetOp(IntPtr handle, int ioNumber, ref uint value);
        }
    }

    internal static class NativeMotionLibrary
    {
        private const uint LoadWithAlteredSearchPath = 0x00000008;
        private static readonly object SyncRoot = new object();
        private static bool _loaded;

        public static void EnsureLoaded()
        {
            lock (SyncRoot)
            {
                if (_loaded)
                    return;

                string baseDirectory = AppDomain.CurrentDomain.BaseDirectory;
                string[] searchDirectories =
                {
                    baseDirectory,
                    AppContext.BaseDirectory,
                    Environment.CurrentDirectory,
                    Path.Combine(baseDirectory, "MotionSdk")
                };

                foreach (string directory in searchDirectories)
                {
                    if (!Directory.Exists(directory))
                        continue;

                    if (!SetDllDirectory(directory))
                        throw CreateWin32Exception("设置运动控制DLL搜索目录失败", directory);

                    string oldPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
                    if (oldPath.IndexOf(directory, StringComparison.OrdinalIgnoreCase) < 0)
                        Environment.SetEnvironmentVariable("PATH", directory + Path.PathSeparator + oldPath);

                    string zmotion = Path.Combine(directory, "zmotion.dll");
                    string zaux = Path.Combine(directory, "zauxdll.dll");
                    if (File.Exists(zmotion))
                        LoadLibraryChecked(zmotion);
                    if (File.Exists(zaux))
                    {
                        LoadLibraryChecked(zaux);
                        _loaded = true;
                        return;
                    }
                }

                throw new FileNotFoundException("未找到运动控制DLL，请确认发布目录中存在 zauxdll.dll 和 zmotion.dll。");
            }
        }

        private static void LoadLibraryChecked(string path)
        {
            IntPtr handle = LoadLibraryEx(path, IntPtr.Zero, LoadWithAlteredSearchPath);
            if (handle == IntPtr.Zero)
                handle = LoadLibrary(path);

            if (handle == IntPtr.Zero)
                throw CreateWin32Exception("加载运动控制DLL失败", path);
        }

        private static Win32Exception CreateWin32Exception(string operation, string path)
        {
            int errorCode = Marshal.GetLastWin32Error();
            string details = operation + "：" + path
                + "；Windows错误码：" + errorCode
                + "；" + new Win32Exception(errorCode).Message
                + "。请确认此目录中同时存在 zauxdll.dll、zmotion.dll、msvcr100.dll、msvcp100.dll，且都是 x64 版本。";
            return new Win32Exception(errorCode, details);
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetDllDirectory(string lpPathName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibrary(string lpFileName);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryEx(string lpFileName, IntPtr hFile, uint dwFlags);
    }

    public sealed class ZMotionException : Exception
    {
        public ZMotionException(string operation, int errorCode)
            : base(operation + "失败，厂家函数返回码：" + errorCode + "。")
        {
            ErrorCode = errorCode;
        }

        public int ErrorCode { get; }
    }
}
