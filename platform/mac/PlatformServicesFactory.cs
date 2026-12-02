internal static class PlatformServicesFactory
{
    internal const string DefaultBrowser = "open";

    internal static IPlatformServices Create()
    {
        if (OperatingSystem.IsMacOS()) return new UnavailablePlatformServices();
        throw new PlatformNotSupportedException("运行系统与构建的平台不一致，请按目标系统重新构建。");
    }
}
