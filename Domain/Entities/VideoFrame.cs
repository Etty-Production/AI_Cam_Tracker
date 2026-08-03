using System;

namespace RTSP.Domain.Entities;

public class VideoFrame
{
    public byte[] Data { get; set; } = Array.Empty<byte>();
    public int Width { get; set; }
    public int Height { get; set; }
    public DateTime Timestamp { get; set; }
}