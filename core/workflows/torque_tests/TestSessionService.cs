using System.Diagnostics;
using System.Text.Json;
using Nl.Torque.Models;
using Nl.Torque.SignalProcessing;

namespace Nl.Torque.Services;

public enum TestSessionState { Ready, Running, Paused, Saving, SaveFailed }

public sealed class TestSessionService : IDisposable, IAsyncDisposable
{
    private const int DefaultQuietPeriodMilliseconds = 200;
    private readonly object _sync = new();
    private readonly Action<TestRecord, IReadOnlyList<double>, IReadOnlyList<double?>> _persist;
    private readonly Func<IEnumerable<TorqueSensorProfile>> _loadSensors;
    private readonly Func<bool> _isAcquisitionRunning;
    private readonly Func<TestSampleSnapshot> _lastSnapshot;
    private readonly Func<SampleSpool> _createSpool;
    private readonly MovingAverageFilter _filter = new();
    private readonly Queue<(ulong TimestampNs, ulong DroppedSamples, double Value, double? AngleDegrees)>
        _preTriggerSamples = new();
    private readonly List<double?> _angleSamples = [];
    private SampleSpool? _samples;
    private PendingSave? _failedSave;
    private Task _saveTask = Task.CompletedTask;
    private long _saveVersion;
    private ToolRecord? _tool;
    private TorqueSensorProfile? _sensor;
    private TestSessionState _state;
    private string _testMode = "第一峰值";
    private string? _testOrigin;
    private double? _currentValue;
    private double _resultValue;
    private int _sampleCount;
    private int _measurementDirection;
    private bool _rejectedDirection;
    private double _measuredSampleRateHz;
    private long _droppedSampleCount;
    private string? _lastSaveError;
    private bool _disposed;
    private bool _judgementUsesKgfCentimetres;
    private bool _triggered;
    private MaximumTorqueAlgorithm? _maximumPeak;
    private double _peakSensitivity = .05;
    private int _resultSampleIndex = -1;
    private int _quietPeriodMilliseconds = DefaultQuietPeriodMilliseconds;
    private int _calculationStartIndex, _calculationSampleCount;
    private bool _resultLocked;
    private long _lastUiUpdateMs, _samplePeriodMicroseconds;
    private DateTimeOffset _startedAt;
    private ulong _firstSampleTimestampNs, _lastSampleTimestampNs, _belowThresholdStartedTimestampNs;
    private ulong _droppedSamplesAtStart, _convertedTimestampNs;
    private double _convertedValue;
    private bool _hasConvertedTimestamp;
    // Acquisition-thread preview, including both threshold crossings.
    internal event Action<double, bool>? PlotSampleCaptured;
    internal event Action<double?, bool>? PlotAngleSampleCaptured;

    private sealed record PendingSave(TestRecord Record, SampleSpool Samples, int EffectiveCount,
        int CalculationStart, int CalculationCount, int WindowMilliseconds,
        double LowerLimit, double UpperLimit, double PeakSensitivity, string? AcquisitionError,
        double?[] AngleSamples);

    public ToolRecord? Tool { get { lock (_sync) return _tool?.Copy(); } }
    public string TestMode { get { lock (_sync) return _testMode; } }
    public TestSessionState State { get { lock (_sync) return _state; } }
    public double CurrentValue => LiveValue ?? 0;
    public double? LiveValue { get { lock (_sync) return _currentValue; } }
    public double ResultValue { get { lock (_sync) return _resultValue; } }
    public (int SampleIndex, double Value)? ResultPoint
    {
        get
        {
            lock (_sync) return _resultSampleIndex >= 0
                ? (_resultSampleIndex, _resultValue) : null;
        }
    }
    public int SampleCount { get { lock (_sync) return _sampleCount; } }
    public IReadOnlyList<double?> AngleSamples { get { lock (_sync) return _angleSamples.ToArray(); } }
    /// <summary>0 until trigger; then the first threshold-crossing sample's post-inversion sign for this measurement.</summary>
    public int MeasurementDirection { get { lock (_sync) return _measurementDirection; } }
    public double MeasuredSampleRateHz { get { lock (_sync) return _measuredSampleRateHz; } }
    public long DroppedSampleCount { get { lock (_sync) return _droppedSampleCount; } }
    public string? LastSaveError { get { lock (_sync) return _lastSaveError; } }
    public string? FailedWaveformDirectory { get { lock (_sync) return _failedSave?.Samples.DirectoryPath; } }
    public event EventHandler? Changed;
    public event EventHandler<TestRecord>? Completed;
    public event EventHandler<string>? SaveFailed;

