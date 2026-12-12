using Avalonia;
using Avalonia.Headless;

// Integration tests bind TCP ports and share one Avalonia dispatcher: run them one at a time.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
[assembly: AvaloniaTestApplication(typeof(Gekpull.Tests.TestApp))]

namespace Gekpull.Tests;

public static class TestApp
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UseHeadless(new AvaloniaHeadlessPlatformOptions());
}
