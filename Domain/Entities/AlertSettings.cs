using System.Collections.Generic;

namespace RTSP.Domain.Entities;

public class AlertSettings
{
    public bool   Enabled  { get; set; }
    public string BotToken { get; set; } = "";
    public string ChatId   { get; set; } = "";

    /// <summary>Per-camera alert rules. Key = Camera.Id.</summary>
    public Dictionary<int, CameraAlertRules> CameraRules { get; set; } = new();

    public CameraAlertRules GetOrCreate(int cameraId)
    {
        if (!CameraRules.TryGetValue(cameraId, out var r))
            CameraRules[cameraId] = r = new CameraAlertRules();
        return r;
    }
}

public class CameraAlertRules
{
    public DwellTimeRule DwellTime { get; set; } = new();
    public FrequencyRule Frequency { get; set; } = new();
    public CountRule     Count     { get; set; } = new();
}

/// <summary>Alert if object stays in active zone longer than ThresholdSeconds.</summary>
public class DwellTimeRule
{
    public bool Enabled          { get; set; }
    public int  ThresholdSeconds { get; set; } = 5;
    public int  CooldownSeconds  { get; set; } = 60;
}

/// <summary>Alert if object appears (absent→present transition) more than MaxAppearances times in WindowSeconds.</summary>
public class FrequencyRule
{
    public bool Enabled         { get; set; }
    public int  MaxAppearances  { get; set; } = 3;
    public int  WindowSeconds   { get; set; } = 30;
    public int  CooldownSeconds { get; set; } = 60;
}

/// <summary>Alert if active-zone object count crosses above/below thresholds.</summary>
public class CountRule
{
    public bool Enabled         { get; set; }
    public bool AlertOnAbove    { get; set; } = true;
    public int  AboveThreshold  { get; set; } = 5;
    public bool AlertOnBelow    { get; set; }
    public int  BelowThreshold  { get; set; } = 1;
    public int  CooldownSeconds { get; set; } = 60;
}
