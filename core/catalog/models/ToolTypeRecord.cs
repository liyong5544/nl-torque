namespace Nl.Torque.Models;

public sealed class ToolTypeRecord
{
    public string Name { get; set; } = "";
    public string ImageFile { get; set; } = "";
    public DateTime CreatedAt { get; set; } = Services.BeijingClock.Now.DateTime;
    public int ToolCount { get; set; }
    public bool IsPulse => Name == ToolRecord.PulseToolType;
}
