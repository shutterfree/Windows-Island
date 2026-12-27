using System;
using System.Diagnostics;
using System.Windows.Media;

namespace Island.Rendering;

/// <summary>
/// Apple-inspired interruptible analytical damped spring physics animator driven by WPF's CompositionTarget.Rendering.
/// Uses exact closed-form damped harmonic oscillator math (100% frame-rate invariant across 60/120/144/240Hz),
/// asymmetric expand-vs-collapse damping (organic expansion, critically-damped decisive retraction),
/// and detaches automatically when settled (0% idle CPU).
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

        /// <summary>
        /// Configures stiffness and damping using Apple SwiftUI's perceptual Spring(response:, dampingFraction:) model:
        /// omega0 = 2*pi / responseSec, stiffness = omega0^2, damping = 2 * dampingRatio * omega0.
        /// </summary>
        public void ConfigureFromResponse(double responseSec, double dampingRatio)
        {
            double resp = Math.Clamp(responseSec, 0.06, 2.0);
            double zeta = Math.Clamp(dampingRatio, 0.45, 1.5);
            double omega0 = (2.0 * Math.PI) / resp;
            Stiffness = omega0 * omega0;
            Damping = 2.0 * zeta * omega0;
        }

        /// <summary>
        /// Exact analytical closed-form integration of x'' + c*x' + k*x = 0.
        /// Unconditionally stable and frame-rate independent for any dt > 0.
        /// </summary>
        public bool Step(double dt)
        {
            if (dt <= 0)
                return Math.Abs(Value - Target) > Epsilon || Math.Abs(Velocity) > Epsilon * 2.5;

            double x0 = Value - Target;
            double v0 = Velocity;
            double k = Math.Max(1.0, Stiffness);
            double c = Math.Max(0.1, Damping);
            double omega0 = Math.Sqrt(k);
            double zeta = c / (2.0 * omega0);

            double x;
            double v;

            if (zeta < 0.9995)
            {
                // Underdamped: organic Apple Dynamic Island elasticity
                double decay = Math.Exp(-zeta * omega0 * dt);
                double omegaD = omega0 * Math.Sqrt(1.0 - zeta * zeta);
                double cos = Math.Cos(omegaD * dt);
                double sin = Math.Sin(omegaD * dt);
                double a = x0;
                double b = (v0 + zeta * omega0 * x0) / omegaD;

                x = decay * (a * cos + b * sin);
                v = decay * ((omegaD * b - zeta * omega0 * a) * cos - (omegaD * a + zeta * omega0 * b) * sin);
            }
            else if (zeta <= 1.0005)
            {
                // Critically damped: fastest settle with zero overshoot
                double decay = Math.Exp(-omega0 * dt);
                double a = x0;
                double b = v0 + omega0 * x0;

                x = decay * (a + b * dt);
                v = decay * (b - omega0 * (a + b * dt));
            }
            else
            {
                // Overdamped: smooth velvety deceleration with zero overshoot
                double gamma = omega0 * Math.Sqrt(zeta * zeta - 1.0);
                double r1 = -zeta * omega0 + gamma;
                double r2 = -zeta * omega0 - gamma;
                double c1 = (v0 - r2 * x0) / (r1 - r2);
                double c2 = x0 - c1;
                double e1 = Math.Exp(r1 * dt);
                double e2 = Math.Exp(r2 * dt);

                x = c1 * e1 + c2 * e2;
                v = c1 * r1 * e1 + c2 * r2 * e2;
            }

            Value = Target + x;
            Velocity = v;

            if (Math.Abs(Value - Target) <= Epsilon && Math.Abs(Velocity) <= Epsilon * 2.5)
            {
                Value = Target;
                Velocity = 0;
                return false;
            }
            return true;
        }
    }

    // Calibrated Apple Dynamic Island spring defaults (response ~0.30s, dampingRatio ~0.85)
    public SpringChannel Width = new(148, stiffness: 430, damping: 35.5, epsilon: 0.22);
    public SpringChannel Height = new(32, stiffness: 410, damping: 34.5, epsilon: 0.22);
    public SpringChannel CornerRadius = new(16, stiffness: 430, damping: 36, epsilon: 0.10);
    public SpringChannel StatusOpacity = new(0, stiffness: 420, damping: 36, epsilon: 0.008);
    public SpringChannel PanelOpacity = new(0, stiffness: 380, damping: 34, epsilon: 0.008);
    public SpringChannel MessageOpacity = new(0, stiffness: 420, damping: 36, epsilon: 0.008);

    // Filter out WPF's duplicate same-frame CompositionTarget.Rendering notifications via RenderingTime + 3.2ms guard,
    // allowing tear-free native VSync pacing across 60Hz, 120Hz, 144Hz, 165Hz, and 240Hz without jitter drops or beat judder.
    private const double MinFrameIntervalSec = 0.0032;

    private readonly Action _onFrame;
    private readonly Action? _onSettled;
    private bool _running;
    private long _lastTicks;
    private TimeSpan _lastRenderingTime = TimeSpan.MinValue;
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
        // Apple Dynamic Island axis-aware asymmetric physics:
        // - Expanding: Width leads slightly ahead of Height with gentle organic elasticity (dampingRatio 0.84-0.86)
        // - Collapsing/Retracting: Height tucks slightly ahead of Width with decisive critical damping (0.98, zero bounce)
        // - Mixed transitions (one axis grows while the other shrinks): shrinking axis NEVER overshoots inward
        bool expandingW = width > Width.Value + 4.0;
        bool expandingH = height > Height.Value + 4.0;
        bool expandingAny = expandingW || expandingH;

        if (expandingW)
            Width.ConfigureFromResponse(snappy ? 0.25 : 0.29, 0.84);
        else
            Width.ConfigureFromResponse(snappy ? 0.22 : 0.25, 0.98);

        if (expandingH)
            Height.ConfigureFromResponse(snappy ? 0.28 : 0.32, 0.86);
        else
            Height.ConfigureFromResponse(snappy ? 0.19 : 0.22, 0.98);

        if (expandingAny)
            CornerRadius.ConfigureFromResponse(snappy ? 0.26 : 0.30, 0.91);
        else
            CornerRadius.ConfigureFromResponse(snappy ? 0.21 : 0.24, 0.98);

        // Asymmetric opacity choreography: outgoing content clears swiftly before pill shrinks,
        // incoming content blooms smoothly as the shell reaches target dimensions.
        ConfigureOpacityChannel(ref StatusOpacity, statusOpacity);
        ConfigureOpacityChannel(ref PanelOpacity, panelOpacity);
        ConfigureOpacityChannel(ref MessageOpacity, messageOpacity);

        Width.Target = width;
        Height.Target = height;
        CornerRadius.Target = cornerRadius;
        StatusOpacity.Target = statusOpacity;
        PanelOpacity.Target = panelOpacity;
        MessageOpacity.Target = messageOpacity;

        EnsureRunning();
    }

    private static void ConfigureOpacityChannel(ref SpringChannel channel, double nextTarget)
    {
        bool fadingOut = nextTarget < channel.Value - 0.01;
        channel.ConfigureFromResponse(fadingOut ? 0.14 : 0.24, fadingOut ? 1.0 : 0.96);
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
        _lastRenderingTime = TimeSpan.MinValue;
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

        if (e is RenderingEventArgs rea)
        {
            if (rea.RenderingTime == _lastRenderingTime) return;
            _lastRenderingTime = rea.RenderingTime;
        }

        long now = Stopwatch.GetTimestamp();
        double dt = (now - _lastTicks) / (double)Stopwatch.Frequency;
        if (dt < MinFrameIntervalSec) return;
        _lastTicks = now;

        // Clamp dt to protect visual continuity across sleep wake or brief system stalls
        dt = Math.Clamp(dt, 0.001, 0.045);

        // Analytical spring is exact for any dt -> single step per channel with zero drift
        bool a = Width.Step(dt);
        bool b = Height.Step(dt);
        bool c = CornerRadius.Step(dt);
        bool d = StatusOpacity.Step(dt);
        bool f = PanelOpacity.Step(dt);
        bool g = MessageOpacity.Step(dt);
        bool active = a || b || c || d || f || g;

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
