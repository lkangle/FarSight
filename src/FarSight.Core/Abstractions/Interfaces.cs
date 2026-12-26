using FarSight.Core.Models;

namespace FarSight.Core.Abstractions;

public interface IClock
{
    DateTime Now { get; }
    DateTimeOffset NowOffset { get; }
}

public sealed class SystemClock : IClock
{
    public DateTime Now => DateTime.Now;
    public DateTimeOffset NowOffset => DateTimeOffset.Now;
}

/// <summary>
/// Captures current Windows user-activity signals (keyboard/mouse idle, lock state, audio, DND, coarse app category).
/// </summary>
public interface IActivitySensor
{
    ActivitySnapshot Capture();
}

/// <summary>
/// Extension point for future camera-based presence/distance/gaze sensors (e.g. WinRT MediaCapture + ONNX Runtime).
/// </summary>
public interface IPresenceSensor
{
    bool IsEnabled { get; }
    PresenceReading ReadPresence();
}

public sealed class NullPresenceSensor : IPresenceSensor
{
    public bool IsEnabled => false;
    public PresenceReading ReadPresence() => new(PresenceState.Unknown, null, null);
}

/// <summary>
/// Controls physical monitor brightness (DDC/CI) and color temperature (Gamma ramp).
/// </summary>
public interface IDisplayController : IDisposable
{
    IReadOnlyList<MonitorInfo> GetMonitors();
    bool SupportsHardwareBrightness { get; }
    int CurrentBrightness { get; }
    int CurrentKelvin { get; }

    bool SetBrightness(int percent);
    bool SetColorTemperature(int kelvin);
    void RestoreDefaults();
}
