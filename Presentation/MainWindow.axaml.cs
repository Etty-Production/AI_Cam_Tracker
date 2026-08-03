using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using RTSP.Application.Services;
using RTSP.Domain.Entities;
using RTSP.Infrastructure.Services;

namespace RTSP;

public partial class MainWindow : Window
{
    private readonly CameraService _cameraService;
    private readonly ObservableCollection<Camera> _cameras = new();
    private Camera? _selectedCamera;
    private bool _suppressSelection;

    // Stream pool: all cameras connected simultaneously
    private readonly CameraStreamPool _pool = new();

    // Display: latest frame of the active camera (written by pool thread, read by render timer)
    private VideoFrame? _lastFrame;
    private volatile bool _newFrameAvailable;
    private readonly object _captureLock = new();
    private WriteableBitmap? _videoBitmap;
    private DispatcherTimer? _renderTimer;

    // FPS tracking
    private int _fpsFrameCount;
    private DateTime _fpsLastTime = DateTime.Now;
    private double _currentFps;
    private long _totalFrames;

    // Detection
    private readonly YoloDetectionService _detectionService = new();
    private readonly MultiCameraDetector  _multiDetector;
    private volatile bool _detectionEnabled;

    // Alerts
    private readonly AlertService _alertService = new();

    // Thread-safe camera name lookup (accessed from detection background thread)
    private readonly ConcurrentDictionary<int, string> _cameraNames = new();
    private Dictionary<int, IReadOnlyList<IReadOnlyList<(double X, double Y)>>> _allCameraZones = new();

    /// <summary>Detections not overlapping inactive zones by more than 50%.</summary>
    public IReadOnlyList<Detection> ActiveDetections { get; private set; } = Array.Empty<Detection>();

    public MainWindow()
    {
        _multiDetector = new MultiCameraDetector(_detectionService, _pool);
        _multiDetector.DetectionUpdated += OnDetectionUpdated;

        _alertService.AlertFired          += OnAlertFired;
        _alertService.DiagnosticReceived  += OnAlertDiagnostic;

        // Pool events → update UI for the active camera
        _pool.FrameReceived      += OnPoolFrameReceived;
        _pool.CameraConnected    += OnPoolCameraConnected;
        _pool.CameraDisconnected += OnPoolCameraDisconnected;
        _pool.CameraError        += OnPoolCameraError;

        InitializeComponent();

        string dbPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "cameras.db");
        _cameraService = new CameraService(new CameraRepository(dbPath));

        CameraListBox.ItemsSource = _cameras;
        CameraTypeCombo.SelectedIndex = 0;
        DetectionOverlay.SetVideoImage(VideoImage);

