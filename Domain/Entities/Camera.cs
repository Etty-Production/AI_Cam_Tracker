namespace RTSP.Domain.Entities;

public class Camera
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public StreamType Type { get; set; }
    public string? MaskFile { get; set; }

    public string TypeLabel => Type == StreamType.Rtsp ? "RTSP" : "HTTP";
}
