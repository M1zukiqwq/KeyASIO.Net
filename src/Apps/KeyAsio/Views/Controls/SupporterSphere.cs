using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Styling;
using KeyAsio.ViewModels;
using SkiaSharp;
using System.Buffers;
using System.Collections.Specialized;

namespace KeyAsio.Views.Controls;

public class SupporterSphere : UserControl
{
    private static readonly Comparison<SphereTag> s_zOrderComparer = static (a, b) => a.Z.CompareTo(b.Z);

    // SKResources (Cached for measurement)
    private static readonly SKTypeface s_defaultTypeface = SKTypeface.FromFamilyName(null, SKFontStyle.Bold);
    private static readonly SKFont s_measureFont = new() { Typeface = s_defaultTypeface };

    private static readonly SKPaint s_tagBgPaint = new()
    {
        Color = new SKColor(16, 16, 16, 48),
        Style = SKPaintStyle.Fill,
        IsAntialias = true
    };

    private TagBatch? _tagBatch;
    private TopLevel? _cachedTopLevel;

    // Rotation state
    private double _currentVelocityX;
    private double _currentVelocityY;

    // Configuration
    private double _radius = 150;
    private const double Friction = 0.95;
    private const double AutoRotationSpeed = 0.02;
    private const double Sensitivity = 0.005;

    // Interaction state
    private bool _isDragging;
    private Point _lastMousePosition;
    private long _lastMoveTicks;

    private TimeSpan _lastFrameTime = TimeSpan.Zero;
    private bool _isRunning;
    private bool _frameRequested;

    public static readonly StyledProperty<System.Collections.IEnumerable?> ItemsSourceProperty =
        AvaloniaProperty.Register<SupporterSphere, System.Collections.IEnumerable?>(nameof(ItemsSource));

    public System.Collections.IEnumerable? ItemsSource
    {
        get => GetValue(ItemsSourceProperty);
        set => SetValue(ItemsSourceProperty, value);
    }

    public SupporterSphere()
    {
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;

        // Ensure we receive hit test events
        Background = Brushes.Transparent;

        // 开启 ClipToBounds 可以避免绘制到控件外部，提升合成器效率
        ClipToBounds = true;
    }

    private void OnLoaded(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _cachedTopLevel = TopLevel.GetTopLevel(this);

        _lastFrameTime = TimeSpan.Zero;
        _isRunning = true;

        UpdateTags();
        EnsureAnimationLoop();
    }

    private void OnUnloaded(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _isRunning = false;
        _frameRequested = false;
        _cachedTopLevel = null;
        ReplaceTagBatch(null);
    }

    private void EnsureAnimationLoop()
    {
        if (!_isRunning || _frameRequested || _tagBatch == null || _tagBatch.Tags.Count == 0)
        {
            return;
        }

        if (_cachedTopLevel != null)
        {
            _frameRequested = true;
            _lastFrameTime = TimeSpan.Zero;
            _cachedTopLevel.RequestAnimationFrame(OnFrame);
        }
    }

    private void OnFrame(TimeSpan timestamp)
    {
        _frameRequested = false;
        if (!_isRunning || _tagBatch == null || _tagBatch.Tags.Count == 0)
        {
            return;
        }

        if (_lastFrameTime != TimeSpan.Zero)
        {
            double deltaMs = (timestamp - _lastFrameTime).TotalMilliseconds;

            double scale = deltaMs / 16.666; // Target 60fps => ~16.66ms
            scale = Math.Clamp(scale, 0.1, 4.0); // Clamp scale to avoid huge jumps if lag spike

            if (!_isDragging)
            {
                ApplyInertia(scale);
            }
        }

        _lastFrameTime = timestamp;
        if (_cachedTopLevel != null)
        {
            _frameRequested = true;
            _cachedTopLevel.RequestAnimationFrame(OnFrame);
        }
    }

