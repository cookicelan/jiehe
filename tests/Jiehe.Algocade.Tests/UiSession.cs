using Avalonia.Headless;

[assembly: AvaloniaTestApplication(typeof(Jiehe.Algocade.Tests.TestApplication))]

namespace Jiehe.Algocade.Tests;

internal static class UiSession
{
    // Official assembly cache: one dispatcher, while each Dispatch retains PerTest application isolation.
    // Avoid repeated StartNew's captured-task initialization race in Avalonia.Headless 12.0.1.
    public static HeadlessUnitTestSession Shared => HeadlessUnitTestSession.GetOrStartForAssembly(typeof(TestApplication).Assembly);
}
