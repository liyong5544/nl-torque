using System.Text.Json;
using Nl.Torque.Models;
using Nl.Torque.Services;

internal static class TorquePersistenceChecks
{
    internal static async Task Run()
    {
        var root=Path.Combine(Path.GetTempPath(),"nl-torque-persistence-"+Guid.NewGuid().ToString("N"));
        try
        {
            var store=new ToolStore(Path.Combine(root,"database"),()=>{});store.Initialize();
            var sensor=new TorqueSensorProfile{Channel=0,RatedOutput=2,CalibrationDate=BeijingClock.Today,CalibrationValidUntil=BeijingClock.Today.AddDays(30)};
            var tool=store.SaveTool(new ToolRecord{Name="自动工具",SerialNumber="AUTO1",Type="数显扳手",Sensor="CH0",Target=100,Threshold=20,LowerLimit=97,UpperLimit=103,FilterWindowSize=1,MeasurementDurationMs=100,TestMode="最大值"});
            TestSampleSnapshot snapshot=new(){State=1,Ft6AReadyMask=1,MainCycleUs=1000,TimestampNs=1_000_000};
            using var run=new TorqueTestRun(store,Path.Combine(root,"spool"),()=>snapshot,()=>true);
            void Sample(double value){snapshot.TimestampNs+=1_000_000;snapshot.Fx=value;run.OnSample(snapshot);}
            void Measure(double peak){Sample(peak);for(var i=0;i<100;i++)Sample(0);}
            var archive=Path.Combine(root,"curve");run.Start(tool,sensor,true,archive);
            Measure(100);await Wait(()=>run.Status.LastResult?.Id>0,"第1次保存");await Task.Delay(30);
            Measure(130);await Wait(()=>run.Status.LastResult?.ResultValue==130,"第2次保存");await Task.Delay(30);
            if(!run.Status.Running||store.CountHistory(category:"torque")!=2)throw new Exception("自动连续测量或数据库写入失败");
            foreach(var result in store.QueryHistory(category:"torque"))
            {
                var samples=store.LoadTestSamples(result.Id)!;if(samples.Length!=101||samples[0]!=result.ResultValue||samples.Skip(1).Any(v=>v!=0))throw new Exception("完整曲线数据库回读失败");
                if(result.TestOrigin!=TestRecord.AutomaticOrigin)throw new Exception("自动测试来源未保存");
            }
            if(!store.QueryHistory(category:"torque").Any(r=>r.Result=="不合格"))throw new Exception("普通测试必须保留不合格记录");
            var resultFiles=Directory.GetFiles(archive,"result.json",SearchOption.AllDirectories);
            if(resultFiles.Length!=2)throw new Exception("结果文件数量错误");
            foreach(var file in resultFiles)
            {
                using var json=JsonDocument.Parse(File.ReadAllText(file));var record=json.RootElement.GetProperty("record");
                if(record.GetProperty("Id").GetInt64()<=0||json.RootElement.GetProperty("unit").GetString()!="N·m")throw new Exception("归档元数据无效");
                var csv=File.ReadAllLines(Path.Combine(Path.GetDirectoryName(file)!,"curve.csv"));if(csv.Length!=102)throw new Exception("CSV未保存全部采样点");
            }
            run.Stop();
            var blocked=Path.Combine(root,"blocked-archive");run.Start(tool,sensor,true,blocked);Directory.Delete(blocked);File.WriteAllText(blocked,"unwritable");
            Measure(101);await Wait(()=>run.Status.Phase=="save-failed","保存失败状态");
            if(store.CountHistory(category:"torque")!=2)throw new Exception("文件保存失败时不应宣称完成保存");
            File.Delete(blocked);run.RetrySave();await Wait(()=>run.Status.LastResult?.ResultValue==101,"失败重试");await Task.Delay(30);
            var latest=run.Status.LastResult!;new TorqueResultPersistence(store,blocked,tool).Save(latest,store.LoadTestSamples(latest.Id)!);
            if(store.CountHistory(category:"torque")!=3||Directory.GetFiles(blocked,"result.json",SearchOption.AllDirectories).Length!=1)throw new Exception("保存重试重复记录");
            run.Stop();run.Start(tool,sensor,false,archive);Sample(5);
            if(run.Status.Curve.Length!=1||run.Status.Curve[0]!=5||run.Status.LastResult is not null||store.CountHistory(category:"torque")!=3)throw new Exception("手动开始后门槛前应立即输出曲线且不记录");
            Console.WriteLine("PASS 手动开始后门槛前实时曲线，不入库");
            Measure(99);await Wait(()=>run.Status.LastResult?.ResultValue==99&&!run.Status.Running,"手动单次结束");
            if(store.CountHistory(category:"torque")!=3||run.Status.LastResult?.Id!=0||Directory.GetFiles(archive,"result.json",SearchOption.AllDirectories).Length!=2)throw new Exception("手动不应写数据库或正式曲线归档");
            Sample(110);if(store.CountHistory(category:"torque")!=3)throw new Exception("手动意外自动重复");
            run.DeleteCurrent(0);
            if(run.Status.LastResult is not null || store.CountHistory(category:"torque")!=3)throw new Exception("清除未保存的手动结果不能删除历史");
            run.Select(tool,false,archive);
            if(run.Status.LastResult?.ResultValue!=101||run.Status.Curve.Length==0||run.Status.Recent.Length!=3)throw new Exception("选工具后历史散点与最近曲线未恢复");
            run.Clear();if(run.Status.LastResult is not null||run.Status.Curve.Length!=0||store.CountHistory(category:"torque")!=3)throw new Exception("清除误删数据库或未清空显示");
            run.Select(tool,false,archive);var deletion=run.Status.LastResult!.Id;
            try{run.DeleteCurrent(deletion+100);throw new Exception("未拦截过期删除");}catch(InvalidOperationException){}
            run.DeleteCurrent(deletion);
            if(store.CountHistory(category:"torque")!=2||run.Status.Curve.Length!=0||Directory.GetFiles(archive,"result.json",SearchOption.AllDirectories).Length!=2)throw new Exception("删除当前数据库记录或归档保留错误");
            run.Start(tool,sensor,true,archive);Sample(110);run.Pause();run.DeleteCurrent(0);
            if(run.Status.Running||store.CountHistory(category:"torque")!=2||run.Status.Curve.Length!=0)throw new Exception("删除未完成测量不应影响已保存记录");
            var manualDestination=Path.Combine(root,"manual-not-an-archive");File.WriteAllText(manualDestination,"blocked");
            run.Start(tool,sensor,false,manualDestination);Measure(99);await Wait(()=>run.Status.LastResult?.ResultValue==99&&!run.Status.Running,"手动显示不依赖正式归档目录");
            if(store.CountHistory(category:"torque")!=2||!File.Exists(manualDestination))throw new Exception("手动模式不应创建或修改正式归档");
            await PreviewAlignmentChecks(root,store,sensor,tool);
            Console.WriteLine("PASS 选工具恢复最近曲线/散点、清除仅清界面、删除当前记录及数据库波形、取消未保存测量、删除身份校验");
            Console.WriteLine("PASS 自动连续结果+完整曲线数据库回读、合格/不合格保存、CSV+JSON归档、保存故障与幂等重试、手动单次结束且不入库/不归档");
        }
        finally{Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();if(Directory.Exists(root))Directory.Delete(root,true);}
    }
    private static async Task PreviewAlignmentChecks(string root,ToolStore store,TorqueSensorProfile sensor,ToolRecord tool)
    {
        var archive=Path.Combine(root,"preview-archive");
        TestSampleSnapshot snapshot=new(){State=1,Ft6AReadyMask=1,MainCycleUs=100,TimestampNs=1_000_000};
        using var run=new TorqueTestRun(store,Path.Combine(root,"preview-spool"),()=>snapshot,()=>true);
        var rawTorque=new List<double>();var rawAngles=new List<double?>();
        static double? Angle(double torque)=>torque==0?null:torque==21?0:torque*10;
        void Sample(double torque,bool record=false)
        {
            snapshot.TimestampNs+=100_000;snapshot.Fx=torque;snapshot.AngleDegrees=Angle(torque);
            if(record){rawTorque.Add(torque);rawAngles.Add(snapshot.AngleDegrees);}
            run.OnSample(snapshot);
        }
        static void Aligned(TorqueRunSnapshot status,string name)
        {
            if(status.Curve.Length!=status.AngleCurve.Length)throw new Exception(name+" 曲线长度不一致");
            for(var i=0;i<status.Curve.Length;i++)
                if(status.AngleCurve[i]!=Angle(status.Curve[i]))throw new Exception(name+" 扭矩角度索引不一致 "+i);
        }
        var initialCount=store.CountHistory(category:"torque");
        run.Start(tool,sensor,true,archive);
        Sample(21,true);
        for(var i=1;i<12001;i++)Sample(22+i%7,true);
        Aligned(run.Status,"自动多次压缩");
        if(run.Status.Curve.Length>4000||run.Status.Curve.Length>=rawTorque.Count||run.Status.AngleCurve[0]!=0)throw new Exception("自动压缩或零角度错误");
        run.Pause();var beforePause=run.Status;
        for(var i=0;i<50;i++)Sample(29);
        if(run.Status.Curve.Length!=beforePause.Curve.Length)throw new Exception("暂停期间自动曲线变化");
        run.Resume();
        Sample(60,true);
        for(var i=0;i<1000;i++)Sample(0,true);
        await Wait(()=>run.Status.HasCurrentResult&&run.Status.LastResult?.ResultValue==60,"预览对齐自动结果");
        var completed=run.Status;Aligned(completed,"自动完成");
        if(completed.PeakPlotIndex is not { } automaticPeak||automaticPeak!=12001/4||completed.PeakValue!=60)throw new Exception($"自动峰值压缩索引错误: index={completed.PeakPlotIndex}, value={completed.PeakValue}, result={completed.LastResult?.ResultValue}, valid={completed.LastResult?.PeakValid}, length={completed.Curve.Length}");
        var automaticRecordId=completed.LastResult!.Id;
        var stored=store.LoadTestSamples(automaticRecordId)!;
        var paired=new MeasurementCurveStore(archive).QueryTorque([automaticRecordId]).Single();
        if(!stored.SequenceEqual(rawTorque)||!paired.TorqueSamples.SequenceEqual(rawTorque)||!paired.AngleSamples.SequenceEqual(rawAngles))throw new Exception("预览压缩不应影响原始扭矩或角度持久化");
        run.Stop();run.Clear();
        if(run.Status.Curve.Length!=0||run.Status.AngleCurve.Length!=0)throw new Exception("清除后角度残留");

        run.Start(tool,sensor,false,archive);
        for(var i=0;i<9000;i++)Sample(1+i%2);
        Aligned(run.Status,"手动长预触发");
        run.Pause();beforePause=run.Status;
        for(var i=0;i<50;i++)Sample(2);
        if(run.Status.Curve.Length!=beforePause.Curve.Length||run.Status.AngleCurve.Length!=beforePause.AngleCurve.Length)throw new Exception("暂停期间手动曲线变化");
        run.Resume();Sample(60);
        for(var i=0;i<1000;i++)Sample(0);
        await Wait(()=>run.Status.LastResult is not null&&!run.Status.Running,"手动长预触发完成");
        completed=run.Status;Aligned(completed,"手动完成");
        if(completed.PeakPlotIndex is not { } manualPeak||manualPeak!=9000/4||completed.PeakValue!=60)throw new Exception("手动长预触发峰值映射错误");
        if(store.CountHistory(category:"torque")!=initialCount+1||completed.LastResult!.Id!=0)throw new Exception("手动预览不得入库");
        run.Clear();if(run.Status.Curve.Length!=0||run.Status.AngleCurve.Length!=0)throw new Exception("手动清除后角度残留");
        run.Select(tool,false,archive);
        var history=run.Status;Aligned(history,"选工具后历史配对曲线");
        var step=Math.Max(1,(int)Math.Ceiling(rawTorque.Count/2000d));
        var indexes=Enumerable.Range(0,rawTorque.Count).Where(i=>i%step==0).ToList();
        if(rawTorque.Count>1&&(rawTorque.Count-1)%step!=0)indexes.Add(rawTorque.Count-1);
        if(!history.Curve.SequenceEqual(indexes.Select(i=>rawTorque[i]))||
            !history.AngleCurve.SequenceEqual(indexes.Select(i=>rawAngles[i])))throw new Exception("选工具后历史配对曲线采样索引错误");
        var missing=Path.Combine(root,"missing-curve-directory");
        run.Select(tool,false,missing);
        history=run.Status;
        if(!history.Curve.SequenceEqual(indexes.Select(i=>rawTorque[i]))||history.AngleCurve.Length!=history.Curve.Length||
            history.AngleCurve.Any(a=>a is not null)||Directory.Exists(missing))throw new Exception("缺少曲线库时应回退扭矩和空角度且不创建目录");
        var noRecord=Path.Combine(root,"curve-without-record");
        new MeasurementCurveStore(noRecord).SaveTorque(automaticRecordId+10000,Guid.NewGuid().ToString("N"),[1d],[2d],1000,DateTimeOffset.UtcNow);
        run.Select(tool,false,noRecord);
        history=run.Status;
        if(!history.Curve.SequenceEqual(indexes.Select(i=>rawTorque[i]))||history.AngleCurve.Length!=history.Curve.Length||
            history.AngleCurve.Any(a=>a is not null))throw new Exception("旧记录没有角度曲线时应回退扭矩和空角度");
        var mismatch=Path.Combine(root,"curve-with-wrong-record");
        new MeasurementCurveStore(mismatch).SaveTorque(automaticRecordId,Guid.NewGuid().ToString("N"),[1d],[2d],1000,DateTimeOffset.UtcNow);
        run.Select(tool,false,mismatch);
        history=run.Status;
        if(!history.Curve.SequenceEqual(indexes.Select(i=>rawTorque[i]))||history.AngleCurve.Length!=history.Curve.Length||
            history.AngleCurve.Any(a=>a is not null))throw new Exception("同 ID 不同波形不应误配角度");
        var other=store.SaveTool(new ToolRecord{Name="预览切换工具",SerialNumber="PREVIEW2",Type="数显扳手",Sensor="CH0",Target=100,Threshold=20,LowerLimit=97,UpperLimit=103,FilterWindowSize=1,MeasurementDurationMs=100,TestMode="最大值"});
        run.Select(other,false,archive);
        if(run.Status.Curve.Length!=0||run.Status.AngleCurve.Length!=0)throw new Exception("换工具后曲线残留");
        Console.WriteLine("PASS 扭矩角度配对、多次压缩、空值与零值、长预触发、暂停恢复、峰值映射、清理及原始样本持久化");
    }
    private static async Task Wait(Func<bool> condition,string name){var deadline=DateTime.UtcNow.AddSeconds(8);while(!condition()){if(DateTime.UtcNow>deadline)throw new Exception(name);await Task.Delay(10);}}
}
