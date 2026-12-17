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
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Xtream.Configuration;

namespace Jellyfin.Xtream.Service;

/// <summary>
/// Provides the HTTP client used for all Xtream provider traffic. When Cloudflare WARP routing is enabled,
/// the client sends every request through the plugin's local SOCKS5 proxy instead of connecting directly.
/// </summary>
public sealed class XtreamHttpClientProvider : IDisposable
{
    private static readonly TimeSpan RetireGrace = TimeSpan.FromSeconds(30);

    private readonly WarpService _warpService;
    private readonly object _lock = new();
    private ClientEntry? _directEntry;
    private ClientEntry? _proxiedEntry;
    private volatile bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="XtreamHttpClientProvider"/> class.
    /// </summary>
    /// <param name="warpService">Instance of the <see cref="WarpService"/> class.</param>
    public XtreamHttpClientProvider(WarpService warpService)
    {
        _warpService = warpService;
    }

    /// <summary>
    /// Gets the HTTP client to use for provider traffic.
    /// </summary>
    /// <returns>The HTTP client.</returns>
    /// <exception cref="WarpUnavailableException">Cloudflare WARP routing is enabled but the local proxy is not ready.</exception>
    public HttpClient GetClient()
    {
        PluginConfiguration configuration = Plugin.Instance.Configuration;
        string userAgent = configuration.UserAgent;
        if (!configuration.UseWarp)
        {
            lock (_lock)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (_directEntry is null || !string.Equals(_directEntry.UserAgent, userAgent, StringComparison.Ordinal))
                {
                    Retire(_directEntry);
                    _directEntry = CreateEntry(null, userAgent);
                }

                Retire(_proxiedEntry);
                _proxiedEntry = null;
                return _directEntry.Client;
            }
        }

        int? port = _warpService.ProxyPort;
        if (port is null)
        {
            WarpStatus status = _warpService.Status;
            string message = string.IsNullOrWhiteSpace(status.Message)
                ? "Cloudflare WARP routing is enabled but the local proxy is not ready."
                : string.Create(
                    CultureInfo.InvariantCulture,
                    $"Cloudflare WARP routing is enabled but not ready ({status.State}): {status.Message}");
            throw new WarpUnavailableException(message);
        }

        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_proxiedEntry is null
                || _proxiedEntry.Port != port.Value
                || !string.Equals(_proxiedEntry.UserAgent, userAgent, StringComparison.Ordinal))
            {
                Retire(_proxiedEntry);
                _proxiedEntry = CreateEntry(port.Value, userAgent);
            }

            Retire(_directEntry);
            _directEntry = null;
            return _proxiedEntry.Client;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Retire(_directEntry);
            _directEntry = null;
            Retire(_proxiedEntry);
            _proxiedEntry = null;
        }

        GC.SuppressFinalize(this);
    }

    internal static SocketsHttpHandler CreateHandler(int? proxyPort)
    {
        SocketsHttpHandler handler = new()
        {
            UseProxy = proxyPort.HasValue,
            ConnectTimeout = TimeSpan.FromSeconds(20),
            AutomaticDecompression = DecompressionMethods.All,
            AllowAutoRedirect = true,
        };
        if (proxyPort.HasValue)
        {
            handler.Proxy = new WebProxy(new Uri(string.Create(
                CultureInfo.InvariantCulture,
                $"socks5://127.0.0.1:{proxyPort.Value}")));
        }

        return handler;
    }

    internal static HttpClient CreateClient(int? proxyPort, string userAgent)
    {
        return CreateEntry(proxyPort, userAgent).Client;
    }

    private static ClientEntry CreateEntry(int? proxyPort, string userAgent)
    {
        TrackedHttpMessageHandler tracked = new(CreateHandler(proxyPort));
        HttpClient client = new(tracked, disposeHandler: true)
        {
            // Requests carry their own per-attempt timeouts where applicable; streams stay open indefinitely.
            Timeout = Timeout.InfiniteTimeSpan,
        };

        if (string.IsNullOrWhiteSpace(userAgent))
        {
            ProductHeaderValue header = new("Jellyfin.Xtream", Assembly.GetExecutingAssembly().GetName().Version?.ToString());
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue(header));
        }
        else
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", userAgent);
        }

        return new ClientEntry(client, tracked, userAgent, proxyPort ?? 0);
    }

    private void Retire(ClientEntry? entry)
    {
        if (entry is null)
        {
            return;
        }

        entry.Handler.Retire(() => ScheduleClientDispose(entry.Client));
    }

    private void ScheduleClientDispose(HttpClient client)
    {
        if (_disposed)
        {
            client.Dispose();
            return;
        }

        _ = DisposeClientAfterGraceAsync(client);
    }

    private static async Task DisposeClientAfterGraceAsync(HttpClient client)
    {
        await Task.Delay(RetireGrace).ConfigureAwait(false);
        client.Dispose();
    }

    private sealed record ClientEntry(HttpClient Client, TrackedHttpMessageHandler Handler, string UserAgent, int Port);
}
