if (args is not ["--station-backend"])
{
    Console.Error.WriteLine("请使用 NL Torque V4.exe 启动工位模式。");
    return 2;
}

await BackendHost.RunAsync(PlatformServicesFactory.Create());
return 0;
