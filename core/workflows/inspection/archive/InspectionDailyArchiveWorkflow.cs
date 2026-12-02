using System.Globalization;
using System.Text.Json;
using ClosedXML.Excel;
using Nl.Torque.Models;
using Nl.Torque.Services;

public sealed class InspectionDailyArchiveWorkflow(InspectionResultStore inspections, CurveStorageSettings settings, ToolStore store)
{
    public void Publish(IEnumerable<DateTime> dates)
    {
            foreach(var date in dates.Distinct())
            {
                var rows=inspections.LoadPassedForDate(date);var bytes=InspectionExcelService.Export(rows, store.LoadSensors(), store.LoadTools().ToDictionary(t => t.Id));
                var dir=settings.InspectionDirectory;Directory.CreateDirectory(dir);
                var target=Path.Combine(dir,$"每日工具点检_{date:yyyyMMdd}.xlsx");var temp=target+"."+Guid.NewGuid().ToString("N")+".tmp";
                try{using(var file=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None)){file.Write(bytes);file.Flush(true);}using(var file=File.OpenRead(temp))using(var book=new XLWorkbook(file)){if(book.Worksheets.Count==0)throw new InvalidDataException("点检表回读失败。");}File.Move(temp,target,true);}finally{if(File.Exists(temp))File.Delete(temp);}
            }
    }
}
