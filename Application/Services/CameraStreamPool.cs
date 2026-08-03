using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RTSP.Domain.Entities;
using RTSP.Domain.Interfaces;
using RTSP.Infrastructure.Services;

namespace RTSP.Application.Services;

/// <summary>
/// Keeps persistent FFmpeg connections to all cameras simultaneously.
/// Each camera buffers its latest frame. Display and detection read from this pool.
/// </summary>
public sealed class CameraStreamPool : IDisposable
{
    private sealed class Entry
    {
        public FFmpegStreamClient Client  { get; }
        public Camera             Camera  { get; }
        public volatile VideoFrame? LatestFrame;
        public volatile bool        HasNewFrame;
        public CancellationTokenSource Cts { get; } = new();

        public Entry(FFmpegStreamClient client, Camera camera)
        {
            Client = client;
            Camera = camera;
        }
    }

    private readonly ConcurrentDictionary<int, Entry> _entries = new();

    public event Action<int, VideoFrame>? FrameReceived;
    public event Action<int>?            CameraConnected;
    public event Action<int>?            CameraDisconnected;
    public event Action<int, string>?    CameraError;

    public IReadOnlyList<int> CameraIds => _entries.Keys.ToList();

    public VideoFrame? GetLatestFrame(int cameraId) =>
        _entries.TryGetValue(cameraId, out var e) ? e.LatestFrame : null;

    /// <summary>Connects to all cameras in parallel (fire-and-forget per camera).</summary>
    public void ConnectAll(IEnumerable<Camera> cameras)
    {
        foreach (var cam in cameras)
            AddCamera(cam);
    }

    /// <summary>Adds one camera and starts connecting in the background.</summary>
    public void AddCamera(Camera cam)
    {
        if (_entries.ContainsKey(cam.Id)) return;
        _ = ConnectCameraAsync(cam);
    }

    /// <summary>Disconnects and removes one camera from the pool.</summary>
    public void RemoveCamera(int cameraId)
    {
        if (_entries.TryRemove(cameraId, out var entry))
        {
            entry.Cts.Cancel();
            entry.Client.Disconnect();
            entry.Client.Dispose();
        }
    }

    private async Task ConnectCameraAsync(Camera cam)
    {
        var client = new FFmpegStreamClient();
        var entry  = new Entry(client, cam);

        client.FrameReceived += frame =>
        {
            entry.LatestFrame = frame;
            entry.HasNewFrame = true;
            FrameReceived?.Invoke(cam.Id, frame);
        };
        client.ErrorOccurred += error => CameraError?.Invoke(cam.Id, error);

        _entries[cam.Id] = entry;

        try
        {
            await client.ConnectAsync(cam.Url, 640, 480, entry.Cts.Token);
            CameraConnected?.Invoke(cam.Id);
        }
        catch (OperationCanceledException) { /* camera removed before connect */ }
        catch (Exception ex)
        {
            CameraError?.Invoke(cam.Id, ex.Message);
            CameraDisconnected?.Invoke(cam.Id);
        }
    }

    public void Dispose()
    {
        foreach (var entry in _entries.Values)
        {
            entry.Cts.Cancel();
            entry.Client.Disconnect();
            entry.Client.Dispose();
        }
        _entries.Clear();
    }
}
