using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using RTSP.Domain.Entities;

namespace RTSP.Application.Services;

public static class ZoneFilterService
{
    // 6×6 = 36 sample points per bbox — достаточно точно и очень быстро
    private const int GridSize = 6;

    /// <summary>Parses zone polygons from the mask JSON saved by ZoneCanvas.</summary>
    public static IReadOnlyList<IReadOnlyList<(double X, double Y)>> ParseZones(string? maskJson)
    {
        if (string.IsNullOrWhiteSpace(maskJson))
            return Array.Empty<IReadOnlyList<(double X, double Y)>>();

        try
        {
            using var doc = JsonDocument.Parse(maskJson);
            return doc.RootElement.GetProperty("zones")
                .EnumerateArray()
                .Select(z => (IReadOnlyList<(double X, double Y)>)z
                    .EnumerateArray()
                    .Select(p =>
                    {
                        var coords = p.EnumerateArray().Select(v => v.GetDouble()).ToArray();
                        return (X: coords[0], Y: coords[1]);
                    })
                    .ToList())
                .ToList();
        }
        catch
        {
            return Array.Empty<IReadOnlyList<(double X, double Y)>>();
        }
    }

    /// <summary>
    /// Tags each detection: IsActive=false when more than 50% of its bbox
    /// falls inside any inactive zone polygon.
    /// </summary>
    public static void TagDetections(
        IList<Detection> detections,
        IReadOnlyList<IReadOnlyList<(double X, double Y)>> zones,
        int frameW, int frameH)
    {
        if (zones.Count == 0) return;

        foreach (var det in detections)
            det.IsActive = ComputeInsideRatio(det, zones, frameW, frameH) <= 0.5;
    }

    private static double ComputeInsideRatio(
        Detection det,
        IReadOnlyList<IReadOnlyList<(double X, double Y)>> zones,
        int frameW, int frameH)
    {
        int inside = 0;

        for (int gy = 0; gy < GridSize; gy++)
        {
            // relative Y of sample point in frame space
            double py = (det.Y1 + (det.Y2 - det.Y1) * (gy + 0.5) / GridSize) / frameH;

            for (int gx = 0; gx < GridSize; gx++)
            {
                double px = (det.X1 + (det.X2 - det.X1) * (gx + 0.5) / GridSize) / frameW;

                foreach (var zone in zones)
                {
                    if (IsPointInPolygon(px, py, zone)) { inside++; break; }
                }
            }
        }

        return (double)inside / (GridSize * GridSize);
    }

    // Ray-casting point-in-polygon test (works for convex and concave polygons)
    private static bool IsPointInPolygon(
        double px, double py,
        IReadOnlyList<(double X, double Y)> poly)
    {
        bool inside = false;
        int  n      = poly.Count;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            double xi = poly[i].X, yi = poly[i].Y;
            double xj = poly[j].X, yj = poly[j].Y;
            if ((yi > py) != (yj > py) &&
                px < (xj - xi) * (py - yi) / (yj - yi) + xi)
                inside = !inside;
        }
        return inside;
    }
}
