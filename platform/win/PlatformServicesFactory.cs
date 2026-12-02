internal static class PlatformServicesFactory
{
    internal static IPlatformServices Create()
    {
        if (OperatingSystem.IsWindows()) return new WindowsPlatformServices();
        throw new PlatformNotSupportedException("运行系统与构建的平台不一致，请按目标系统重新构建。");
    }
}
