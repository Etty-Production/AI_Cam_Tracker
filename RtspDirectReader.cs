using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

namespace RTSP;

public class RtspDirectReader : IDisposable
{
    private Process? _ffmpegProcess;
    private Stream? _outputStream;
    private byte[]? _frameBuffer;
    private int _frameWidth = 640;
    private int _frameHeight = 480;
    private int _frameSize;
    private bool _isRunning;
    private Thread? _readerThread;
    private readonly object _lockObject = new object();

    public int FrameWidth => _frameWidth;
    public int FrameHeight => _frameHeight;
    public bool IsRunning => _isRunning;
    
    public event Action<byte[], int, int>? FrameReady;
    public event Action<string>? ErrorOccurred;

    public void Start(string rtspUrl, int targetWidth = 640, int targetHeight = 480)
    {
        lock (_lockObject)
        {
            if (_isRunning)
                Stop();

            _frameWidth = targetWidth;
            _frameHeight = targetHeight;
            _frameSize = targetWidth * targetHeight * 3;
            _frameBuffer = new byte[_frameSize];
            _isRunning = true;
        }

        try
        {
            _ffmpegProcess = new Process();
            _ffmpegProcess.StartInfo.FileName = "ffmpeg";
            _ffmpegProcess.StartInfo.Arguments = $"-rtsp_transport tcp -i \"{rtspUrl}\" " +
                                                  $"-f rawvideo -pix_fmt bgr24 -vsync 0 " +
                                                  $"-s {targetWidth}x{targetHeight} pipe:1";
            _ffmpegProcess.StartInfo.UseShellExecute = false;
            _ffmpegProcess.StartInfo.RedirectStandardOutput = true;
            _ffmpegProcess.StartInfo.RedirectStandardError = true;
            _ffmpegProcess.StartInfo.CreateNoWindow = true;
            _ffmpegProcess.EnableRaisingEvents = true;

            _ffmpegProcess.ErrorDataReceived += (sender, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data))
                    Debug.WriteLine($"FFmpeg: {e.Data}");
            };

            _ffmpegProcess.Start();
            _ffmpegProcess.BeginErrorReadLine();
            _outputStream = _ffmpegProcess.StandardOutput.BaseStream;

            _readerThread = new Thread(ReadFramesLoop);
            _readerThread.IsBackground = true;
            _readerThread.Start();

            Debug.WriteLine($"RTSP Reader started: {rtspUrl}");
        }
        catch (Exception ex)
        {
            _isRunning = false;
            ErrorOccurred?.Invoke($"Ошибка запуска FFmpeg: {ex.Message}");
        }
    }

    private void ReadFramesLoop()
    {
        while (_isRunning && _ffmpegProcess != null && !_ffmpegProcess.HasExited)
        {
            try
            {
                if (_outputStream == null) continue;

                int bytesRead = 0;
                int totalRead = 0;
                
                while (totalRead < _frameSize && _isRunning)
                {
                    bytesRead = _outputStream.Read(_frameBuffer, totalRead, _frameSize - totalRead);
                    if (bytesRead == 0)
                    {
                        Thread.Sleep(100);
                        break;
                    }
                    totalRead += bytesRead;
                }

                if (totalRead == _frameSize && _isRunning)
                {
                    byte[] frameCopy = new byte[_frameSize];
                    Buffer.BlockCopy(_frameBuffer, 0, frameCopy, 0, _frameSize);
                    FrameReady?.Invoke(frameCopy, _frameWidth, _frameHeight);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Read error: {ex.Message}");
                Thread.Sleep(100);
            }
        }

        Debug.WriteLine("RTSP Reader stopped");
    }

    public void Stop()
    {
        lock (_lockObject)
        {
            if (!_isRunning) return;
            _isRunning = false;
        }

        try
        {
            _ffmpegProcess?.Kill();
            _ffmpegProcess?.WaitForExit(1000);
            _ffmpegProcess?.Dispose();
            _ffmpegProcess = null;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Stop error: {ex.Message}");
        }

        _outputStream = null;
        _readerThread?.Join(100);
        _readerThread = null;
        
        Debug.WriteLine("RTSP Reader stopped");
    }

    public void Dispose()
    {
        Stop();
    }
}