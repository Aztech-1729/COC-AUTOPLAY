using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace CocAutoplay.Vision;

/// <summary>
/// Fast, SIMD-accelerated, allocation-free frame difference helpers for verifying post-action screen changes.
/// </summary>
public static class FrameDiff
{
    /// <summary>
    /// Computes the fraction (0.0 to 1.0) of pixels whose maximum per-channel absolute difference
    /// is greater than or equal to <paramref name="threshold"/>.
    /// </summary>
    /// <remarks>
    /// Comparing the maximum per-channel delta ensures equal-luminance hue swaps register as changes.
    /// Uses <see cref="Vector256{T}"/> / <see cref="Vector128{T}"/> SIMD fast paths without unsafe code.
    /// Returns <c>1.0</c> on length or channel-alignment mismatch, and <c>0.0</c> when both spans are empty.
    /// </remarks>
    public static double ComputeChangeRatio(
        ReadOnlySpan<byte> before,
        ReadOnlySpan<byte> after,
        int channels = 3,
        int threshold = 25)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(channels, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(threshold);

        if (before.Length != after.Length)
        {
            return 1.0;
        }

        if (before.IsEmpty)
        {
            return 0.0;
        }

        if (before.Length % channels != 0)
        {
            return 1.0;
        }

        if (threshold == 0)
        {
            return 1.0;
        }

        if (threshold > byte.MaxValue)
        {
            return 0.0;
        }

        byte thresh = (byte)threshold;
        int pixelCount = before.Length / channels;
        int changed = channels switch
        {
            1 => CountChangedGray(before, after, thresh),
            3 => CountChanged3Channel(before, after, thresh),
            4 => CountChanged4Channel(before, after, thresh),
            _ => CountChangedGeneric(before, after, channels, threshold),
        };

        return (double)changed / pixelCount;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int CountChangedGray(ReadOnlySpan<byte> before, ReadOnlySpan<byte> after, byte thresh)
    {
        int i = 0;
        int changed = 0;
        ref byte pBefore = ref MemoryMarshal.GetReference(before);
        ref byte pAfter = ref MemoryMarshal.GetReference(after);

        if (Vector256.IsHardwareAccelerated && before.Length >= Vector256<byte>.Count)
        {
            var vThresh = Vector256.Create(thresh);
            int limit = before.Length - Vector256<byte>.Count;
            for (; i <= limit; i += Vector256<byte>.Count)
            {
                var va = Vector256.LoadUnsafe(ref pBefore, (nuint)i);
                var vb = Vector256.LoadUnsafe(ref pAfter, (nuint)i);
                var diff = Vector256.Subtract(Vector256.Max(va, vb), Vector256.Min(va, vb));
                var mask = Vector256.GreaterThanOrEqual(diff, vThresh);
                uint bits = mask.ExtractMostSignificantBits();
                if (bits != 0)
                {
                    changed += BitOperations.PopCount(bits);
                }
            }
        }
        else if (Vector128.IsHardwareAccelerated && before.Length >= Vector128<byte>.Count)
        {
            var vThresh = Vector128.Create(thresh);
            int limit = before.Length - Vector128<byte>.Count;
            for (; i <= limit; i += Vector128<byte>.Count)
            {
                var va = Vector128.LoadUnsafe(ref pBefore, (nuint)i);
                var vb = Vector128.LoadUnsafe(ref pAfter, (nuint)i);
                var diff = Vector128.Subtract(Vector128.Max(va, vb), Vector128.Min(va, vb));
                var mask = Vector128.GreaterThanOrEqual(diff, vThresh);
                uint bits = mask.ExtractMostSignificantBits();
                if (bits != 0)
                {
                    changed += BitOperations.PopCount(bits);
                }
            }
        }

        for (; i < before.Length; i++)
        {
            int d = before[i] - after[i];
            if (d < 0) d = -d;
            if (d >= thresh)
            {
                changed++;
            }
        }

        return changed;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int CountChanged4Channel(ReadOnlySpan<byte> before, ReadOnlySpan<byte> after, byte thresh)
    {
        int i = 0;
        int changed = 0;
        ref byte pBefore = ref MemoryMarshal.GetReference(before);
        ref byte pAfter = ref MemoryMarshal.GetReference(after);

        if (Vector256.IsHardwareAccelerated && before.Length >= Vector256<byte>.Count)
        {
            var vThresh = Vector256.Create(thresh);
            int limit = before.Length - Vector256<byte>.Count;
            for (; i <= limit; i += Vector256<byte>.Count)
            {
                var va = Vector256.LoadUnsafe(ref pBefore, (nuint)i);
                var vb = Vector256.LoadUnsafe(ref pAfter, (nuint)i);
                var diff = Vector256.Subtract(Vector256.Max(va, vb), Vector256.Min(va, vb));
                var mask = Vector256.GreaterThanOrEqual(diff, vThresh);
                uint eqZero = Vector256.Equals(mask.AsUInt32(), Vector256<uint>.Zero).ExtractMostSignificantBits();
                changed += 8 - BitOperations.PopCount(eqZero);
            }
        }

        for (; i < before.Length; i += 4)
        {
            int d0 = Math.Abs(before[i] - after[i]);
            int d1 = Math.Abs(before[i + 1] - after[i + 1]);
            int d2 = Math.Abs(before[i + 2] - after[i + 2]);
            int d3 = Math.Abs(before[i + 3] - after[i + 3]);
            if (d0 >= thresh || d1 >= thresh || d2 >= thresh || d3 >= thresh)
            {
                changed++;
            }
        }

        return changed;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static int CountChanged3Channel(ReadOnlySpan<byte> before, ReadOnlySpan<byte> after, byte thresh)
    {
        int i = 0;
        int changed = 0;
        ref byte pBefore = ref MemoryMarshal.GetReference(before);
        ref byte pAfter = ref MemoryMarshal.GetReference(after);

        // Process 32 pixels (96 bytes = 3 x Vector256<byte>) per iteration with zero misalignment.
        if (Vector256.IsHardwareAccelerated && before.Length >= 96)
        {
            var vThresh = Vector256.Create(thresh);
            int limit = before.Length - 96;
            for (; i <= limit; i += 96)
            {
                var va0 = Vector256.LoadUnsafe(ref pBefore, (nuint)i);
                var vb0 = Vector256.LoadUnsafe(ref pAfter, (nuint)i);
                uint m0 = Vector256.GreaterThanOrEqual(
                    Vector256.Subtract(Vector256.Max(va0, vb0), Vector256.Min(va0, vb0)),
                    vThresh).ExtractMostSignificantBits();

                var va1 = Vector256.LoadUnsafe(ref pBefore, (nuint)(i + 32));
                var vb1 = Vector256.LoadUnsafe(ref pAfter, (nuint)(i + 32));
                uint m1 = Vector256.GreaterThanOrEqual(
                    Vector256.Subtract(Vector256.Max(va1, vb1), Vector256.Min(va1, vb1)),
                    vThresh).ExtractMostSignificantBits();

                var va2 = Vector256.LoadUnsafe(ref pBefore, (nuint)(i + 64));
                var vb2 = Vector256.LoadUnsafe(ref pAfter, (nuint)(i + 64));
                uint m2 = Vector256.GreaterThanOrEqual(
                    Vector256.Subtract(Vector256.Max(va2, vb2), Vector256.Min(va2, vb2)),
                    vThresh).ExtractMostSignificantBits();

                if ((m0 | m1 | m2) == 0)
                {
                    continue;
                }

                // Pack 3 x 32-bit channel-hit masks into 32 pixel-level hit checks (3 bits per pixel).
                // Fast check via UInt128 shift-free slice on m0 (pixels 0..9 + partial 10), m1, m2:
                ulong lo = m0 | ((ulong)m1 << 32);
                uint hi = m2;
                uint pixelBits = 0;

                // Pixels 0..20 sit in `lo` (bits 0..62); pixel 21 spans bit 63 of `lo` and bits 0..1 of `hi`.
                for (int p = 0; p < 21; p++)
                {
                    pixelBits |= (lo & 0b111UL) != 0 ? (1u << p) : 0u;
                    lo >>= 3;
                }

                if (((lo & 1UL) | (hi & 0b11u)) != 0)
                {
                    pixelBits |= 1u << 21;
                }

                hi >>= 2;
                for (int p = 22; p < 32; p++)
                {
                    pixelBits |= (hi & 0b111u) != 0 ? (1u << p) : 0u;
                    hi >>= 3;
                }

                changed += BitOperations.PopCount(pixelBits);
            }
        }

        for (; i < before.Length; i += 3)
        {
            int d0 = before[i] - after[i];
            if (d0 < 0) d0 = -d0;
            if (d0 >= thresh)
            {
                changed++;
                continue;
            }

            int d1 = before[i + 1] - after[i + 1];
            if (d1 < 0) d1 = -d1;
            if (d1 >= thresh)
            {
                changed++;
                continue;
            }

            int d2 = before[i + 2] - after[i + 2];
            if (d2 < 0) d2 = -d2;
            if (d2 >= thresh)
            {
                changed++;
            }
        }

        return changed;
    }

    private static int CountChangedGeneric(ReadOnlySpan<byte> before, ReadOnlySpan<byte> after, int channels, int threshold)
    {
        int changed = 0;
        for (int i = 0; i < before.Length; i += channels)
        {
            for (int c = 0; c < channels; c++)
            {
                int diff = before[i + c] - after[i + c];
                if (diff < 0) diff = -diff;
                if (diff >= threshold)
                {
                    changed++;
                    break;
                }
            }
        }

        return changed;
    }
}
