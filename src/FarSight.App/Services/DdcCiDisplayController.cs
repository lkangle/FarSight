using System.Runtime.InteropServices;
using FarSight.Core.Abstractions;
using FarSight.Core.Engine;
using FarSight.Core.Models;

namespace FarSight.App.Services;

/// <summary>
/// Controls external monitor hardware brightness via DDC/CI (dxva2.dll) and smooth
/// color temperature via Windows Gamma ramps (gdi32.dll).
/// Uses a background latest-value worker so DDC/CI I2C latency never stalls the WPF UI.
/// </summary>
public sealed class DdcCiDisplayController : IDisplayController
{
    private readonly object _sync = new();
    private readonly WindowsNightLightService _nightLight = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly AutoResetEvent _brightnessSignal = new(false);

    private List<MonitorInfo> _monitors = new();
    private int _currentBrightness = 65;
    private int _currentKelvin = 6500;
    private int _lastAppliedBrightness = -1;
    private int _lastAppliedKelvin = 6500;
    private int? _pendingBrightness;
    private int? _pendingKelvin;
    private int? _pendingStrengthPercent;
    private bool _pendingStrengthPreviewing;
    private bool? _pendingNightLightToggle;
    private bool _immediateWorkerWake;
    private int _activeHardwareOps;
    private int? _preBreakBrightness;
    private bool _disposed;

    public DdcCiDisplayController()
    {
        RefreshMonitors();
        RefreshNightLightState();

        var worker = new Thread(BrightnessWorkerLoop)
        {
            Name = "FarSight.DdcCiWorker",
            IsBackground = true
        };
        worker.Start();
    }

    public bool SupportsNightLight => _nightLight.IsSupported;
    public bool IsNightLightEnabled
    {
        get { lock (_sync) return _isNightLightEnabled; }
    }
    public int CurrentNightLightStrengthPercent
    {
        get { lock (_sync) return _isNightLightEnabled ? NightLightBlobCodec.KelvinToStrengthPercent(_currentKelvin) : 0; }
    }
    public bool HasPendingHardwareOps => Volatile.Read(ref _activeHardwareOps) > 0;

    private bool _isNightLightEnabled;

    public void RefreshNightLightState()
    {
        // Never overwrite optimistic UI state while an explicit user command is mid-flight
        if (Volatile.Read(ref _activeHardwareOps) > 0) return;

        _nightLight.Refresh();
        lock (_sync)
        {
            if (Volatile.Read(ref _activeHardwareOps) > 0) return;
            _isNightLightEnabled = _nightLight.IsEnabled;
            _currentKelvin = _nightLight.IsEnabled ? _nightLight.CurrentKelvin : 6500;
            _lastAppliedKelvin = _currentKelvin;
        }
    }

    public bool SetNightLightEnabled(bool enable)
    {
        lock (_sync)
        {
            _isNightLightEnabled = enable;
            _currentKelvin = enable ? _nightLight.CurrentKelvin : 6500;
            _lastAppliedKelvin = _currentKelvin;
            _pendingNightLightToggle = enable;
            _pendingKelvin = null;
            _pendingStrengthPercent = null;
            _immediateWorkerWake = true;
            Interlocked.Increment(ref _activeHardwareOps);
        }
        _brightnessSignal.Set();
        return true;
    }

    public bool SetNightLightStrengthAsync(int strengthPercent, bool isPreviewing = false)
    {
        strengthPercent = Math.Clamp(strengthPercent, 0, 100);
        int kelvin = NightLightBlobCodec.StrengthPercentToKelvin(strengthPercent);
        lock (_sync)
        {
            if (strengthPercent > 0) _isNightLightEnabled = true;
            _currentKelvin = kelvin;
            _lastAppliedKelvin = kelvin;
            _pendingStrengthPercent = strengthPercent;
            _pendingStrengthPreviewing = isPreviewing;
            _pendingKelvin = null;
            _pendingNightLightToggle = null;
            _immediateWorkerWake = true;
            Interlocked.Increment(ref _activeHardwareOps);
        }
        _brightnessSignal.Set();
        return true;
    }

    public bool SetNightLightStrengthSync(int strengthPercent)
    {
        strengthPercent = Math.Clamp(strengthPercent, 0, 100);
        int kelvin = NightLightBlobCodec.StrengthPercentToKelvin(strengthPercent);
        lock (_sync)
        {
            if (strengthPercent > 0) _isNightLightEnabled = true;
            _currentKelvin = kelvin;
            _pendingStrengthPercent = null;
            _pendingKelvin = null;
        }
        bool ok = _nightLight.SetStrengthPercent(strengthPercent, autoToggleState: true);
        if (ok)
        {
            lock (_sync)
            {
                _isNightLightEnabled = _nightLight.IsEnabled;
                _currentKelvin = _nightLight.CurrentKelvin;
                _lastAppliedKelvin = _currentKelvin;
            }
        }
        return ok;
    }

