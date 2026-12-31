using System.Numerics;

namespace CognitiveRp.Kernel.Primitives;

/// <summary>
/// Hardware-accelerated SIMD vector primitives using inbox <see cref="Vector{T}"/>
/// without requiring external System.Numerics.Tensors NuGet packages.
/// </summary>
public static class SimdVectorMath
{
    public static float Dot(ReadOnlySpan<float> x, ReadOnlySpan<float> y)
    {
        int len = Math.Min(x.Length, y.Length);
        if (len == 0) return 0f;

        int i = 0;
        float sum = 0f;
        int width = Vector<float>.Count;
        if (Vector.IsHardwareAccelerated && len >= width)
        {
            var acc = Vector<float>.Zero;
            for (; i <= len - width; i += width)
            {
                var vx = new Vector<float>(x.Slice(i, width));
                var vy = new Vector<float>(y.Slice(i, width));
                acc += vx * vy;
            }
            sum = Vector.Sum(acc);
        }

        for (; i < len; i++)
        {
            sum += x[i] * y[i];
        }
        return sum;
    }

    public static float Norm(ReadOnlySpan<float> x) =>
        MathF.Sqrt(Dot(x, x));

    public static float CosineSimilarity(ReadOnlySpan<float> x, ReadOnlySpan<float> y)
    {
        int len = Math.Min(x.Length, y.Length);
        if (len == 0) return 0f;

        int i = 0;
        float dot = 0f, normX = 0f, normY = 0f;
        int width = Vector<float>.Count;
        if (Vector.IsHardwareAccelerated && len >= width)
        {
            var accDot = Vector<float>.Zero;
            var accX = Vector<float>.Zero;
            var accY = Vector<float>.Zero;
            for (; i <= len - width; i += width)
            {
                var vx = new Vector<float>(x.Slice(i, width));
                var vy = new Vector<float>(y.Slice(i, width));
                accDot += vx * vy;
                accX += vx * vx;
                accY += vy * vy;
            }
            dot = Vector.Sum(accDot);
            normX = Vector.Sum(accX);
            normY = Vector.Sum(accY);
        }

        for (; i < len; i++)
        {
            float xi = x[i];
            float yi = y[i];
            dot += xi * yi;
            normX += xi * xi;
            normY += yi * yi;
        }

        float denom = MathF.Sqrt(normX * normY);
        return denom > 1e-8f ? dot / denom : 0f;
    }

    public static void Add(ReadOnlySpan<float> x, ReadOnlySpan<float> y, Span<float> destination)
    {
        int len = Math.Min(destination.Length, Math.Min(x.Length, y.Length));
        int i = 0;
        int width = Vector<float>.Count;
        if (Vector.IsHardwareAccelerated && len >= width)
        {
            for (; i <= len - width; i += width)
            {
                var sum = new Vector<float>(x.Slice(i, width)) + new Vector<float>(y.Slice(i, width));
                sum.CopyTo(destination.Slice(i, width));
            }
        }
        for (; i < len; i++)
        {
            destination[i] = x[i] + y[i];
        }
    }

    public static void Divide(ReadOnlySpan<float> x, float divisor, Span<float> destination)
    {
        int len = Math.Min(destination.Length, x.Length);
        float inv = 1.0f / divisor;
        int i = 0;
        int width = Vector<float>.Count;
        if (Vector.IsHardwareAccelerated && len >= width)
        {
            var vInv = new Vector<float>(inv);
            for (; i <= len - width; i += width)
            {
                var scaled = new Vector<float>(x.Slice(i, width)) * vInv;
                scaled.CopyTo(destination.Slice(i, width));
            }
        }
        for (; i < len; i++)
        {
            destination[i] = x[i] * inv;
        }
    }
}
