using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using NE.ChatAI.Settings;

namespace NE.ChatAI.Hosting;

/// <summary>Outcome of a serialized PIN verification attempt.</summary>
internal sealed record PinVerifyResult(bool Verified, bool LockedOut, int RemainingSeconds);

/// <summary>Serializes and rate-limits failed PIN guesses per client and globally to prevent LAN brute-forcing.</summary>
internal sealed class PinAttemptThrottle(TimeProvider clock) : IDisposable
{
    public const int MaxAttemptsBeforeCooldown = 6;
    public const int MaxGlobalAttemptsBeforeCooldown = 24;
    private const int MaxClientBuckets = 128;
    private static readonly TimeSpan Cooldown = TimeSpan.FromSeconds(20);

    private readonly SemaphoreSlim _verifyGate = new(1, 1);
    private readonly Lock _lock = new();
    private readonly Dictionary<string, ClientBucket> _clients = [with(StringComparer.Ordinal)];
    private readonly Queue<string> _clientOrder = new();
    private int _globalFailures;
    private DateTimeOffset _globalLockedUntil;

    public async Task<PinVerifyResult> VerifyAsync(string candidatePin, string pinHash, string? clientKey, CancellationToken cancellationToken)
    {
        var key = string.IsNullOrWhiteSpace(clientKey) ? string.Empty : clientKey.Trim();
        await _verifyGate.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            if (IsLockedOut(key, out var remainingSeconds))
                return new PinVerifyResult(false, true, remainingSeconds);

            if (PinSecurity.Verify(candidatePin, pinHash))
            {
                ResetClient(key);
                return new PinVerifyResult(true, false, 0);
            }

            var lockedNow = RecordFailure(key, out var cooldownSeconds);
            return new PinVerifyResult(false, lockedNow, cooldownSeconds);
        }
        finally
        {
            _ = _verifyGate.Release();
        }
    }

    public bool IsLockedOut(string? clientKey, out int remainingSeconds)
    {
        var key = string.IsNullOrWhiteSpace(clientKey) ? string.Empty : clientKey.Trim();
        DateTimeOffset now = clock.GetUtcNow();

        lock (_lock)
            return TryGetLockoutNoLock(key, now, out remainingSeconds);
    }

    private bool TryGetLockoutNoLock(string key, DateTimeOffset now, out int remainingSeconds)
    {
        DateTimeOffset lockedUntil = _globalLockedUntil;

        if (_clients.TryGetValue(key, out ClientBucket? bucket) && bucket.LockedUntil > lockedUntil)
            lockedUntil = bucket.LockedUntil;

        if (now >= lockedUntil)
        {
            remainingSeconds = 0;
            return false;
        }

        remainingSeconds = Math.Max(1, (int)Math.Ceiling((lockedUntil - now).TotalSeconds));
        return true;
    }

    private void ResetClient(string key)
    {
        lock (_lock)
        {
            if (_clients.TryGetValue(key, out ClientBucket? bucket))
            {
                bucket.Failures = 0;
                bucket.LockedUntil = default;
            }
        }
    }

    private bool RecordFailure(string key, out int remainingSeconds)
    {
        DateTimeOffset now = clock.GetUtcNow();

        lock (_lock)
        {
            if (TryGetLockoutNoLock(key, now, out remainingSeconds))
                return true;

            ClientBucket bucket = GetOrCreateBucketNoLock(key);
            bucket.Failures++;
            _globalFailures++;

            var clientLocked = bucket.Failures >= MaxAttemptsBeforeCooldown;
            var globalLocked = _globalFailures >= MaxGlobalAttemptsBeforeCooldown;

            if (clientLocked)
            {
                bucket.Failures = 0;
                bucket.LockedUntil = now + Cooldown;
            }

            if (globalLocked)
            {
                _globalFailures = 0;
                _globalLockedUntil = now + Cooldown;
            }

            if (clientLocked || globalLocked)
            {
                remainingSeconds = (int)Cooldown.TotalSeconds;
                return true;
            }

            remainingSeconds = 0;
            return false;
        }
    }

    private ClientBucket GetOrCreateBucketNoLock(string key)
    {
        if (_clients.TryGetValue(key, out ClientBucket? existing))
            return existing;

        while (_clients.Count >= MaxClientBuckets && _clientOrder.TryDequeue(out var oldest))
            _ = _clients.Remove(oldest);

        ClientBucket created = new();
        _clients[key] = created;
        _clientOrder.Enqueue(key);

        return created;
    }

    public void Reset()
    {
        lock (_lock)
        {
            _clients.Clear();
            _clientOrder.Clear();
            _globalFailures = 0;
            _globalLockedUntil = default;
        }
    }

    public void Dispose()
        => _verifyGate.Dispose();

    private sealed class ClientBucket
    {
        public int Failures { get; set; }

        public DateTimeOffset LockedUntil { get; set; }
    }
}