    public bool SupportsHardwareBrightness
    {
        get { lock (_sync) return _monitors.Any(m => m.SupportsDdcCi); }
    }

    public int CurrentBrightness
    {
        get { lock (_sync) return _currentBrightness; }
    }

    public int CurrentKelvin
    {
        get { lock (_sync) return _currentKelvin; }
    }

    public IReadOnlyList<MonitorInfo> GetMonitors()
    {
        lock (_sync) return _monitors.ToList();
    }

    public void RefreshMonitors()
    {
        var found = new List<MonitorInfo>();
        try
        {
            Win32Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr hdc, ref Win32Native.RECT rect, IntPtr data) =>
            {
                if (Win32Native.GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out uint count) && count > 0)
                {
                    var arr = new Win32Native.PHYSICAL_MONITOR[count];
                    if (Win32Native.GetPhysicalMonitorsFromHMONITOR(hMon, count, arr))
                    {
                        try
                        {
                            foreach (var pm in arr)
                            {
                                bool ok = Win32Native.GetMonitorBrightness(pm.hPhysicalMonitor, out uint minB, out uint curB, out uint maxB);
                                string desc = string.IsNullOrWhiteSpace(pm.szPhysicalMonitorDescription)
                                    ? "外接显示器"
                                    : pm.szPhysicalMonitorDescription.Trim();
                                found.Add(new MonitorInfo(
                                    Name: desc,
                                    MinBrightness: ok ? (int)minB : 0,
                                    CurrentBrightness: ok ? (int)curB : _currentBrightness,
                                    MaxBrightness: ok ? (int)maxB : 100,
                                    SupportsDdcCi: ok));
                            }
                        }
                        finally
                        {
                            Win32Native.DestroyPhysicalMonitors(count, arr);
                        }
                    }
                }
                return true;
            }, IntPtr.Zero);
        }
        catch
        {
            // Keep graceful fallback when display topology changes
        }

        lock (_sync)
        {
            _monitors = found;
            var firstDdc = found.FirstOrDefault(m => m.SupportsDdcCi);
            if (firstDdc != null)
            {
                _currentBrightness = Math.Clamp(firstDdc.CurrentBrightness, 0, 100);
                _lastAppliedBrightness = _currentBrightness;
            }
        }
    }

    public bool SetBrightness(int percent) => SetBrightness(percent, immediate: false);

    public bool SetBrightness(int percent, bool immediate)
    {
        percent = Math.Clamp(percent, 0, 100);
        lock (_sync)
        {
            _currentBrightness = percent;
            _pendingBrightness = percent;
            if (immediate) _immediateWorkerWake = true;
        }
        _brightnessSignal.Set();
        return SupportsHardwareBrightness;
    }

    public bool SetBrightnessSync(int percent)
    {
        percent = Math.Clamp(percent, 0, 100);
        lock (_sync)
        {
            _currentBrightness = percent;
            _pendingBrightness = null;
        }
        return ApplyBrightnessDdcCi(percent);
    }

    public bool SetColorTemperature(int kelvin) => SetColorTemperature(kelvin, immediate: false);

    public bool SetColorTemperature(int kelvin, bool immediate)
    {
        kelvin = Math.Clamp(kelvin, NightLightBlobCodec.MinKelvin, NightLightBlobCodec.MaxKelvin);
        lock (_sync)
        {
            _isNightLightEnabled = kelvin < 6450;
            _currentKelvin = kelvin;
            _pendingKelvin = kelvin;
            _pendingStrengthPercent = null;
            _pendingNightLightToggle = null;
            if (immediate)
            {
                _immediateWorkerWake = true;
                Interlocked.Increment(ref _activeHardwareOps);
            }
        }
        _brightnessSignal.Set();
        return true;
    }

    public bool SetColorTemperatureSync(int kelvin)
    {
        kelvin = Math.Clamp(kelvin, NightLightBlobCodec.MinKelvin, NightLightBlobCodec.MaxKelvin);
        lock (_sync)
        {
            _isNightLightEnabled = kelvin < 6450;
            _currentKelvin = kelvin;
            _pendingKelvin = null;
            _pendingStrengthPercent = null;
        }
        bool ok = _nightLight.SetColorTemperature(kelvin, autoToggleState: true);
        if (ok)
        {
            lock (_sync)
            {
                _isNightLightEnabled = _nightLight.IsEnabled;
                _lastAppliedKelvin = kelvin;
            }
        }
        return ok;
    }

    private bool ApplyColorTemperatureNative(int kelvin)
    {
        return _nightLight.SetColorTemperature(kelvin, autoToggleState: true);
    }

    public void BeginBreakDim(int deltaPercent)
    {
        if (!SupportsHardwareBrightness) return;
        int target;
        lock (_sync)
        {
            if (_preBreakBrightness.HasValue) return;
            _preBreakBrightness = _currentBrightness;
            target = Math.Clamp(_currentBrightness - Math.Max(5, deltaPercent), 10, 100);
        }
        SetBrightness(target);
    }

    public void EndBreakDim()
    {
        int? restore;
        lock (_sync)
        {
            restore = _preBreakBrightness;
            _preBreakBrightness = null;
        }
        if (restore.HasValue)
        {
            SetBrightness(restore.Value);
        }
    }

    public void RestoreDefaults()
    {
        EndBreakDim();
        // Native Windows Night Light stays safely managed by Windows DWM (no legacy Gamma ramp to clean up)
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        _brightnessSignal.Set();
        RestoreDefaults();
        _brightnessSignal.Dispose();
        _cts.Dispose();
    }

    private void BrightnessWorkerLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            // Sleep indefinitely with ZERO idle wakeups until an explicit change is queued
            _brightnessSignal.WaitOne();
            if (_cts.IsCancellationRequested) break;

            bool immediate;
            lock (_sync)
            {
                immediate = _immediateWorkerWake;
                _immediateWorkerWake = false;
            }

            // Explicit user clicks/releases run with 0ms wait; background schedule coalesces smoothly
            if (!immediate)
            {
                Thread.Sleep(180);
                if (_cts.IsCancellationRequested) break;
            }

            int? targetB;
            int? targetK;
            int? targetStrength;
            bool targetStrengthPreview;
            bool? targetToggle;
            lock (_sync)
            {
                targetB = _pendingBrightness;
                _pendingBrightness = null;
                targetK = _pendingKelvin;
                _pendingKelvin = null;
                targetStrength = _pendingStrengthPercent;
                _pendingStrengthPercent = null;
                targetStrengthPreview = _pendingStrengthPreviewing;
                _pendingStrengthPreviewing = false;
                targetToggle = _pendingNightLightToggle;
                _pendingNightLightToggle = null;
            }

            try
            {
                // Run Night Light first (<1ms in live preview / ~60ms commit) before DDC/CI (~40-70ms)
                if (targetToggle.HasValue)
                {
                    if (_nightLight.SetEnabled(targetToggle.Value))
                    {
                        lock (_sync)
                        {
                            _isNightLightEnabled = _nightLight.IsEnabled;
                            _currentKelvin = _nightLight.IsEnabled ? _nightLight.CurrentKelvin : 6500;
                            _lastAppliedKelvin = _currentKelvin;
                        }
                    }
                }
                else if (targetStrength.HasValue)
                {
                    if (_nightLight.SetStrengthPercent(targetStrength.Value, autoToggleState: true, isPreviewing: targetStrengthPreview))
                    {
                        lock (_sync)
                        {
                            _isNightLightEnabled = _nightLight.IsEnabled;
                            _currentKelvin = _nightLight.CurrentKelvin;
                            _lastAppliedKelvin = _currentKelvin;
                        }
                    }
                }
                else if (targetK.HasValue)
                {
                    if (ApplyColorTemperatureNative(targetK.Value))
                    {
                        lock (_sync)
                        {
                            _isNightLightEnabled = _nightLight.IsEnabled;
                            _lastAppliedKelvin = targetK.Value;
                        }
                    }
                }

                if (targetB.HasValue && targetB.Value != _lastAppliedBrightness)
                {
                    if (ApplyBrightnessDdcCi(targetB.Value))
                    {
                        _lastAppliedBrightness = targetB.Value;
                    }
                }
            }
            finally
            {
                // Drain pending op counter safely when queue is empty
                lock (_sync)
                {
                    if (!_pendingNightLightToggle.HasValue && !_pendingStrengthPercent.HasValue && !_pendingKelvin.HasValue)
                    {
                        Volatile.Write(ref _activeHardwareOps, 0);
                    }
                }
            }
        }
    }

    private bool ApplyBrightnessDdcCi(int percent)
    {
        bool anySuccess = false;
        try
        {
            Win32Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr hdc, ref Win32Native.RECT rect, IntPtr data) =>
            {
                if (Win32Native.GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out uint count) && count > 0)
                {
                    var arr = new Win32Native.PHYSICAL_MONITOR[count];
                    if (Win32Native.GetPhysicalMonitorsFromHMONITOR(hMon, count, arr))
                    {
                        try
                        {
                            foreach (var pm in arr)
                            {
                                if (Win32Native.SetMonitorBrightness(pm.hPhysicalMonitor, (uint)percent))
                                {
                                    anySuccess = true;
                                }
                            }
                        }
                        finally
                        {
                            Win32Native.DestroyPhysicalMonitors(count, arr);
                        }
                    }
                }
                return true;
            }, IntPtr.Zero);
        }
        catch
        {
            // Ignore transient DDC/CI errors when monitor is waking up
        }
        return anySuccess;
    }
}
