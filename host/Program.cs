var openUi = args.Contains("--open-ui", StringComparer.Ordinal);
var uiOnly = args.Contains("--ui-only", StringComparer.Ordinal);
IPlatformServices platform = uiOnly ? new UiOnlyPlatformServices() : PlatformServicesFactory.Create();
await BackendHost.RunAsync(platform, openUi ? BrowserLauncher.Open : null);
