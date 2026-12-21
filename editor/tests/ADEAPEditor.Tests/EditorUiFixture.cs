using Avalonia;
using Avalonia.Headless;
using AdeapEditor.Desktop;
using Xunit;

namespace AdeapEditor.Tests;

public static class EditorTestApplication
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false, ShouldRenderOnUIThread = true });
}

public sealed class EditorUiFixture : IDisposable
{
    public HeadlessUnitTestSession Session { get; } =
        HeadlessUnitTestSession.StartNew(typeof(EditorTestApplication), AvaloniaTestIsolationLevel.PerAssembly);

    public void Dispose() => Session.Dispose();
}

[CollectionDefinition("Editor UI", DisableParallelization = true)]
public sealed class EditorUiCollection : ICollectionFixture<EditorUiFixture> { }
