namespace CocAutoplay.Vision;

/// <summary>
/// Fast, allocation-free frame difference helpers for verifying post-action screen changes.
/// </summary>
public static class FrameDiff
{
    /// <summary>
    /// Computes the fraction (0.0 to 1.0) of pixels whose maximum per-channel absolute difference
    /// is greater than or equal to <paramref name="threshold"/>.
    /// </summary>
    /// <remarks>
    /// Comparing the maximum per-channel delta ensures equal-luminance hue swaps register as changes.
    /// Returns <c>1.0</c> on length or channel-alignment mismatch, and <c>0.0</c> when both spans are empty.
    /// </remarks>
    /// <param name="before">Interleaved pixel bytes for the reference frame.</param>
    /// <param name="after">Interleaved pixel bytes for the comparison frame.</param>
    /// <param name="channels">Number of interleaved channels per pixel (e.g., 1 for gray, 3 for BGR/RGB, 4 for BGRA/RGBA).</param>
    /// <param name="threshold">Minimum per-channel absolute difference required to mark a pixel as changed.</param>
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

        int pixelCount = before.Length / channels;
        int changed = 0;

        if (channels == 1)
        {
            for (int i = 0; i < before.Length; i++)
            {
                int diff = before[i] - after[i];
                if (diff < 0) diff = -diff;
                if (diff >= threshold)
                {
                    changed++;
                }
            }
        }
        else if (channels == 3)
        {
            for (int i = 0; i < before.Length; i += 3)
            {
                int d0 = before[i] - after[i];
                if (d0 < 0) d0 = -d0;
                if (d0 >= threshold)
                {
                    changed++;
                    continue;
                }

                int d1 = before[i + 1] - after[i + 1];
                if (d1 < 0) d1 = -d1;
                if (d1 >= threshold)
                {
                    changed++;
                    continue;
                }

                int d2 = before[i + 2] - after[i + 2];
                if (d2 < 0) d2 = -d2;
                if (d2 >= threshold)
                {
                    changed++;
                }
            }
        }
        else if (channels == 4)
        {
            for (int i = 0; i < before.Length; i += 4)
            {
                int d0 = before[i] - after[i];
                if (d0 < 0) d0 = -d0;
                int d1 = before[i + 1] - after[i + 1];
                if (d1 < 0) d1 = -d1;
                int d2 = before[i + 2] - after[i + 2];
                if (d2 < 0) d2 = -d2;
                int d3 = before[i + 3] - after[i + 3];
                if (d3 < 0) d3 = -d3;

                if (d0 >= threshold || d1 >= threshold || d2 >= threshold || d3 >= threshold)
                {
                    changed++;
                }
            }
        }
        else
        {
            for (int i = 0; i < before.Length; i += channels)
            {
                bool pixelChanged = false;
                for (int c = 0; c < channels; c++)
                {
                    int diff = before[i + c] - after[i + c];
                    if (diff < 0) diff = -diff;
                    if (diff >= threshold)
                    {
                        pixelChanged = true;
                        break;
                    }
                }

                if (pixelChanged)
                {
                    changed++;
                }
            }
        }

        return (double)changed / pixelCount;
    }
}
