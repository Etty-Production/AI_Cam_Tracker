using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using RTSP.Domain.Entities;
using RTSP.Domain.Interfaces;

namespace RTSP.Infrastructure.Services;

public class FFmpegStreamClient : IStreamClient
{
    private Process? _ffmpegProcess;
    private Stream? _outputStream;
    private byte[]? _frameBuffer;
    private int _frameWidth;
    private int _frameHeight;
    private int _frameSize;
    private bool _isRunning;
    private Thread? _readerThread;
    private CancellationToken _cancellationToken;

    public event Action<VideoFrame>? FrameReceived;
    public event Action<string>? ErrorOccurred;
    public bool IsConnected { get; private set; }

    public async Task ConnectAsync(string url, int width, int height, CancellationToken cancellationToken)
    {
        _cancellationToken = cancellationToken;
        _frameWidth  = width;
        _frameHeight = height;
        _frameSize   = width * height * 3;
        _frameBuffer = new byte[_frameSize];

        var tcs = new TaskCompletionSource<bool>();

        try
        {
            _ffmpegProcess = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName  = "ffmpeg",
                    Arguments = BuildArguments(url, width, height),
                    UseShellExecute        = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError  = true,
                    CreateNoWindow         = true
                },
                EnableRaisingEvents = true
            };

            _ffmpegProcess.ErrorDataReceived += (_, e) =>
            {
                if (string.IsNullOrEmpty(e.Data)) return;
                Debug.WriteLine($"FFmpeg: {e.Data}");
                if (e.Data.Contains("Connection refused") || e.Data.Contains("Invalid data found"))
                {
                    ErrorOccurred?.Invoke(e.Data);
                    tcs.TrySetResult(false);
                }
            };

            _ffmpegProcess.Start();
            _ffmpegProcess.BeginErrorReadLine();
            _outputStream = _ffmpegProcess.StandardOutput.BaseStream;

            _ = Task.Run(async () =>
            {
                try { await Task.Delay(-1, cancellationToken); }
                catch (OperationCanceledException)
                {
                    _ffmpegProcess?.Kill();
                    tcs.TrySetResult(false);
                }
            });

            for (int i = 0; i < 50; i++)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    _ffmpegProcess.Kill();
                    throw new OperationCanceledException();
                }

                if (!_ffmpegProcess.HasExited && _outputStream.CanRead && i > 20)
                {
                    IsConnected = true;
                    _isRunning  = true;
                    _readerThread = new Thread(ReadFramesLoop) { IsBackground = true };
                    _readerThread.Start();
                    tcs.TrySetResult(true);
                    break;
                }

                await Task.Delay(100, cancellationToken);
            }

            if (!IsConnected && !tcs.Task.IsCompleted)
            {
                _ffmpegProcess.Kill();
                throw new TimeoutException("Не удалось подключиться к потоку");
            }

            await tcs.Task;
        }
        catch (Exception ex)
        {
            IsConnected = false;
            ErrorOccurred?.Invoke(ex.Message);
            throw;
        }
    }

    private static string BuildArguments(string url, int width, int height)
    {
        bool isRtsp = url.StartsWith("rtsp://", StringComparison.OrdinalIgnoreCase)
                   || url.StartsWith("rtsps://", StringComparison.OrdinalIgnoreCase);

        string inputOpts = isRtsp
            ? "-rtsp_transport tcp -timeout 5000000"
            : "-timeout 5000000";

        return $"{inputOpts} -i \"{url}\" -f rawvideo -pix_fmt bgr24 -vsync 0 -s {width}x{height} pipe:1";
    }

    private void ReadFramesLoop()
    {
        var buffer = _frameBuffer ?? new byte[_frameSize];

        while (_isRunning && _ffmpegProcess != null && !_ffmpegProcess.HasExited)
        {
            try
            {
                if (_outputStream == null) continue;

                int totalRead = 0;
                while (totalRead < _frameSize && _isRunning)
                {
                    if (_cancellationToken.IsCancellationRequested) { _isRunning = false; break; }

                    if (_outputStream.CanRead)
                    {
                        int n = _outputStream.Read(buffer, totalRead, _frameSize - totalRead);
                        if (n == 0) break;
                        totalRead += n;
                    }
                    else Thread.Sleep(10);
                }

                if (totalRead == _frameSize && _isRunning)
                {
                    var copy = new byte[_frameSize];
                    Buffer.BlockCopy(buffer, 0, copy, 0, _frameSize);
                    FrameReceived?.Invoke(new VideoFrame
                    {
                        Data      = copy,
                        Width     = _frameWidth,
                        Height    = _frameHeight,
                        Timestamp = DateTime.Now
                    });
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Read error: {ex.Message}");
                Thread.Sleep(100);
            }
        }

        IsConnected = false;
    }

    public void Disconnect()
    {
        _isRunning = false;
        _readerThread?.Join(500);

        try { _ffmpegProcess?.Kill(); _ffmpegProcess?.WaitForExit(1000); _ffmpegProcess?.Dispose(); }
        catch { }

        _ffmpegProcess = null;
        _outputStream  = null;
        IsConnected    = false;
    }

    public void Dispose() => Disconnect();
}
