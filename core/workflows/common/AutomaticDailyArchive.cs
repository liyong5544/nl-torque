using System.Globalization;
using System.Text.Json;
using ClosedXML.Excel;
using Nl.Torque.Models;
using Nl.Torque.Services;

// The database remains the source of truth; expiry removes only published automatic-test CSV files.
public sealed class AutomaticDailyArchive : IDisposable
{
    readonly ToolStore store;
    readonly CurveStorageSettings settings;
    readonly Func<bool> busy;
    readonly InspectionResultStore inspections;
    DateTime observedDate=DateTimeOffset.UtcNow.ToOffset(BeijingClock.Offset).Date;
    DateTime? pendingDate;
    readonly object runLock=new();
    readonly Timer timer;
    int running;
    string status = "等待归档检查";
    public string Status => Volatile.Read(ref status);
    public AutomaticDailyArchive(ToolStore store, CurveStorageSettings settings, string storePath, Func<bool> busy)
    {
        this.store=store; this.settings=settings; this.busy=busy; inspections=new InspectionResultStore(storePath);
        timer=new Timer(_=>Tick(),null,TimeSpan.FromSeconds(15),TimeSpan.FromSeconds(30));
    }
    public void RequestCheck(){Volatile.Write(ref status,"等待归档检查");timer.Change(TimeSpan.FromSeconds(1),TimeSpan.FromSeconds(30));}
    void Tick(){var today=DateTimeOffset.UtcNow.ToOffset(BeijingClock.Offset).Date;if(today!=observedDate){pendingDate=observedDate;observedDate=today;}if(status=="等待归档检查"||pendingDate.HasValue)Run();}
    public void RunForShutdown(){lock(runLock){RunCore(true);}}
    void Run(){lock(runLock){RunCore(false);}}
    void RunCore(bool shuttingDown)
    {
        if(Interlocked.Exchange(ref running,1)!=0)return;
        try
        {
            if(!shuttingDown&&busy()){Volatile.Write(ref status,"等待归档检查");return;}
            store.Initialize();var root=settings.DirectoryPath;Directory.CreateDirectory(root);
            var today=DateTimeOffset.UtcNow.ToOffset(BeijingClock.Offset).Date;
            var productArchive = new TorqueDailyArchiveWorkflow(store, settings);
            var archived = productArchive.Publish();
            new InspectionDailyArchiveWorkflow(inspections, settings, store).Publish([today, pendingDate ?? today]);
            pendingDate = null;
            productArchive.ApplyRetention(today, archived);
            Volatile.Write(ref status,$"上次检查：{DateTimeOffset.UtcNow.ToOffset(BeijingClock.Offset):yyyy-MM-dd HH:mm:ss}");
        }catch(Exception e){Volatile.Write(ref status,"归档检查失败："+e.Message);Console.Error.WriteLine(e);}
        finally{Volatile.Write(ref running,0);}
    }
    public void Dispose(){timer.Dispose();RunForShutdown();}
}
