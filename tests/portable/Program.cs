using System.Text.Json;
using Nl.Torque.Services;

var temporary=Path.Combine(Path.GetTempPath(),"nl-portable-"+Guid.NewGuid().ToString("N"));
void Check(bool condition,string message){if(!condition)throw new Exception(message);}
void Write(string path,string content){Directory.CreateDirectory(Path.GetDirectoryName(path)!);File.WriteAllText(path,content);}
try
{
    var root=Path.Combine(temporary,"old");var data=Path.Combine(root,"data");
    var external=Path.Combine(temporary,"external-curves");
    Write(Path.Combine(external,"day","curve.csv"),"1,2");
    Write(Path.Combine(root,"accounts","users.json"),"account-fixture");
    var image=new string('a',32)+".png";
    Write(Path.Combine(root,"uploads",image),"image-fixture");
    var old=Path.Combine(root,"data-from-v3");
    Write(Path.Combine(old,"license.lic"),"license-fixture");
    Write(Path.Combine(old,"store-v2","calibration.json"),"sensor-fixture");
    Write(Path.Combine(old,"curve-storage.json"),JsonSerializer.Serialize(new{Directory=external,RetentionDays=7}));
    Environment.SetEnvironmentVariable("NL_V3_ROOT",root);
    Environment.SetEnvironmentVariable("NL_V3_DATA_DIR",old);
    Environment.SetEnvironmentVariable("NL_V3_USERS_DIR",Path.Combine(root,"accounts"));
    Environment.SetEnvironmentVariable("NL_V3_UPLOADS_DIR",Path.Combine(root,"uploads"));
    Check(PortableData.Initialize()==data,"canonical data directory");
    var settings=new CurveStorageSettings(data);
    Check(File.ReadAllText(Path.Combine(data,"accounts","users.json"))=="account-fixture","account migration");
    Check(File.Exists(Path.Combine(data,"settings","images",image)),"image migration");
    Check(File.Exists(ToolImages.DefaultPathFor("digital_wrench.png",data)),"default image seeded");
    Check(File.Exists(Path.Combine(data,"license.lic")),"license retained");
    Check(File.Exists(Path.Combine(data,"curve","day","curve.csv")),"external curve migration");
    Check(File.Exists(Path.Combine(old,"license.lic"))&&File.Exists(Path.Combine(external,"day","curve.csv")),"source retained");
    Check(!File.ReadAllText(Path.Combine(data,"curve-storage.json")).Contains(external),"relative paths persisted");
    // A later startup must not merge stale source data back into the active store.
    Write(Path.Combine(data,"settings","calibration.json"),"updated-sensor");
    PortableData.Initialize();
    var moved=Path.Combine(temporary,"new-computer","data");
    PortableData.CopyDirectory(data,moved);
    Environment.SetEnvironmentVariable("NL_V3_ROOT",Path.GetDirectoryName(moved));
    Environment.SetEnvironmentVariable("NL_V3_DATA_DIR",moved);
    Directory.Move(external,external+"-unavailable");
    Check(PortableData.Initialize()==moved,"copied data startup");
    var movedSettings=new CurveStorageSettings(moved);
    Check(movedSettings.DirectoryPath==Path.Combine(moved,"curve"),"rebase curves");
    Check(movedSettings.RetentionDays==7,"retention retained");
    Check(File.Exists(Path.Combine(movedSettings.DirectoryPath,"day","curve.csv")),"copied curve accessible");
    movedSettings.Save(movedSettings.DirectoryPath,14);
    Check(new CurveStorageSettings(moved).RetentionDays==14,"settings save roundtrip");
    try{movedSettings.Save(Path.Combine(temporary,"outside"));throw new Exception("external path accepted");}catch(ArgumentException){}
    var conflict=Path.Combine(temporary,"conflict");Write(Path.Combine(conflict,"license.lic"),"other");
    try{PortableData.CopyDirectory(moved,conflict);throw new Exception("conflict overwritten");}catch(IOException){}
    Check(File.ReadAllText(Path.Combine(conflict,"license.lic"))=="other","conflict preserved");
    // A new installer creates settings/images before the first catalog initialization.
    var fresh = Path.Combine(temporary,"fresh-install","data");
    Write(Path.Combine(fresh,"settings","images",image),"seed-image");
    var catalog = new ToolStore(fresh, () => {}); catalog.Initialize();
    var sensor = new Nl.Torque.Models.TorqueSensorProfile { Channel=0, Name="CH0", FilterWindowSize=20 };
    catalog.SaveSensor(sensor);
    var tool = catalog.SaveTool(new Nl.Torque.Models.ToolRecord { Name="迁移工具", SerialNumber="MOVE-001", Type="数显扳手", Sensor="CH0", Target=50, LowerLimit=45, UpperLimit=55 });
    Check(File.Exists(Path.Combine(fresh,"settings","tools.db")),"fresh settings initialized");
    Check(File.Exists(Path.Combine(fresh,"settings","images",image)),"seed image retained");
    // Existing deployed SQLite catalogs must survive the store-v2 -> settings rename.
    Directory.Move(Path.Combine(fresh,"settings"),Path.Combine(fresh,"store-v2"));
    File.Delete(Path.Combine(fresh,"SETTINGS-LAYOUT-READY"));
    var migratedCatalog=new ToolStore(fresh,()=>{});migratedCatalog.Initialize();
    Check(migratedCatalog.LoadTools().Single().SerialNumber=="MOVE-001","real legacy catalog migrated");
    var cloned=Path.Combine(temporary,"fresh-clone","data");
    PortableData.CopyDirectory(fresh,cloned);
    var reopened=new ToolStore(cloned,()=>{});reopened.Initialize();
    Check(reopened.LoadSensors().Single().FilterWindowSize==20,"sensor configuration copied");
    Check(reopened.LoadTools().Single().SerialNumber=="MOVE-001","tool configuration copied");
    // Previous installers used AppData rather than the installation directory.
    var install = Path.Combine(temporary,"installed");
    Environment.SetEnvironmentVariable("NL_V3_ROOT",install);
    Environment.SetEnvironmentVariable("NL_V3_DATA_DIR",Path.Combine(install,"data"));
    Environment.SetEnvironmentVariable("NL_V4_LEGACY_ROOT",Path.GetDirectoryName(moved));
    Check(PortableData.Initialize()==Path.Combine(install,"data"),"installation data root");
    Check(File.Exists(Path.Combine(install,"data","settings","calibration.json")),"old installation imported");
    var installedSettings = new CurveStorageSettings(Path.Combine(install,"data"));
    Check(installedSettings.ProductDirectory==Path.Combine(install,"data","扭矩工具"),"archive in installation");
    Console.WriteLine("PASS portable data: legacy migration, external curves, copied-folder rebasing, restart, conflict protection");
}
finally{Directory.Delete(temporary,true);}
