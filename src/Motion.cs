using System.Diagnostics;

namespace LiquidDock;

/// <summary>
/// A damped spring solved exactly, so the path is the same at any frame rate and a
/// late frame never adds error. Changing Target mid-flight keeps the current velocity.
/// </summary>
internal struct Spring
{
    public float Value, Velocity, Target;

    public Spring(float value) { Value = Target = value; Velocity = 0; }

    /// <summary>Jumps to a value and stops.</summary>
    public void Set(float value) { Value = Target = value; Velocity = 0; }

    /// <param name="response">Seconds, roughly the time to get there.</param>
    /// <param name="damping">1 = no overshoot, lower = bouncier.</param>
    /// <param name="epsilon">Distance at which it counts as arrived.</param>
    /// <returns>True while still moving.</returns>
    public bool Step(float dt, float response, float damping, float epsilon)
    {
        float x = Value - Target, v = Velocity;
        if (x == 0 && v == 0) return false;

        float w = 2 * MathF.PI / response;
        if (damping >= 1)
        {
            float c = v + w * x, e = MathF.Exp(-w * dt);
            x = (x + c * dt) * e;
            v = (v - c * w * dt) * e;
        }
        else
        {
            float wd = w * MathF.Sqrt(1 - damping * damping), a = damping * w;
            float b = (v + a * x) / wd, e = MathF.Exp(-a * dt);
            (float sin, float cos) = MathF.SinCos(wd * dt);
            float x0 = x;
            x = e * (x0 * cos + b * sin);
            v = e * ((b * wd - a * x0) * cos - (a * b + x0 * wd) * sin);
        }

        if (MathF.Abs(x) < epsilon && MathF.Abs(v) < epsilon * 20)
        {
            Set(Target);
            return false;
        }
        Value = Target + x;
        Velocity = v;
        return true;
    }
}

/// <summary>
/// Turns noisy wake-up times into whole refresh intervals. Stepping the springs by
/// raw measured time would put the wake-up jitter on screen.
/// </summary>
internal sealed class FrameClock(double refreshHz)
{
    private readonly double _interval = 1 / refreshHz;
    private long _last;
    private double _drift;

    /// <summary>Call after a pause so the first frame isn't one huge step.</summary>
    public void Restart() { _last = 0; _drift = 0; }

    public float Tick()
    {
        long now = Stopwatch.GetTimestamp();
        double elapsed = _last == 0 ? _interval : (now - _last) / (double)Stopwatch.Frequency;
        _last = now;

        double frames = Math.Max(1, Math.Round((elapsed + _drift) / _interval));
        double step = frames * _interval;
        _drift += elapsed - step;
        // After a real stall, continue from here instead of jumping to catch up.
        if (frames > 6) { step = 2 * _interval; _drift = 0; }
        return (float)step;
    }
}
