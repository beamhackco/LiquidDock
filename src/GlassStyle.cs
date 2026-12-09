namespace LiquidDock;

/// <summary>
/// Look and feel. Lengths are in DIPs (1 = 1 px at 100% scaling) at 48 px icons, and
/// grow with the icons.
/// </summary>
internal sealed record GlassStyle
{
    public const float BaseIcon = 48, MinIcon = 32, MaxIcon = 72;

    public float IconSize { get; init; } = BaseIcon;
    public float K => IconSize / BaseIcon;

    // Layout, measured from the reference.
    public float IconGap { get; init; } = 16;
    public float Padding { get; init; } = 18;
    public float PanelHeight { get; init; } = 82;
    public float BottomGap { get; init; } = 6;
    public float Radius { get; init; } = 33;
    public float CornerPower { get; init; } = 2.5f;
    public float IconRadius { get; init; } = 13;
    public float DotRadius { get; init; } = 2.7f;

    // Glass.
    public float BlurSigma { get; init; } = 3;
    public float Bevel { get; init; } = 16;
    public float Thickness { get; init; } = 18;
    public float Dome { get; init; } = 5;
    public float Dispersion { get; init; } = 0.06f;
    public float TintMul { get; init; } = 0.96f;
    public float TintAdd { get; init; } = 0.134f;
    public float RimTop { get; init; } = 0.25f;
    public float RimBottom { get; init; } = 0.21f;
    public float RimSide { get; init; } = 0.09f;
    public float ShadowAlpha { get; init; } = 0.035f;
    public float ShadowSigma { get; init; } = 9;
    public float ShadowDrop { get; init; } = 3;

    // Motion.
    public float MagnifyScale { get; init; } = 1.55f;
    /// <summary>How far from the pointer icons still grow.</summary>
    public float MagnifyRange { get; init; } = 156;
    public float BounceHeight { get; init; } = 34;
    public float BounceSeconds { get; init; } = 0.62f;

    /// <summary>Room above the panel for magnified icons, bounces, drags and labels.</summary>
    public const float Headroom = 112;
    /// <summary>Space around the panel that its shadow can reach.</summary>
    public const float ShadowReach = 26;

    /// <summary>Height of the drawing window: enough for the largest icons, so it never has to change.</summary>
    public int WindowHeight(float scale) => (int)MathF.Round((PanelHeight + BottomGap + Headroom) * MaxIcon / BaseIcon * scale);

    /// <summary>Space to keep free at the bottom of the screen, with a gap (DIPs) between windows and dock.</summary>
    public int ReservedHeight(float scale, float gap) =>
        (int)MathF.Round(((PanelHeight + BottomGap) * K + MathF.Max(BottomGap * K, gap)) * scale);

    public static GlassStyle From(Settings s) => new()
    {
        IconSize = Math.Clamp(s.IconSize, MinIcon, MaxIcon),
        MagnifyScale = Math.Clamp(s.Magnify, 1, 2),
        BlurSigma = Math.Clamp(s.Frost, 0, 12),
    };
}
