using Microsoft.Data.Sqlite;
using Nl.Torque.Models;
using Nl.Torque.Services;

internal static class ToolParametersChecks
{
    internal static async Task Run()
    {
        var root=Path.Combine(Path.GetTempPath(),"nl-tool-params-"+Guid.NewGuid().ToString("N"));
        try
        {
            var store=new ToolStore(root,()=>{});store.Initialize();
            var sensor=new TorqueSensorProfile{Channel=0,RatedOutput=2,CalibrationSlope=1};store.SaveSensor(sensor);
            var tool=store.SaveTool(new ToolRecord{Name="参数检查",SerialNumber="P1",Sensor="CH0",Type="数显扳手",Target=100,Threshold=20,LowerLimit=97,UpperLimit=103,TestMode="第一峰值",FilterWindowSize=1});
            if(tool.PeakSensitivity!=.05||tool.MeasurementDurationMs!=200)throw new Exception("默认参数错误");
            foreach(var duration in new[]{100,200,500})foreach(var sensitivity in new[]{.025,.05,.10})
            {
                tool.MeasurementDurationMs=duration;tool.PeakSensitivity=sensitivity;store.SaveTool(tool);
                var reader=new ToolStore(root,()=>{});reader.Initialize();var loaded=reader.LoadTools().Single(t=>t.Id==tool.Id);
                if(loaded.MeasurementDurationMs!=duration||loaded.PeakSensitivity!=sensitivity)throw new Exception("数据库参数未持久化");
                TestRecord? saved=null;TestSampleSnapshot snapshot=new(){Ft6AReadyMask=1,MainCycleUs=1000};
                using var session=new TestSessionService((r,_)=>saved=r,()=>[sensor],()=>true,()=>snapshot,Path.Combine(root,"spool"));
                session.SelectTool(loaded);if(!session.TryStart(out var reason))throw new Exception(reason);
                void Sample(double v){snapshot.TimestampNs+=1_000_000;snapshot.Fx=v;session.OnSample(snapshot);}
                Sample(100);Sample(94);Sample(100);
                for(var i=0;i<duration-1;i++)Sample(0);
                if(session.State!=TestSessionState.Running)throw new Exception("持续时间未读取工具参数");
                Sample(0);await session.DrainAsync();
                if(saved is null||saved.PeakValid!=(sensitivity<.10))throw new Exception("灵敏度未读取工具参数");
            }
            tool.MeasurementDurationMs=123;
            try{store.SaveTool(tool);throw new Exception("非法持续时间未拒绝");}catch(ArgumentException){}
            tool.MeasurementDurationMs=200;tool.PeakSensitivity=.03;
            try{store.SaveTool(tool);throw new Exception("非法灵敏度未拒绝");}catch(ArgumentException){}
            SqliteConnection.ClearAllPools();
            using (var connection = new SqliteConnection($"Data Source={Path.Combine(store.DataDirectory, "catalog.db")};Pooling=False"))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    ALTER TABLE tools DROP COLUMN measurement_duration_ms;
                    ALTER TABLE tools DROP COLUMN peak_sensitivity;
                    INSERT INTO tools (id,name,serial_number,type,sensor,test_mode,unit,threshold,target,tolerance,
                        upper_limit,lower_limit,calibration_days,calibration_date,created_at,invert_torque)
                    VALUES ($id,'旧工具','P1','数显扳手','CH0','第一峰值','N·m',20,100,3,103,97,180,
                        '2026-09-04','2026-09-04T00:00:00+08:00',0);
                    """;
                command.Parameters.AddWithValue("$id", tool.Id);
                command.ExecuteNonQuery();
            }
            foreach (var name in new[] { "tools.db", "tool-types.json", "calibration.json", "FILE-LAYOUT-READY" })
                File.Delete(Path.Combine(store.DataDirectory, name));
            var upgrade=new ToolStore(root,()=>{});upgrade.Initialize();var old=upgrade.LoadTools().Single(t=>t.Id==tool.Id);
            if(old.MeasurementDurationMs!=200||old.PeakSensitivity!=.05||old.Target!=100)throw new Exception("旧数据库默认值升级失败");
            Console.WriteLine("PASS 工具参数：默认200ms/5%、九种组合存取与实际测量结束/寻峰、非法值拦截、旧库默认值升级");
        }
        finally{SqliteConnection.ClearAllPools();if(Directory.Exists(root))Directory.Delete(root,true);}
    }
}
