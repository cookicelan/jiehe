using System.ComponentModel;
using System.Runtime.InteropServices;
using Jiehe.Algocade.Core.Motion;

namespace Jiehe.Algocade.Infrastructure.Motion;

/// <summary>Original ZAux signatures and 1-based terminal numbers, with serialized native calls.</summary>
public sealed class ZMotionController : IMotionController
{
    private readonly object gate=new();
    private IntPtr handle;
    public string IpAddress { get; }
    private ZMotionController(IntPtr handle,string ip){this.handle=handle;IpAddress=ip;}
    public static ZMotionController Connect(string ip)
    {
        new MotionSettings{IpAddress=ip}.Validate();EnsureNativeLoaded();
        int code=Native.Open(ip,out var handle);Check(code,"连接 "+ip);
        if(handle==IntPtr.Zero)throw new IOException("运动卡返回空连接句柄。");
        return new ZMotionController(handle,ip);
    }
    private void Ready(){if(handle==IntPtr.Zero)throw new ObjectDisposedException(nameof(ZMotionController));}
    private static void Check(int code,string action){if(code!=0)throw new IOException($"运动控制卡{action}失败，厂家返回码{code}。");}
    public bool ReadInput(int number)
    {
        if(number is <1 or >14)throw new ArgumentOutOfRangeException(nameof(number));
        lock(gate){Ready();uint value=0;Check(Native.GetIn(handle,number,ref value),"读取IN"+number);return value!=0;}
    }
    public bool ReadOutput(int number)
    {
        if(number is <1 or >6)throw new ArgumentOutOfRangeException(nameof(number));
        lock(gate){Ready();uint value=0;Check(Native.GetOp(handle,number,ref value),"读取OUT"+number);return value!=0;}
    }
    public void WriteOutput(int number,bool enabled)
    {
        if(number is <1 or >6)throw new ArgumentOutOfRangeException(nameof(number));
        lock(gate){Ready();Check(Native.SetOp(handle,number,enabled?1u:0u),$"设置OUT{number}={(enabled?1:0)}");}
    }
    public MotionIoSnapshot ReadSnapshot()
    {lock(gate){Ready();return new(StationIoMap.A.Read(this),StationIoMap.B.Read(this),DateTimeOffset.Now);}}
    public void Dispose()
    {lock(gate){if(handle==IntPtr.Zero)return;var closing=handle;handle=IntPtr.Zero;Check(Native.Close(closing),"关闭");}}
    private static readonly object nativeGate=new();
    private static IntPtr zaux,zmotion;
    public static void EnsureNativeLoaded()
    {
        lock(nativeGate)
        {
            if(zaux!=IntPtr.Zero)return;
            if(!OperatingSystem.IsWindows()||!Environment.Is64BitProcess)throw new PlatformNotSupportedException("运动卡要求Windows x64进程。");
            string root=Path.Combine(AppContext.BaseDirectory,"MotionSdk");
            foreach(string name in new[]{"zmotion.dll","zauxdll.dll"})if(!File.Exists(Path.Combine(root,name)))throw new FileNotFoundException("缺少运动控制运行库。",Path.Combine(root,name));
            // DLL_LOAD_DIR + DEFAULT_DIRS: dependencies beside the trusted SDK; no process PATH/cwd mutation.
            zmotion=LoadLibraryEx(Path.Combine(root,"zmotion.dll"),IntPtr.Zero,0x1100);
            if(zmotion==IntPtr.Zero)throw new Win32Exception(Marshal.GetLastWin32Error(),"加载x64 zmotion.dll失败，请检查厂家运行库依赖。");
            zaux=LoadLibraryEx(Path.Combine(root,"zauxdll.dll"),IntPtr.Zero,0x1100);
            if(zaux==IntPtr.Zero)throw new Win32Exception(Marshal.GetLastWin32Error(),"加载x64 zauxdll.dll失败，请检查VC++运行库和厂家依赖。");
            NativeLibrary.SetDllImportResolver(typeof(ZMotionController).Assembly,(name,_,_)=>name=="zauxdll.dll"?zaux:IntPtr.Zero);
        }
    }
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)]private static extern IntPtr LoadLibraryEx(string path,IntPtr file,uint flags);
    private static class Native
    {
        [DllImport("zauxdll.dll",EntryPoint="ZAux_OpenEth",CharSet=CharSet.Ansi,CallingConvention=CallingConvention.StdCall)]public static extern int Open(string ip,out IntPtr handle);
        [DllImport("zauxdll.dll",EntryPoint="ZAux_Close",CallingConvention=CallingConvention.StdCall)]public static extern int Close(IntPtr handle);
        [DllImport("zauxdll.dll",EntryPoint="ZAux_Direct_GetIn",CallingConvention=CallingConvention.StdCall)]public static extern int GetIn(IntPtr handle,int number,ref uint value);
        [DllImport("zauxdll.dll",EntryPoint="ZAux_Direct_GetOp",CallingConvention=CallingConvention.StdCall)]public static extern int GetOp(IntPtr handle,int number,ref uint value);
        [DllImport("zauxdll.dll",EntryPoint="ZAux_Direct_SetOp",CallingConvention=CallingConvention.StdCall)]public static extern int SetOp(IntPtr handle,int number,uint value);
    }
}
