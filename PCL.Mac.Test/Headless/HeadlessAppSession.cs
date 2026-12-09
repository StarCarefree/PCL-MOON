using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Headless;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PCL.Mac.Test.Headless;

[TestClass]
public static class HeadlessSessionFixture
{
    public static HeadlessUnitTestSession Session { get; private set; } = null!;

    [AssemblyInitialize]
    public static void Initialize(TestContext _)
    {
        Session = HeadlessUnitTestSession.StartNew(typeof(HeadlessTestAppEntryPoint));
    }

    [AssemblyCleanup]
    public static void Cleanup()
    {
        Session?.Dispose();
    }

    public static Task RunOnUiAsync(Action action) => Session.Dispatch(action, default);
}

public sealed class HeadlessTestAppEntryPoint
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions
            {
                UseHeadlessDrawing = true
            });
}