    public TestSessionService(Action<TestRecord, IReadOnlyList<double>> persist,
        Func<IEnumerable<TorqueSensorProfile>> loadSensors, Func<bool> isAcquisitionRunning,
        Func<TestSampleSnapshot> lastSnapshot, string spoolDirectory)
        : this((record, samples, _) => persist(record, samples), loadSensors, isAcquisitionRunning,
            lastSnapshot, () => new SampleSpool(spoolDirectory))
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(spoolDirectory);
    }

    internal TestSessionService(Action<TestRecord, IReadOnlyList<double>> persist,
        Func<IEnumerable<TorqueSensorProfile>> loadSensors, Func<bool> isAcquisitionRunning,
        Func<TestSampleSnapshot> lastSnapshot, Func<SampleSpool> createSpool)
        : this((record, samples, _) => persist(record, samples), loadSensors, isAcquisitionRunning,
            lastSnapshot, createSpool)
    { }

    internal TestSessionService(Action<TestRecord, IReadOnlyList<double>, IReadOnlyList<double?>> persist,
        Func<IEnumerable<TorqueSensorProfile>> loadSensors, Func<bool> isAcquisitionRunning,
        Func<TestSampleSnapshot> lastSnapshot, Func<SampleSpool> createSpool)
    {
        _persist = persist;
        _loadSensors = loadSensors;
        _isAcquisitionRunning = isAcquisitionRunning;
        _lastSnapshot = lastSnapshot;
        _createSpool = createSpool;
    }

    /// <summary>Updates the display unit used by the next not-yet-completed judgement.</summary>
    public void SetJudgementUnit(bool useKgfCentimetres)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _judgementUsesKgfCentimetres = useKgfCentimetres;
        }
    }

    public void SelectTool(ToolRecord? tool)
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_state != TestSessionState.Ready)
                throw new InvalidOperationException("请先结束当前测量或处理未保存的数据。");
            _tool = tool?.Copy();
            ReloadSensorLocked();
            _testMode = NormalizeMode(tool?.TestMode);
            ResetLocked();
        }
        NotifyChanged();
    }

    public double ConvertSample(TestSampleSnapshot snapshot)
    {
        lock (_sync) return _disposed ? 0 : ConvertSampleLocked(snapshot);
    }

    private double ConvertSampleLocked(TestSampleSnapshot snapshot)
    {
        if (_tool is null) return 0;
        // A UI snapshot may be older than the last acquisition callback. Do not
        // apply it twice or roll the moving-average window backward.
        if (_hasConvertedTimestamp && snapshot.TimestampNs <= _convertedTimestampNs) return _convertedValue;
        var channel = ToolChannel(_tool);
        if (channel < 0) return 0;
        var raw = snapshot.Channel(channel);
        var value = _sensor?.Channel == channel ? _sensor.Convert(raw) : raw;
        _rejectedDirection = _tool.InvertTorque ? value > 0 : value < 0;
        if (_rejectedDirection) _filter.Reset();
        else value = _filter.Apply(value, _tool.FilterWindowSize);
        _convertedTimestampNs = snapshot.TimestampNs;
        _hasConvertedTimestamp = true;
        _convertedValue = _rejectedDirection ? 0 : value;
        return _convertedValue;
    }

    public bool IsAtOrAboveThreshold(double value)
    {
        lock (_sync) return _tool is not null && !_rejectedDirection &&
            (_tool.InvertTorque ? -value : value) > Math.Abs(_tool.Threshold);
    }

    public bool TrySetTestMode(string? mode)
    {
        lock (_sync)
        {
            if (_disposed || _state != TestSessionState.Ready) return false;
            _testMode = NormalizeMode(mode);
            ResetLocked();
        }
        NotifyChanged();
        return true;
    }

    public bool TryStart(out string error, int? quietPeriodMilliseconds = null,
        bool automatic = false, double? peakSensitivity = null)
    {
        lock (_sync)
        {
            if (_disposed) { error = "测试会话已关闭。"; return false; }
            var sensitivity = peakSensitivity ?? _tool?.PeakSensitivity ?? .05;
            if (!FirstPeakTorqueAlgorithm.IsValidSensitivity(sensitivity)) { error = "峰值灵敏度仅支持 2.5%、5%、10%。"; return false; }
            if (_tool is not null && (!double.IsFinite(_tool.Target) || _tool.Target <= 0)) { error = "目标扭矩必须为有效正数。"; return false; }
            if (_state != TestSessionState.Ready) { error = "请先结束当前测量或处理未保存的数据。"; return false; }
            if (_tool is null) { error = "请先选择需要测试的工具。"; return false; }
            if (!double.IsFinite(_tool.Threshold) || _tool.Threshold <= 0)
            { error = "当前工具的门槛值必须大于 0。"; return false; }
            if (!_isAcquisitionRunning()) { error = "检查硬件连接"; return false; }
            var channel = ToolChannel(_tool);
            if (channel < 0) { error = "当前工具没有关联有效的 EtherCAT 通道。"; return false; }
            var snapshot = _lastSnapshot();
            if ((snapshot.Ft6AReadyMask & (1u << channel)) == 0)
            { error = $"关联的 CH{channel} 尚未 Ready。"; return false; }
            var windowMilliseconds = Math.Max(1, quietPeriodMilliseconds ?? _tool.MeasurementDurationMs);
            try
            {
                ReloadSensorLocked();
                if (_sensor is null)
                { error = $"未找到 CH{channel} 的传感器配置，已禁止测量。"; return false; }
                if (_sensor?.RequiresHardwareCalibration == true)
                { error = "EtherCAT参数已更改或尚未确认，请重新保存配置并完成标定后再测量。"; return false; }
                ResetLocked();
                _testOrigin = automatic ? TestRecord.AutomaticOrigin : TestRecord.ManualOrigin;
                _quietPeriodMilliseconds = windowMilliseconds;
                _peakSensitivity = sensitivity;
                _samples = _createSpool();
                // A process interruption during acquisition still leaves the raw
                // segment format and the selected tool/sensor recoverable.
                File.WriteAllText(Path.Combine(_samples.DirectoryPath, "session.json"), JsonSerializer.Serialize(new
                {
                    Version = 1, SampleEncoding = "f64-le", _samples.SamplesPerSegment,
                    ArmedAt = BeijingClock.Now, Tool = _tool, Sensor = _sensor, TestMode = _testMode,
                    TestOrigin = _testOrigin,
                    PeakSensitivity = _peakSensitivity,
                    PreTriggerMilliseconds = _quietPeriodMilliseconds,
                    PostTriggerMilliseconds = _quietPeriodMilliseconds
                }, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                if (_samples is { } samples) SafeDispose(samples);
                _samples = null;
                error = "无法创建波形暂存文件：" + exception.Message;
                return false;
            }
            _samplePeriodMicroseconds = snapshot.MainCycleUs;
            _state = TestSessionState.Running;
            error = "";
        }
        NotifyChanged();
        return true;
    }

    public void Pause() => ChangeRunningState(TestSessionState.Running, TestSessionState.Paused);
    public void Resume() => ChangeRunningState(TestSessionState.Paused, TestSessionState.Running);

    private void ChangeRunningState(TestSessionState expected, TestSessionState next)
    {
        lock (_sync)
        {
            if (_disposed || _state != expected) return;
            _state = next;
        }
        NotifyChanged();
    }

    public void Cancel()
    {
        lock (_sync)
        {
            if (_disposed || _state == TestSessionState.Saving) return;
            var acknowledgedSaveFailure = _state == TestSessionState.SaveFailed;
            if (_failedSave is { } failed) { failed.Samples.KeepFiles(); SafeDispose(failed.Samples); _failedSave = null; }
            ResetLocked();
            // The operator explicitly acknowledged this failure. Keep its files,
            // but do not repeat the same error while later draining for shutdown.
            if (acknowledgedSaveFailure) _saveTask = Task.CompletedTask;
        }
        NotifyChanged();
    }

    public bool TryRetrySave(out string error)
    {
        lock (_sync)
        {
            if (_disposed || _state != TestSessionState.SaveFailed || _failedSave is not { } pending)
            { error = "没有可重试的波形保存任务。"; return false; }
            _failedSave = null;
            QueueSaveLocked(pending);
            error = "";
        }
        NotifyChanged();
        return true;
    }


    public void AcquisitionSnapshotChanged(TestSampleSnapshot snapshot)
    {
        if (snapshot.State == 1) return;
        lock (_sync)
        {
            if (_disposed || _state is not (TestSessionState.Running or TestSessionState.Paused)) return;
            var error = $"EtherCAT 连接中断（驱动 {snapshot.DriverError} / EtherCAT {snapshot.VendorError}），" +
                        "本次测量已停止；连接恢复后请重新开始测量。";
            if (_triggered && _samples?.Count > 0) CompleteLocked(error);
            else
            {
                ResetLocked();
                _lastSaveError = error;
            }
        }
        NotifyChanged();
    }

    public void OnSample(TestSampleSnapshot snapshot)
    {
        bool changed;
        lock (_sync)
        {
            if (_disposed || _state != TestSessionState.Running || _tool is null) return;
            changed = OnSampleLocked(snapshot);
        }
        if (changed) NotifyChanged();
    }

    private bool OnSampleLocked(TestSampleSnapshot snapshot)
    {
        if (_triggered && snapshot.TimestampNs <= _lastSampleTimestampNs) return false;
        if (_samplePeriodMicroseconds == 0 && snapshot.MainCycleUs > 0) _samplePeriodMicroseconds = snapshot.MainCycleUs;
        var value = ConvertSampleLocked(snapshot);
        if (!double.IsFinite(value)) return CompleteLocked("采集到非有限数值，测量已停止。");
        _currentValue = value;
        var magnitude = Math.Abs(value);
        var threshold = Math.Abs(_tool!.Threshold);
        if (!_triggered && magnitude > threshold)
        {
            _triggered = true;
            // Presentation direction follows the converted measurement, not
            // the inversion switch. Keep it stable through zero/noise and save.
            _measurementDirection = value < 0 ? -1 : 1;
            _startedAt = BeijingClock.Now;
            if (_preTriggerSamples.TryPeek(out var first))
            {
                _firstSampleTimestampNs = first.TimestampNs;
                _droppedSamplesAtStart = first.DroppedSamples;
            }
            else
            {
                _firstSampleTimestampNs = snapshot.TimestampNs;
                _droppedSamplesAtStart = snapshot.Ft6ADroppedSamples;
            }
            try
            {
                var firstPlotSample = true;
                _calculationStartIndex = _preTriggerSamples.Count;
                foreach (var sample in _preTriggerSamples)
                {
                    _samples!.Append(sample.Value);
                    _angleSamples.Add(sample.AngleDegrees);
                    PlotSampleCaptured?.Invoke(sample.Value, firstPlotSample);
                    PlotAngleSampleCaptured?.Invoke(sample.AngleDegrees, firstPlotSample);
                    firstPlotSample = false;
                }
                _preTriggerSamples.Clear();
                PlotSampleCaptured?.Invoke(value, firstPlotSample);
                PlotAngleSampleCaptured?.Invoke(snapshot.AngleDegrees, firstPlotSample);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            { return CompleteLocked("波形暂存失败，测量已停止：" + exception.Message); }
        }
        else if (_triggered)
        {
            PlotSampleCaptured?.Invoke(value, false);
            PlotAngleSampleCaptured?.Invoke(snapshot.AngleDegrees, false);
        }
        else
        {
            _preTriggerSamples.Enqueue((snapshot.TimestampNs, snapshot.Ft6ADroppedSamples, value, snapshot.AngleDegrees));
            var capacity = CaptureWindowSampleCount(_samplePeriodMicroseconds, _quietPeriodMilliseconds);
            while (_preTriggerSamples.Count > capacity) _preTriggerSamples.Dequeue();
        }
        if (_triggered)
        {
            try { _samples!.Append(value); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            { return CompleteLocked("波形暂存失败，测量已停止：" + exception.Message); }
            _sampleCount = _samples.Count;
            _angleSamples.Add(snapshot.AngleDegrees);
            var sampleIndex = _sampleCount - 1;
            _lastSampleTimestampNs = snapshot.TimestampNs;
            _droppedSampleCount = snapshot.Ft6ADroppedSamples >= _droppedSamplesAtStart
                ? (long)Math.Min(snapshot.Ft6ADroppedSamples - _droppedSamplesAtStart, (ulong)long.MaxValue) : 0;
            UpdateSampleRateLocked();
            if (!_resultLocked && magnitude < threshold)
            {
                _resultLocked = true;
                _calculationSampleCount = Math.Max(1, _sampleCount - _calculationStartIndex - 1);
            }
            if (_testMode == "最大值")
            {
                _maximumPeak ??= new MaximumTorqueAlgorithm(_tool.Target);
                _maximumPeak.Append(value, sampleIndex);
                var preview = _maximumPeak.Current;
                _resultValue = preview.Value;
                _resultSampleIndex = checked((int)preview.SampleIndex);
            }
            if (magnitude < threshold)
                _belowThresholdStartedTimestampNs = _belowThresholdStartedTimestampNs == 0
                    ? snapshot.TimestampNs : _belowThresholdStartedTimestampNs;
            else
                _belowThresholdStartedTimestampNs = 0;
        }
        var belowThresholdNanoseconds = _belowThresholdStartedTimestampNs == 0 ? 0 :
            snapshot.TimestampNs - _belowThresholdStartedTimestampNs +
            (ulong)Math.Max(0, _samplePeriodMicroseconds) * 1_000;
        if (_triggered && belowThresholdNanoseconds >= (ulong)_quietPeriodMilliseconds * 1_000_000)
            return CompleteLocked();
        var now = Environment.TickCount64;
        if (now - _lastUiUpdateMs < 33) return false;
        _lastUiUpdateMs = now;
        return true;
    }

    private bool CompleteLocked(string? acquisitionError = null)
    {
        if (_tool is null || _samples is null) return false;
        // Keep the complete release/rebound tail. Maximum mode uses the whole
        // saved segment; statistics and first-peak use the threshold-active part.
        var effectiveCount = _samples.Count;
        if (effectiveCount == 0 && acquisitionError is null) { ResetLocked(); return true; }
        var calculationStart = Math.Min(_calculationStartIndex, effectiveCount);
        var calculationCount = _calculationSampleCount > 0
            ? Math.Min(_calculationSampleCount, effectiveCount - calculationStart)
            : effectiveCount - calculationStart;
        _sampleCount = effectiveCount;
        UpdateSampleRateLocked();
        var record = new TestRecord
        {
            ToolId = _tool.Id, ToolName = _tool.Name, SerialNumber = _tool.SerialNumber,
            StartedAt = _startedAt == default ? BeijingClock.Now : _startedAt, EndedAt = BeijingClock.Now,
            TestMode = _testMode, TestOrigin = _testOrigin, Channel = ToolChannel(_tool),
            SamplePeriodMicroseconds = _samplePeriodMicroseconds, SampleRateHz = _measuredSampleRateHz,
            DroppedSamples = _droppedSampleCount, ResultValue = _resultValue, SampleCount = effectiveCount,
            TorqueTarget = double.IsFinite(_tool.Target) ? _tool.Target : null,
            TorqueLowerLimit = double.IsFinite(_tool.LowerLimit) ? _tool.LowerLimit : null,
            TorqueUpperLimit = double.IsFinite(_tool.UpperLimit) ? _tool.UpperLimit : null,
            AngleTargetDegrees = _tool.AngleTargetDegrees,
            AngleTolerancePercent = _tool.AngleTolerancePercent
        };
        var pending = new PendingSave(record, _samples, effectiveCount, calculationStart,
            calculationCount, _quietPeriodMilliseconds, _tool.LowerLimit, _tool.UpperLimit,
            _peakSensitivity, acquisitionError, _angleSamples.ToArray());
        _samples = null;
        QueueSaveLocked(pending);
        return true;
    }

    private void QueueSaveLocked(PendingSave pending)
    {
        _state = TestSessionState.Saving;
        _lastSaveError = null;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var version = ++_saveVersion;
        _saveTask = completion.Task;
        _ = _saveTask.ContinueWith(task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted);
        _ = Task.Run(() => SavePending(pending, completion, version));
    }

    private void SavePending(PendingSave pending, TaskCompletionSource completion, long version)
    {
        Exception? failure = null;
        var finalPeakIndex = -1;
        try
        {
            pending.Samples.KeepFiles();
            // Attempt each recovery step independently: an angle or manifest
            // failure must not prevent flushing the original torque segments.
            Exception? sealError = null, angleError = null, manifestError = null;
            try { pending.Samples.Seal(pending.EffectiveCount); }
            catch (Exception exception) { sealError = exception; }
            try { pending.Samples.WriteAngles(pending.AngleSamples, pending.EffectiveCount); }
            catch (Exception exception) { angleError = exception; }
            try { WriteManifest(pending, angleError is null, sealError is null); }
            catch (Exception exception) { manifestError = exception; }
            var recoveryErrors = new[] { sealError, angleError, manifestError }.OfType<Exception>().ToArray();
            if (recoveryErrors.Length != 0)
                throw new AggregateException("波形恢复数据暂存失败。", recoveryErrors);
            var peak = pending.Record.TestMode == "第一峰值"
                ? FirstPeakTorqueAlgorithm.Evaluate(pending.Samples, pending.Record.TorqueTarget!.Value, pending.PeakSensitivity)
                : MaximumTorqueAlgorithm.Evaluate(pending.Samples, pending.Record.TorqueTarget!.Value);
            finalPeakIndex = checked((int)peak.SampleIndex);

            // The lock makes a unit change and the first judgement totally ordered.
            // A failed save is retried with the same judgement, even if the UI unit changed.
            lock (_sync)
            {
                if (pending.Record.JudgementUsesKgfCentimetres is null)
                {
                    pending.Record.ResultValue = peak.Value;
                    pending.Record.PeakValid = peak.Confirmed;
                    pending.Record.PeakError = peak.FailureReason;
                    pending.Record.Result = TorqueJudgement.Evaluate(pending.Record, _judgementUsesKgfCentimetres,
                        pending.AcquisitionError);
                    pending.Record.JudgementUsesKgfCentimetres = _judgementUsesKgfCentimetres;
                }
            }
            WriteManifest(pending);
            _persist(pending.Record, pending.Samples, pending.AngleSamples);
            // If temporary-file cleanup is interrupted, the manifest identifies
            // the already committed history ID instead of looking like lost data.
            try { WriteManifest(pending); } catch (Exception exception) { Debug.WriteLine(exception); }
            pending.Samples.DeleteFilesAfterSave();
            SafeDispose(pending.Samples);
        }
        catch (Exception exception)
        {
            pending.Samples.KeepFiles();
            failure = new IOException($"保存失败：{exception.Message}\n波形恢复目录：{pending.Samples.DirectoryPath}", exception);
        }
        lock (_sync)
        {
            _resultValue = pending.Record.ResultValue;
            _resultSampleIndex = finalPeakIndex;
            _state = failure is null ? TestSessionState.Ready : TestSessionState.SaveFailed;
            _lastSaveError = failure?.Message ?? pending.AcquisitionError;
            _failedSave = failure is null ? null : pending;
            if (_disposed && failure is not null) SafeDispose(pending.Samples);
            // Continuations run asynchronously: final state and its drain task
            // become visible together, before cancel/retry can take the lock.
            if (failure is null) completion.TrySetResult();
            else completion.TrySetException(failure);
        }
        NotifyChanged();
        if (failure is not null) PublishForSave(SaveFailed, failure.Message, version);
        else PublishForSave(Completed, pending.Record, version);
    }

    /// <summary>
    /// Read a completed-save recovery snapshot. Returns null for a legacy manifest
    /// without angle data; null entries in a returned array are missing samples, not zero.
    /// A v2 unavailable or inconsistent snapshot throws rather than inventing samples.
    /// Acquisition-time interruption and interruption before the snapshot commits can
    /// lose angles. This method does not restore or automatically persist a session.
    /// </summary>
    public static double?[]? ReadRecoveryAngles(string recoveryDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(recoveryDirectory);
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(recoveryDirectory, "record.json")));
        var root = manifest.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("Version", out var versionProperty) ||
            versionProperty.ValueKind != JsonValueKind.Number || !versionProperty.TryGetInt32(out var version) ||
            version is not (1 or 2))
            throw new InvalidDataException("不支持或无效的波形恢复清单版本。");
        var hasFile = root.TryGetProperty("AngleSampleFile", out var file);
        var hasEncoding = root.TryGetProperty("AngleSampleEncoding", out var encoding);
        var hasStatus = root.TryGetProperty("AngleSampleStatus", out var status);
        if (version == 1 && !hasFile && !hasEncoding && !hasStatus) return null;
        if (version == 2)
        {
            if (!hasStatus || status.ValueKind != JsonValueKind.String)
                throw new InvalidDataException("角度恢复状态缺失或无效。");
            var statusValue = status.GetString();
            if (statusValue == "unavailable" && !hasFile && !hasEncoding)
                throw new InvalidDataException("角度暂存失败，恢复文件中没有可用角度样本。");
            if (statusValue != "available")
                throw new InvalidDataException("角度恢复状态与清单不一致。");
        }
        else if (hasStatus)
            throw new InvalidDataException("旧版清单包含不支持的角度恢复状态。");
        if (!hasFile || !hasEncoding || file.ValueKind != JsonValueKind.String ||
            file.GetString() != SampleSpool.AngleFileName || encoding.ValueKind != JsonValueKind.String ||
            encoding.GetString() != SampleSpool.AngleEncoding ||
            !root.TryGetProperty("AngleSampleCount", out var countProperty) ||
            countProperty.ValueKind != JsonValueKind.Number || !countProperty.TryGetInt32(out var count) || count < 0 ||
            !root.TryGetProperty("LogicalSampleCount", out var logicalProperty) ||
            logicalProperty.ValueKind != JsonValueKind.Number || !logicalProperty.TryGetInt32(out var logicalCount) || count != logicalCount)
            throw new InvalidDataException("角度恢复清单无效或与扭矩样本数量不一致。");
        var angles = JsonSerializer.Deserialize<double?[]>(File.ReadAllBytes(Path.Combine(recoveryDirectory, SampleSpool.AngleFileName)))
            ?? throw new InvalidDataException("角度恢复文件为空。");
        if (angles.Length != count || angles.Any(angle => angle is double value && !double.IsFinite(value)))
            throw new InvalidDataException("角度恢复样本数量或数值无效。");
        return angles;
    }

    private static void WriteManifest(PendingSave pending, bool angleAvailable = true, bool torqueSealed = true)
    {
        var path = Path.Combine(pending.Samples.DirectoryPath, "record.json");
        var temporaryPath = path + ".tmp";
        var manifest = new Dictionary<string, object?>
        {
            ["Version"] = 2, ["SampleEncoding"] = "f64-le", ["SamplesPerSegment"] = pending.Samples.SamplesPerSegment,
            ["LogicalSampleCount"] = pending.EffectiveCount, ["CalculationStartIndex"] = pending.CalculationStart,
            ["CalculationSampleCount"] = pending.CalculationCount,
            ["TorqueSampleStatus"] = torqueSealed ? "sealed" : "unsealed",
            ["AngleSampleCount"] = pending.AngleSamples.Length,
            ["AngleSampleStatus"] = angleAvailable ? "available" : "unavailable",
            ["PreTriggerMilliseconds"] = pending.WindowMilliseconds,
            ["PostTriggerMilliseconds"] = pending.WindowMilliseconds,
            ["LowerLimit"] = pending.LowerLimit, ["UpperLimit"] = pending.UpperLimit,
            ["PeakSensitivity"] = pending.PeakSensitivity, ["AcquisitionError"] = pending.AcquisitionError,
            ["Record"] = pending.Record
        };
        if (angleAvailable)
        {
            manifest["AngleSampleFile"] = SampleSpool.AngleFileName;
            manifest["AngleSampleEncoding"] = SampleSpool.AngleEncoding;
        }
        var bytes = JsonSerializer.SerializeToUtf8Bytes(manifest, new JsonSerializerOptions { WriteIndented = true });
        using (var stream = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temporaryPath, path, overwrite: true);
    }

    private void UpdateSampleRateLocked()
    {
        _measuredSampleRateHz = _sampleCount > 1 && _lastSampleTimestampNs > _firstSampleTimestampNs
            ? (_sampleCount - 1) * 1_000_000_000d / (_lastSampleTimestampNs - _firstSampleTimestampNs)
            : _samplePeriodMicroseconds > 0 ? 1_000_000d / _samplePeriodMicroseconds : 0;
    }

    private static int CaptureWindowSampleCount(long samplePeriodMicroseconds, int windowMilliseconds)
    {
        if (samplePeriodMicroseconds <= 0) return 1;
        var windowMicroseconds = (long)windowMilliseconds * 1_000;
        var count = windowMicroseconds / samplePeriodMicroseconds;
        if (windowMicroseconds % samplePeriodMicroseconds != 0) count++;
        return (int)Math.Clamp(count, 1, int.MaxValue);
    }

    private void ResetLocked()
    {
        _saveVersion++;
        if (_samples is { } samples) SafeDispose(samples);
        _samples = null;
        _state = TestSessionState.Ready;
        _testOrigin = null;
        _sampleCount = 0;
        _measurementDirection = 0;
        _currentValue = null;
        _resultValue = 0;
        _triggered = _resultLocked = false;
        _calculationStartIndex = _calculationSampleCount = 0;
        _maximumPeak = null;
        _resultSampleIndex = -1;
        _lastUiUpdateMs = _samplePeriodMicroseconds = 0;
        _startedAt = default;
        _firstSampleTimestampNs = _lastSampleTimestampNs = _belowThresholdStartedTimestampNs =
            _droppedSamplesAtStart = 0;
        _measuredSampleRateHz = 0;
        _droppedSampleCount = 0;
        _lastSaveError = null;
        _filter.Reset();
        _convertedTimestampNs = 0;
        _convertedValue = 0;
        _hasConvertedTimestamp = false;
        _preTriggerSamples.Clear();
        _angleSamples.Clear();
    }

    private void ReloadSensorLocked()
    {
        var channel = _tool is null ? -1 : ToolChannel(_tool);
        _sensor = channel < 0 ? null : _loadSensors().FirstOrDefault(sensor => sensor.Channel == channel)?.Copy();
        _filter.Reset();
        _hasConvertedTimestamp = false;
    }

    public Task DrainAsync() { lock (_sync) return _saveTask; }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            if (_state is TestSessionState.Running or TestSessionState.Paused)
            {
                if (_triggered && _samples?.Count > 0) CompleteLocked("测量在结束前被关闭。");
                else if (_samples is { } samples) { SafeDispose(samples); _samples = null; }
            }
            _disposed = true;
            if (_failedSave is { } failed) { failed.Samples.KeepFiles(); SafeDispose(failed.Samples); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        await DrainAsync().ConfigureAwait(false);
    }

    private void NotifyChanged()
    {
        EventHandler? handlers;
        lock (_sync) handlers = _disposed ? null : Changed;
        if (handlers is null) return;
        foreach (EventHandler handler in handlers.GetInvocationList())
            try { handler(this, EventArgs.Empty); } catch (Exception exception) { Debug.WriteLine(exception); }
    }

    private void PublishForSave<T>(EventHandler<T>? handlers, T value, long version)
    {
        lock (_sync) if (_disposed || version != _saveVersion) return;
        if (handlers is null) return;
        foreach (EventHandler<T> handler in handlers.GetInvocationList())
            try { handler(this, value); } catch (Exception exception) { Debug.WriteLine(exception); }
    }

    private static void SafeDispose(SampleSpool samples)
    {
        try { samples.Dispose(); } catch (Exception exception) { Debug.WriteLine(exception); }
    }

    private static string NormalizeMode(string? mode) =>
        string.Equals(mode, "最大值", StringComparison.Ordinal) ? "最大值" : "第一峰值";

    public static int ToolChannel(ToolRecord tool)
    {
        var match = System.Text.RegularExpressions.Regex.Match(tool.Sensor ?? "", @"^CH([0-5])$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return match.Success ? int.Parse(match.Groups[1].Value) : -1;
    }
    internal static bool HardwareConfigurationSelfTest()
    {
        var sensor = new TorqueSensorProfile { Channel = 0, CalibrationSlope = 2, ZeroRawOffset = 3 };
        using (var missing = new TestSessionService((_, _) => { },
            () => Array.Empty<TorqueSensorProfile>(),
            () => true, () => new TestSampleSnapshot { Ft6AReadyMask = 1 },
            () => throw new InvalidOperationException("Missing sensor configuration must not create a spool.")))
        {
            missing.SelectTool(new ToolRecord { Sensor = "CH0", Target = 10, Threshold = 2 });
            if (missing.TryStart(out var missingError) || !missingError.Contains("传感器配置")) return false;
        }
        using var session = new TestSessionService((_, _) => { }, () => new[] { sensor },
            () => true, () => new TestSampleSnapshot { Ft6AReadyMask = 1 },
            () => throw new InvalidOperationException("Unverified calibration must not start a measurement."));
        session.SelectTool(new ToolRecord { Sensor = "CH0", Target = 10, Threshold = 2 });
        foreach (var uncertain in new[] { false, true })
        {
            sensor.InvalidateHardwareCalibration(uncertain);
            if (session.TryStart(out var error) || !error.Contains("标定") ||
                !sensor.Copy().RequiresHardwareCalibration || sensor.CalibrationSlope != 1 ||
                sensor.ZeroRawOffset != 0) return false;
        }
        return true;
    }

    internal static bool SelfTest()
    {
        if (!HardwareConfigurationSelfTest() || !SampleSpool.SelfTest()) return false;
        var parent = Path.Combine(Path.GetTempPath(), "nl-session-selftest-" + Guid.NewGuid().ToString("N"));
        var saved = new List<(TestRecord Record, double[] Samples)>();
        var ready = new TestSampleSnapshot { Ft6AReadyMask = 1, MainCycleUs = 1000 };
        var sensor = new TorqueSensorProfile { Channel = 0, FilterWindowSize = 1 };
        TestSessionService Session(Action<TestRecord, IReadOnlyList<double>> persist) => new(persist,
            () => new[] { sensor }, () => true, () => ready, () => new SampleSpool(parent, 257));
        var tool = new ToolRecord { Id = 7, Name = "self-test", Sensor = "CH0", Target = 10, Threshold = 2, FilterWindowSize = 1,
            TestMode = "最大值", LowerLimit = 8, UpperLimit = 12 };
        try
        {
            foreach (var paused in new[] { false, true })
            {
                using var interrupted = Session((record, samples) => saved.Add((record, samples.ToArray())));
                interrupted.SelectTool(tool);
                if (!interrupted.TryStart(out _)) return false;
                interrupted.OnSample(new TestSampleSnapshot { TimestampNs = 1_000_000, Fx = 10 });
                if (paused) interrupted.Pause();
                interrupted.AcquisitionSnapshotChanged(new TestSampleSnapshot { DriverError = -9 });
                interrupted.DrainAsync().GetAwaiter().GetResult();
                if (interrupted.State != TestSessionState.Ready || interrupted.LastSaveError is null) return false;
                interrupted.OnSample(new TestSampleSnapshot { TimestampNs = 2_000_000, Fx = 11 });
                if (interrupted.SampleCount != 1) return false;
            }
            if (saved.Count != 2 || saved.Any(item => item.Record.Result != "采集异常" ||
                    item.Record.TestOrigin != TestRecord.ManualOrigin || item.Record.IsAutomaticTest ||
                    item.Samples.Length != 1))
                return false;
            saved.Clear();
            using (var armed = Session((_, _) => throw new InvalidOperationException("No triggered data to save")))
            {
                armed.SelectTool(tool);
                if (!armed.TryStart(out _)) return false;
                armed.AcquisitionSnapshotChanged(default);
                if (armed.State != TestSessionState.Ready || armed.LastSaveError is null) return false;
            }
            using (var filtered = Session((_, _) => { }))
            {
                var filteredTool = tool.Copy();
                filteredTool.FilterWindowSize = 40;
                filtered.SelectTool(filteredTool);
                for (var i = 1; i <= 60; i++)
                {
                    var sample = new TestSampleSnapshot { TimestampNs = (ulong)i, Fx = i };
                    var expected = (Math.Max(1, i - 39) + i) / 2d;
                    if (filtered.ConvertSample(sample) != expected || filtered.ConvertSample(sample) != expected) return false;
                }
                filtered.SelectTool(tool);
                if (filtered.ConvertSample(new TestSampleSnapshot { TimestampNs = 100, Fx = 12 }) != 12) return false;
            }
            foreach (var sign in new[] { 1.0, -1.0 })
            {
                using var session = Session((record, samples) => { lock (saved) saved.Add((record, samples.ToArray())); });
                var signedTool = tool.Copy();
                signedTool.InvertTorque = sign < 0;
                session.SelectTool(signedTool);
                if (!session.TryStart(out _, 2) || session.MeasurementDirection != 0) return false;
                var values = new[] { 1d, 3, 10, 6, 1, 0 };
                for (var i = 0; i < values.Length; i++)
                    session.OnSample(new TestSampleSnapshot { TimestampNs = (ulong)(i + 1) * 1_000_000, Fx = values[i] * sign, MainCycleUs = 1000 });
                session.DrainAsync().GetAwaiter().GetResult();
                if (session.MeasurementDirection != (int)sign) return false;
            }
            if (saved.Count != 2 || saved[0].Record.ResultValue != -saved[1].Record.ResultValue ||
                saved.Any(item => item.Record.Result != "合格" || item.Record.SampleCount != 6) ||
                !saved[0].Samples.SequenceEqual(saved[1].Samples.Select(value => -value))) return false;

            saved.Clear();
            foreach (var sign in new[] { 1.0, -1.0 })
            {
                using var session = Session((record, samples) => saved.Add((record, samples.ToArray())));
                var signedTool = tool.Copy();
                signedTool.InvertTorque = sign < 0;
                session.SelectTool(signedTool);
                if (!session.TrySetTestMode("第一峰值") || !session.TryStart(out _, 2)) return false;
                var values = new[] { 3d, 10, 9, 8.5, 8, 9, 9, 9, 1, 0 };
                for (var i = 0; i < values.Length; i++)
                    session.OnSample(new TestSampleSnapshot { TimestampNs = (ulong)(i + 1) * 1_000_000, Fx = values[i] * sign });
                session.DrainAsync().GetAwaiter().GetResult();
                if (session.MeasurementDirection != (int)sign) return false;
            }
            if (saved.Count != 2 || saved[0].Record.ResultValue != 10 || saved[1].Record.ResultValue != -10 ||
                saved.Any(item => item.Record.SampleCount != 10 || item.Record.Result != "合格")) return false;

            saved.Clear();
            using (var session = Session((record, samples) => saved.Add((record, samples.ToArray()))))
            {
                session.SelectTool(tool);
                if (!session.TryStart(out _, 500)) return false;
                session.OnSample(new TestSampleSnapshot { TimestampNs = 1_000_000, Fx = 10, MainCycleUs = 1000 });
                session.OnSample(new TestSampleSnapshot { TimestampNs = 2_000_000, Fx = 1, MainCycleUs = 1000 });
                session.OnSample(new TestSampleSnapshot { TimestampNs = 100_000_000, Fx = 20, MainCycleUs = 1000 });
                session.OnSample(new TestSampleSnapshot { TimestampNs = 101_000_000, Fx = 1, MainCycleUs = 1000 });
                session.OnSample(new TestSampleSnapshot { TimestampNs = 601_000_000, Fx = 0, MainCycleUs = 1000 });
                session.DrainAsync().GetAwaiter().GetResult();
            }
            if (saved.Count != 1 || saved[0].Record.ResultValue != 20 || saved[0].Record.SampleCount != 5 ||
                !saved[0].Samples.SequenceEqual(new[] { 10d, 1, 20, 1, 0 })) return false;

            if (CaptureWindowSampleCount(1_000, 500) != 500 ||
                CaptureWindowSampleCount(2_000, 500) != 250 ||
                CaptureWindowSampleCount(3_000, 500) != 167 ||
                CaptureWindowSampleCount(0, 500) != 1) return false;
            saved.Clear();
            var plotted = new List<(double Value, bool First)>();
            string sessionManifest, recordManifest = "";
            var halfKhzReady = ready;
            halfKhzReady.MainCycleUs = 2_000;
            using (var session = new TestSessionService(
                (record, samples) =>
                {
                    saved.Add((record, samples.ToArray()));
                    recordManifest = File.ReadAllText(Path.Combine(((SampleSpool)samples).DirectoryPath, "record.json"));
                }, () => new[] { sensor }, () => true, () => halfKhzReady,
                () => new SampleSpool(parent, 257)))
            {
                session.SelectTool(tool);
                session.PlotSampleCaptured += (value, first) => plotted.Add((value, first));
                if (!session.TryStart(out _, 500, automatic: true)) return false;
                sessionManifest = File.ReadAllText(Path.Combine(session._samples!.DirectoryPath, "session.json"));
                ulong timestamp = 0;
                void Sample(double value) => session.OnSample(new TestSampleSnapshot
                {
                    TimestampNs = (timestamp += 2_000_000), Fx = value, MainCycleUs = 2_000
                });
                for (var index = 1; index <= 251; index++) Sample(index / 1_000d);
                if (session.SampleCount != 0 || plotted.Count != 0) return false;
                Sample(8); Sample(10); Sample(12);
                if (session.SampleCount != 253 || plotted.Count != 253 || !plotted[0].First ||
                    plotted.Skip(1).Any(sample => sample.First)) return false;
                for (var index = 0; index < 249; index++) Sample(0);
                if (session.State != TestSessionState.Running || session.SampleCount != 502) return false;
                Sample(0);
                session.DrainAsync().GetAwaiter().GetResult();
            }
            using (var metadata = JsonDocument.Parse(sessionManifest))
                if (metadata.RootElement.GetProperty("PreTriggerMilliseconds").GetInt32() != 500 ||
                    metadata.RootElement.GetProperty("PostTriggerMilliseconds").GetInt32() != 500 ||
                    metadata.RootElement.GetProperty("TestOrigin").GetString() != TestRecord.AutomaticOrigin)
                    return false;
            using (var metadata = JsonDocument.Parse(recordManifest))
                if (metadata.RootElement.GetProperty("CalculationStartIndex").GetInt32() != 250 ||
                    metadata.RootElement.GetProperty("CalculationSampleCount").GetInt32() != 3 ||
                    metadata.RootElement.GetProperty("PreTriggerMilliseconds").GetInt32() != 500 ||
                    metadata.RootElement.GetProperty("PostTriggerMilliseconds").GetInt32() != 500 ||
                    metadata.RootElement.GetProperty("Record").GetProperty("TestOrigin").GetString() !=
                    TestRecord.AutomaticOrigin) return false;
            if (saved.Count != 1 || saved[0].Record.SampleCount != 503 ||
                !saved[0].Record.IsAutomaticTest ||
                saved[0].Record.ResultValue != 12 || saved[0].Record.SampleRateHz != 500 ||
                saved[0].Record.Cm is not null ||
                saved[0].Record.Cmk is not null ||
                saved[0].Samples[0] != .002 || saved[0].Samples[249] != .251 ||
                !saved[0].Samples.Skip(250).Take(3).SequenceEqual(new[] { 8d, 10, 12 }) ||
                plotted.Count != 503 || plotted[^1].Value != 0) return false;

            foreach (var inverted in new[] { false, true })
            {
                var directionRecords = new List<(TestRecord Record, double[] Samples)>();
                using var session = Session((record, samples) => directionRecords.Add((record, samples.ToArray())));
                var directionTool = tool.Copy();
                directionTool.InvertTorque = inverted;
                session.SelectTool(directionTool);
                ulong timestamp = 0;
                void Sample(double value) => session.OnSample(new TestSampleSnapshot
                {
                    TimestampNs = ++timestamp * 1_000_000, Fx = value, MainCycleUs = 1000
                });
                // Reuse the same session twice. A new run must unlock; rejected
                // direction noise and pause must not flip the selected polarity.
                var rawSign = inverted ? -1 : 1;
                for (var run = 0; run < 2; run++)
                {
                    if (!session.TryStart(out _, 3) || session.MeasurementDirection != 0) return false;
                    Sample(.1); Sample(-.1);
                    if (session.MeasurementDirection != 0 || session.SampleCount != 0) return false;
                    var expectedSign = rawSign;
                    Sample(rawSign * 3);
                    if (session.MeasurementDirection != expectedSign) return false;
                    session.Pause();
                    Sample(-rawSign * 20);
                    if (session.MeasurementDirection != expectedSign || session.SampleCount != 3) return false;
                    session.Resume();
                    Sample(-rawSign * .2); Sample(rawSign * .1);
                    if (session.MeasurementDirection != expectedSign) return false;
                    Sample(rawSign * 10);
                    Sample(-rawSign * .1); Sample(0); Sample(rawSign * .1);
                    session.DrainAsync().GetAwaiter().GetResult();
                    if (session.State != TestSessionState.Ready || session.MeasurementDirection != expectedSign) return false;
                    var recorded = directionRecords[^1];
                    var expected = new[] { inverted ? 0 : .1, inverted ? -.1 : 0,
                        3d * rawSign, 0, .1 * rawSign, 10 * rawSign, 0, 0, .1 * rawSign };
                    if (recorded.Record.ResultValue != expectedSign * 10 || recorded.Record.Result != "合格" ||
                        !recorded.Samples.SequenceEqual(expected)) return false;
                }
                if (directionRecords.Count != 2) return false;
                session.Cancel();
                if (session.MeasurementDirection != 0) return false;
            }

            using (var session = Session((_, _) => { }))
            {
                session.SelectTool(tool);
                Parallel.For(0, 2000, index =>
                {
                    if ((index & 1) == 0) session.ConvertSample(new TestSampleSnapshot { TimestampNs = (ulong)index, Fx = index });
                    else session.TrySetTestMode("最大值");
                });
            }

            using var saveEntered = new ManualResetEventSlim();
            using var releaseSave = new ManualResetEventSlim();
            using (var session = Session((record, samples) => { saveEntered.Set(); releaseSave.Wait(); }))
            {
                session.SelectTool(tool);
                if (!session.TryStart(out _, 1)) return false;
                session.OnSample(new TestSampleSnapshot { TimestampNs = 1_000_000, Fx = 10 });
                session.OnSample(new TestSampleSnapshot { TimestampNs = 2_000_000, Fx = 0 });
                if (!saveEntered.Wait(TimeSpan.FromSeconds(5))) { releaseSave.Set(); return false; }
                try
                {
                    if (session.State != TestSessionState.Saving || session.MeasurementDirection != 1 ||
                        session.TryStart(out _) || session.DrainAsync().IsCompleted) return false;
                    Parallel.For(0, 1000, index => { session.ConvertSample(ready); _ = session.SampleCount; session.Pause(); session.Resume(); });
                    session.Dispose();
                    if (session.DrainAsync().IsCompleted || session.ConvertSample(ready) != 0) return false;
                }
                finally { releaseSave.Set(); }
                session.DrainAsync().GetAwaiter().GetResult();
                if (session.MeasurementDirection != 1) return false;
            }
            var fail = true;
            using (var session = Session((record, samples) => { if (fail) throw new IOException("simulated database failure"); }))
            {
                session.SelectTool(tool);
                if (!session.TryStart(out _, 1)) return false;
                session.OnSample(new TestSampleSnapshot { TimestampNs = 1_000_000, Fx = 10 });
                session.OnSample(new TestSampleSnapshot { TimestampNs = 2_000_000, Fx = 0 });
                try { session.DrainAsync().GetAwaiter().GetResult(); return false; } catch (IOException) { }
                var recovery = session.FailedWaveformDirectory;
                if (session.State != TestSessionState.SaveFailed || recovery is null || !File.Exists(Path.Combine(recovery, "record.json"))) return false;
                fail = false;
                if (!session.TryRetrySave(out _)) return false;
                session.DrainAsync().GetAwaiter().GetResult();
                if (session.State != TestSessionState.Ready || Directory.Exists(recovery)) return false;
            }
            using (var session = Session((_, _) => throw new IOException("simulated acknowledged save failure")))
            {
                session.SelectTool(tool);
                if (!session.TryStart(out _, 1)) return false;
                session.OnSample(new TestSampleSnapshot { TimestampNs = 1_000_000, Fx = 10 });
                session.OnSample(new TestSampleSnapshot { TimestampNs = 2_000_000, Fx = 0 });
                try { session.DrainAsync().GetAwaiter().GetResult(); return false; } catch (IOException) { }
                var recovery = session.FailedWaveformDirectory;
                long obsoleteVersion;
                lock (session._sync) obsoleteVersion = session._saveVersion;
                session.Cancel();
                if (session.State != TestSessionState.Ready || !session.DrainAsync().IsCompletedSuccessfully ||
                    recovery is null || !Directory.Exists(recovery)) return false;
                var obsoleteNotificationCount = 0;
                session.SaveFailed += (_, _) => obsoleteNotificationCount++;
                session.PublishForSave(session.SaveFailed, "obsolete error", obsoleteVersion);
                if (obsoleteNotificationCount != 0) return false;
                session.Dispose();
                session.DrainAsync().GetAwaiter().GetResult();
            }
            return true;
        }
        finally { if (Directory.Exists(parent)) Directory.Delete(parent, recursive: true); }
    }
}
