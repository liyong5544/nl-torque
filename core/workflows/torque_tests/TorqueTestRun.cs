using System.Text.RegularExpressions;
using Nl.Torque.Models;
using Nl.Torque.SignalProcessing;

namespace Nl.Torque.Services;

public sealed record TorqueRunSnapshot(long ToolId,bool Running,bool Automatic,string Phase,double Current,
    TestRecord? LastResult,string? Error,string CurveDirectory,double[] Curve,double[] Recent,long RecentTotal,int SampleCount,double SampleRateHz,string MeasurementMode,double ProvisionalValue,int? PeakPlotIndex,double? PeakValue,string? PeakMode, string[]? RecentVerdicts = null, bool HasCurrentResult = false)
{
    public double? LiveTorque { get; init; }
    public double?[] AngleCurve { get; init; } = [];
    public double?[] RecentAngles { get; init; } = [];
    public long[] RecentIds { get; init; } = [];
}

/// <summary>One manual measurement, or continuous automatic measurements. Consumes real device callbacks only.</summary>
public sealed class TorqueTestRun : IDisposable
{
    private readonly object gate=new();
    private readonly ToolStore store;
    private readonly string spoolDirectory;
    private readonly Func<TestSampleSnapshot> lastSnapshot;
    private readonly Func<bool> acquisitionRunning;
    private TestSessionService? session;
    private ToolRecord? tool;
    private bool active,automatic,disposed;
    private ulong timestamp,dropped;
    private string? error;
    private string curveDirectory="";
    private TestRecord? lastResult;
    private readonly List<double> curve=[];
    private readonly List<double?> angleCurve=[];
    private readonly Queue<TestRecord> recent=[];
    private long recentTotal;
    private bool hasCurrentResult;
    private long plotStride=1,plotCounter;
    private int channel;
    private long segmentStart;
    private int callbacksThisSample;
    private bool segmentStartedThisSample;
    private double? pendingPlotTorque;
    private long? peakRawIndex;
    private double? peakValue;
    private string? peakMode;
    public TorqueTestRun(ToolStore store,string spoolDirectory,Func<TestSampleSnapshot> lastSnapshot,Func<bool> acquisitionRunning)
    {this.store=store;this.spoolDirectory=spoolDirectory;this.lastSnapshot=lastSnapshot;this.acquisitionRunning=acquisitionRunning;}
    public static int Validate(ToolRecord tool,TorqueSensorProfile sensor)
    {
        var match=Regex.Match(tool.Sensor,@"^CH([0-5])$",RegexOptions.IgnoreCase);
        if(tool.Id<=0||tool.IsPulseTool||!match.Success||int.Parse(match.Groups[1].Value)!=sensor.Channel)throw new ArgumentException("请选择有效的工具和关联通道。");
        if(!double.IsFinite(tool.Target)||tool.Target<=0||!double.IsFinite(tool.Threshold)||tool.Threshold<=0||
            !double.IsFinite(tool.LowerLimit)||!double.IsFinite(tool.UpperLimit)||tool.LowerLimit>tool.UpperLimit||
            tool.MeasurementDurationMs is not(100 or 200 or 500)||!FirstPeakTorqueAlgorithm.IsValidSensitivity(tool.PeakSensitivity)||tool.TestMode is not("最大值" or "第一峰值"))
            throw new ArgumentException("工具测试参数无效。");
        if(!double.IsFinite(sensor.RatedOutput)||sensor.RatedOutput<=0||!double.IsFinite(sensor.RangeMinimum)||!double.IsFinite(sensor.RangeMaximum)||
            Math.Max(Math.Abs(sensor.RangeMinimum),Math.Abs(sensor.RangeMaximum))<=0||sensor.RequiresHardwareCalibration||!sensor.CalibrationDate.HasValue||!sensor.CalibrationValidUntil.HasValue||sensor.CalibrationValidUntil.Value.Date<BeijingClock.Today||
            !double.IsFinite(sensor.CalibrationSlope)||sensor.CalibrationSlope==0||!double.IsFinite(sensor.CalibrationOffset)||!double.IsFinite(sensor.ZeroRawOffset))throw new ArgumentException("请先完成有效的传感器标定。");
        return sensor.Channel;
    }
    private void LoadHistoryLocked()
    {
        store.Initialize();var records=store.QueryHistory(tool!.Id,limit:50);recentTotal=store.CountHistory(tool.Id);
        recent.Clear();foreach(var record in records.AsEnumerable().Reverse())recent.Enqueue(record);
        hasCurrentResult=false;lastResult=records.FirstOrDefault();curve.Clear();angleCurve.Clear();pendingPlotTorque=null;peakRawIndex=null;peakValue=null;peakMode=null;
        if(lastResult is not null)
        {
            var samples=store.LoadTestSamples(lastResult.Id)??[];
            double?[]? angles=null;
            if(!string.IsNullOrWhiteSpace(curveDirectory))
            {
                var paired=new MeasurementCurveStore(curveDirectory).QueryTorque([lastResult.Id]);
                // Older history does not persist RecordingKey. Only use a unique matching
                // record whose complete torque waveform agrees with the history store.
                if(paired.Count==1&&paired[0].TorqueSamples.Length==paired[0].AngleSamples.Length&&
                    paired[0].TorqueSamples.SequenceEqual(samples))angles=paired[0].AngleSamples;
            }
            var step=Math.Max(1,(int)Math.Ceiling(samples.Length/2000d));
            void AppendHistory(int i){curve.Add(samples[i]);angleCurve.Add(angles?[i]);}
            for(var i=0;i<samples.Length;i+=step)AppendHistory(i);
            if(samples.Length>1&&(samples.Length-1)%step!=0)AppendHistory(samples.Length-1);
        }
        plotStride=1;plotCounter=0;segmentStart=0;
    }
    public void Select(ToolRecord selected,bool automatic,string folder)
    {
        lock(gate)
        {
            ObjectDisposedException.ThrowIf(disposed,this);
            if(session?.State is TestSessionState.Saving or TestSessionState.SaveFailed)throw new InvalidOperationException("请先等待保存完成或处理保存失败。");
            active=false;session?.Cancel();session?.Dispose();session=null;
            tool=selected.Copy();this.automatic=automatic;curveDirectory=folder;error=null;LoadHistoryLocked();
        }
    }
    public void Clear()
    {
        lock(gate)
        {
            if(session?.State==TestSessionState.Saving)throw new InvalidOperationException("正在保存，请稍后清除。");
            active=false;session?.Cancel();hasCurrentResult=false;lastResult=null;peakRawIndex=null;peakValue=null;peakMode=null;curve.Clear();angleCurve.Clear();pendingPlotTorque=null;segmentStart=0;error=null;plotStride=1;plotCounter=0;
        }
    }
    public void DeleteCurrent(long expectedRecordId)
    {
        lock(gate)
        {
            if(session?.State is TestSessionState.Saving or TestSessionState.SaveFailed)throw new InvalidOperationException("请先处理保存任务。");
            if(session?.State==TestSessionState.Running)throw new InvalidOperationException("请先暂停当前测量再确认删除。");
            var unfinished=session?.State==TestSessionState.Paused&&session.SampleCount>0;
            var record=unfinished?null:lastResult;
            if(unfinished?expectedRecordId!=0:record is null||record.Id!=expectedRecordId)throw new InvalidOperationException("当前测量已变化，请重新确认删除。");
            if(record is not null && record.Id > 0)store.DeleteTestRecords([record.Id]);
            Clear();
            if(tool is not null){recent.Clear();foreach(var r in store.QueryHistory(tool.Id,limit:50).AsEnumerable().Reverse())recent.Enqueue(r);recentTotal=store.CountHistory(tool.Id);}
        }
    }
    public bool Busy {get{lock(gate)return active||session?.State is TestSessionState.Saving or TestSessionState.SaveFailed;}}
    public void SetJudgementUnit(bool useKgfCentimetres){lock(gate)session?.SetJudgementUnit(useKgfCentimetres);}
    public void Start(ToolRecord selected,TorqueSensorProfile sensor,bool automatic,string folder,bool useKgfCentimetres=false)
    {
        lock(gate)
        {
            ObjectDisposedException.ThrowIf(disposed,this);
            if(Busy)throw new InvalidOperationException("请先停止当前测试或处理未保存结果。");
            channel=Validate(selected,sensor);
            var snapshot=lastSnapshot();
            if(!acquisitionRunning()||snapshot.State!=1||snapshot.TimestampNs==0||(snapshot.Ft6AReadyMask&(1u<<channel))==0)throw new InvalidOperationException("关联采集通道尚未就绪。");
            session?.Dispose();tool=selected.Copy();var frozen=sensor.Copy();
            var persistence=new TorqueResultPersistence(store,folder,tool);
            curveDirectory=persistence.DirectoryPath;
            if(automatic)Directory.CreateDirectory(curveDirectory);
            this.automatic=automatic;active=false;error=null;lastResult=null;curve.Clear();angleCurve.Clear();recent.Clear();plotStride=1;plotCounter=0;LoadHistoryLocked();if(!automatic){lastResult=null;curve.Clear();angleCurve.Clear();}
            session=new TestSessionService((record, samples, angles) => {
                // Manual measurements complete for display only; only automatic results enter history/archive.
                if(automatic)persistence.Save(record,samples,angles);
            },()=>[frozen],acquisitionRunning,lastSnapshot,() => new SampleSpool(spoolDirectory));
            session.SelectTool(tool);session.SetJudgementUnit(useKgfCentimetres);session.Completed+=Completed;
            session.PlotSampleCaptured+=(value,first)=>{
                if(first){segmentStartedThisSample=true;callbacksThisSample=0;peakRawIndex=null;peakValue=null;peakMode=null;if(this.automatic){curve.Clear();angleCurve.Clear();pendingPlotTorque=null;plotStride=1;plotCounter=0;segmentStart=0;}}
                callbacksThisSample++;
                if(this.automatic)pendingPlotTorque=value;
            };
            session.PlotAngleSampleCaptured+=(value,first)=>{
                if(this.automatic&&pendingPlotTorque is { } torque){AppendPreview(torque,value);pendingPlotTorque=null;}
            };
            session.SaveFailed+=(_,message)=>{lock(gate){if(session.State!=TestSessionState.SaveFailed)return;active=false;error=message;}};
            timestamp=snapshot.TimestampNs;dropped=snapshot.Ft6ADroppedSamples;
            if(!session.TryStart(out var reason,automatic:automatic))throw new InvalidOperationException(reason);
            snapshot=lastSnapshot();timestamp=snapshot.TimestampNs;dropped=snapshot.Ft6ADroppedSamples;
            active=true;
        }
    }
    private void Completed(object? sender,TestRecord record)
    {
        lock(gate)
        {
            if(disposed || !ReferenceEquals(sender,session) || (!active && session?.SampleCount==0))return;
            if(record.PeakValid && session?.ResultPoint is { } peak && peak.SampleIndex>=0){peakRawIndex=segmentStart+peak.SampleIndex;peakValue=peak.Value;peakMode=record.TestMode;}
            hasCurrentResult=true;lastResult=record;if(automatic){recent.Enqueue(record);recentTotal++;while(recent.Count>50)recent.Dequeue();}
            if(disposed||!active)return;
            if(record.Result=="采集异常"){active=false;error=automatic?"采集异常，结果已记录，测试已停止。":"采集异常，测试已停止。";return;}
            if(!automatic){active=false;return;}
            if(!session!.TryStart(out var reason,automatic:automatic)){active=false;error=reason;}
        }
    }
    private void AppendPreview(double torque,double? angle)
    {
        var index=plotCounter++;
        if(index%plotStride!=0)return;
        if(curve.Count>=4000)
        {
            var retained=(curve.Count+1)/2;
            for(var i=0;i<retained;i++){curve[i]=curve[i*2];angleCurve[i]=angleCurve[i*2];}
            curve.RemoveRange(retained,curve.Count-retained);
            angleCurve.RemoveRange(retained,angleCurve.Count-retained);
            plotStride*=2;
            if(index%plotStride!=0)return;
        }
        curve.Add(torque);angleCurve.Add(angle);
    }
    public void OnSample(TestSampleSnapshot sample)
    {
        lock(gate)
        {
            if(!active||disposed)return;
            if(sample.State!=1||(sample.Ft6AReadyMask&(1u<<channel))==0||!double.IsFinite(sample.Channel(channel))){Fail("采集通道断开或数值无效，测试已停止。");return;}
            if(sample.TimestampNs==timestamp)return;
            if(sample.TimestampNs<timestamp||sample.Ft6ADroppedSamples!=dropped||sample.TimestampNs-timestamp>1_000_000_000){Fail("采集出现丢样或中断，测试已停止。");return;}
            timestamp=sample.TimestampNs;dropped=sample.Ft6ADroppedSamples;
            segmentStartedThisSample=false;callbacksThisSample=0;
            if(!automatic&&session!.State==TestSessionState.Running)AppendPreview(session.ConvertSample(sample),sample.AngleDegrees);
            session!.OnSample(sample);
            if(!automatic&&segmentStartedThisSample)segmentStart=Math.Max(0,plotCounter-callbacksThisSample);
        }
    }
    public void Fail(string message){lock(gate){if(!active)return;active=false;error=message;if(session?.State is not (TestSessionState.Saving or TestSessionState.SaveFailed))session?.Cancel();}}
    public void Stop(){lock(gate){active=false;session?.Cancel();}}
    public void Pause(){lock(gate)session?.Pause();}
    public void Resume(){lock(gate)session?.Resume();}
    public void RetrySave(bool resumeAfterSave = true){lock(gate){if(session is null||!session.TryRetrySave(out _))throw new InvalidOperationException("没有待重试的结果。");active=resumeAfterSave;error=null;}}
    public TorqueRunSnapshot Status
    {
        get
        {
            lock (gate)
            {
                var liveValue = session?.LiveValue;
                var phase = session?.State switch
                {
                    TestSessionState.SaveFailed => "save-failed",
                    TestSessionState.Saving => "saving",
                    _ when error is not null => "error",
                    TestSessionState.Paused when active => "paused",
                    _ => active ? "running" : "idle"
                };
                return new(tool?.Id ?? 0, active, automatic, phase, liveValue ?? 0, lastResult, error,
                    curveDirectory, curve.ToArray(), recent.Select(r => r.ResultValue).ToArray(), recentTotal,
                    session?.SampleCount ?? 0, session?.MeasuredSampleRateHz ?? 0,
                    session?.TestMode ?? tool?.TestMode ?? "第一峰值", session?.ResultValue ?? 0,
                    peakRawIndex.HasValue && curve.Count>0 ? (int)Math.Min(curve.Count - 1, peakRawIndex.Value / plotStride) : null,
                    peakValue, peakMode, recent.Select(r => r.DisplayResult).ToArray(), hasCurrentResult)
                {
                    LiveTorque = active ? liveValue : null,
                    AngleCurve = angleCurve.ToArray(),
                    RecentAngles = recent.Select(r => r.MeasuredAngleDegrees).ToArray(),
                    RecentIds = recent.Select(r => r.Id).ToArray()
                };
            }
        }
    }
    public Task DrainAsync(){lock(gate)return session?.DrainAsync()??Task.CompletedTask;}
    public void Dispose(){lock(gate){active=false;disposed=true;session?.Cancel();session?.Dispose();}}
}
