using System;
using System.Diagnostics;
using System.Windows.Media;

namespace Island.Rendering;

/// <summary>
/// Interruptible damped spring physics animator driven by WPF's CompositionTarget.Rendering.
/// Preserves momentum on rapid hover/unhover and detaches automatically when settled (0% idle CPU).
/// </summary>
public sealed class IslandSpringEngine : IDisposable
{
    public struct SpringChannel
    {
        public double Value;
        public double Target;
        public double Velocity;
        public double Stiffness;
        public double Damping;
        public double Epsilon;

        public SpringChannel(double initial, double stiffness, double damping, double epsilon = 0.08)
        {
            Value = initial;
            Target = initial;
            Velocity = 0;
            Stiffness = stiffness;
            Damping = damping;
            Epsilon = epsilon;
        }

        public bool Step(double dt)
        {
            double disp = Value - Target;
            double accel = -Stiffness * disp - Damping * Velocity;
            Velocity += accel * dt;
            Value += Velocity * dt;

            if (Math.Abs(Value - Target) <= Epsilon && Math.Abs(Velocity) <= Epsilon * 2.5)
            {
                Value = Target;
                Velocity = 0;
                return false;
            }
            return true;
        }
    }

    // Crisp, responsive iOS Dynamic Island spring physics (fast 220-280ms settle with delicate bounce)
    public SpringChannel Width = new(148, stiffness: 460, damping: 35, epsilon: 0.25);
    public SpringChannel Height = new(32, stiffness: 440, damping: 34, epsilon: 0.25);
    public SpringChannel CornerRadius = new(16, stiffness: 460, damping: 36, epsilon: 0.12);
    public SpringChannel StatusOpacity = new(0, stiffness: 420, damping: 36, epsilon: 0.01);
    public SpringChannel PanelOpacity = new(0, stiffness: 380, damping: 34, epsilon: 0.01);
    public SpringChannel MessageOpacity = new(0, stiffness: 420, damping: 36, epsilon: 0.01);

    private readonly Action _onFrame;
    private readonly Action? _onSettled;
    private bool _running;
    private long _lastTicks;
    private bool _disposed;

    public bool IsAnimating => _running;

    public IslandSpringEngine(Action onFrame, Action? onSettled = null)
    {
        _onFrame = onFrame;
        _onSettled = onSettled;
    }

    public void SetTargets(
        double width,
        double height,
        double cornerRadius,
        double statusOpacity,
        double panelOpacity,
        double messageOpacity,
        bool snappy = false)
    {
        double kScale = snappy ? 1.22 : 1.0;
        Width.Stiffness = 460 * kScale;
        Width.Damping = snappy ? 39 : 34.5;
        Height.Stiffness = 440 * kScale;
        Height.Damping = snappy ? 38 : 33.5;

        Width.Target = width;
        Height.Target = height;
        CornerRadius.Target = cornerRadius;
        StatusOpacity.Target = statusOpacity;
        PanelOpacity.Target = panelOpacity;
        MessageOpacity.Target = messageOpacity;

        EnsureRunning();
    }

    public void SnapTo(double width, double height, double cornerRadius, double statusOpacity, double panelOpacity, double messageOpacity)
    {
        Width.Value = Width.Target = width; Width.Velocity = 0;
        Height.Value = Height.Target = height; Height.Velocity = 0;
        CornerRadius.Value = CornerRadius.Target = cornerRadius; CornerRadius.Velocity = 0;
        StatusOpacity.Value = StatusOpacity.Target = statusOpacity; StatusOpacity.Velocity = 0;
        PanelOpacity.Value = PanelOpacity.Target = panelOpacity; PanelOpacity.Velocity = 0;
        MessageOpacity.Value = MessageOpacity.Target = messageOpacity; MessageOpacity.Velocity = 0;
        Stop();
        _onFrame();
    }

    private void EnsureRunning()
    {
        if (_running || _disposed) return;
        _running = true;
        _lastTicks = Stopwatch.GetTimestamp();
        CompositionTarget.Rendering += OnRenderFrame;
    }

    private void Stop()
    {
        if (!_running) return;
        _running = false;
        CompositionTarget.Rendering -= OnRenderFrame;
    }

    private void OnRenderFrame(object? sender, EventArgs e)
    {
        if (_disposed) { Stop(); return; }

        long now = Stopwatch.GetTimestamp();
        double dt = (now - _lastTicks) / (double)Stopwatch.Frequency;
        _lastTicks = now;

        // Clamp dt to protect stability across frame hiccups or sleep wake
        dt = Math.Clamp(dt, 0.001, 0.032);

        // 2 substeps per frame for unconditionally smooth spring integration even on 60Hz monitors
        double subDt = dt * 0.5;
        bool active = false;
        for (int s = 0; s < 2; s++)
        {
            bool a = Width.Step(subDt);
            bool b = Height.Step(subDt);
            bool c = CornerRadius.Step(subDt);
            bool d = StatusOpacity.Step(subDt);
            bool f = PanelOpacity.Step(subDt);
            bool g = MessageOpacity.Step(subDt);
            active = a || b || c || d || f || g;
        }

        _onFrame();

        if (!active)
        {
            Stop();
            _onSettled?.Invoke();
        }
    }

    public void Dispose()
    {
        _disposed = true;
        Stop();
    }
}
