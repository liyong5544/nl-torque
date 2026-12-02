using Nl.Torque.Models;
using Nl.Torque.Services;

internal static class SessionPeakRulesChecks
{
    internal static async Task Run()
    {
        CheckJudgement();
        var directory=Path.Combine(Path.GetTempPath(),"nl-peak-rules-"+Guid.NewGuid().ToString("N"));
        try
        {
            var snapshot=new TestSampleSnapshot{Ft6AReadyMask=1,MainCycleUs=1000};
            var sensor=new TorqueSensorProfile{Channel=0,CalibrationSlope=1};
            var tool=new ToolRecord{Id=1,Target=100,Threshold=20,LowerLimit=97,UpperLimit=103,Sensor="CH0",TestMode="最大值",FilterWindowSize=1};
            var records=new List<TestRecord>();
            using var session=new TestSessionService((r,_)=>records.Add(r),()=>[sensor],()=>true,()=>snapshot,directory);
            void Sample(double v){snapshot.TimestampNs+=1_000_000;snapshot.Fx=v;session.OnSample(snapshot);}
            void Release(int n){for(var i=0;i<n;i++)Sample(0);}
            session.SelectTool(tool);if(!session.TryStart(out var reason))throw new Exception(reason);
            Sample(20);if(session.SampleCount!=0)throw new Exception("等于门槛不应触发");
            tool.Threshold=500;Sample(100);if(session.SampleCount==0)throw new Exception("门槛应冻结为20");
            Release(199);if(session.State!=TestSessionState.Running)throw new Exception("提前结束");
            Sample(20);Release(199);if(session.State!=TestSessionState.Running)throw new Exception("低于门槛需连续200ms");
            Release(1);await session.DrainAsync();if(!records[^1].PeakValid||records[^1].ResultValue!=100)throw new Exception("最大值结果");
            tool.Threshold=20;session.SelectTool(tool);session.TryStart(out _);Sample(50);Release(200);await session.DrainAsync();
            if(records[^1].PeakValid||records[^1].ResultValue!=50||records[^1].PeakError!="未达到有效峰值门槛"||records[^1].Result!="不合格")throw new Exception("50%边界无效标记");
            tool.TestMode="第一峰值";
            foreach(var sensitivity in new[]{.025,.05,.10})
            {
                session.SelectTool(tool);session.TryStart(out _,peakSensitivity:sensitivity);Sample(100);Sample(94);Sample(100);Release(200);await session.DrainAsync();
                if(records[^1].PeakValid!=(sensitivity<.10))throw new Exception("灵敏度未传递");
            }
            session.SelectTool(tool);session.TryStart(out _);Sample(100);Sample(10);Sample(96);Release(199);
            if(session.ResultPoint is not null)throw new Exception("第一峰值不应在测量结束前确认");
            Release(1);await session.DrainAsync();if(records[^1].ResultValue!=100||!records[^1].PeakValid)throw new Exception("结束后全段第一峰值搜索");
            var inspectionTool=tool.Copy();inspectionTool.InspectionEnabled=true;inspectionTool.ProductionLine="A";inspectionTool.LowerLimit=0;inspectionTool.UpperLimit=100;
            var workflow=new InspectionWorkflow(inspectionTool,new InspectionResultStore(directory));
            workflow.AcceptCompleted(new TestRecord{ToolId=tool.Id,ResultValue=40,Result="不合格",PeakValid=false});
            if(workflow.Status.Passed!=0||workflow.Status.Attempts!=1)throw new Exception("无效峰值不应累计合格");
            // Angle samples are a waveform, not a defined measured-angle result.
            // Until the driver supplies a result, even populated samples cannot pass angle judgement.
            TestRecord? angleRecord=null;
            using(var angleSession=new TestSessionService((r,_)=>angleRecord=r,()=>[sensor],()=>true,()=>snapshot,directory))
            {
                var angleTool=tool.Copy();angleTool.TestMode="最大值";
                angleTool.AngleTargetDegrees=100;angleTool.AngleTolerancePercent=3;
                angleSession.SelectTool(angleTool);
                if(!angleSession.TryStart(out reason,1))throw new Exception(reason);
                snapshot.TimestampNs+=1_000_000;snapshot.Fx=100;snapshot.AngleDegrees=100;angleSession.OnSample(snapshot);
                snapshot.TimestampNs+=1_000_000;snapshot.Fx=0;snapshot.AngleDegrees=100;angleSession.OnSample(snapshot);
                await angleSession.DrainAsync();
                if(angleSession.AngleSamples.Count==0 || angleSession.AngleSamples.Any(a=>a!=100) ||
                    angleRecord?.MeasuredAngleDegrees is not null || angleRecord?.Result!="角度未判定")
                    throw new Exception("角度样本不应被擅自当作实测角度");
                snapshot.AngleDegrees=null;
            }
            // The live unit applies at judgement, not when the run starts. A failed
            // persistence attempt keeps its original judgement when retried.
            var persistAttempt=0;
            TestRecord? retryRecord=null;
            using(var retrySession=new TestSessionService((r,_)=>{
                retryRecord=r;
                if(++persistAttempt==1)throw new IOException("simulated save failure");
            },()=>[sensor],()=>true,()=>snapshot,directory))
            {
                var boundaryTool=tool.Copy();boundaryTool.TestMode="最大值";boundaryTool.LowerLimit=97;boundaryTool.UpperLimit=103;
                retrySession.SelectTool(boundaryTool);
                retrySession.SetJudgementUnit(true);
                if(!retrySession.TryStart(out reason,1))throw new Exception(reason);
                snapshot.TimestampNs+=1_000_000;snapshot.Fx=103.0005;retrySession.OnSample(snapshot);
                retrySession.SetJudgementUnit(false);
                snapshot.TimestampNs+=1_000_000;snapshot.Fx=0;retrySession.OnSample(snapshot);
                try{await retrySession.DrainAsync();throw new Exception("应模拟保存失败");}catch(IOException){}
                if(retryRecord?.Result!="合格"||retryRecord.JudgementUsesKgfCentimetres!=false)
                    throw new Exception("测量中切换单位未影响判定");
                retrySession.SetJudgementUnit(true);
                if(!retrySession.TryRetrySave(out reason))throw new Exception(reason);
                await retrySession.DrainAsync();
                if(persistAttempt!=2||retryRecord?.Result!="合格"||retryRecord.JudgementUsesKgfCentimetres!=false)
                    throw new Exception("保存重试不应改变已冻结判定");
            }
            Console.WriteLine("PASS 新规则会话：严格触发、固定门槛、连续200ms、50%有效性、三档灵敏度、结束后搜索、无效峰不计合格、单位及角度判定");
        }
        finally {Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();if(Directory.Exists(directory))Directory.Delete(directory,true);}
    }

