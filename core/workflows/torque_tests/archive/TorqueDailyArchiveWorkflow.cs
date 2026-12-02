using System.Globalization;
using System.Text.Json;
using ClosedXML.Excel;
using Nl.Torque.Models;
using Nl.Torque.Services;

public sealed class TorqueDailyArchiveWorkflow(ToolStore store, CurveStorageSettings settings)
{
    public HashSet<(long Id, DateTime Date)> Publish()
    {
        store.Initialize();
        var archived = new HashSet<(long Id, DateTime Date)>();
            foreach(var date in store.ListHistoryDates().Select(d=>d.Date).Distinct().Order())
            {
                var from=new DateTimeOffset(date,BeijingClock.Offset);
                var records=store.QueryHistory(limit:1_048_576,startedFrom:from,startedBefore:from.AddDays(1)).Where(r=>r.IsAutomaticTest).OrderBy(r=>r.StartedAt).ThenBy(r=>r.Id).ToList();
                if(records.Count==0)continue;
                if(records.Count>1_048_575)throw new InvalidOperationException("单日记录超过 Excel 容量，未执行归档和清理。");
                var dir=settings.ProductDirectory;Directory.CreateDirectory(dir);
                var target=Path.Combine(dir,$"测量记录_{date:yyyy-MM-dd}.xlsx");var temp=target+"."+Guid.NewGuid().ToString("N")+".tmp";
                try{
                    using(var stream=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){stream.Write(BusinessTableWriter.Write(TorqueResultTableWorkflow.Build(records, store.LoadTools().ToDictionary(t => t.Id), store.LoadSensors())));stream.Flush(true);}
                    using(var read=File.OpenRead(temp))using(var book=new XLWorkbook(read)){var sheet=book.Worksheet("普通测试");if((sheet.LastRowUsed()?.RowNumber()??0)!=records.Count+1)throw new InvalidDataException("每日表格回读校验失败。");}
                    File.Move(temp,target,true);
                    foreach(var record in records)archived.Add((record.Id,date));
                }finally{if(File.Exists(temp))File.Delete(temp);}
            }
        return archived;
    }
    public void ApplyRetention(DateTime today, HashSet<(long Id, DateTime Date)> archived)
    {
        var root = settings.DirectoryPath; Directory.CreateDirectory(root);
            // Delete only matching regular files from known date/GUID directories whose committed metadata identifies an automatic test.
            var cutoff=today.AddDays(-settings.RetentionDays);
            foreach(var dateDir in Directory.EnumerateDirectories(root))
            {
                if((File.GetAttributes(dateDir)&FileAttributes.ReparsePoint)!=0||!DateTime.TryParseExact(Path.GetFileName(dateDir),"yyyy-MM-dd",CultureInfo.InvariantCulture,DateTimeStyles.None,out var date)||date.Date>cutoff)continue;
                foreach(var item in Directory.EnumerateDirectories(dateDir))
                {
                    if((File.GetAttributes(item)&FileAttributes.ReparsePoint)!=0||!Guid.TryParseExact(Path.GetFileName(item),"N",out _))continue;
                    var meta=Path.Combine(item,"result.json");var curve=Path.Combine(item,"curve.csv");
                    if(!File.Exists(meta)||!File.Exists(curve)||(File.GetAttributes(meta)&FileAttributes.ReparsePoint)!=0||(File.GetAttributes(curve)&FileAttributes.ReparsePoint)!=0)continue;
                    try{
                        using var json=JsonDocument.Parse(File.ReadAllBytes(meta));var record=json.RootElement.GetProperty("record");
                        if(record.GetProperty("TestOrigin").GetString()!=TestRecord.AutomaticOrigin||record.GetProperty("RecordingKey").GetString()!=Path.GetFileName(item)||!record.TryGetProperty("Id",out var id)||id.GetInt64()<=0||!archived.Contains((id.GetInt64(),date.Date)))continue;
                        File.Delete(curve);
                    }catch(JsonException){continue;}catch(KeyNotFoundException){continue;}
                }
            }
    }
}
