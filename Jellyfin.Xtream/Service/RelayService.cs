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
using System.Globalization;
using System.Net;
using MediaBrowser.Controller;

namespace Jellyfin.Xtream.Service;

/// <summary>
/// Builds signed relay URLs that let Jellyfin clients and FFmpeg fetch provider streams and artwork through
/// the plugin while Cloudflare WARP routing is enabled.
/// </summary>
/// <param name="appHost">Instance of the <see cref="IServerApplicationHost"/> interface.</param>
/// <param name="tokens">Instance of the <see cref="RelayTokenService"/> interface.</param>
public sealed class RelayService(IServerApplicationHost appHost, RelayTokenService tokens)
{
    /// <summary>
    /// Gets the client-facing URL for a provider artwork URL. When WARP routing is disabled or the URL is empty,
    /// the original URL is returned. When WARP routing is enabled, an empty string is returned if the URL cannot
    /// be relayed so that no provider URL is handed to the client.
    /// </summary>
    /// <param name="providerUrl">The provider artwork URL.</param>
    /// <returns>The URL to hand to Jellyfin, the original URL, or an empty string.</returns>
    public string? GetImageUrl(string? providerUrl)
    {
        if (string.IsNullOrWhiteSpace(providerUrl) || !Plugin.Instance.Configuration.UseWarp)
        {
            return providerUrl;
        }

        return GetRelayUrl(providerUrl) ?? string.Empty;
    }

    /// <summary>
    /// Gets the signed relay URL for an arbitrary HTTP(S) provider URL, such as artwork or an HLS entry.
    /// </summary>
    /// <param name="providerUrl">The absolute provider URL.</param>
    /// <returns>The relay URL, or null when the URL cannot be relayed.</returns>
    public string? GetRelayUrl(string providerUrl)
    {
        if (!tokens.TryCreateUrlToken(providerUrl, out string token))
        {
            return null;
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{appHost.GetSmartApiUrl(IPAddress.Any)}/Xtream/Relay/url/{token}");
    }

    /// <summary>
    /// Gets the signed relay URL for a provider stream.
    /// </summary>
    /// <param name="type">The stream type.</param>
    /// <param name="id">The Xtream stream identifier.</param>
    /// <param name="extension">The optional container extension.</param>
    /// <param name="start">The optional catch-up start time.</param>
    /// <param name="durationMinutes">The catch-up duration in minutes.</param>
    /// <returns>The absolute relay URL.</returns>
    public string GetStreamUrl(StreamType type, int id, string? extension, DateTime? start, int durationMinutes)
    {
        string token = tokens.CreateStreamToken(type, id, extension, start, durationMinutes);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{appHost.GetSmartApiUrl(IPAddress.Any)}/Xtream/Relay/stream/{token}");
    }
}
