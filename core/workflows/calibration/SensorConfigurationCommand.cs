using System.Text.Json.Serialization;

[JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
public sealed class SensorWrite
{
    public string Unit { get; set; } = "N·m";
    public int Channel { get; set; }
    public double Range { get; set; }
    public double Sensitivity { get; set; }
    public double? Accuracy { get; set; }
    public string Identifier { get; set; } = "";
    public int Filter { get; set; } = 1;
}

