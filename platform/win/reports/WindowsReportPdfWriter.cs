using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

internal sealed class WindowsReportPdfWriter : IReportPdfWriter
{
    public async Task<string> SaveAsync(PdfReportDocument document,string directory)
    {
        var executable=Path.Combine(AppContext.BaseDirectory,"windows-reports","Nl.Torque.WindowsReports.exe");
        if(!File.Exists(executable))throw new InvalidOperationException("Windows 报告组件未安装，请先构建并部署 platform/win/reports。");
        Directory.CreateDirectory(directory);var name=$"扭矩工具_报告_{DateTimeOffset.Now:yyyyMMdd_HHmmss}_{Guid.NewGuid():N}.pdf";
        var destination=Path.Combine(directory,name);var temporary=destination+".tmp";
        try{
            var options=new ProcessStartInfo(executable){UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardError=true,RedirectStandardOutput=true};
            using var process=Process.Start(options)??throw new InvalidOperationException("无法启动 Windows 报告组件。");
            var input=System.Text.Json.JsonSerializer.Serialize(new{path=temporary,unit=document.Unit,tool=document.Tool,sensor=document.Sensor,records=document.Records});
            await process.StandardInput.WriteAsync(input);process.StandardInput.Close();var stderr=process.StandardError.ReadToEndAsync();var stdout=process.StandardOutput.ReadToEndAsync();
            using var timeout=new CancellationTokenSource(TimeSpan.FromSeconds(120));try{await process.WaitForExitAsync(timeout.Token);}catch(OperationCanceledException){try{process.Kill(true);}catch{}throw new InvalidOperationException("报告生成超时。");}
            var message=await stderr;await stdout;if(process.ExitCode!=0||!File.Exists(temporary))throw new InvalidOperationException("报告生成失败："+message);
            using(var file=File.OpenRead(temporary)){var bytes=new byte[5];if(file.Read(bytes)!=5||Encoding.ASCII.GetString(bytes)!="%PDF-")throw new InvalidDataException("PDF 文件校验失败。");}
            File.Move(temporary,destination);return destination;
        }finally{if(File.Exists(temporary))File.Delete(temporary);}
    }
}
