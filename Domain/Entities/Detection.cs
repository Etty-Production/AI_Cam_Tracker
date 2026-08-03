namespace RTSP.Domain.Entities;

public sealed class Detection
{
    public int ClassId { get; init; }
    public string Label { get; init; } = "";
    public float Confidence { get; init; }
    public float X1 { get; init; }
    public float Y1 { get; init; }
    public float X2 { get; init; }
    public float Y2 { get; init; }
    public bool IsActive { get; set; } = true;
}
