namespace KionController.App.Controls;

public sealed class JoystickMovedEventArgs(double x, double y, bool interacting, bool started = false) : EventArgs
{
    public double X { get; } = x;
    public double Y { get; } = y;
    public bool Interacting { get; } = interacting;
    public bool Started { get; } = started;
}

/// <summary>Virtual two-axis joystick. Returns to center on release. X/Y range -1..1 (Y up = positive).</summary>
public sealed class JoystickView : GraphicsView, IDrawable
{
    private double _x, _y;
    private bool _active;

    public event EventHandler<JoystickMovedEventArgs>? Moved;

    public static readonly BindableProperty IsActiveProperty =
        BindableProperty.Create(nameof(IsActive), typeof(bool), typeof(JoystickView), true, propertyChanged: (b, _, _) => ((JoystickView)b).Release());

    public bool IsActive
    {
        get => (bool)GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    public JoystickView()
    {
        Drawable = this;
        StartInteraction += (_, e) => { if (e.Touches.Length > 0) Update(e.Touches[0]); };
        DragInteraction += (_, e) => { if (_active && e.Touches.Length > 0) Update(e.Touches[0]); };
        EndInteraction += (_, _) => Release();
        CancelInteraction += (_, _) => Release();
        if (Application.Current is { } app) app.RequestedThemeChanged += (_, _) => Invalidate();
    }

    private (float cx, float cy, float radius, float knob, float max) Geometry()
    {
        var r = (float)Math.Min(Width, Height) / 2f;
        var knob = r * 0.28f;
        return ((float)Width / 2f, (float)Height / 2f, r, knob, r - knob);
    }

    private void Update(PointF p)
    {
        if (!IsActive) return;
        var (cx, cy, _, _, max) = Geometry();
        if (max <= 0) return;

        double dx = p.X - cx, dy = p.Y - cy;
        var len = Math.Sqrt(dx * dx + dy * dy);
        if (len > max) { dx *= max / len; dy *= max / len; }

        _x = dx / max;
        _y = -dy / max;
        var started = !_active;
        _active = true;
        Invalidate();
        Moved?.Invoke(this, new JoystickMovedEventArgs(_x, _y, true, started));
    }

    public void Release()
    {
        _x = 0; _y = 0; _active = false;
        Invalidate();
        Moved?.Invoke(this, new JoystickMovedEventArgs(0, 0, false));
    }

    public void Draw(ICanvas canvas, RectF dirtyRect)
    {
        var (cx, cy, r, knob, max) = Geometry();

        canvas.FillColor = IsActive ? Color.FromArgb("#E3E3EA") : Color.FromArgb("#C8C8CC");
        canvas.FillCircle(cx, cy, r);

        canvas.StrokeColor = Color.FromArgb("#B5B5C0");
        canvas.StrokeSize = 2;
        canvas.DrawCircle(cx, cy, r * 0.62f);

        var kx = cx + (float)_x * max;
        var ky = cy - (float)_y * max;
        canvas.FillColor = IsActive ? (_active ? Color.FromArgb("#0F8CA0") : Color.FromArgb("#1BA3B8")) : Colors.Gray;
        canvas.FillCircle(kx, ky, knob);
        canvas.StrokeColor = Color.FromArgb("#0A5F6E");
        canvas.DrawCircle(kx, ky, knob);
    }
}
