using System.Runtime.CompilerServices;

namespace Cdax.Constellation.Renderer.Core;

/// <summary>
/// One frame's world-to-clip transform plus the viewport size, in a shape the point and line planner can test
/// against without branching on 2D or 3D. Clip space follows the Vulkan convention: x and y inside [-w, w], depth
/// inside [0, w]. A 2D orthographic camera and a 3D perspective camera both reduce to this, so the planner has one
/// code path. Build one per frame; it is immutable.
/// </summary>
public sealed class ProjectionView
{
    /// <summary>Outcode bit: x below the left edge.</summary>
    public const int OutLeft = 1;

    /// <summary>Outcode bit: x beyond the right edge.</summary>
    public const int OutRight = 2;

    /// <summary>Outcode bit: y below the lower clip edge.</summary>
    public const int OutBottom = 4;

    /// <summary>Outcode bit: y beyond the upper clip edge.</summary>
    public const int OutTop = 8;

    /// <summary>Outcode bit: in front of the near plane (or behind the eye).</summary>
    public const int OutNear = 16;

    /// <summary>Outcode bit: beyond the far plane.</summary>
    public const int OutFar = 32;

    /// <summary>Every outcode bit. Returned for points that cannot be projected (NaN or infinite).</summary>
    public const int OutAll = 63;

    private readonly float[] _m = new float[16];
    private readonly bool _flipY;

    private ProjectionView(ReadOnlySpan<float> columnMajor, int widthPixels, int heightPixels, bool flipY)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(widthPixels);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(heightPixels);
        if (columnMajor.Length < 16)
        {
            throw new ArgumentException("A 4x4 matrix needs 16 floats.", nameof(columnMajor));
        }

