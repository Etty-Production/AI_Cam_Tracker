using System;
using System.Threading;
using System.Threading.Tasks;
using RTSP.Domain.Entities;
using RTSP.Domain.Interfaces;

namespace RTSP.Application.Services;

public class StreamingService
{
    private readonly IStreamClient _client;
    private CancellationTokenSource? _cts;

    public event Action<VideoFrame>? FrameReceived;
    public event Action<string>? ErrorOccurred;
    public event Action? Connected;
    public event Action? Disconnected;

    public bool IsConnected => _client.IsConnected;

    public StreamingService(IStreamClient client)
    {
        _client = client;
        _client.FrameReceived += frame => FrameReceived?.Invoke(frame);
        _client.ErrorOccurred += error => ErrorOccurred?.Invoke(error);
    }

    public async Task<bool> ConnectAsync(string url, int width, int height, CancellationToken userToken)
    {
        try
        {
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(userToken, timeoutCts.Token);
            _cts = linked;

            await _client.ConnectAsync(url, width, height, linked.Token);
            Connected?.Invoke();
            return true;
        }
        catch (OperationCanceledException)
        {
            ErrorOccurred?.Invoke(userToken.IsCancellationRequested
                ? "Подключение отменено"
                : "Таймаут подключения (15 сек)");
            return false;
        }
        catch (Exception ex)
        {
            ErrorOccurred?.Invoke($"Ошибка подключения: {ex.Message}");
            return false;
        }
    }

    public void CancelConnection() => _cts?.Cancel();

    public void Disconnect()
    {
        _client.Disconnect();
        Disconnected?.Invoke();
    }
}