    private void ApplyInertia(double scale)
    {
        // 1. 应用摩擦力
        double frictionFactor = Math.Pow(Friction, scale);
        _currentVelocityX *= frictionFactor;
        _currentVelocityY *= frictionFactor;

        // 2. 速度极低时切换到自动旋转
        if (Math.Abs(_currentVelocityX) < 0.0001 && Math.Abs(_currentVelocityY) < 0.0001)
        {
            _currentVelocityY = AutoRotationSpeed;
            _currentVelocityX = 0;
        }

        // 3. 计算本帧的旋转量
        double rotX = _currentVelocityX * scale;
        double rotY = _currentVelocityY * scale;

        // 4. 应用旋转
        PerformRotation(rotX, rotY);

        // 5. 触发重绘
        InvalidateVisual();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ItemsSourceProperty)
        {
            if (change.OldValue is INotifyCollectionChanged oldCollection)
            {
                oldCollection.CollectionChanged -= OnCollectionChanged;
            }

            if (change.NewValue is INotifyCollectionChanged newCollection)
            {
                newCollection.CollectionChanged += OnCollectionChanged;
            }

            if (_isRunning)
            {
                UpdateTags();
            }
        }
        else if (change.Property == BoundsProperty)
        {
            var newRadius = Math.Min(Bounds.Width, Bounds.Height) / 2 * 0.8;
            if (Math.Abs(newRadius - _radius) > 0.5)
            {
                _radius = newRadius;
                if (_isRunning)
                {
                    UpdateTags();
                }
            }
        }
    }

    private void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_isRunning)
        {
            UpdateTags();
        }
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        _isDragging = true;
        _lastMousePosition = e.GetPosition(this);
        _lastMoveTicks = DateTime.UtcNow.Ticks;
        e.Pointer.Capture(this);

        _currentVelocityX = 0;
        _currentVelocityY = 0;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_isDragging)
        {
            var currentPos = e.GetPosition(this);
            double deltaX = currentPos.X - _lastMousePosition.X;
            double deltaY = currentPos.Y - _lastMousePosition.Y;
            long nowTicks = DateTime.UtcNow.Ticks;

            // 1. 直接应用旋转 (Direct Manipulation)
            double rotY = -deltaX * Sensitivity;
            double rotX = -deltaY * Sensitivity;

            PerformRotation(rotX, rotY);
            InvalidateVisual();

            // 2. 计算基于时间的物理速度
            double dtMs = (nowTicks - _lastMoveTicks) / 10000.0;
            if (dtMs < 1.0) dtMs = 1.0;

            double instantVelY = (rotY / dtMs) * 16.666;
            double instantVelX = (rotX / dtMs) * 16.666;

            const double alpha = 0.3;
            _currentVelocityY = _currentVelocityY * (1 - alpha) + instantVelY * alpha;
            _currentVelocityX = _currentVelocityX * (1 - alpha) + instantVelX * alpha;

            _lastMousePosition = currentPos;
            _lastMoveTicks = nowTicks;
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);

        if ((DateTime.UtcNow.Ticks - _lastMoveTicks) / 10000.0 > 50)
        {
            _currentVelocityX = 0;
            _currentVelocityY = 0;
        }

        _isDragging = false;
        e.Pointer.Capture(null);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _isDragging = false;
        e.Pointer.Capture(null);
    }

    private void ReplaceTagBatch(TagBatch? nextBatch)
    {
        var previous = _tagBatch;
        _tagBatch = nextBatch;
        previous?.Release();
    }

    private void UpdateTags()
    {
        var isDarkMode = Avalonia.Application.Current?.ActualThemeVariant == ThemeVariant.Dark;
        s_tagBgPaint.Color = isDarkMode
            ? new SKColor(16, 16, 16, 48)
            : new SKColor(242, 242, 242, 210);

        if (ItemsSource == null)
        {
            ReplaceTagBatch(null);
            InvalidateVisual();
            return;
        }

        var items = ItemsSource as IList<object> ?? ItemsSource.Cast<object>().ToList();
        int count = items.Count;
        if (count == 0)
        {
            ReplaceTagBatch(null);
            InvalidateVisual();
            return;
        }

        var newTags = new List<SphereTag>(count);
        using var textPaint = new SKPaint { IsAntialias = true };
        using var font = new SKFont { Typeface = s_defaultTypeface };

        for (int i = 0; i < count; i++)
        {
            // Fibonacci Sphere Algorithm
            double phi = Math.Acos(-1.0 + (2.0 * i + 1.0) / count);
            double theta = Math.Sqrt(count * Math.PI) * phi;

            double x = _radius * Math.Cos(theta) * Math.Sin(phi);
            double y = _radius * Math.Sin(theta) * Math.Sin(phi);
            double z = _radius * Math.Cos(phi);

            var tag = CreateTag(items[i], isDarkMode, textPaint, font);
            tag.X = x;
            tag.Y = y;
            tag.Z = z;
            newTags.Add(tag);
        }

        newTags.Sort(s_zOrderComparer);
        ReplaceTagBatch(new TagBatch(newTags));
        InvalidateVisual();
        EnsureAnimationLoop();
    }

    private static SphereTag CreateTag(object item, bool isDarkMode, SKPaint textPaint, SKFont font)
    {
        string text = item.ToString() ?? "";
        SKColor color = isDarkMode
            ? new SKColor(0xE0C0C0C0)
            : new SKColor(30, 30, 30, 210);
        float fontSize = 12;

        if (item is SupporterItem supporter)
        {
            text = supporter.Name;
            if (supporter.Tier.Contains("Gold", StringComparison.OrdinalIgnoreCase))
            {
                color = isDarkMode ? SKColors.Gold : SKColors.DarkGoldenrod;
                fontSize = 20;
            }
            else if (supporter.Tier.Contains("Silver", StringComparison.OrdinalIgnoreCase))
            {
                color = isDarkMode ? SKColors.Cornsilk : SKColors.SlateGray;
                fontSize = 16;
            }
        }

        s_measureFont.Size = fontSize;
        float textWidth = s_measureFont.MeasureText(text);
        s_measureFont.GetFontMetrics(out var metrics);
        float textHeight = metrics.Descent - metrics.Ascent;

        const float paddingH = 8;
        const float paddingV = 3;

        int imgWidth = Math.Max(1, (int)Math.Ceiling(textWidth + paddingH * 2));
        int imgHeight = Math.Max(1, (int)Math.Ceiling(textHeight + paddingV * 2));

        using var surface = SKSurface.Create(new SKImageInfo(imgWidth, imgHeight));
        textPaint.Color = color;
        font.Size = fontSize;

        surface.Canvas.Clear(SKColors.Transparent);
        var rect = new SKRect(0, 0, imgWidth, imgHeight);
        surface.Canvas.DrawRoundRect(rect, 6, 6, s_tagBgPaint);

        float textX = paddingH;
        float textY = paddingV - metrics.Ascent;
        surface.Canvas.DrawText(text, textX, textY, font, textPaint);

        var image = surface.Snapshot();

        return new SphereTag
        {
            HalfWidth = imgWidth / 2.0,
            HalfHeight = imgHeight / 2.0,
            CachedImage = image
        };
    }

    private void PerformRotation(double rotX, double rotY)
    {
        var tags = _tagBatch?.Tags;
        if (tags == null || tags.Count == 0) return;

        double sinX = Math.Sin(rotX);
        double cosX = Math.Cos(rotX);
        double sinY = Math.Sin(rotY);
        double cosY = Math.Cos(rotY);

        for (var i = 0; i < tags.Count; i++)
        {
            var tag = tags[i];
            double x = tag.X;
            double y = tag.Y;
            double z = tag.Z;

            double x1 = x * cosY - z * sinY;
            double z1 = z * cosY + x * sinY;

            double y2 = y * cosX - z1 * sinX;
            double z2 = z1 * cosX + y * sinX;

            tag.X = x1;
            tag.Y = y2;
            tag.Z = z2;

            double len = Math.Sqrt(tag.X * tag.X + tag.Y * tag.Y + tag.Z * tag.Z);
            if (len > 0)
            {
                double s = _radius / len;
                tag.X *= s;
                tag.Y *= s;
                tag.Z *= s;
            }
        }

        tags.Sort(s_zOrderComparer);
    }

    public override void Render(DrawingContext context)
    {
        var batch = _tagBatch;
        if (batch == null || batch.Tags.Count == 0) return;

        double cx = Bounds.Width / 2;
        double cy = Bounds.Height / 2;
        double radius = _radius;
        if (radius <= 0) return;

        var tags = batch.Tags;
        var count = tags.Count;

        var pool = ArrayPool<TagRenderData>.Shared;
        var dataArray = pool.Rent(count);

        int renderCount = 0;

        for (var i = 0; i < count; i++)
        {
            var tag = tags[i];

            double tagScale = (radius * 2 + tag.Z) / (radius * 3);
            double alpha = (tag.Z + radius) / (2 * radius);

            if (count >= 1000)
            {
                if (tagScale < 0.45 || alpha < 0.45) continue;
            }
            else if (count >= 500)
            {
                if (tagScale < 0.3 || alpha < 0.3) continue;
            }
            else
            {
                if (tagScale < 0.1 || alpha < 0.0666666666) continue;
            }

            double opacity = Math.Clamp(alpha + 0.2, 0.2, 1.0);
            float x = (float)(cx + tag.X);
            float y = (float)(cy + tag.Y);
            float s = (float)tagScale;

            dataArray[renderCount++] = new TagRenderData(
                tag.CachedImage!,
                x,
                y,
                s,
                (float)opacity
            );
        }

        if (renderCount == 0)
        {
            pool.Return(dataArray, clearArray: true);
            return;
        }

        var op = new SphereDrawOperation(Bounds, batch, dataArray, renderCount);
        context.Custom(op);
    }

    private readonly struct TagRenderData
    {
        public readonly SKImage? Image;
        public readonly float X;
        public readonly float Y;
        public readonly float Scale;
        public readonly float Opacity;

        public TagRenderData(SKImage image, float x, float y, float scale, float opacity)
        {
            Image = image;
            X = x;
            Y = y;
            Scale = scale;
            Opacity = opacity;
        }
    }

    /// <summary>
    /// Ref-counted owner of pre-rendered <see cref="SKImage"/> textures so UI-thread rebuilds
    /// never dispose an image while Avalonia's render thread is still drawing a previous frame.
    /// </summary>
    private sealed class TagBatch
    {
        private int _refCount = 1;

        public List<SphereTag> Tags { get; }

        public TagBatch(List<SphereTag> tags)
        {
            Tags = tags;
        }

        public void AddRef() => Interlocked.Increment(ref _refCount);

        public void Release()
        {
            if (Interlocked.Decrement(ref _refCount) != 0) return;

            for (int i = 0; i < Tags.Count; i++)
            {
                Tags[i].CachedImage?.Dispose();
                Tags[i].CachedImage = null;
            }

            Tags.Clear();
        }
    }

    private sealed class SphereDrawOperation : ICustomDrawOperation
    {
        private static readonly ThreadLocal<SKPaint> s_paintCache = new(() => new SKPaint
        {
            IsAntialias = true
        });

        private static readonly SKSamplingOptions s_linearSampling = new(SKFilterMode.Linear);

        private readonly TagBatch _batch;
        private readonly TagRenderData[] _rentedData;
        private readonly int _count;
        private int _disposed;

        public Rect Bounds { get; }

        public SphereDrawOperation(Rect bounds, TagBatch batch, TagRenderData[] rentedData, int count)
        {
            Bounds = bounds;
            _batch = batch;
            _batch.AddRef();
            _rentedData = rentedData;
            _count = count;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

            ArrayPool<TagRenderData>.Shared.Return(_rentedData, clearArray: true);
            _batch.Release();
        }

        public bool HitTest(Point p) => false;

        public bool Equals(ICustomDrawOperation? other) => false;

        public void Render(ImmediateDrawingContext context)
        {
            var leaseFeature = context.TryGetFeature<ISkiaSharpApiLeaseFeature>();
            if (leaseFeature == null) return;

            using var lease = leaseFeature.Lease();
            var canvas = lease.SkCanvas;

            var paint = s_paintCache.Value!;

            for (var i = 0; i < _count; i++)
            {
                ref readonly var tag = ref _rentedData[i];
                if (tag.Image == null) continue;

                paint.Color = SKColors.White.WithAlpha((byte)(255 * tag.Opacity));

                var w = tag.Image.Width * tag.Scale;
                var h = tag.Image.Height * tag.Scale;

                var dest = SKRect.Create(
                    tag.X - w / 2.0f,
                    tag.Y - h / 2.0f,
                    w,
                    h);

                canvas.DrawImage(tag.Image, dest, s_linearSampling, paint);
            }
        }
    }

    private sealed class SphereTag
    {
        public SKImage? CachedImage { get; set; }

        public double HalfWidth { get; init; }
        public double HalfHeight { get; init; }
        public double X { get; set; }
        public double Y { get; set; }
        public double Z { get; set; }
    }
}