    private static void CheckJudgement()
    {
        void Check(bool condition, string message) { if(!condition)throw new Exception(message); }
        var kgfEpsilon=TorqueJudgement.EpsilonNm(true);
        Check(kgfEpsilon==.001*TorqueUnits.NewtonMetresPerKgfCentimetre && TorqueJudgement.EpsilonNm(false)==.001,"单位容差");
        foreach(var epsilon in new[]{.001,kgfEpsilon})
        {
            Check(TorqueJudgement.IsWithinLimits(97-epsilon,97,103,epsilon),"下边界包含容差");
            Check(TorqueJudgement.IsWithinLimits(103+epsilon,97,103,epsilon),"上边界包含容差");
            Check(!TorqueJudgement.IsWithinLimits(97-epsilon-1e-7,97,103,epsilon),"低于容差");
            Check(!TorqueJudgement.IsWithinLimits(103+epsilon+1e-7,97,103,epsilon),"高于容差");
        }
        Check(!TorqueJudgement.IsWithinLimits(double.NaN,0,1,0) &&
            !TorqueJudgement.IsWithinLimits(0,double.NegativeInfinity,1,0) &&
            !TorqueJudgement.IsWithinLimits(0,0,double.PositiveInfinity,0) &&
            !TorqueJudgement.IsWithinLimits(0,0,1,double.NaN) &&
            !TorqueJudgement.IsWithinLimits(0,0,1,-1) &&
            !TorqueJudgement.IsWithinLimits(0,1,0,0),"非法数值和上下限不可通过");
        var record=new TestRecord{ResultValue=-103.0005,TorqueLowerLimit=97,TorqueUpperLimit=103,PeakValid=true};
        Check(TorqueJudgement.Evaluate(record,false)=="合格" && TorqueJudgement.Evaluate(record,true)=="不合格","方向和单位容差");
        record.ResultValue=100;record.AngleTargetDegrees=100;record.AngleTolerancePercent=3;
        Check(TorqueJudgement.Evaluate(record,false)=="角度未判定","缺实测角度");
        record.MeasuredAngleDegrees=double.NaN;
        Check(TorqueJudgement.Evaluate(record,false)=="角度未判定","非有限角度");
        foreach(var angle in new[]{96.999,103.001})
        {record.MeasuredAngleDegrees=angle;Check(TorqueJudgement.Evaluate(record,false)=="合格","角度容差包含边界");}
        record.MeasuredAngleDegrees=103.0011;
        Check(TorqueJudgement.Evaluate(record,false)=="不合格","角度越界");
        record.MeasuredAngleDegrees=100;record.ResultValue=104;
        Check(TorqueJudgement.Evaluate(record,false)=="不合格","扭矩与角度联合");
        record.AngleTolerancePercent=null;
        Check(TorqueJudgement.Evaluate(record,false)=="角度未判定","不完整角度配置");
        record.PeakValid=false;
        Check(TorqueJudgement.Evaluate(record,false)=="不合格" && TorqueJudgement.Evaluate(record,false,"采集异常")=="采集异常","采集异常及无效峰优先");
        record.PeakValid=true;record.AngleTargetDegrees=record.AngleTolerancePercent=null;record.ResultValue=double.PositiveInfinity;
        Check(TorqueJudgement.Evaluate(record,false)=="不合格","无效扭矩");
    }
}
