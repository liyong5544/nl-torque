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
    private readonly string? pulseDirectory;
    public CurveStorageSettings(string settingsDirectory)
    {
        settingsPath=Path.Combine(settingsDirectory,"curve-storage.json");
        var root=FindProjectRoot();
        directory=Path.Combine(root,"data","curve");
        productDirectory=Path.Combine(root,"data","扭矩工具");
        var legacyProductDirectory=Path.Combine(root,"data","扭矩产品");
        if(!Directory.Exists(productDirectory)&&Directory.Exists(legacyProductDirectory))
            productDirectory=legacyProductDirectory;
        inspectionDirectory=Path.Combine(root,"data","点检");
        if(File.Exists(settingsPath)){var saved=JsonSerializer.Deserialize<FolderSetting>(File.ReadAllText(settingsPath));directory=Path.GetFullPath(saved?.Directory??directory);retentionDays=saved?.RetentionDays is >=1 and <=30?saved.RetentionDays:30;productDirectory=saved?.ProductDirectory??productDirectory;inspectionDirectory=saved?.InspectionDirectory??inspectionDirectory;pulseDirectory=saved?.PulseDirectory??pulseDirectory;}
    }
    public string DirectoryPath{get{lock(gate)return directory;}}
    public int RetentionDays{get{lock(gate)return retentionDays;}}
    public string ProductDirectory{get{lock(gate)return productDirectory;}}
    public string InspectionDirectory{get{lock(gate)return inspectionDirectory;}}
    public void Save(string path,int? days=null,string? product=null,string? inspection=null)
    {
        if(string.IsNullOrWhiteSpace(path)||path.Length>2048||!Path.IsPathFullyQualified(path))throw new ArgumentException("请输入本机完整文件夹路径。");
        if(days.HasValue && (days<1||days>30))throw new ArgumentException("保存时长须为 1 至 30 天。");
        var resolved=Path.GetFullPath(path);
        if(product is not null && !Path.IsPathFullyQualified(product) || inspection is not null && !Path.IsPathFullyQualified(inspection))throw new ArgumentException("请输入本机完整文件夹路径。");
        Directory.CreateDirectory(resolved);
        var probe=Path.Combine(resolved,".nl-write-check-"+Guid.NewGuid().ToString("N"));
        using(var stream=new FileStream(probe,FileMode.CreateNew,FileAccess.Write,FileShare.None)){stream.WriteByte(0);stream.Flush(true);}File.Delete(probe);
        lock(gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
            var selectedDays=days??retentionDays;var selectedProduct=product is null?productDirectory:Path.GetFullPath(product);var selectedInspection=inspection is null?inspectionDirectory:Path.GetFullPath(inspection);
            Directory.CreateDirectory(selectedProduct);Directory.CreateDirectory(selectedInspection);
            var bytes=JsonSerializer.SerializeToUtf8Bytes(new FolderSetting(resolved,selectedDays,selectedProduct,selectedInspection,pulseDirectory));
            using(var stream=new FileStream(settingsPath+".tmp",FileMode.Create,FileAccess.Write,FileShare.None)){stream.Write(bytes);stream.Flush(true);}
            File.Move(settingsPath+".tmp",settingsPath,true);directory=resolved;retentionDays=selectedDays;productDirectory=selectedProduct;inspectionDirectory=selectedInspection;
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

