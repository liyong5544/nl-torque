public sealed class StorageSettingsWorkflow(CurveStorageSettings settings, Func<bool> busy, Action requestArchive)
{
    public void Save(CurveDirectoryRequest input, Action authorize)
    {
        authorize();
        if (busy()) throw new InvalidOperationException("请先停止测试并完成结果保存，再修改文件夹。");
        settings.Save(input.Directory, input.RetentionDays, input.ProductDirectory, input.InspectionDirectory);
        requestArchive();
    }
}
