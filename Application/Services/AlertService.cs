using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using RTSP.Domain.Entities;

namespace RTSP.Application.Services;

public sealed class AlertService : IDisposable
{
    private static readonly string SettingsPath =
        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "alert_settings.json");

    private static readonly JsonSerializerOptions JsonOpts =
        new() { WriteIndented = true };

    private readonly TelegramService _telegram = new();
    private AlertSettings _settings = new();

    private readonly ConcurrentDictionary<int, CameraAlertState> _states = new();

    public AlertSettings Settings => _settings;

    /// <summary>Fired on the thread that called Evaluate when an alert rule triggers.</summary>
    public event Action<int, string, string>? AlertFired;

    /// <summary>Fired on every Evaluate call — shows current state even when no alert fires.
    /// (cameraId, shortStatus) — use for status-bar diagnostics.</summary>
    public event Action<int, string>? DiagnosticReceived;

    public AlertService() => Load();

    // ─── Persistence ──────────────────────────────────────────────────────────

    public void Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
                _settings = JsonSerializer.Deserialize<AlertSettings>(
                    File.ReadAllText(SettingsPath)) ?? new AlertSettings();
        }
        catch { _settings = new AlertSettings(); }
    }

    public void Save(AlertSettings settings)
    {
        _settings = settings;
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings, JsonOpts));
    }

    // ─── Rule evaluation ──────────────────────────────────────────────────────

    /// <summary>
    /// Call once per detection cycle per camera.
    /// Non-blocking: Telegram HTTP calls are fire-and-forget.
    /// </summary>
    public void Evaluate(int cameraId, string cameraName, IReadOnlyList<Detection> activeDetections)
    {
        var s = _settings;

        if (!s.Enabled)
        {
            DiagnosticReceived?.Invoke(cameraId, "Оповещения отключены");
            return;
        }
        if (string.IsNullOrWhiteSpace(s.BotToken) || string.IsNullOrWhiteSpace(s.ChatId))
        {
            DiagnosticReceived?.Invoke(cameraId, "Bot Token или Chat ID не заполнены");
            return;
        }
        if (!s.CameraRules.TryGetValue(cameraId, out var rules))
        {
            DiagnosticReceived?.Invoke(cameraId, $"Нет правил для камеры (id={cameraId})");
            return;
        }

        var state          = _states.GetOrAdd(cameraId, _ => new CameraAlertState());
        var now            = DateTime.Now;
        var activeClassIds = activeDetections.Select(d => d.ClassId).ToHashSet();

        // Show current object count in status bar even when nothing fires
        DiagnosticReceived?.Invoke(cameraId,
            $"Объектов в активной зоне: {activeDetections.Count}");

        if (rules.DwellTime.Enabled)
            EvaluateDwell(s, rules.DwellTime, state, now, activeClassIds, activeDetections, cameraId, cameraName);

        if (rules.Frequency.Enabled)
            EvaluateFrequency(s, rules.Frequency, state, now, activeClassIds, activeDetections, cameraId, cameraName);

        if (rules.Count.Enabled)
            EvaluateCount(s, rules.Count, state, now, activeDetections.Count, cameraId, cameraName);
    }

    // ─── Rule 1: Dwell time ───────────────────────────────────────────────────

    private void EvaluateDwell(
        AlertSettings s, DwellTimeRule rule, CameraAlertState state, DateTime now,
        HashSet<int> activeIds, IReadOnlyList<Detection> dets,
        int cameraId, string cameraName)
    {
        // Record first-seen for newly appeared classes
        foreach (var id in activeIds)
        {
            state.DwellStart.TryAdd(id, now);
            state.DwellLastSeen[id] = now; // update last-seen always
        }

        // Reset timer only if absent for more than 2 s (grace period avoids flicker resets)
        var grace = TimeSpan.FromSeconds(2);
        foreach (var gone in state.DwellStart.Keys
            .Where(k => !state.DwellLastSeen.ContainsKey(k)
                        || now - state.DwellLastSeen[k] > grace).ToList())
        {
            state.DwellStart.Remove(gone);
            state.DwellLastSeen.Remove(gone);
            state.DwellLastAlert.Remove(gone);
        }

        var threshold = TimeSpan.FromSeconds(rule.ThresholdSeconds);
        var cooldown  = TimeSpan.FromSeconds(rule.CooldownSeconds);

        foreach (var (classId, firstSeen) in state.DwellStart)
        {
            if (now - firstSeen < threshold) continue;

            state.DwellLastAlert.TryGetValue(classId, out var lastAlert);
            if (now - lastAlert < cooldown) continue;

            state.DwellLastAlert[classId] = now;

            var label = dets.FirstOrDefault(d => d.ClassId == classId)?.Label ?? classId.ToString();
            var msg   = $"«{label}» в зоне более {rule.ThresholdSeconds} сек";
            Fire(s, cameraId, cameraName, msg);
        }
    }

    // ─── Rule 2: Frequency ────────────────────────────────────────────────────

    private void EvaluateFrequency(
        AlertSettings s, FrequencyRule rule, CameraAlertState state, DateTime now,
        HashSet<int> activeIds, IReadOnlyList<Detection> dets,
        int cameraId, string cameraName)
    {
        // Count only absent→present transitions as "appearances"
        foreach (var classId in activeIds.Except(state.PreviousClassIds))
        {
            if (!state.AppearanceHistory.ContainsKey(classId))
                state.AppearanceHistory[classId] = new Queue<DateTime>();
            state.AppearanceHistory[classId].Enqueue(now);
        }
        state.PreviousClassIds = activeIds;

        var window   = TimeSpan.FromSeconds(rule.WindowSeconds);
        var cooldown = TimeSpan.FromSeconds(rule.CooldownSeconds);

        foreach (var (classId, history) in state.AppearanceHistory)
        {
            while (history.Count > 0 && now - history.Peek() > window)
                history.Dequeue();

            if (history.Count < rule.MaxAppearances) continue;

            state.FreqLastAlert.TryGetValue(classId, out var lastAlert);
            if (now - lastAlert < cooldown) continue;

            state.FreqLastAlert[classId] = now;

            var label = dets.FirstOrDefault(d => d.ClassId == classId)?.Label ?? classId.ToString();
            var msg   = $"«{label}» появился {history.Count}× за {rule.WindowSeconds} сек";
            Fire(s, cameraId, cameraName, msg);
        }
    }

    // ─── Rule 3: Count threshold ──────────────────────────────────────────────

    private void EvaluateCount(
        AlertSettings s, CountRule rule, CameraAlertState state, DateTime now,
        int count, int cameraId, string cameraName)
    {
        var cooldown = TimeSpan.FromSeconds(rule.CooldownSeconds);
        if (now - state.CountLastAlert < cooldown) return;

        string? msg = null;

        if (rule.AlertOnAbove && count > rule.AboveThreshold)
            msg = $"Объектов в зоне: {count} (> {rule.AboveThreshold})";
        else if (rule.AlertOnBelow && count < rule.BelowThreshold)
            msg = $"Объектов в зоне: {count} (< {rule.BelowThreshold})";

        if (msg == null) return;

        state.CountLastAlert = now;
        Fire(s, cameraId, cameraName, msg);
    }

    // ─── Send + notify ────────────────────────────────────────────────────────

    private void Fire(AlertSettings s, int cameraId, string cameraName, string shortMsg)
    {
        AlertFired?.Invoke(cameraId, cameraName, shortMsg);
        _ = _telegram.SendMessageAsync(s.BotToken, s.ChatId,
            $"⚠️ <b>{cameraName}</b>\n{shortMsg}");
    }

    public System.Threading.Tasks.Task<bool> TestAsync() =>
        _telegram.SendMessageAsync(
            _settings.BotToken, _settings.ChatId,
            "✅ Тест оповещений — RTSP Camera Viewer");

    public void Dispose() => _telegram.Dispose();

    // ─── Per-camera state ─────────────────────────────────────────────────────

    private sealed class CameraAlertState
    {
        // Dwell
        public Dictionary<int, DateTime> DwellStart     { get; } = new();
        public Dictionary<int, DateTime> DwellLastSeen  { get; } = new();
        public Dictionary<int, DateTime> DwellLastAlert { get; } = new();

        // Frequency
        public HashSet<int>                     PreviousClassIds  { get; set; } = new();
        public Dictionary<int, Queue<DateTime>> AppearanceHistory { get; } = new();
        public Dictionary<int, DateTime>        FreqLastAlert     { get; } = new();

        // Count
        public DateTime CountLastAlert { get; set; } = DateTime.MinValue;
    }
}