        _ = LoadCamerasAsync();
    }

    // ─── Camera list loading ──────────────────────────────────────────────────

    private async Task LoadCamerasAsync()
    {
        var list = await _cameraService.GetCamerasAsync();

        _suppressSelection = true;
        _cameras.Clear();
        foreach (var cam in list) _cameras.Add(cam);
        _suppressSelection = false;

        // Keep thread-safe name lookup in sync
        _cameraNames.Clear();
        foreach (var cam in _cameras) _cameraNames[cam.Id] = cam.Name;

        _pool.ConnectAll(_cameras);
        RebuildAllCameraZones();
    }

    // ─── Camera selection ─────────────────────────────────────────────────────

    private void OnCameraSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelection) return;
        if (CameraListBox.SelectedItem is not Camera camera) return;

        _selectedCamera = camera;

        _suppressSelection = true;
        CameraNameBox.Text = camera.Name;
        CameraUrlBox.Text  = camera.Url;
        CameraTypeCombo.SelectedIndex = camera.Type == StreamType.Rtsp ? 0 : 1;
        _suppressSelection = false;

        SaveCameraButton.IsEnabled   = true;
        DeleteCameraButton.IsEnabled = true;
        EditZonesButton.IsEnabled    = true;

        SwitchDisplayTo(camera);
    }

    /// <summary>Switches the display to the given camera without touching stream connections.</summary>
    private void SwitchDisplayTo(Camera camera)
    {
        // Reset display buffer (old camera's frames shouldn't appear on new camera)
        lock (_captureLock) { _lastFrame = null; _newFrameAvailable = false; }

        // Start render timer if not running
        if (_renderTimer == null)
        {
            _renderTimer = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(33)
            };
            _renderTimer.Tick += OnRenderTick;
            _renderTimer.Start();
        }

        _fpsFrameCount = 0;
        _fpsLastTime   = DateTime.Now;
        _totalFrames   = 0;

        RefreshZoneOverlay();
        ShowCachedDetections(camera.Id);

        // Show current connection state
        var hasFrames = _pool.GetLatestFrame(camera.Id) != null;
        StatusText.Text = hasFrames
            ? $"✅ {camera.Name} — воспроизведение"
            : $"🔄 Подключение к «{camera.Name}»...";

        StopButton.IsEnabled = true;
    }

    // ─── Camera list management ───────────────────────────────────────────────

    private async void OnAddCameraClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        string name = CameraNameBox.Text?.Trim() ?? "";
        string url  = CameraUrlBox.Text?.Trim()  ?? "";

        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(url))
        {
            StatusText.Text = "❌ Заполните название и URL";
            return;
        }

        var type   = CameraTypeCombo.SelectedIndex == 0 ? StreamType.Rtsp : StreamType.Http;
        var camera = await _cameraService.AddCameraAsync(new Camera { Name = name, Url = url, Type = type });

        _suppressSelection = true;
        _cameras.Add(camera);
        _suppressSelection = false;

        _cameraNames[camera.Id] = camera.Name;
        _pool.AddCamera(camera);
        RebuildAllCameraZones();

        CameraListBox.SelectedItem = camera;
    }

    private async void OnSaveCameraClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_selectedCamera == null) return;

        string name = CameraNameBox.Text?.Trim() ?? "";
        string url  = CameraUrlBox.Text?.Trim()  ?? "";
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(url))
        {
            StatusText.Text = "❌ Заполните название и URL";
            return;
        }

        _selectedCamera.Name = name;
        _selectedCamera.Url  = url;
        _selectedCamera.Type = CameraTypeCombo.SelectedIndex == 0 ? StreamType.Rtsp : StreamType.Http;

        await _cameraService.UpdateCameraAsync(_selectedCamera);

        int idx = _cameras.IndexOf(_selectedCamera);
        if (idx >= 0)
        {
            _suppressSelection = true;
            var updated = new Camera
            {
                Id   = _selectedCamera.Id,
                Name = _selectedCamera.Name,
                Url  = _selectedCamera.Url,
                Type = _selectedCamera.Type
            };
            _cameras[idx]   = updated;
            _selectedCamera = updated;
            _suppressSelection = false;
            CameraListBox.SelectedIndex = idx;
        }

        StatusText.Text = "✅ Камера сохранена";
    }

    private async void OnDeleteCameraClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_selectedCamera == null) return;

        int deletedId = _selectedCamera.Id;

        _cameraNames.TryRemove(deletedId, out _);
        _pool.RemoveCamera(deletedId);
        await _cameraService.DeleteCameraAsync(deletedId);

        _suppressSelection = true;
        _cameras.Remove(_selectedCamera);
        _suppressSelection = false;

        _selectedCamera = null;
        CameraNameBox.Text = "";
        CameraUrlBox.Text  = "";
        CameraTypeCombo.SelectedIndex = 0;
        SaveCameraButton.IsEnabled   = false;
        DeleteCameraButton.IsEnabled = false;
        EditZonesButton.IsEnabled    = false;

        StopDisplay();
        StatusText.Text = "Выберите камеру из списка";
        RebuildAllCameraZones();
    }

    // ─── Pool event handlers ──────────────────────────────────────────────────

    // Called on FFmpeg reader thread — buffer frame if it's for the active camera
    private void OnPoolFrameReceived(int cameraId, VideoFrame frame)
    {
        if (cameraId != _selectedCamera?.Id) return;

        lock (_captureLock)
        {
            _lastFrame         = frame;
            _newFrameAvailable = true;
        }

        _fpsFrameCount++;
        _totalFrames++;
        var now     = DateTime.Now;
        var elapsed = (now - _fpsLastTime).TotalSeconds;
        if (elapsed >= 1.0)
        {
            _currentFps    = _fpsFrameCount / elapsed;
            _fpsFrameCount = 0;
            _fpsLastTime   = now;
        }
    }

    private void OnPoolCameraConnected(int cameraId)
    {
        if (cameraId != _selectedCamera?.Id) return;
        Dispatcher.UIThread.Post(() =>
            StatusText.Text = $"✅ {_selectedCamera?.Name ?? "Поток"} — воспроизведение");
    }

    private void OnPoolCameraDisconnected(int cameraId)
    {
        if (cameraId != _selectedCamera?.Id) return;
        Dispatcher.UIThread.Post(() =>
            StatusText.Text = $"⏹ {_selectedCamera?.Name ?? "Камера"} — отключена");
    }

    private void OnPoolCameraError(int cameraId, string error)
    {
        if (cameraId != _selectedCamera?.Id) return;
        Dispatcher.UIThread.Post(() => StatusText.Text = $"❌ {error}");
    }

    // ─── Render timer ─────────────────────────────────────────────────────────

    private void OnRenderTick(object? sender, EventArgs e)
    {
        VideoFrame? frame;
        bool hasNew;
        lock (_captureLock)
        {
            frame              = _lastFrame;
            hasNew             = _newFrameAvailable;
            _newFrameAvailable = false;
        }

        if (frame == null || !hasNew) return;

        try
        {
            var bmp = new WriteableBitmap(
                new PixelSize(frame.Width, frame.Height),
                new Vector(96, 96),
                PixelFormat.Bgra8888, AlphaFormat.Premul);

            using (var locked = bmp.Lock())
            {
                unsafe
                {
                    byte* dst    = (byte*)locked.Address.ToPointer();
                    int   stride = locked.RowBytes;
                    for (int y = 0; y < frame.Height; y++)
                    {
                        int sr = y * frame.Width * 3;
                        int dr = y * stride;
                        for (int x = 0; x < frame.Width; x++)
                        {
                            int si = sr + x * 3, di = dr + x * 4;
                            dst[di]     = frame.Data[si];
                            dst[di + 1] = frame.Data[si + 1];
                            dst[di + 2] = frame.Data[si + 2];
                            dst[di + 3] = 255;
                        }
                    }
                }
            }

            VideoImage.Source = bmp;
            var old = _videoBitmap;
            _videoBitmap = bmp;
            old?.Dispose();

            CaptureButton.IsEnabled = true;
            FrameInfoText.Text =
                $"{frame.Width}×{frame.Height} px  │  {_currentFps:F1} fps  │  кадр {_totalFrames}";
        }
        catch (Exception ex) { Debug.WriteLine($"Render error: {ex.Message}"); }
    }

    // ─── Buttons ──────────────────────────────────────────────────────────────

    private void OnStopButtonClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        StopDisplay();
        StatusText.Text = "⏹ Остановлено";
    }

    /// <summary>Stops display rendering; pool streams keep running for detection.</summary>
    private void StopDisplay()
    {
        _renderTimer?.Stop();
        _renderTimer = null;

        lock (_captureLock) { _lastFrame = null; _newFrameAvailable = false; }

        Dispatcher.UIThread.Post(() =>
        {
            StopButton.IsEnabled    = false;
            CaptureButton.IsEnabled = false;
            VideoImage.Source       = null;
            _videoBitmap            = null;
            FrameInfoText.Text      = "";
            _fpsFrameCount = 0;
            _totalFrames   = 0;
            _currentFps    = 0;
            ActiveDetections = Array.Empty<Detection>();
            DetectionOverlay.Clear();
        });
    }

    private void OnCaptureButtonClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        VideoFrame? frame;
        lock (_captureLock)
        {
            frame = _lastFrame == null ? null : new VideoFrame
            {
                Data      = new byte[_lastFrame.Data.Length],
                Width     = _lastFrame.Width,
                Height    = _lastFrame.Height,
                Timestamp = _lastFrame.Timestamp
            };
            if (frame != null)
                Buffer.BlockCopy(_lastFrame!.Data, 0, frame.Data, 0, _lastFrame.Data.Length);
        }

        if (frame == null || frame.Width == 0) { StatusText.Text = "❌ Нет кадра"; return; }

        try
        {
            string ts   = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string file = $"capture_{ts}.bmp";
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), file);
            SaveBitmap(frame.Data, frame.Width, frame.Height, path);
            StatusText.Text = $"📸 Сохранено: {file}";
            _ = Process.Start(new ProcessStartInfo
            {
                FileName        = "xdg-open",
                Arguments       = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                UseShellExecute = false
            });
        }
        catch (Exception ex) { StatusText.Text = $"❌ Ошибка: {ex.Message}"; }
    }

    // ─── Detection ────────────────────────────────────────────────────────────

    private void OnConfidenceChanged(object? sender, NumericUpDownValueChangedEventArgs e)
    {
        if (e.NewValue.HasValue)
            _detectionService.ConfidenceThreshold = (float)e.NewValue.Value / 100f;
    }

    private async void OnDetectionToggled(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        bool enable = DetectionToggle.IsChecked == true;

        if (enable && !_detectionService.IsLoaded)
        {
            string autoPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "yolov10n.onnx");
            string? modelPath = File.Exists(autoPath) ? autoPath : await PickModelFileAsync();

            if (modelPath == null) { DetectionToggle.IsChecked = false; return; }

            try
            {
                StatusText.Text = "⏳ Загрузка модели...";
                await Task.Run(() => _detectionService.LoadModel(modelPath));
                StatusText.Text = $"✅ Модель загружена: {Path.GetFileName(modelPath)}";
            }
            catch (Exception ex)
            {
                StatusText.Text = $"❌ Ошибка загрузки модели: {ex.Message}";
                DetectionToggle.IsChecked = false;
                return;
            }
        }

        _detectionEnabled          = enable;
        DetectionOverlay.IsVisible = enable;

        if (enable)
            _multiDetector.Start();
        else
        {
            _multiDetector.Stop();
            ActiveDetections = Array.Empty<Detection>();
            DetectionOverlay.Clear();
        }
    }

    private async Task<string?> PickModelFileAsync()
    {
        var result = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title          = "Выберите ONNX модель",
            AllowMultiple  = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("ONNX Model") { Patterns = new[] { "*.onnx" } }
            }
        });
        return result.Count > 0 ? result[0].Path.LocalPath : null;
    }

    private void OnDetectionUpdated(int cameraId, IReadOnlyList<Detection> dets)
    {
        // Thread-safe name lookup (avoids ObservableCollection access from background thread)
        var camName    = _cameraNames.TryGetValue(cameraId, out var n) ? n : $"Камера {cameraId}";
        var activeDets = dets.Where(d => d.IsActive).ToList();

        // Evaluate alert rules for ALL cameras, not just the displayed one
        _alertService.Evaluate(cameraId, camName, activeDets);

        if (_selectedCamera?.Id != cameraId) return;

        Dispatcher.UIThread.Post(() =>
        {
            if (!_detectionEnabled) return;
            DetectionOverlay.SetDetections(dets, 640, 480);
            ActiveDetections = activeDets;
        });
    }

    private void OnAlertFired(int cameraId, string cameraName, string shortMsg)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var time = DateTime.Now.ToString("HH:mm:ss");
            AlertStatusText.Text      = $"🔔 {time}  {cameraName}: {shortMsg}";
            AlertStatusText.IsVisible = true;
        });
    }

    // Показывает текущее состояние проверки правил в статус-баре
    private void OnAlertDiagnostic(int cameraId, string status)
    {
        if (_selectedCamera?.Id != cameraId) return;
        Dispatcher.UIThread.Post(() =>
        {
            // Не перекрываем недавнее уведомление о срабатывании (оно важнее)
            if (AlertStatusText.Text?.StartsWith("🔔") == true) return;
            AlertStatusText.Text      = $"🔍 {status}";
            AlertStatusText.IsVisible = true;
        });
    }

    private void ShowCachedDetections(int cameraId)
    {
        if (!_detectionEnabled) return;
        var dets = _multiDetector.GetDetections(cameraId);
        DetectionOverlay.SetDetections(dets, 640, 480);
        ActiveDetections = dets.Where(d => d.IsActive).ToList();
    }

    // ─── Zone overlay ─────────────────────────────────────────────────────────

    private async void OnEditZonesClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_selectedCamera == null) return;
        int camId = _selectedCamera.Id;

        var editor = new ZoneEditorWindow(_cameras.ToList(), _cameraService, _selectedCamera);
        await editor.ShowDialog(this);

        var all     = await _cameraService.GetCamerasAsync();
        var updated = all.FirstOrDefault(c => c.Id == camId);
        if (updated != null)
        {
            int idx = _cameras.IndexOf(_selectedCamera);
            if (idx >= 0)
            {
                _suppressSelection = true;
                _cameras[idx]   = updated;
                _selectedCamera = updated;
                _suppressSelection = false;
                CameraListBox.SelectedIndex = idx;
            }
        }

        RefreshZoneOverlay();
    }

    private void OnShowZonesToggled(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        RefreshZoneOverlay();

    private async void OnAlertsClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var win = new AlertSettingsWindow(_alertService, _cameras.ToList());
        await win.ShowDialog(this);
    }

    private void RefreshZoneOverlay()
    {
        bool show = ShowZonesToggle.IsChecked == true;

        string? maskJson = _selectedCamera?.MaskFile != null && File.Exists(_selectedCamera.MaskFile)
            ? File.ReadAllText(_selectedCamera.MaskFile)
            : null;

        RebuildAllCameraZones();

        if (show && maskJson != null)
        {
            ZoneOverlay.ClearAll();
            ZoneOverlay.LoadJson(maskJson);
            ZoneOverlay.IsVisible = true;
        }
        else
        {
            ZoneOverlay.IsVisible = false;
            ZoneOverlay.ClearAll();
        }
    }

    private void RebuildAllCameraZones()
    {
        _allCameraZones.Clear();
        foreach (var cam in _cameras)
        {
            string? json = cam.MaskFile != null && File.Exists(cam.MaskFile)
                ? File.ReadAllText(cam.MaskFile) : null;
            _allCameraZones[cam.Id] = ZoneFilterService.ParseZones(json);
        }
        _multiDetector.UpdateZones(_allCameraZones);
    }

    // ─── Lifecycle ────────────────────────────────────────────────────────────

    protected override void OnClosed(EventArgs e)
    {
        _multiDetector.Stop();
        _multiDetector.DetectionUpdated -= OnDetectionUpdated;
        _alertService.AlertFired         -= OnAlertFired;
        _alertService.DiagnosticReceived -= OnAlertDiagnostic;
        _detectionService.Dispose();
        _alertService.Dispose();
        _pool.Dispose();
        base.OnClosed(e);
    }

    // ─── Helpers ──────────────────────────────────────────────────────────────

    private static void SaveBitmap(byte[] bgrData, int width, int height, string filePath)
    {
        int stride    = width * 3;
        int imageSize = stride * height;
        using var fs = new FileStream(filePath, FileMode.Create);
        using var bw = new BinaryWriter(fs);
        bw.Write((byte)'B'); bw.Write((byte)'M');
        bw.Write(54 + imageSize); bw.Write(0); bw.Write(54);
        bw.Write(40); bw.Write(width); bw.Write(height);
        bw.Write((short)1); bw.Write((short)24);
        bw.Write(0); bw.Write(imageSize);
        bw.Write(0); bw.Write(0); bw.Write(0); bw.Write(0);
        for (int y = height - 1; y >= 0; y--)
            bw.Write(bgrData, y * stride, stride);
    }
}
