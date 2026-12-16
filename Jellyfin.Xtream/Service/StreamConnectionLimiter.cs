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
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream.Service;

/// <summary>
/// Acquires an upstream connection slot from the plugin's <see cref="StreamLimiter"/>.
/// </summary>
internal static class StreamConnectionLimiter
{
    private static readonly TimeSpan ProviderLookupTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Resolves the effective limit and reserves a slot, throwing <see cref="StreamLimitReachedException"/>
    /// when all slots are in use.
    /// </summary>
    /// <param name="logger">The logger.</param>
    /// <param name="key">The key identifying the owner, used to release the slot.</param>
    /// <param name="description">A human-readable description, such as the channel name.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The lease to dispose when the connection ends.</returns>
    public static async Task<IDisposable> AcquireAsync(ILogger logger, string key, string description, CancellationToken cancellationToken)
    {
        Plugin plugin = Plugin.Instance;
        int configured = plugin.Configuration.MaxConcurrentStreams;
        int? providerMax = null;
        if (configured <= 0)
        {
            try
            {
                // Don't hold up playback or recording on a slow player_api call; the lookup keeps running and is cached.
                providerMax = await plugin.ProviderConnectionLimit.GetAsync(plugin.DataVersion, cancellationToken)
                    .WaitAsync(ProviderLookupTimeout, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                providerMax = plugin.ProviderConnectionLimit.GetLastKnown(plugin.DataVersion);
                if (providerMax is > 0)
                {
                    logger.LogWarning(
                        "Provider max_connections lookup is slow; using the last known limit of {Limit} streams",
                        providerMax.Value);
                }
                else
                {
                    logger.LogWarning("Provider max_connections lookup is slow; opening the stream without a limit");
                }
            }
        }

        int limit = StreamLimiter.ResolveLimit(configured, providerMax);
        if (plugin.StreamLimiter.TryAcquire(key, description, limit, out IDisposable? lease, out IReadOnlyList<string> inUse))
        {
            logger.LogDebug("Xtream stream slot taken for {Stream} ({Count} of {Limit} in use)", description, inUse.Count, limit);
            return lease!;
        }

        logger.LogInformation(
            "Xtream stream limit blocked {Stream}: {Count} of {Limit} in use ({InUse})",
            description,
            inUse.Count,
            limit,
            string.Join(", ", inUse));
        throw new StreamLimitReachedException(limit, inUse);
    }
}