        columnMajor[..16].CopyTo(_m);
        WidthPixels = widthPixels;
        HeightPixels = heightPixels;
        _flipY = flipY;
    }

    /// <summary>Viewport width in pixels.</summary>
    public int WidthPixels { get; }

    /// <summary>Viewport height in pixels.</summary>
    public int HeightPixels { get; }

    /// <summary>The 2D pan and zoom view. Screen y points down, as in <see cref="Camera2D"/>.</summary>
    public static ProjectionView ForCamera2D(Camera2D camera, int widthPixels, int heightPixels)
    {
        ArgumentNullException.ThrowIfNull(camera);
        Span<float> m = stackalloc float[16];
        camera.WriteProjection(m, widthPixels, heightPixels);
        return new ProjectionView(m, widthPixels, heightPixels, flipY: false);
    }

    /// <summary>The 3D perspective view. Camera space has y up, so pixel y is flipped to point down.</summary>
    public static ProjectionView ForCamera3D(PerspectiveCamera3D camera, int widthPixels, int heightPixels)
    {
        ArgumentNullException.ThrowIfNull(camera);
        Span<float> m = stackalloc float[16];
        camera.WriteViewProjection(m, (float)widthPixels / heightPixels);
        return new ProjectionView(m, widthPixels, heightPixels, flipY: true);
    }

    /// <summary>A view from a column-major world-to-clip matrix you built yourself. Depth must map to [0, w].</summary>
    public static ProjectionView FromMatrix(ReadOnlySpan<float> columnMajor, int widthPixels, int heightPixels, bool flipY = false) =>
        new(columnMajor, widthPixels, heightPixels, flipY);

    /// <summary>Transforms a world point to homogeneous clip space.</summary>
    public void ToClip(float x, float y, float z, out float cx, out float cy, out float cz, out float cw)
    {
        float[] m = _m;
        cx = (m[0] * x) + (m[4] * y) + (m[8] * z) + m[12];
        cy = (m[1] * x) + (m[5] * y) + (m[9] * z) + m[13];
        cz = (m[2] * x) + (m[6] * y) + (m[10] * z) + m[14];
        cw = (m[3] * x) + (m[7] * y) + (m[11] * z) + m[15];
    }

    /// <summary>
    /// Cohen-Sutherland style outcode of a world point against the six clip planes. Zero means inside. Two points whose
    /// outcodes share a bit are on the same outer side of one plane, so the segment between them is invisible.
    /// </summary>
    public int Outcode(float x, float y, float z)
    {
        ToClip(x, y, z, out float cx, out float cy, out float cz, out float cw);
        return OutcodeClip(cx, cy, cz, cw);
    }

    /// <summary>Outcode of a point already in clip space.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int OutcodeClip(float cx, float cy, float cz, float cw)
    {
        if (!float.IsFinite(cx) || !float.IsFinite(cy) || !float.IsFinite(cz) || !float.IsFinite(cw))
        {
            return OutAll;
        }

        // At or behind the eye plane the perspective divide flips sign, so the plane tests below mean nothing.
        // Such a point is in front of the near plane by definition.
        if (cw <= 0f)
        {
            return OutNear;
        }

        int code = 0;
        if (cx < -cw)
        {
            code |= OutLeft;
        }
        else if (cx > cw)
        {
            code |= OutRight;
        }

        if (cy < -cw)
        {
            code |= OutBottom;
        }
        else if (cy > cw)
        {
            code |= OutTop;
        }

        if (cz < 0f)
        {
            code |= OutNear;
        }
        else if (cz > cw)
        {
            code |= OutFar;
        }

        return code;
    }

    /// <summary>
    /// Projects a world point to pixels (origin top left, y down). Returns false when the point is at or behind the
    /// eye plane, where the perspective divide is meaningless.
    /// </summary>
    public bool TryProject(float x, float y, float z, out float pixelX, out float pixelY)
    {
        ToClip(x, y, z, out float cx, out float cy, out _, out float cw);
        if (!(cw > 1e-12f))
        {
            pixelX = 0f;
            pixelY = 0f;
            return false;
        }

        float ndcX = cx / cw;
        float ndcY = cy / cw;
        pixelX = ((ndcX * 0.5f) + 0.5f) * WidthPixels;
        pixelY = (((_flipY ? -ndcY : ndcY) * 0.5f) + 0.5f) * HeightPixels;
        return true;
    }

    /// <summary>A copy of the matrix in locals, for the planner's hot loops.</summary>
    internal ClipTransform Transform => new(_m);

    /// <summary>
    /// On-screen length in pixels of a segment whose endpoints are already in clip space. Positive infinity when an
    /// endpoint is at or behind the eye plane.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal float SegmentPixelsClip(float cx0, float cy0, float cw0, float cx1, float cy1, float cw1)
    {
        if (!(cw0 > 1e-12f) || !(cw1 > 1e-12f))
        {
            return float.PositiveInfinity;
        }

        float dx = ((cx1 / cw1) - (cx0 / cw0)) * 0.5f * WidthPixels;
        float dy = ((cy1 / cw1) - (cy0 / cw0)) * 0.5f * HeightPixels;
        return MathF.Sqrt((dx * dx) + (dy * dy));
    }

    /// <summary>
    /// On-screen length of a segment in pixels. When an endpoint is at or behind the eye plane the length is
    /// unbounded, so this returns positive infinity and the caller keeps the segment (the GPU clips it).
    /// </summary>
    public float SegmentPixels(float x0, float y0, float z0, float x1, float y1, float z1)
    {
        if (!TryProject(x0, y0, z0, out float ax, out float ay) || !TryProject(x1, y1, z1, out float bx, out float by))
        {
            return float.PositiveInfinity;
        }

        float dx = bx - ax;
        float dy = by - ay;
        return MathF.Sqrt((dx * dx) + (dy * dy));
    }
}

/// <summary>The view matrix held in 16 locals so a hot loop pays no array loads or bounds checks per point.</summary>
internal readonly struct ClipTransform
{
    private readonly float _m0;
    private readonly float _m1;
    private readonly float _m2;
    private readonly float _m3;
    private readonly float _m4;
    private readonly float _m5;
    private readonly float _m6;
    private readonly float _m7;
    private readonly float _m8;
    private readonly float _m9;
    private readonly float _m10;
    private readonly float _m11;
    private readonly float _m12;
    private readonly float _m13;
    private readonly float _m14;
    private readonly float _m15;

    public ClipTransform(float[] m)
    {
        _m0 = m[0];
        _m1 = m[1];
        _m2 = m[2];
        _m3 = m[3];
        _m4 = m[4];
        _m5 = m[5];
        _m6 = m[6];
        _m7 = m[7];
        _m8 = m[8];
        _m9 = m[9];
        _m10 = m[10];
        _m11 = m[11];
        _m12 = m[12];
        _m13 = m[13];
        _m14 = m[14];
        _m15 = m[15];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Clip(float x, float y, float z, out float cx, out float cy, out float cz, out float cw)
    {
        cx = (_m0 * x) + (_m4 * y) + (_m8 * z) + _m12;
        cy = (_m1 * x) + (_m5 * y) + (_m9 * z) + _m13;
        cz = (_m2 * x) + (_m6 * y) + (_m10 * z) + _m14;
        cw = (_m3 * x) + (_m7 * y) + (_m11 * z) + _m15;
    }
}
