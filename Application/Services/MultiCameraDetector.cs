using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using RTSP.Domain.Entities;

namespace RTSP.Application.Services;

/// <summary>
/// Cycles detection through all cameras in the pool round-robin.
/// Detection is fully serial: one frame from camera A → infer → one frame from B → infer → …
/// The YoloDetectionService owns a shared tensor buffer and must never be called concurrently.
/// </summary>
public sealed class MultiCameraDetector : IDisposable
{
    private readonly YoloDetectionService _detector;
    private readonly CameraStreamPool     _pool;

    private IReadOnlyDictionary<int, IReadOnlyList<IReadOnlyList<(double X, double Y)>>> _zones =
        new Dictionary<int, IReadOnlyList<IReadOnlyList<(double X, double Y)>>>();

    private readonly ConcurrentDictionary<int, IReadOnlyList<Detection>> _results = new();
    private CancellationTokenSource? _cts;

    public event Action<int, IReadOnlyList<Detection>>? DetectionUpdated;

    public MultiCameraDetector(YoloDetectionService detector, CameraStreamPool pool)
    {
        _detector = detector;
        _pool     = pool;
    }

    public IReadOnlyList<Detection> GetDetections(int cameraId) =>
        _results.TryGetValue(cameraId, out var d) ? d : Array.Empty<Detection>();

    public void UpdateZones(
        Dictionary<int, IReadOnlyList<IReadOnlyList<(double X, double Y)>>> zones) =>
        _zones = zones;

    public void Start()
    {
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        _ = CycleAsync(_cts.Token);
    }

    public void Stop() => _cts?.Cancel();

    private async Task CycleAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var ids     = _pool.CameraIds;
            bool anyWork = false;

            foreach (var id in ids)
            {
                if (ct.IsCancellationRequested) break;

                var frame = _pool.GetLatestFrame(id);
                if (frame == null) continue;

                anyWork = true;

                try
                {
                    // Capture locals before entering Task.Run
                    byte[] fData = frame.Data;
                    int    fW    = frame.Width;
                    int    fH    = frame.Height;
                    var zones = _zones.TryGetValue(id, out var z)
                        ? z : Array.Empty<IReadOnlyList<(double X, double Y)>>();

                    // CPU inference on thread-pool thread; cycle loop awaits completion
                    // so Detect() is never called concurrently
                    var dets = await Task.Run(() =>
                    {
                        var detections = _detector.Detect(fData, fW, fH);
                        ZoneFilterService.TagDetections(detections, zones, fW, fH);
                        return (IReadOnlyList<Detection>)detections;
                    }, ct);

                    _results[id] = dets;
                    DetectionUpdated?.Invoke(id, dets);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[MultiDetect cam{id}]: {ex.Message}");
                }
            }

            // Nothing to detect yet (cameras still connecting)
            if (!anyWork)
                await Task.Delay(200, ct).ConfigureAwait(false);
        }
    }

    public void Dispose() => _cts?.Cancel();
}
