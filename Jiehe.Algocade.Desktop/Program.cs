using Avalonia;

namespace Jiehe.Algocade.Desktop;

public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if(args.Length==1&&args[0]=="--motion-guard")
        {
            Console.InputEncoding=System.Text.Encoding.UTF8;Console.OutputEncoding=new System.Text.UTF8Encoding(false);
            Environment.ExitCode=Jiehe.Algocade.Infrastructure.Motion.MotionGuardHost.RunAsync(Console.In,Console.Out).GetAwaiter().GetResult();
            return;
        }
        if(string.Equals(Path.GetFileName(Environment.ProcessPath),"Jiehe.MotionGuard.exe",StringComparison.OrdinalIgnoreCase))return;
        if (args.Length == 2 && args[0] == "--verify-svm-runtime")
        {
            Environment.ExitCode = SvmRuntimeVerification.RunAsync(args[1]).GetAwaiter().GetResult();
            return;
        }
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect().LogToTrace();
}
