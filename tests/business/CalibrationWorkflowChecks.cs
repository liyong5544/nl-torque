using System.Text.Json;
using Nl.Torque.Acquisition;
using Nl.Torque.Models;
using Nl.Torque.Services;
using Nl.Torque.Sensors;

internal static class CalibrationWorkflowChecks
{
    internal static async Task Run()
    {
        var directory = Path.Combine(Path.GetTempPath(), "nl-calibration-check-" + Guid.NewGuid().ToString("N"));
        var clock = new ManualClock();
        using var device = new Card(clock);
        using var capture = new CalibrationCapture(device, _ => device.Online && device.Ready, clock);
        var store = new ToolStore(directory, () => { });
        bool testing = false; int refreshed = 0;
        var workflow = new CalibrationWorkflow(store, capture, () => testing, device, directory, () => refreshed++);
        try
        {
            await Throws<UnauthorizedAccessException>(() => workflow.ConfigureAsync(0, () => throw new UnauthorizedAccessException()));
            Check(!Directory.Exists(directory) && device.Starts == 0, "拒绝未授权标定，不创建配置或操作设备");
            var configuration = new SensorConfigurationWorkflow(directory, _ => workflow.Busy, () => { }, workflow.Invalidate);
            configuration.SaveDraft(new() { Channel = 0, Range = 100, Sensitivity = 2, Filter = 1, Identifier = "CAL-0" }, () => { });
            var confirmed = await workflow.ConfigureAsync(0, () => { });
            Check(device.Starts == 1 && device.Writes == 1 && refreshed > 0, "显式确认启动模拟采集卡、写入配置并独立回读");
            await Throws<ArgumentException>(() => workflow.StartPointAsync(new() { Channel = 0, Standard = 100 }, () => { }));
            var sampleZero = await workflow.StartPointAsync(new() { Channel = 0, Zero = true }, () => { });
            await Finish(sampleZero, 2);
            var loadRequest = new CalibrationCaptureRequest { Channel = 0, ZeroCaptureId = sampleZero, Standard = 50 };
            var trimmed = await workflow.StartPointAsync(loadRequest, () => { });
            var trimmedStatus = await FinishWindow(trimmed, Enumerable.Repeat(10.25, 98).Prepend(-99).Append(80));
            Check(trimmedStatus.GetProperty("state").GetString() == "completed" &&
                trimmedStatus.GetProperty("mean").GetDouble() == 10.25 &&
                trimmedStatus.GetProperty("standardDeviation").GetDouble() == 0 &&
                trimmedStatus.GetProperty("removedCount").GetInt32() == 2, "P1–P99 剔除两端异常值并返回均值与标准差");
            var boundary = await workflow.StartPointAsync(loadRequest, () => { });
            var boundaryStatus = await FinishWindow(boundary, Enumerable.Repeat(2.5, 50).Concat(Enumerable.Repeat(3.5, 50)));
            Check(boundaryStatus.GetProperty("state").GetString() == "completed" &&
                boundaryStatus.GetProperty("standardDeviation").GetDouble() == 0.5 &&
                boundaryStatus.GetProperty("removedCount").GetInt32() == 0, "保留分位边界上的同值样本，标准差等于 0.5 N·m 时通过");
            var unstable = await workflow.StartPointAsync(loadRequest, () => { });
            var unstableStatus = await FinishWindow(unstable, Enumerable.Repeat(2.0, 50).Concat(Enumerable.Repeat(4.0, 50)));
            Check(unstableStatus.GetProperty("state").GetString() == "failed" &&
                unstableStatus.GetProperty("raw").ValueKind == JsonValueKind.Null &&
                unstableStatus.GetProperty("mean").GetDouble() == 3 &&
                unstableStatus.GetProperty("standardDeviation").GetDouble() == 1 &&
                unstableStatus.GetProperty("error").GetString() == "采集失败：数据不稳定，请保持稳定后重新测试。", "标准差超限保留质量信息并拒绝该点");
            await Throws<ArgumentException>(() => workflow.CalculateAsync(new() { Channel = 0, CaptureIds = [sampleZero, unstable], ValidDays = 365 }, () => { }));
            var (fit, ids) = await Fit();
            Check(Math.Abs(fit.Slope - 1.25) < 1e-10 && fit.Zero == 2 && fit.Offset == 0 && fit.Points.Count == 3,
                "本轮采集编号生成含零点的标定，支持kgf·cm标准值换算");
            Check(store.LoadSensors().Single().CalibrationDate is null, "计算预览不提前保存或启用标定");
            await workflow.ApplyZeroAsync(new() { Channel = 0, ZeroCaptureId = ids[0] }, () => { });
            Check(store.LoadSensors().Single().ZeroRawOffset == 2 && store.LoadSensors().Single().CalibrationDate is null,
                "同批零点可独立清零，未伪造有效标定");
            fit = await workflow.CalculateAsync(new() { Channel = 0, CaptureIds = ids, ValidDays = 365 }, () => { });
            Check(Math.Abs(fit.Slope - 1.25) < 1e-10, "应用清零后保留同批采点继续标定");
            var beforePrepareWrites = device.Writes;
            await workflow.PrepareAsync(0, () => { });
            workflow.ClearParameters(0, () => { });
            Check(store.LoadSensors().Single().ZeroRawOffset == 0 && store.LoadSensors().Single().CalibrationDate is null,
                "清除参数恢复未标定状态");
            fit = await workflow.CalculateAsync(new() { Channel = 0, CaptureIds = ids, ValidDays = 365 }, () => { });
            Check(Math.Abs(fit.Slope - 1.25) < 1e-10 && device.Writes == beforePrepareWrites,
                "自动准备和清除参数不写卡，保留同批采点标定");


            await Throws<ArgumentException>(() => workflow.CalculateAsync(new() { Channel = 0, CaptureIds = [ids[0], ids[0]], ValidDays = 365 }, () => { }));
            fit = await workflow.CalculateAsync(new() { Channel = 0, CaptureIds = ids, ValidDays = 365 }, () => { });
            await Throws<ArgumentException>(() => workflow.SaveAsync(new() { Channel = 0, CalculationId = "forged" }, () => { }));
            int authorizationCalls = 0;
            await Throws<UnauthorizedAccessException>(() => workflow.SaveAsync(new() { Channel = 0, CalculationId = fit.CalculationId }, () =>
            { if (++authorizationCalls > 1) throw new UnauthorizedAccessException(); }));
            Check(store.LoadSensors().Single().CalibrationDate is null, "标定提交失败不提前生效，保留计算以便重试");
            await workflow.SaveAsync(new() { Channel = 0, CalculationId = fit.CalculationId }, () => { });
            var sensor = store.LoadSensors().Single();
            Check(!sensor.RequiresHardwareCalibration && sensor.CalibrationDate == BeijingClock.Today &&
                sensor.CalibrationValidUntil == BeijingClock.Today.AddDays(365) && Math.Abs(sensor.Convert(82) - 100) < 1e-10 &&
                store.LoadCalibrationPoints(0).Count == 3, "标定系数、零点、有效期及采样点一起持久化并生效");
            await Throws<ArgumentException>(() => workflow.SaveAsync(new() { Channel = 0, CalculationId = fit.CalculationId }, () => { }));
            var tool = new ToolRecord { Name = "Calibrated", SerialNumber = "CAL-TOOL", Type = "数显扳手", Sensor = "CH0",
                TestMode = "最大值", Target = 100, Threshold = 20, LowerLimit = 90, UpperLimit = 110, FilterWindowSize = 1,
                InspectionEnabled = true, ProductionLine = "A线" };
            tool = store.SaveTool(tool);
            Check(TorqueTestRun.Validate(tool, sensor) == 0, "保存后的标定满足扭矩测试入口校验");
            using (var runtime = new TorqueRuntime(device, store, new CurveStorageSettings(directory), directory))
            {
                runtime.Select(tool.Id, true, null);
                await runtime.StartAsync(tool.Id, true, null);
                Check(runtime.Status is { Running: true, Automatic: true } && runtime.Status.ToolId == tool.Id,
                    "点检工具可按同一个档案启动自动测试");
                runtime.Command("stop");
                runtime.Select(tool.Id, false, "最大值");
                await runtime.StartAsync(tool.Id, false, "最大值");
                device.Emit(6);
                Check(runtime.Status.Running && runtime.Status.Curve.Length > 0 && store.CountHistory() == 0,
                    "完成标定后可开始手动测试，门槛前显示曲线且不写测试记录");
                runtime.Command("stop");
                using var inspectionRuntime = new InspectionRuntime(device, store, directory);
                var operations = new TestOperationsWorkflow(runtime, inspectionRuntime);
                var readEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var releaseRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                device.CalibrationReadEntered = readEntered;
                device.CalibrationReadRelease = releaseRead;
                var racingStart = operations.TorqueAsync("start", tool.Id, "手动", "最大值", 0, () => { }, "N·m");
                await readEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                operations.SetJudgementUnit("kgf·cm");
                releaseRead.SetResult();
                await Throws<InvalidOperationException>(() => racingStart);
                Check(!runtime.Status.Running && operations.ReadJudgementUnit() == "kgf·cm", "启动等待设备时单位改变，安装会话前拒绝旧单位");
                device.CalibrationReadEntered = null;
                device.CalibrationReadRelease = null;
                await operations.TorqueAsync("start", tool.Id, "手动", "最大值", 0, () => { });
                Check(runtime.Status.Running, "旧版未指定单位的启动沿用最新权威单位");
                runtime.Command("stop");
            }
            await workflow.ConfigureAsync(0, () => { });
            (fit, ids) = await Fit();
            var changed = store.LoadSensors().Single(); changed.SerialNumber = "CHANGED"; store.SaveSensor(changed);
            await Throws<InvalidOperationException>(() => workflow.SaveAsync(new() { Channel = 0, CalculationId = fit.CalculationId }, () => { }));
            Check(store.LoadSensors().Single().SerialNumber == "CHANGED", "采集后档案改变时拒绝旧计算，不覆盖新档案");
            await workflow.ConfigureAsync(0, () => { });
            (fit, ids) = await Fit();
            var nextZero = await workflow.StartPointAsync(new() { Channel = 0, Zero = true }, () => { });
            Check(workflow.Busy, "标定采集中保持设备业务互斥");
            ThrowsSync<InvalidOperationException>(() => new TestOperationsWorkflow(null!, null!, () => workflow.Busy).EnsureTorqueAllowed());
            await Finish(nextZero, 3);
            await Throws<ArgumentException>(() => workflow.SaveAsync(new() { Channel = 0, CalculationId = fit.CalculationId }, () => { }));
            Check(true, "重新采零点后旧拟合结果失效");
            device.Configuration = new(1, 50); device.Uncertain = true;
            await Throws<InvalidOperationException>(() => workflow.ConfigureAsync(0, () => { }));
            Check(store.LoadSensors().Single().RequiresHardwareCalibration && store.LoadSensors().Single().CalibrationDate is null,
                "硬件写入不确定时持久标记未确认，旧标定不继续生效");
            device.Uncertain = false;
            await workflow.ConfigureAsync(0, () => { });
            Check(device.Ready, "不确定写入屏蔽通道后可通过参数重放恢复确认");
            device.Configuration = new(1, 50); device.IgnoreWrite = true;
            await Throws<InvalidOperationException>(() => workflow.ConfigureAsync(0, () => { }));
            await Throws<InvalidOperationException>(() => workflow.StartPointAsync(new() { Channel = 0, Zero = true }, () => { }));
            Check(store.LoadSensors().Single().RequiresHardwareCalibration, "写入返回成功但独立回读不一致时拒绝确认和标定采样");
            device.IgnoreWrite = false; await workflow.ConfigureAsync(0, () => { });
            testing = true;
            var writes = device.Writes;
            await Throws<InvalidOperationException>(() => workflow.ConfigureAsync(0, () => { }));
            Check(device.Writes == writes, "测试进行时拒绝参数配置且不触发硬件写入");
            testing = false;
            var badZero = await workflow.StartPointAsync(new() { Channel = 0, Zero = true }, () => { });
            await Finish(badZero, 2, corrupt: true);
            ThrowsSync<ArgumentException>(() => capture.Completed(badZero));
            Check(true, "采样中出现非有限读数时整点作废");
            device.MatrixMode = true;
            device.DroppedKnown = false;
            device.Configuration = new(1, 120); // Deliberately differs from software torque range/sensitivity.
            writes = device.Writes;
            var profileBefore = JsonSerializer.Serialize(store.LoadSensors().Single());
            var matrixConfirmation = JsonSerializer.Serialize(await workflow.ConfigureAsync(0, () => { }));
            Check(device.Writes == writes && profileBefore == JsonSerializer.Serialize(store.LoadSensors().Single()) &&
                matrixConfirmation.Contains("matrix"), "矩阵输入只读确认，不写卡、不覆盖软件档案");
            (fit, ids) = await Fit();
            Check(Math.Abs(fit.Slope - 1.25) < 1e-10 && fit.Zero == 2 && fit.Offset == 0,
                "矩阵输出沿用同一零点采样和拟合算法");
            await workflow.SaveAsync(new() { Channel = 0, CalculationId = fit.CalculationId }, () => { });
            Check(device.Writes == writes && Math.Abs(store.LoadSensors().Single().Convert(82) - 100) < 1e-10,
                "矩阵模式按原算法保存软件系数，未改厂家矩阵");
            Check((await device.ReadCalibrationInputAsync(0)).MatchesCalibration(store.LoadSensors().Single()),
                "保存的矩阵输入指纹可供测量入口复核，仍使用原有软件换算");
            await workflow.ConfigureAsync(0, () => { });
            (fit, ids) = await Fit();
            device.Matrix[0] += 1;
            await Throws<InvalidOperationException>(() => workflow.CalculateAsync(new() { Channel = 0, CaptureIds = ids, ValidDays = 365 }, () => { }));
            Check(device.Writes == writes, "矩阵系数改变后拒绝旧标定会话，不写入硬件");
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, true); }

