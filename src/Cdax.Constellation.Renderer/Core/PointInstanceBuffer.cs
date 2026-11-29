using System.Runtime.InteropServices;

namespace Cdax.Constellation.Renderer.Core;

/// <summary>
/// Packed point instances for a GPU vertex buffer, in 2D or 3D. Unlike <see cref="NodeInstanceBuffer"/> it keeps z, so
/// the same buffer serves both modes. Storage is reused between frames and only grows.
/// </summary>
public sealed class PointInstanceBuffer
{
    /// <summary>Floats per instance, in order: x, y, z, style index. z is 0 for 2D scenes.</summary>
    public const int FloatsPerInstance = 4;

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
    public void Append(float x, float y, float z, float styleIndex)
    {
        int at = _count * FloatsPerInstance;
        float[] f = _floats;
        f[at] = x;
        f[at + 1] = y;
        f[at + 2] = z;
        f[at + 3] = styleIndex;
        _count++;
    }
}
