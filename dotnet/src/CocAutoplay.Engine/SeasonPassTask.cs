using System.Security.Cryptography;

namespace CocAutoplay.Engine;

/// <summary>
/// Thread-safe Season Pass badge cooldown tracker mirroring Python commit <c>515aeb6</c>:
/// skips reopening the Season Pass screen when the notification badge hash is unchanged
/// within <see cref="LookEvery"/> (1 hour by default).
/// </summary>
public sealed class SeasonPassCooldown
{
    public static readonly TimeSpan DefaultLookEvery = TimeSpan.FromHours(1);

    private readonly Lock _lock = new();
    private string? _lastBadgeHash;
    private DateTimeOffset? _waitUntilUtc;

    public TimeSpan LookEvery { get; }

    public string? LastBadgeHash
    {
        get
        {
            lock (_lock)
            {
                return _lastBadgeHash;
            }
        }
    }

    public DateTimeOffset? WaitUntilUtc
    {
        get
        {
            lock (_lock)
            {
                return _waitUntilUtc;
            }
        }
    }

    public SeasonPassCooldown(TimeSpan? lookEvery = null)
    {
        var interval = lookEvery ?? DefaultLookEvery;
        if (interval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(lookEvery), "LookEvery must be positive.");
        }
        LookEvery = interval;
    }

    /// <summary>
    /// Computes a deterministic lowercase SHA-256 hex digest for badge bytes, or <c>null</c> when empty.
    /// </summary>
    public static string? ComputeBadgeHash(ReadOnlySpan<byte> badgeBytes) =>
        badgeBytes.IsEmpty ? null : Convert.ToHexStringLower(SHA256.HashData(badgeBytes));

    /// <summary>
    /// Returns <c>true</c> when Season Pass should be opened (no active cooldown, cooldown expired,
    /// or badge bytes changed since the last check).
    /// </summary>
    public bool ShouldCheck(ReadOnlySpan<byte> currentBadgeBytes, DateTimeOffset nowUtc)
    {
        var currentHash = ComputeBadgeHash(currentBadgeBytes);
        lock (_lock)
        {
            if (_waitUntilUtc is null || nowUtc >= _waitUntilUtc.Value)
            {
                return true;
            }

            return !string.Equals(_lastBadgeHash, currentHash, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Records the outcome of a Season Pass visit: applies <see cref="LookEvery"/> when nothing
    /// was claimed OR when the badge stayed unchanged after claiming; clears cooldown otherwise.
    /// </summary>
    public void RecordCheck(
        int claimedCount,
        ReadOnlySpan<byte> beforeBadgeBytes,
        ReadOnlySpan<byte> afterBadgeBytes,
        DateTimeOffset nowUtc)
    {
        var beforeHash = ComputeBadgeHash(beforeBadgeBytes);
        var afterHash = ComputeBadgeHash(afterBadgeBytes);

        lock (_lock)
        {
            if (claimedCount <= 0)
            {
                _lastBadgeHash = afterHash;
                _waitUntilUtc = nowUtc + LookEvery;
            }
            else if (afterHash is not null && string.Equals(beforeHash, afterHash, StringComparison.Ordinal))
            {
                _lastBadgeHash = afterHash;
                _waitUntilUtc = nowUtc + LookEvery;
            }
            else
            {
                _lastBadgeHash = null;
                _waitUntilUtc = null;
            }
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _lastBadgeHash = null;
            _waitUntilUtc = null;
        }
    }
}
