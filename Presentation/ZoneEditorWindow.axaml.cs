using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using RTSP.Application.Services;
using RTSP.Domain.Entities;
using RTSP.Infrastructure.Services;

namespace RTSP;

public partial class ZoneEditorWindow : Window
{
    private readonly CameraService      _cameraService;
    private Camera?                     _selectedCamera;

    // Превью потока
    private StreamingService?           _previewService;
    private WriteableBitmap?            _previewBitmap;
    private VideoFrame?                 _lastPreviewFrame;
    private readonly object             _previewLock = new();
    private volatile bool               _newPreviewFrame;
    private DispatcherTimer?            _previewTimer;
    private CancellationTokenSource?    _previewCts;

    private static readonly string MasksDir =
        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "masks");

    public ZoneEditorWindow(IEnumerable<Camera> cameras, CameraService cameraService,
                            Camera? preselected = null)
    {
        InitializeComponent();
        _cameraService = cameraService;

        CameraCombo.ItemsSource = cameras;

        if (preselected != null)
            CameraCombo.SelectedItem = preselected;
    }

    // ─── Выбор камеры ────────────────────────────────────────────────────────

    private async void OnCameraSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (CameraCombo.SelectedItem is not Camera cam) return;

        _selectedCamera = cam;
        Title = $"Неактивные зоны — {cam.Name}";

        StopPreview();

        // Загружаем существующие зоны для выбранной камеры
        ZoneCanvas.ClearAll();
        if (!string.IsNullOrEmpty(cam.MaskFile) && File.Exists(cam.MaskFile))
            ZoneCanvas.LoadJson(File.ReadAllText(cam.MaskFile));

        UpdateStatus();

        // Запускаем превью потока
        StreamStatus.Text = $"🔄 Подключение...";
        _previewCts = new CancellationTokenSource();

        _previewService = new StreamingService(new FFmpegStreamClient());
        _previewService.FrameReceived += OnPreviewFrameReceived;
        _previewService.Connected     += OnPreviewConnected;
        _previewService.ErrorOccurred += err => Dispatcher.UIThread.Post(() => StreamStatus.Text = $"❌ {err}");
        _previewService.Disconnected  += ()  => Dispatcher.UIThread.Post(StopPreview);

        await _previewService.ConnectAsync(cam.Url, 640, 480, _previewCts.Token);
    }

    // ─── Превью видеопотока ───────────────────────────────────────────────────

    private void OnPreviewConnected()
    {
        Dispatcher.UIThread.Post(() =>
        {
            StreamStatus.Text = "✅ Поток активен";

            // Переключаем холст в режим оверлея (прозрачный, видно видео)
            ZoneCanvas.IsOverlay = true;
            ZoneCanvas.InvalidateVisual();

            _previewTimer = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = TimeSpan.FromMilliseconds(33)
            };
            _previewTimer.Tick += OnPreviewTick;
            _previewTimer.Start();
        });
    }

    private void OnPreviewFrameReceived(VideoFrame frame)
    {
        lock (_previewLock) { _lastPreviewFrame = frame; _newPreviewFrame = true; }
    }

    private void OnPreviewTick(object? sender, EventArgs e)
    {
        VideoFrame? frame;
        bool hasNew;
        lock (_previewLock) { frame = _lastPreviewFrame; hasNew = _newPreviewFrame; _newPreviewFrame = false; }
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
                        int sr = y * frame.Width * 3, dr = y * stride;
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

            PreviewImage.Source = bmp;
            var old = _previewBitmap;
            _previewBitmap = bmp;
            old?.Dispose();
        }
        catch (Exception ex) { Debug.WriteLine($"Preview render: {ex.Message}"); }
    }

    private void StopPreview()
    {
        _previewTimer?.Stop();
        _previewTimer = null;
        _previewCts?.Cancel();
        _previewService?.Disconnect();
        _previewService = null;
        PreviewImage.Source = null;
        _previewBitmap?.Dispose();
        _previewBitmap = null;
        ZoneCanvas.IsOverlay = false;
        ZoneCanvas.InvalidateVisual();
        StreamStatus.Text = "";
    }

    // ─── Кнопки управления зонами ────────────────────────────────────────────

    private void OnFinishZone(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (!ZoneCanvas.FinishCurrentZone())
            StatusText.Text = "⚠  Нужно минимум 3 точки для завершения зоны";
        else
            UpdateStatus();
    }

    private void OnCancelZone(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        ZoneCanvas.CancelCurrentZone();
        UpdateStatus();
    }

    private void OnDeleteLast(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        ZoneCanvas.DeleteLastZone();
        UpdateStatus();
    }

    private void OnClearAll(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        ZoneCanvas.ClearAll();
        UpdateStatus();
    }

    // ─── Сохранение / закрытие ───────────────────────────────────────────────

    private async void OnSave(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_selectedCamera == null)
        {
            StatusText.Text = "⚠  Сначала выберите камеру";
            return;
        }

        ZoneCanvas.FinishCurrentZone();

        Directory.CreateDirectory(MasksDir);
        string ts       = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        string filename = Path.Combine(MasksDir, $"mask_cam{_selectedCamera.Id}_{ts}.json");

        File.WriteAllText(filename, ZoneCanvas.ToJson(_selectedCamera.Id));

        _selectedCamera.MaskFile = filename;
        await _cameraService.UpdateCameraAsync(_selectedCamera);

        StatusText.Text =
            $"✅  Сохранено: {Path.GetFileName(filename)}  ({ZoneCanvas.ZoneCount} зон)";
    }

    private void OnClose(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        StopPreview();
        base.OnClosed(e);
    }

    // ─── Вспомогательные ─────────────────────────────────────────────────────

    private void UpdateStatus()
    {
        StatusText.Text =
            $"Зон: {ZoneCanvas.ZoneCount}  |  Точек в текущей: {ZoneCanvas.CurrentPointCount}" +
            "  ·  ЛКМ — добавить точку  ·  ПКМ — отменить";
    }
}
