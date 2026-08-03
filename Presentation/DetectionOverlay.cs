using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using RTSP.Domain.Entities;

namespace RTSP;

public sealed class DetectionOverlay : Control
{
    private IReadOnlyList<Detection> _detections = Array.Empty<Detection>();
    private int _frameW = 640;
    private int _frameH = 480;

    // Reference to the sibling Image control for accurate coordinate mapping
    private Image? _videoImage;

    public void SetVideoImage(Image img) => _videoImage = img;

    public void SetDetections(IReadOnlyList<Detection> detections, int frameW, int frameH)
    {
        _detections = detections;
        _frameW     = frameW;
        _frameH     = frameH;
        InvalidateVisual();
    }

    public void Clear()
    {
        _detections = Array.Empty<Detection>();
        InvalidateVisual();
    }

    public override void Render(DrawingContext ctx)
    {
        if (_detections.Count == 0 || _videoImage == null) return;

        var imgBounds = _videoImage.Bounds;
        if (imgBounds.Width <= 0 || imgBounds.Height <= 0) return;

        // Compute scale and letterbox offset (Image uses Stretch="Uniform" + Center alignment)
        double scale    = Math.Min(imgBounds.Width / _frameW, imgBounds.Height / _frameH);
        double originX  = imgBounds.X + (imgBounds.Width  - _frameW * scale) / 2;
        double originY  = imgBounds.Y + (imgBounds.Height - _frameH * scale) / 2;

        var typeface = new Typeface(FontFamily.DefaultFontFamilyName, FontStyle.Normal, FontWeight.SemiBold);

        foreach (var det in _detections)
        {
            var color     = det.IsActive ? GetClassColor(det.ClassId) : Color.FromRgb(140, 140, 140);
            var stroke    = new Pen(new SolidColorBrush(color), det.IsActive ? 2.0 : 1.5);
            var fillBrush = new SolidColorBrush(Color.FromArgb(210, color.R, color.G, color.B));

            double x1 = originX + det.X1 * scale;
            double y1 = originY + det.Y1 * scale;
            double x2 = originX + det.X2 * scale;
            double y2 = originY + det.Y2 * scale;

            ctx.DrawRectangle(null, stroke, new Rect(x1, y1, x2 - x1, y2 - y1));

            string labelText = $"{det.Label} {det.Confidence:P0}";
            var ft = new FormattedText(
                labelText,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                typeface,
                11,
                Brushes.White);

            double labelW = ft.Width + 8;
            double labelH = ft.Height + 4;
            double labelY = y1 >= labelH ? y1 - labelH : y1;

            ctx.FillRectangle(fillBrush, new Rect(x1, labelY, labelW, labelH), 2);
            ctx.DrawText(ft, new Point(x1 + 4, labelY + 2));
        }
    }

    private static Color GetClassColor(int classId) => classId switch
    {
        0 => Color.FromRgb(235, 52,  52),   // person       — red
        1 => Color.FromRgb(52,  210, 210),  // bicycle      — cyan
        2 => Color.FromRgb(52,  110, 235),  // car          — blue
        3 => Color.FromRgb(235, 140, 52),   // motorcycle   — orange
        4 => Color.FromRgb(140, 52,  235),  // airplane     — purple
        5 => Color.FromRgb(235, 210, 52),   // bus          — yellow
        6 => Color.FromRgb(52,  170, 52),   // train        — green
        7 => Color.FromRgb(52,  235, 100),  // truck        — light green
        8 => Color.FromRgb(100, 170, 235),  // boat         — sky blue
        9 => Color.FromRgb(235, 52,  150),  // traffic light— pink
        _ => Color.FromRgb(
                (byte)((classId * 97  + 50)  % 180 + 75),
                (byte)((classId * 173 + 100) % 180 + 75),
                (byte)((classId * 53  + 150) % 180 + 75))
    };
}