        async Task<(CalibrationFit Fit, long[] Ids)> Fit()
        {
            var zero = await workflow.StartPointAsync(new() { Channel = 0, Zero = true }, () => { }); await Finish(zero, 2);
            var full = await workflow.StartPointAsync(new() { Channel = 0, ZeroCaptureId = zero, Standard = 100 }, () => { }); await Finish(full, 82);
            var half = await workflow.StartPointAsync(new() { Channel = 0, ZeroCaptureId = zero, Standard = 50 / TorqueUnits.NewtonMetresPerKgfCentimetre, Unit = "kgf·cm" }, () => { }); await Finish(half, 42);
            long[] ids = [zero, full, half];
            return (await workflow.CalculateAsync(new() { Channel = 0, CaptureIds = ids, ValidDays = 365 }, () => { }), ids);
        }
        async Task Finish(long id, double value, bool corrupt = false)
        {
            for (var i = 0; i < 150; i++)
            {
                device.Emit(corrupt && i == 2 ? double.NaN : value);
                clock.Advance(TimeSpan.FromMilliseconds(100));
                await Task.Delay(1);
                using var state = JsonDocument.Parse(JsonSerializer.Serialize(capture.Status(id)));
                if (state.RootElement.GetProperty("state").GetString() != "running") return;
            }
            throw new Exception("模拟采样未完成");
        }
        async Task<JsonElement> FinishWindow(long id, IEnumerable<double> values)
        {
            foreach (var value in values) device.Emit(value);
            clock.Advance(TimeSpan.FromSeconds(1));
            for (var i = 0; i < 100; i++)
            {
                using var status = JsonDocument.Parse(JsonSerializer.Serialize(capture.Status(id)));
                if (status.RootElement.GetProperty("state").GetString() != "running") return status.RootElement.Clone();
                await Task.Delay(1);
            }
            throw new Exception("模拟加载点采样未完成");
        }
    }
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); Console.WriteLine("PASS " + message); }
    private static async Task Throws<T>(Func<Task> action) where T : Exception
    { try { await action(); } catch (T) { return; } throw new Exception("Expected " + typeof(T).Name); }
    private static void ThrowsSync<T>(Action action) where T : Exception
    { try { action(); } catch (T) { return; } throw new Exception("Expected " + typeof(T).Name); }
    private sealed class Card(ManualClock clock) : IAcquisitionAdapter, ISensorHardware
    {
        public bool Online, Ready = true, Uncertain, IgnoreWrite;
        public int Starts, Writes;
        public TaskCompletionSource? CalibrationReadEntered, CalibrationReadRelease;
        public SensorConfiguration Configuration = new(1, 50);
        public bool MatrixMode;
        public bool DroppedKnown = true;
        public double[] Matrix = [1, 0, 0, 0, 0, 0];
        private long samples = 1; private ulong timestamp = 1; private double raw;
        public string Source => "simulated";
        public bool Available => true;
        public ISensorHardware Hardware => this;
        public event Action<SensorSample>? SampleCaptured;
        public event Action<AcquisitionSample>? SampleReceived;
        public void Emit(double value)
        {
            raw = value; samples++; timestamp = (ulong)clock.GetTimestamp() * 100 + (ulong)samples;
            var status = ReadStatus(); double[] values = [raw, 0, 0, 0, 0, 0];
            SampleCaptured?.Invoke(new(1, status.ReadyMask, timestamp, DroppedKnown ? 0u : (ulong)samples, values, DroppedSamplesKnown: DroppedKnown));
            SampleReceived?.Invoke(new(status, values));
        }
        public AcquisitionStatus ReadStatus() => new() { State = Online ? 1 : 0, ReadyMask = Ready ? 1u : 0, TimestampNs = timestamp,
            SampleCount = (ulong)samples, CycleUs = 1000, Tx = raw, Fx = raw };
        public Task<int> StartAcquisitionAsync() { Starts++; Online = true; return Task.FromResult(0); }
        public Task StopAcquisitionAsync() { Online = false; return Task.CompletedTask; }
        public Task<int> StartAsync(string path) => StartAcquisitionAsync();
        public Task StopAsync() => StopAcquisitionAsync();
        public async Task<CalibrationInputConfiguration> ReadCalibrationInputAsync(int channel)
        {
            CalibrationReadEntered?.TrySetResult();
            if (CalibrationReadRelease is { } release) await release.Task;
            return new CalibrationInputConfiguration(Configuration, MatrixMode ? 1 : 0, Matrix.ToArray());
        }
        public Task<SensorConfiguration> ReadConfigurationAsync(int channel) => Task.FromResult(Configuration);
        public Task<ConfigurationResult> WriteConfigurationAsync(int channel, SensorConfiguration value)
        { Writes++; var before = Configuration; if (!IgnoreWrite) Configuration = value; Ready = !Uncertain; return Task.FromResult(new ConfigurationResult(!Uncertain, Uncertain, true, before, value, Uncertain ? "模拟写入未确认" : null)); }
        public void Dispose() { }
    }
    private sealed class ManualClock : TimeProvider
    {
        private long ticks;
        private readonly List<DelayTimer> timers = new();
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref ticks);
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(GetTimestamp());
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        { var timer = new DelayTimer(this, callback, state); lock (timers) timers.Add(timer); timer.Change(dueTime, period); return timer; }
        public void Advance(TimeSpan delta)
        {
            Interlocked.Add(ref ticks, delta.Ticks);
            DelayTimer[] ready; lock (timers) ready = timers.Where(t => t.Due <= GetTimestamp()).ToArray();
            foreach (var timer in ready) timer.Fire();
        }
        private sealed class DelayTimer(ManualClock clock, TimerCallback callback, object? state) : ITimer
        {
            internal long Due = long.MaxValue;
            public bool Change(TimeSpan dueTime, TimeSpan period) { Due = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : clock.GetTimestamp() + dueTime.Ticks; return true; }
            public void Fire() { Due = long.MaxValue; callback(state); }
            public void Dispose() { lock (clock.timers) clock.timers.Remove(this); }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
