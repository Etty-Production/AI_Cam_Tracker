using System;
using System.Threading;
using System.Threading.Tasks;
using RTSP.Domain.Entities;

namespace RTSP.Domain.Interfaces;

public interface IStreamClient : IDisposable
{
    event Action<VideoFrame>? FrameReceived;
    event Action<string>? ErrorOccurred;

    Task ConnectAsync(string url, int width, int height, CancellationToken cancellationToken);
    void Disconnect();
    bool IsConnected { get; }
}
