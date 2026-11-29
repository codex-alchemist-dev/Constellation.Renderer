using System.Runtime.InteropServices;

namespace Cdax.Constellation.Renderer.Core;

/// <summary>
/// Packed line-segment instances for a GPU vertex buffer. One instance is one edge: both endpoints and an alpha that
/// the level-of-detail pass lowered for short edges. The vertex shader expands each instance to a quad. Storage is
/// reused between frames and only grows.
/// </summary>
public sealed class EdgeInstanceBuffer
{
    /// <summary>Floats per instance, in order: x0, y0, z0, x1, y1, z1, alpha. z is 0 for 2D scenes.</summary>
    public const int FloatsPerInstance = 7;

    private float[] _floats = [];
    private int _count;

    /// <summary>Number of packed instances.</summary>
    public int InstanceCount => _count;

    /// <summary>The packed instances: exactly <see cref="InstanceCount"/> times <see cref="FloatsPerInstance"/> floats.</summary>
    public ReadOnlySpan<float> Floats => _floats.AsSpan(0, _count * FloatsPerInstance);

    /// <summary>The packed instances as raw bytes, for a vertex buffer upload.</summary>
    public ReadOnlySpan<byte> Bytes => MemoryMarshal.AsBytes(Floats);

    /// <summary>Forgets the packed instances. The storage is kept for reuse.</summary>
    public void Clear() => _count = 0;

    /// <summary>Makes room for <paramref name="instances"/> instances without keeping old contents.</summary>
    public void Reserve(int instances)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(instances);
        long needed = (long)instances * FloatsPerInstance;
        if (needed > Array.MaxLength)
        {
            throw new ArgumentOutOfRangeException(nameof(instances), instances, "Too many instances for one buffer.");
        }

        if (_floats.Length < needed)
        {
            _floats = new float[needed];
        }
    }

    /// <summary>
    /// Sets the count and returns the backing array for the caller to fill, in parallel if it likes. Entries below the
    /// count are unspecified until written.
    /// </summary>
    internal float[] Resize(int instances)
    {
        Reserve(instances);
        _count = instances;
        return _floats;
    }

    /// <summary>Sets the count after the caller filled the array from <see cref="Resize"/>.</summary>
    internal void SetCount(int instances) => _count = instances;

    /// <summary>Appends one instance. <see cref="Reserve"/> must have made room.</summary>
    public void Append(float x0, float y0, float z0, float x1, float y1, float z1, float alpha)
    {
        int at = _count * FloatsPerInstance;
        float[] f = _floats;
        f[at] = x0;
        f[at + 1] = y0;
        f[at + 2] = z0;
        f[at + 3] = x1;
        f[at + 4] = y1;
        f[at + 5] = z1;
        f[at + 6] = alpha;
        _count++;
    }
}
