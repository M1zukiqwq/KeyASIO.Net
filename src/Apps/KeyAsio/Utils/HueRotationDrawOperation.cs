using System.Collections.Concurrent;
using Avalonia;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using SkiaSharp;

namespace KeyAsio.Utils;

public static class SkiaColorMatrixUtils
{
    private static readonly ConcurrentDictionary<int, SKColorFilter> s_hueFilterCache = new();

    public static SKColorFilter GetOrCreateHueFilter(float angleDegrees)
    {
        // Quantize to 0.1 degree so dynamic angles stay bounded while exact preset hues hit cache immediately.
        int key = (int)MathF.Round(angleDegrees * 10f);
        return s_hueFilterCache.GetOrAdd(key, static k => CreateHueFilter(k / 10f));
    }

    public static SKColorFilter CreateHueFilter(float angleDegrees)
    {
        double angleRad = Math.PI * angleDegrees / 180.0;
        float cosA = (float)Math.Cos(angleRad);
        float sinA = (float)Math.Sin(angleRad);

        const float lumR = 0.213f;
        const float lumG = 0.715f;
        const float lumB = 0.072f;

        float[] matrix =
        [
            lumR + cosA * (1 - lumR) + sinA * (-lumR),    lumG + cosA * (-lumG) + sinA * (-lumG),   lumB + cosA * (-lumB) + sinA * (1 - lumB), 0, 0,
            lumR + cosA * (-lumR) + sinA * 0.143f,        lumG + cosA * (1 - lumG) + sinA * 0.140f, lumB + cosA * (-lumB) + sinA * (-0.283f),  0, 0,
            lumR + cosA * (-lumR) + sinA * (-(1 - lumR)), lumG + cosA * (-lumG) + sinA * lumG,      lumB + cosA * (1 - lumB) + sinA * lumB,    0, 0,
            0, 0, 0, 1, 0
        ];

        return SKColorFilter.CreateColorMatrix(matrix);
    }
}

public class HueRotationDrawOperation : ICustomDrawOperation
{
    private readonly SKPicture _picture;
    private readonly float _hueAngle;
    private readonly Rect _bounds;

    public HueRotationDrawOperation(Rect bounds, SKPicture picture, float hueAngle)
    {
        _bounds = bounds;
        _picture = picture;
        _hueAngle = hueAngle;
    }

    public Rect Bounds => _bounds;

    public void Dispose() { /* SKPicture and cached SKColorFilter are externally owned */ }

    public bool HitTest(Point p) => _bounds.Contains(p);

    public bool Equals(ICustomDrawOperation? other) =>
        other is HueRotationDrawOperation op &&
        ReferenceEquals(_picture, op._picture) &&
        _hueAngle.Equals(op._hueAngle) &&
        _bounds.Equals(op._bounds);

    public void Render(ImmediateDrawingContext context)
    {
        var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
        if (leaseFeature == null) return;

        using var lease = leaseFeature.Lease();
        var canvas = lease.SkCanvas;

        int count = canvas.Save();

        try
        {
            using var paint = new SKPaint();
            paint.ColorFilter = SkiaColorMatrixUtils.GetOrCreateHueFilter(_hueAngle);

            canvas.DrawPicture(_picture, paint);
        }
        finally
        {
            canvas.RestoreToCount(count);
        }
    }
}
