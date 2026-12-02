namespace Nl.Torque.SignalProcessing;

/// <summary>v2 moving average. Window changes reset the existing buffer.</summary>
public sealed class MovingAverageFilter
{
    public const int DefaultWindowSize = 1;
    private readonly Queue<double> values = new();
    private double sum;
    public int WindowSize { get; private set; } = DefaultWindowSize;

    public double Apply(double value, int windowSize)
    {
        windowSize = NormalizeWindow(windowSize);
        if (windowSize != WindowSize) { Reset(); WindowSize = windowSize; }
        if (windowSize == 1) return value;
        values.Enqueue(value);
        sum += value;
        while (values.Count > windowSize) sum -= values.Dequeue();
        return sum / values.Count;
    }
    public void Reset() { values.Clear(); sum = 0; }
    public static int NormalizeWindow(int value) => value is 1 or 5 or 10 or 20 or 40 or 50 ? value : DefaultWindowSize;
}
