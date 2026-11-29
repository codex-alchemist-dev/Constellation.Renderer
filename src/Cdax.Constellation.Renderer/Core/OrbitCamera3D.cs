namespace Cdax.Constellation.Renderer.Core;

/// <summary>
/// Orbit, pan and dolly controller for the 3D view. It turns pointer deltas into a <see cref="PerspectiveCamera3D"/>
/// and never lets the pitch flip over the pole. Right-handed, y up: yaw 0 looks down -z at the target.
/// </summary>
public sealed class OrbitCamera3D
{
    /// <summary>Largest pitch in radians, a hair short of straight up or down so the up vector stays defined.</summary>
    public const float MaxPitch = 1.5607964f;

    /// <summary>Closest the eye may get to the target.</summary>
    public const float MinDistance = 1e-3f;

    /// <summary>Radians turned per pixel of pointer travel.</summary>
    public const float RadiansPerPixel = 0.005f;

    private float _pitch = 0.4f;
    private float _distance = 100f;

    public float TargetX { get; private set; }

    public float TargetY { get; private set; }

    public float TargetZ { get; private set; }

    /// <summary>Turn about the vertical axis, in radians.</summary>
    public float Yaw { get; private set; }

    /// <summary>Elevation in radians, kept within plus or minus <see cref="MaxPitch"/>.</summary>
    public float Pitch
    {
        get => _pitch;
        private set => _pitch = Math.Clamp(value, -MaxPitch, MaxPitch);
    }

    /// <summary>Eye to target distance, at least <see cref="MinDistance"/>.</summary>
    public float Distance
    {
        get => _distance;
        private set => _distance = Math.Max(value, MinDistance);
    }

    /// <summary>Vertical field of view in radians.</summary>
    public float VerticalFovRadians { get; set; } = 1.0471976f;

    /// <summary>The eye position.</summary>
    public (float X, float Y, float Z) Eye
    {
        get
        {
            float cp = MathF.Cos(Pitch);
            return (
                TargetX + (Distance * cp * MathF.Sin(Yaw)),
                TargetY + (Distance * MathF.Sin(Pitch)),
                TargetZ + (Distance * cp * MathF.Cos(Yaw)));
        }
    }

    /// <summary>Turns the view by a pointer drag. Dragging right swings the scene right.</summary>
    public void Orbit(float deltaXPixels, float deltaYPixels)
    {
        Yaw -= deltaXPixels * RadiansPerPixel;
        Pitch += deltaYPixels * RadiansPerPixel;
    }

    /// <summary>Slides the target in the view plane. Content follows the pointer, as in <see cref="Camera2D.PanPixels"/>.</summary>
    public void Pan(float deltaXPixels, float deltaYPixels, int viewportHeightPixels)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(viewportHeightPixels);
        float worldPerPixel = 2f * Distance * MathF.Tan(VerticalFovRadians * 0.5f) / viewportHeightPixels;
        float cy = MathF.Cos(Yaw);
        float sy = MathF.Sin(Yaw);
        float sp = MathF.Sin(Pitch);
        float cp = MathF.Cos(Pitch);

        // Camera right is (cos yaw, 0, -sin yaw); camera up is (-sin pitch * sin yaw, cos pitch, -sin pitch * cos yaw).
        float moveRight = -deltaXPixels * worldPerPixel;
        float moveUp = deltaYPixels * worldPerPixel;
        TargetX += (moveRight * cy) + (moveUp * -sp * sy);
        TargetY += moveUp * cp;
        TargetZ += (moveRight * -sy) + (moveUp * -sp * cy);
    }

    /// <summary>Moves the eye toward (factor below 1) or away from (above 1) the target.</summary>
    public void Dolly(float factor)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(factor);
        Distance *= factor;
    }

    /// <summary>Centres the view on a point.</summary>
    public void CenterOn(float x, float y, float z)
    {
        TargetX = x;
        TargetY = y;
        TargetZ = z;
    }

    /// <summary>Centres on a sphere and backs off until the whole sphere fits the vertical field of view.</summary>
    public void Frame(float centerX, float centerY, float centerZ, float radius)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(radius);
        CenterOn(centerX, centerY, centerZ);
        Distance = Math.Max(radius / MathF.Sin(VerticalFovRadians * 0.5f), MinDistance);
    }

    /// <summary>
    /// Builds the camera for this frame. The near plane scales with the distance and the far plane is infinite (reversed
    /// depth keeps precision over the whole range), so zooming into a dense cluster does not clip it.
    /// </summary>
    public PerspectiveCamera3D ToPerspective()
    {
        (float ex, float ey, float ez) = Eye;
        return new PerspectiveCamera3D(
            ex, ey, ez,
            TargetX, TargetY, TargetZ,
            VerticalFovRadians,
            Near: Math.Max(Distance * 0.001f, 1e-4f),
            Far: float.PositiveInfinity,
            ReversedZ: true);
    }
}
