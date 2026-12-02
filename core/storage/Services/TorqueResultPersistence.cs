using System.Globalization;
using System.Text;
using System.Text.Json;
using Nl.Torque.Models;

namespace Nl.Torque.Services;

/// <summary>Durable SQLite result + waveform, plus an independent atomic CSV/JSON archive. Retries reuse the event identity.</summary>
public sealed class TorqueResultPersistence(ToolStore store, string curveDirectory, ToolRecord tool)
{
    public string DirectoryPath { get; } = Path.GetFullPath(curveDirectory);
    public void Save(TestRecord record, IReadOnlyList<double> samples, IReadOnlyList<double?>? angleSamples = null)
    {
        if (!Guid.TryParseExact(record.RecordingKey,"N",out _) || samples.Count != record.SampleCount)
            throw new ArgumentException("测量数据或保存标识无效。");
        record.ResultValue = TorqueUnits.Significant(record.ResultValue);
        record.TorqueTarget = TorqueUnits.Significant(record.TorqueTarget);
        record.TorqueLowerLimit = TorqueUnits.Significant(record.TorqueLowerLimit);
        record.TorqueUpperLimit = TorqueUnits.Significant(record.TorqueUpperLimit);
        record.AngleTargetDegrees = TorqueUnits.Significant(record.AngleTargetDegrees);
        record.MeasuredAngleDegrees = TorqueUnits.Significant(record.MeasuredAngleDegrees);
        record.AngleTolerancePercent = TorqueUnits.Significant(record.AngleTolerancePercent);
        record.PulseLowerLimit = TorqueUnits.Significant(record.PulseLowerLimit);
        record.PulseUpperLimit = TorqueUnits.Significant(record.PulseUpperLimit);
        record.Cm = TorqueUnits.Significant(record.Cm);
        record.Cmk = TorqueUnits.Significant(record.Cmk);
        var persistedSamples = samples.Select(value => Math.Round(value, 3)).ToArray();
        Directory.CreateDirectory(DirectoryPath);
        var destination=Path.Combine(DirectoryPath,record.StartedAt.ToOffset(BeijingClock.Offset).ToString("yyyy-MM-dd"),record.RecordingKey);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        if (!Directory.Exists(destination))
        {
            var stage=destination+".pending";
            Directory.CreateDirectory(stage);
            using(var stream=new FileStream(Path.Combine(stage,"curve.csv"),FileMode.Create,FileAccess.Write,FileShare.None))
            {
                using(var writer=new StreamWriter(stream,new UTF8Encoding(true),65536,leaveOpen:true))
                {
                    writer.WriteLine("sample_index,time_seconds,torque_Nm");
                    var period=record.SamplePeriodMicroseconds>0?record.SamplePeriodMicroseconds/1_000_000d:record.SampleRateHz>0?1/record.SampleRateHz:0;
                    for(var i=0;i<persistedSamples.Length;i++)
                    {
                        if(!double.IsFinite(persistedSamples[i]))throw new ArgumentException("曲线包含无效数值。");
                        writer.WriteLine(FormattableString.Invariant($"{i},{i*period:R},{persistedSamples[i]:F3}"));
                    }
                    writer.Flush();
                }
                stream.Flush(true);
            }
            WriteMetadata(Path.Combine(stage,"result.json"),record,tool);
            // Publish both complete files together, before the database record becomes visible.
            Directory.Move(stage,destination);
        }
        store.Initialize();
        store.AddTestRecordOnce(record,persistedSamples,"torque:"+record.RecordingKey);
        if (angleSamples is { Count: > 0 } angles)
            new MeasurementCurveStore(DirectoryPath).SaveTorque(record.Id, record.RecordingKey, persistedSamples, angles,
                record.SampleRateHz, record.EndedAt);
        // If this final update fails, retry finds the committed receipt and never creates a duplicate row.
        WriteMetadata(Path.Combine(destination,"result.json"),record,tool);
    }
    private static void WriteMetadata(string path,TestRecord record,ToolRecord tool)
    {
        var bytes=JsonSerializer.SerializeToUtf8Bytes(new{version=1,unit="N·m",curveFile="curve.csv",record,tool},new JsonSerializerOptions{WriteIndented=true});
        var temporary=path+".tmp";
        using(var stream=new FileStream(temporary,FileMode.Create,FileAccess.Write,FileShare.None)){stream.Write(bytes);stream.Flush(true);}
        File.Move(temporary,path,true);
    }
}
