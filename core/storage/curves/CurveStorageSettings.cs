using Nl.Torque.Acquisition;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Nl.Torque.Models;
using Nl.Torque.Services;
using Nl.Torque.Sensors;

public sealed class CurveStorageSettings
{
    private readonly string settingsPath;
    private readonly object gate=new();
    private string directory;
    private int retentionDays=30;
    private string productDirectory;
    private string inspectionDirectory;
    private readonly string dataRoot;
    public CurveStorageSettings(string settingsDirectory)
    {
        dataRoot=Path.GetFullPath(settingsDirectory);
        settingsPath=Path.Combine(dataRoot,"curve-storage.json");
        FolderSetting? saved=File.Exists(settingsPath)?JsonSerializer.Deserialize<FolderSetting>(File.ReadAllText(settingsPath)):null;
        retentionDays=saved?.RetentionDays is >=1 and <=30?saved.RetentionDays:30;
        directory=Path.Combine(dataRoot,"curve");
        productDirectory=Path.Combine(dataRoot,"扭矩工具");
        inspectionDirectory=Path.Combine(dataRoot,"点检");
        var marker=Path.Combine(dataRoot,"CURVES-IN-DATA-READY");
        if(!File.Exists(marker))
        {
            var root=FindProjectRoot();
            Migrate(saved?.Directory,Path.Combine(root,"data","curve"),directory);
            Migrate(saved?.ProductDirectory,Path.Combine(root,"data","扭矩工具"),productDirectory);
            PortableData.CopyDirectory(Path.Combine(root,"data","扭矩产品"),productDirectory);
            Migrate(saved?.InspectionDirectory,Path.Combine(root,"data","点检"),inspectionDirectory);
            if(!string.IsNullOrWhiteSpace(saved?.PulseDirectory))
                Migrate(saved.PulseDirectory,"",Path.Combine(dataRoot,"脉冲工具"));
            Directory.CreateDirectory(dataRoot);
            if(File.Exists(settingsPath)) File.Copy(settingsPath,settingsPath+".before-portable",true);
            Persist();
            File.WriteAllText(marker,"1");
        }
    }
    private void Migrate(string? configured,string fallback,string destination)
    {
        var source=string.IsNullOrWhiteSpace(configured)?fallback:
            Path.IsPathFullyQualified(configured)?configured:Path.Combine(dataRoot,configured);
        if(string.IsNullOrWhiteSpace(source)||Path.GetFullPath(source)==Path.GetFullPath(destination))return;
        if(!Directory.Exists(source))
        {
            // A copied data folder may already contain the data from an unavailable old drive.
            if(!string.IsNullOrWhiteSpace(configured)&&!Directory.Exists(destination))
                throw new DirectoryNotFoundException($"旧曲线目录不可访问，请先将数据复制到 {destination}：{source}");
            return;
        }
        PortableData.CopyDirectory(source,destination);
    }
    private void Persist()
    {
        Directory.CreateDirectory(dataRoot);
        var bytes=JsonSerializer.SerializeToUtf8Bytes(new FolderSetting(
            Path.GetRelativePath(dataRoot,directory),retentionDays,
            Path.GetRelativePath(dataRoot,productDirectory),Path.GetRelativePath(dataRoot,inspectionDirectory)));
        using(var stream=new FileStream(settingsPath+".tmp",FileMode.Create,FileAccess.Write,FileShare.None)){stream.Write(bytes);stream.Flush(true);}
        File.Move(settingsPath+".tmp",settingsPath,true);
    }
    public string DirectoryPath{get{lock(gate)return directory;}}
    public int RetentionDays{get{lock(gate)return retentionDays;}}
    public string ProductDirectory{get{lock(gate)return productDirectory;}}
    public string InspectionDirectory{get{lock(gate)return inspectionDirectory;}}
    public void Save(string path,int? days=null,string? product=null,string? inspection=null)
    {
        if(string.IsNullOrWhiteSpace(path)||path.Length>2048||!Path.IsPathFullyQualified(path))throw new ArgumentException("请输入本机完整文件夹路径。");
        if(days.HasValue && (days<1||days>30))throw new ArgumentException("保存时长须为 1 至 30 天。");
        // Fixed locations keep the complete station data portable as one directory.
        if(Path.GetFullPath(path)!=directory || product is not null&&Path.GetFullPath(product)!=productDirectory || inspection is not null&&Path.GetFullPath(inspection)!=inspectionDirectory)
            throw new ArgumentException("为支持整体迁移，保存目录固定在 data 内，不能单独更改。请迁移整个 data 文件夹。");
        lock(gate)
        {
            Directory.CreateDirectory(directory);Directory.CreateDirectory(productDirectory);Directory.CreateDirectory(inspectionDirectory);
            var previous=retentionDays;
            retentionDays=days??retentionDays;
            try{Persist();}catch{retentionDays=previous;throw;}
        }
    }

    private static string FindProjectRoot()
    {
        var configured=Environment.GetEnvironmentVariable("NL_V3_ROOT");
        if(!string.IsNullOrWhiteSpace(configured))return Path.GetFullPath(configured);
        foreach(var start in new[]{Directory.GetCurrentDirectory(),AppContext.BaseDirectory})
            for(var current=new DirectoryInfo(start);current is not null;current=current.Parent)
                if(Directory.Exists(Path.Combine(current.FullName,"core","devices"))&&Directory.Exists(Path.Combine(current.FullName,"web")))return current.FullName;
        return AppContext.BaseDirectory;
    }
    private sealed record FolderSetting(string Directory,int RetentionDays=30,string? ProductDirectory=null,string? InspectionDirectory=null,string? PulseDirectory=null);
}

