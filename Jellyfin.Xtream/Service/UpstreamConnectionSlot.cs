// Copyright (C) 2022  Kevin Jilissen

// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.

// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU General Public License for more details.

// You should have received a copy of the GNU General Public License
// along with this program.  If not, see <https://www.gnu.org/licenses/>.

using System;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Xtream.Service;

/// <summary>
/// Holds at most one <see cref="StreamLimiter"/> lease for the upstream connection of a single owner, such as a
/// <see cref="Restream"/>. Acquiring while a lease is held is a no-op, and releasing is idempotent and thread-safe.
/// </summary>
/// <param name="acquire">Reserves a slot; throws <see cref="StreamLimitReachedException"/> when the limit is reached.
/// Null disables limiting.</param>
#pragma warning disable CA1001 // SemaphoreSlim holds no unmanaged resources; the slot lives as long as its owner.
public sealed class UpstreamConnectionSlot(Func<CancellationToken, Task<IDisposable>>? acquire)
#pragma warning restore CA1001
{
    private readonly object _lock = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IDisposable? _lease;
    private long _releaseVersion;

    /// <summary>
    /// Gets a value indicating whether a slot is currently held.
    /// </summary>
    public bool IsHeld
    {
        get
        {
            lock (_lock)
            {
                return _lease is not null;
            }
        }
    }

    /// <summary>
    /// Reserves a slot unless one is already held.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task that completes once the slot is held.</returns>
    public async Task EnsureAsync(CancellationToken cancellationToken)
    {
        if (acquire is null)
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            long version;
            lock (_lock)
            {
                if (_lease is not null)
                {
                    return;
                }

                version = _releaseVersion;
            }

            IDisposable lease = await acquire(cancellationToken).ConfigureAwait(false);
            bool keep;
            lock (_lock)
            {
                // Check the version again under the lock: a Release during the acquire must not keep this lease.
                keep = _releaseVersion == version && _lease is null;
                if (keep)
                {
                    _lease = lease;
                }
            }

            if (!keep)
            {
                lease.Dispose();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Releases the slot if one is held.
    /// </summary>
    public void Release()
    {
        IDisposable? lease;
        lock (_lock)
        {
            _releaseVersion++;
            lease = _lease;
            _lease = null;
        }

        lease?.Dispose();
    }
}
