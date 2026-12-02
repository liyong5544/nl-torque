using Nl.Torque.Acquisition;
using Nl.Torque.Licensing;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Nl.Torque.Models;
using Nl.Torque.Services;
using Nl.Torque.Sensors;

public sealed class TorqueRuntime : IDisposable
{
    private readonly IAcquisitionAdapter acquisition;
    private readonly ToolStore store;
    private readonly CurveStorageSettings storage;
    private readonly TorqueTestRun run;
    private readonly SemaphoreSlim commands=new(1,1);
    private readonly Timer watchdog;
    private long lastReceived;
    public TorqueRuntime(IAcquisitionAdapter acquisition,ToolStore store,CurveStorageSettings storage,string dataDirectory)
    {
        this.acquisition=acquisition;this.store=store;this.storage=storage;
        run=new(store,Path.Combine(dataDirectory,"test-spool"),()=>AcquisitionSnapshots.ForTest(acquisition.ReadStatus()),()=>acquisition.AuthorizationError(LicenseFeatures.TorqueTest) is null && acquisition.ReadStatus().State==1);
        acquisition.SampleReceived+=Capture;
        watchdog=new Timer(_=>{if(acquisition.AuthorizationError(LicenseFeatures.TorqueTest) is { } denied){run.Fail(denied);return;}if(run.Status.Running&&(acquisition.ReadStatus().State!=1||Stopwatch.GetElapsedTime(Interlocked.Read(ref lastReceived)).TotalSeconds>2))run.Fail("采集设备断开或超过2秒无数据，测试已停止。");},null,500,500);
    }
    public bool Busy=>run.Busy;
    public TorqueRunSnapshot Status=>run.Status;
    private void Capture(AcquisitionSample sample){if(acquisition.AuthorizationError(LicenseFeatures.TorqueTest) is { } denied){run.Fail(denied);return;}Interlocked.Exchange(ref lastReceived,Stopwatch.GetTimestamp());try{run.OnSample(AcquisitionSnapshots.ForTest(sample));}catch(Exception e){run.Fail("测量处理失败："+e.Message);}}
    public void Select(long id,bool automatic,string? measurementMode)
    {
        store.Initialize();var tool=store.LoadTools().SingleOrDefault(t=>t.Id==id&&!t.IsPulseTool)??throw new ArgumentException("请选择工具。");
        if(!automatic&&measurementMode is not null){if(measurementMode is not("第一峰值" or "最大值"))throw new ArgumentException("测试模式无效。");tool.TestMode=measurementMode;}
        run.Select(tool,automatic,storage.DirectoryPath);
    }
    public void DeleteCurrent(long expectedRecordId)=>run.DeleteCurrent(expectedRecordId);
    public void SetJudgementUnit(bool useKgfCentimetres)=>run.SetJudgementUnit(useKgfCentimetres);
    public async Task StartAsync(long id,bool automatic,string? measurementMode,Action<Action<bool>>? installSession=null)
    {
        await commands.WaitAsync();var startedHere=false;
        try
        {
            acquisition.RequireFeature(LicenseFeatures.TorqueTest);
            if(Busy)throw new InvalidOperationException("请先停止当前测试或重试保存。");
            if(acquisition.Hardware is not { } hardware)throw new InvalidOperationException("当前平台没有兼容的EtherCAT适配器；请使用已验证的 Windows 采集主机或接入兼容驱动。");
            store.Initialize();var tool=store.LoadTools().SingleOrDefault(t=>t.Id==id&&!t.IsPulseTool)??throw new ArgumentException("请选择工具。");
            if(!automatic&&measurementMode is not null){if(measurementMode is not("第一峰值" or "最大值"))throw new ArgumentException("测试模式无效。");tool.TestMode=measurementMode;}
            var match=Regex.Match(tool.Sensor,@"^CH([0-5])$",RegexOptions.IgnoreCase);
            var sensor=match.Success?store.LoadSensors().SingleOrDefault(s=>s.Channel==int.Parse(match.Groups[1].Value)):null;
            if(sensor is null)throw new ArgumentException("关联传感器未配置。");
            var channel=TorqueTestRun.Validate(tool,sensor);
            var folder=storage.DirectoryPath;
            if(automatic)Directory.CreateDirectory(folder);
            if (acquisition.ReadStatus().State == 3) throw new InvalidOperationException("当前处于 EtherCAT 诊断阶段，请先确认进入 OP 后再开始测量。");
            if(acquisition.ReadStatus().State!=1)
            {
                startedHere=true;var result=await acquisition.StartAcquisitionAsync();if(result!=0)throw new InvalidOperationException($"EtherCAT启动失败（{result}）。");
                if (acquisition.ReadStatus().State == 3) { startedHere=false; throw new InvalidOperationException("当前处于 EtherCAT 诊断阶段，请先确认进入 OP 后再开始测量。"); }
            }
            var deadline=Stopwatch.StartNew();
            while(deadline.Elapsed<TimeSpan.FromSeconds(10))
            {var snapshot=acquisition.ReadStatus();if(snapshot.State==1&&snapshot.TimestampNs!=0&&(snapshot.ReadyMask&(1u<<channel))!=0)break;await Task.Delay(50);}
            var actual=await hardware.ReadCalibrationInputAsync(channel);
            if(!actual.MatchesCalibration(sensor))
                throw new InvalidOperationException("EtherCAT参数与传感器档案不一致，请重新确认并标定。");
            acquisition.RequireFeature(LicenseFeatures.TorqueTest);
            Interlocked.Exchange(ref lastReceived,Stopwatch.GetTimestamp());
            if(installSession is null)run.Start(tool,sensor,automatic,folder);
            else installSession(unit=>run.Start(tool,sensor,automatic,folder,unit));
        }
        catch{if(startedHere&&acquisition.Hardware is { } hardware)try{await hardware.StopAsync();}catch(Exception e){Console.Error.WriteLine(e);}throw;}
        finally{commands.Release();}
    }
    public void Command(string command){switch(command){case "stop":run.Stop();break;case "clear":run.Clear();break;case "pause":run.Pause();break;case "resume":acquisition.RequireFeature(LicenseFeatures.TorqueTest);run.Resume();break;case "retry":run.RetrySave(acquisition.AuthorizationError(LicenseFeatures.TorqueTest) is null);break;default:throw new ArgumentException("操作无效。");}}
    public void Dispose(){acquisition.SampleReceived-=Capture;watchdog.Dispose();run.Dispose();}
}
