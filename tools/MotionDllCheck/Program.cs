using System.ComponentModel;
using System.Runtime.InteropServices;

const uint LoadWithAlteredSearchPath = 0x00000008;

string directory = args.Length > 0 && !string.IsNullOrWhiteSpace(args[0])
    ? Path.GetFullPath(args[0])
    : AppContext.BaseDirectory;

Console.OutputEncoding = System.Text.Encoding.UTF8;
Console.WriteLine("运动控制DLL加载检测");
Console.WriteLine("检测目录：" + directory);
Console.WriteLine("进程位数：" + (Environment.Is64BitProcess ? "x64" : "x86"));
Console.WriteLine();

SetDllDirectory(directory);
string oldPath = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
if (oldPath.IndexOf(directory, StringComparison.OrdinalIgnoreCase) < 0)
    Environment.SetEnvironmentVariable("PATH", directory + Path.PathSeparator + oldPath);

CheckFile("zmotion.dll");
CheckFile("zauxdll.dll");
CheckFile("msvcr100.dll");
CheckFile("msvcp100.dll");
Console.WriteLine();

bool zmotionOk = TryLoad("zmotion.dll");
bool zauxOk = TryLoad("zauxdll.dll");
Console.WriteLine();
Console.WriteLine(zmotionOk && zauxOk ? "检测结果：DLL加载通过。" : "检测结果：DLL加载失败，请把本窗口内容截图发回。");
Environment.ExitCode = zmotionOk && zauxOk ? 0 : 1;
if (!Console.IsInputRedirected)
{
    Console.WriteLine("按任意键退出...");
    Console.ReadKey(true);
}

void CheckFile(string fileName)
{
    string path = Path.Combine(directory, fileName);
    Console.WriteLine(File.Exists(path)
        ? "存在：" + fileName + " (" + new FileInfo(path).Length + " bytes)"
        : "缺失：" + fileName);
}

bool TryLoad(string fileName)
{
    string path = Path.Combine(directory, fileName);
    Console.WriteLine("加载：" + path);

    IntPtr handle = LoadLibraryEx(path, IntPtr.Zero, LoadWithAlteredSearchPath);
    if (handle == IntPtr.Zero)
        handle = LoadLibrary(path);

    if (handle != IntPtr.Zero)
    {
        Console.WriteLine("成功：" + fileName);
        return true;
    }

    int error = Marshal.GetLastWin32Error();
    Console.WriteLine("失败：" + fileName);
    Console.WriteLine("Windows错误码：" + error);
    Console.WriteLine("Windows错误信息：" + new Win32Exception(error).Message);
    return false;
}

[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
static extern bool SetDllDirectory(string lpPathName);

[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
static extern IntPtr LoadLibrary(string lpFileName);

[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
static extern IntPtr LoadLibraryEx(string lpFileName, IntPtr hFile, uint dwFlags);
