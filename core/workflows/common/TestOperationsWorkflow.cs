public sealed class TestOperationsWorkflow(TorqueRuntime torque, InspectionRuntime inspection, Func<bool>? calibrationBusy = null)
{
    private readonly object judgementGate = new();
    private bool useKgfCentimetres;

    private static bool ParseUnit(string unit) => unit switch
    {
        "N·m" => false,
        "kgf·cm" => true,
        _ => throw new ArgumentException("扭矩单位无效。")
    };
    private static string UnitName(bool value) => value ? "kgf·cm" : "N·m";
    private void ApplyUnit(bool value)
    {
        torque.SetJudgementUnit(value);
        inspection.SetJudgementUnit(value);
        useKgfCentimetres = value;
    }
    public string ReadJudgementUnit()
    {
        lock (judgementGate) return UnitName(useKgfCentimetres);
    }
    public string SetJudgementUnit(string? unit)
    {
        if (unit is null) throw new ArgumentException("请选择扭矩单位。");
        var value = ParseUnit(unit);
        lock (judgementGate) { ApplyUnit(value); return UnitName(useKgfCentimetres); }
    }
    private void InstallSession(Action<bool> install, bool? requested)
    {
        lock (judgementGate)
        {
            if (requested.HasValue && requested.Value != useKgfCentimetres)
                throw new InvalidOperationException("后台单位已变化，请同步后重试启动。");
            install(useKgfCentimetres);
        }
    }
    public void EnsureTorqueAllowed()
    {
        if (calibrationBusy?.Invoke() == true) throw new InvalidOperationException("传感器标定正在进行，请等待完成。");
        if (inspection.Status.Running || inspection.Status.Phase is "saving" or "save-failed") throw new InvalidOperationException("点检正在进行，请先停止或处理点检保存。");
    }
    public async Task TorqueAsync(string command, long id, string mode, string? measurementMode, long recordId, Action authorize, string? unit = null)
    {
        if (command == "start")
        {
            var requested = unit is null ? (bool?)null : ParseUnit(unit);
            EnsureTorqueAllowed();
            if (id <= 0 || mode is not ("自动" or "手动")) throw new ArgumentException("请选择有效的测试工具。");
            lock (judgementGate) { if (requested.HasValue && requested.Value != useKgfCentimetres) throw new InvalidOperationException("后台单位已变化，请同步后重试启动。"); }
            await torque.StartAsync(id, mode == "自动", measurementMode, install => InstallSession(install, requested));
            return;
        }
        EnsureTorqueAllowed();
        if (id <= 0 || mode is not ("自动" or "手动")) throw new ArgumentException("请选择有效的测试工具。");
        if (command == "delete-current") { authorize(); torque.DeleteCurrent(recordId); }
        else if (command == "select") torque.Select(id, mode == "自动", measurementMode);
        else throw new ArgumentException("操作无效。");
    }
    public async Task StartInspectionAsync(long id, string? unit = null)
    {
        var requested = unit is null ? (bool?)null : ParseUnit(unit);
        if (calibrationBusy?.Invoke() == true) throw new InvalidOperationException("传感器标定正在进行，请等待完成。");
        if (torque.Busy) throw new InvalidOperationException("普通测试正在进行，请先停止。");
        lock (judgementGate) { if (requested.HasValue && requested.Value != useKgfCentimetres) throw new InvalidOperationException("后台单位已变化，请同步后重试启动。"); }
        await inspection.StartAsync(id, install => InstallSession(install, requested));
    }
}
