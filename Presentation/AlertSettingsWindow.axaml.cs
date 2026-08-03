using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using RTSP.Application.Services;
using RTSP.Domain.Entities;

namespace RTSP;

public partial class AlertSettingsWindow : Window
{
    private readonly AlertService           _alertService;
    private readonly IReadOnlyList<Camera>  _cameras;

    // Working copies of rules indexed by camera ID
    private readonly Dictionary<int, CameraAlertRules> _edited = new();
    private int _currentCameraId = -1;
    private bool _loading; // suppress change events while populating controls

    public AlertSettingsWindow(AlertService alertService, IReadOnlyList<Camera> cameras)
    {
        _alertService = alertService;
        _cameras      = cameras;

        // Deep-clone current rules into working copy
        var s = alertService.Settings;
        foreach (var (id, rules) in s.CameraRules)
            _edited[id] = Clone(rules);

        InitializeComponent();

        // Global fields
        EnabledCheck.IsChecked = s.Enabled;
        BotTokenBox.Text       = s.BotToken;
        ChatIdBox.Text         = s.ChatId;

        // Populate camera dropdown
        if (cameras.Count == 0)
        {
            NoCamerasText.IsVisible = true;
            CameraCombo.IsVisible   = false;
        }
        else
        {
            CameraCombo.ItemsSource  = cameras.Select(c => c.Name).ToList();
            CameraCombo.SelectedIndex = 0; // triggers OnCameraComboChanged
        }

        WireSubPanels();
    }

    // ─── Camera switching ─────────────────────────────────────────────────────

    private void OnCameraComboChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;

        // Save rules of the camera we're leaving
        if (_currentCameraId >= 0)
            _edited[_currentCameraId] = ReadCurrentRules();

        // Load rules of the newly selected camera
        int idx = CameraCombo.SelectedIndex;
        if (idx < 0 || idx >= _cameras.Count)
        {
            RulesPanel.IsVisible = false;
            return;
        }

        _currentCameraId = _cameras[idx].Id;
        RulesPanel.IsVisible = true;

        _loading = true;
        var r = _edited.TryGetValue(_currentCameraId, out var rules) ? rules : new CameraAlertRules();
        LoadRules(r);
        _loading = false;

        UpdateSubPanelVisibility();
    }

    // ─── Load / Read rules from controls ─────────────────────────────────────

    private void LoadRules(CameraAlertRules r)
    {
        DwellEnabledCheck.IsChecked  = r.DwellTime.Enabled;
        DwellThresholdBox.Value      = r.DwellTime.ThresholdSeconds;
        DwellCooldownBox.Value       = r.DwellTime.CooldownSeconds;

        FreqEnabledCheck.IsChecked = r.Frequency.Enabled;
        FreqMaxBox.Value           = r.Frequency.MaxAppearances;
        FreqWindowBox.Value        = r.Frequency.WindowSeconds;
        FreqCooldownBox.Value      = r.Frequency.CooldownSeconds;

        CountEnabledCheck.IsChecked = r.Count.Enabled;
        CountAboveCheck.IsChecked   = r.Count.AlertOnAbove;
        CountAboveBox.Value         = r.Count.AboveThreshold;
        CountBelowCheck.IsChecked   = r.Count.AlertOnBelow;
        CountBelowBox.Value         = r.Count.BelowThreshold;
        CountCooldownBox.Value      = r.Count.CooldownSeconds;
    }

    private CameraAlertRules ReadCurrentRules() => new()
    {
        DwellTime = new DwellTimeRule
        {
            Enabled          = DwellEnabledCheck.IsChecked == true,
            ThresholdSeconds = (int)(DwellThresholdBox.Value ?? 5),
            CooldownSeconds  = (int)(DwellCooldownBox.Value  ?? 60)
        },
        Frequency = new FrequencyRule
        {
            Enabled         = FreqEnabledCheck.IsChecked == true,
            MaxAppearances  = (int)(FreqMaxBox.Value      ?? 3),
            WindowSeconds   = (int)(FreqWindowBox.Value   ?? 30),
            CooldownSeconds = (int)(FreqCooldownBox.Value ?? 60)
        },
        Count = new CountRule
        {
            Enabled         = CountEnabledCheck.IsChecked == true,
            AlertOnAbove    = CountAboveCheck.IsChecked   == true,
            AboveThreshold  = (int)(CountAboveBox.Value   ?? 5),
            AlertOnBelow    = CountBelowCheck.IsChecked   == true,
            BelowThreshold  = (int)(CountBelowBox.Value   ?? 1),
            CooldownSeconds = (int)(CountCooldownBox.Value ?? 60)
        }
    };

    // ─── Save / Cancel / Test ─────────────────────────────────────────────────

    private void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        // Flush current camera's rules
        if (_currentCameraId >= 0)
            _edited[_currentCameraId] = ReadCurrentRules();

        _alertService.Save(new AlertSettings
        {
            Enabled     = EnabledCheck.IsChecked == true,
            BotToken    = BotTokenBox.Text?.Trim() ?? "",
            ChatId      = ChatIdBox.Text?.Trim()   ?? "",
            CameraRules = new Dictionary<int, CameraAlertRules>(_edited)
        });
        Close();
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close();

    private async void OnTestClick(object? sender, RoutedEventArgs e)
    {
        // Temporarily save credentials so TestAsync uses the values shown in the UI
        _alertService.Save(new AlertSettings
        {
            Enabled     = EnabledCheck.IsChecked == true,
            BotToken    = BotTokenBox.Text?.Trim() ?? "",
            ChatId      = ChatIdBox.Text?.Trim()   ?? "",
            CameraRules = new Dictionary<int, CameraAlertRules>(_edited)
        });

        TestButton.IsEnabled     = false;
        TestResultText.IsVisible = false;

        bool ok = await _alertService.TestAsync();

        TestResultText.Text       = ok ? "✅ Сообщение отправлено!" : "❌ Ошибка — проверьте token и chat ID";
        TestResultText.Foreground = ok ? Brushes.LightGreen : Brushes.Salmon;
        TestResultText.IsVisible  = true;
        TestButton.IsEnabled      = true;
    }

    // ─── Sub-panel visibility ─────────────────────────────────────────────────

    private void WireSubPanels()
    {
        DwellEnabledCheck.IsCheckedChanged  += (_, _) => UpdateSubPanelVisibility();
        FreqEnabledCheck.IsCheckedChanged   += (_, _) => UpdateSubPanelVisibility();
        CountEnabledCheck.IsCheckedChanged  += (_, _) => UpdateSubPanelVisibility();
    }

    private void UpdateSubPanelVisibility()
    {
        DwellPanel.IsVisible = DwellEnabledCheck.IsChecked == true;
        FreqPanel.IsVisible  = FreqEnabledCheck.IsChecked  == true;
        CountPanel.IsVisible = CountEnabledCheck.IsChecked == true;
    }

    // ─── Deep clone ───────────────────────────────────────────────────────────

    private static CameraAlertRules Clone(CameraAlertRules src)
    {
        // Serialize round-trip for simple deep copy
        var json = JsonSerializer.Serialize(src);
        return JsonSerializer.Deserialize<CameraAlertRules>(json) ?? new CameraAlertRules();
    }
}
