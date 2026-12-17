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
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Mime;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Xtream.Api.Models;
using Jellyfin.Xtream.Client;
using Jellyfin.Xtream.Client.Models;
using Jellyfin.Xtream.Service;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream.Api;

/// <summary>
/// The Jellyfin Xtream configuration API.
/// </summary>
[ApiController]
[Route("[controller]")]
[Produces(MediaTypeNames.Application.Json)]
public class XtreamController(
    IXtreamClient xtreamClient,
    RelayService relayService,
    RelayTokenService relayTokenService,
    XtreamHttpClientProvider httpClientProvider,
    WarpService warpService,
    ILogger<XtreamController> logger) : ControllerBase
{
    private const int MaxPlaylistBytes = 2 * 1024 * 1024;
    private const int SniffBufferSize = 512;
    private static readonly TimeSpan RelayHeaderTimeout = TimeSpan.FromSeconds(30);

    private static CategoryResponse CreateCategoryResponse(Category category) =>
        new()
        {
            Id = category.CategoryId,
            Name = category.CategoryName,
        };

    private static ItemResponse CreateItemResponse(StreamInfo stream) =>
        new()
        {
            Id = stream.StreamId,
            Name = stream.Name,
            HasCatchup = stream.TvArchive,
            CatchupDuration = stream.TvArchiveDuration,
        };

    private static ItemResponse CreateItemResponse(Series series) =>
        new()
        {
            Id = series.SeriesId,
            Name = series.Name,
            HasCatchup = false,
            CatchupDuration = 0,
        };

    private ChannelResponse CreateChannelResponse(StreamInfo stream) =>
        new()
        {
            Id = stream.StreamId,
            LogoUrl = relayService.GetImageUrl(stream.StreamIcon) ?? string.Empty,
            Name = stream.Name,
            Number = stream.Num,
        };

    /// <summary>
    /// Test the configured provider.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token for cancelling requests.</param>
    /// <returns>An enumerable containing the categories.</returns>
    [Authorize(Policy = "RequiresElevation")]
    [HttpGet("TestProvider")]
    public async Task<ActionResult<ProviderTestResponse>> TestProvider(CancellationToken cancellationToken)
    {
        Plugin plugin = Plugin.Instance;
        PlayerApi info = await xtreamClient.GetUserAndServerInfoAsync(plugin.Creds, cancellationToken).ConfigureAwait(false);
        plugin.ProviderConnectionLimit.Set(plugin.DataVersion, info.UserInfo.MaxConnections);
        return Ok(new ProviderTestResponse()
        {
            ActiveConnections = info.UserInfo.ActiveCons,
            ExpiryDate = info.UserInfo.ExpDate,
            MaxConnections = info.UserInfo.MaxConnections,
            ServerTime = info.ServerInfo.TimeNow,
            ServerTimezone = info.ServerInfo.Timezone,
            Status = info.UserInfo.Status,
            SupportsMpegTs = info.UserInfo.AllowedOutputFormats.Contains("ts"),
        });
    }

    /// <summary>
    /// Get all Live TV categories.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token for cancelling requests.</param>
    /// <returns>An enumerable containing the categories.</returns>
    [Authorize(Policy = "RequiresElevation")]
    [HttpGet("LiveCategories")]
    public async Task<ActionResult<IEnumerable<CategoryResponse>>> GetLiveCategories(CancellationToken cancellationToken)
    {
        Plugin plugin = Plugin.Instance;
        List<Category> categories = await xtreamClient.GetLiveCategoryAsync(plugin.Creds, cancellationToken).ConfigureAwait(false);
        return Ok(categories.Select(CreateCategoryResponse));
    }

    /// <summary>
    /// Get all Live TV streams for the given category.
    /// </summary>
    /// <param name="categoryId">The category for which to fetch the streams.</param>
    /// <param name="cancellationToken">The cancellation token for cancelling requests.</param>
    /// <returns>An enumerable containing the streams.</returns>
    [Authorize(Policy = "RequiresElevation")]
    [HttpGet("LiveCategories/{categoryId}")]
    public async Task<ActionResult<IEnumerable<StreamInfo>>> GetLiveStreams(int categoryId, CancellationToken cancellationToken)
    {
        Plugin plugin = Plugin.Instance;
        List<StreamInfo> streams = await xtreamClient.GetLiveStreamsByCategoryAsync(
          plugin.Creds,
          categoryId,
          cancellationToken).ConfigureAwait(false);
        return Ok(streams.Select(CreateItemResponse));
    }

    /// <summary>
    /// Get all VOD categories.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token for cancelling requests.</param>
    /// <returns>An enumerable containing the categories.</returns>
    [Authorize(Policy = "RequiresElevation")]
    [HttpGet("VodCategories")]
    public async Task<ActionResult<IEnumerable<CategoryResponse>>> GetVodCategories(CancellationToken cancellationToken)
    {
        Plugin plugin = Plugin.Instance;
        List<Category> categories = await xtreamClient.GetVodCategoryAsync(plugin.Creds, cancellationToken).ConfigureAwait(false);
        return Ok(categories.Select(CreateCategoryResponse));
    }

    /// <summary>
    /// Get all VOD streams for the given category.
    /// </summary>
    /// <param name="categoryId">The category for which to fetch the streams.</param>
    /// <param name="cancellationToken">The cancellation token for cancelling requests.</param>
    /// <returns>An enumerable containing the streams.</returns>
    [Authorize(Policy = "RequiresElevation")]
    [HttpGet("VodCategories/{categoryId}")]
    public async Task<ActionResult<IEnumerable<StreamInfo>>> GetVodStreams(int categoryId, CancellationToken cancellationToken)
    {
        Plugin plugin = Plugin.Instance;
        List<StreamInfo> streams = await xtreamClient.GetVodStreamsByCategoryAsync(
          plugin.Creds,
          categoryId,
          cancellationToken).ConfigureAwait(false);
        return Ok(streams.Select(CreateItemResponse));
    }

    /// <summary>
    /// Get all Series categories.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token for cancelling requests.</param>
    /// <returns>An enumerable containing the categories.</returns>
    [Authorize(Policy = "RequiresElevation")]
    [HttpGet("SeriesCategories")]
    public async Task<ActionResult<IEnumerable<CategoryResponse>>> GetSeriesCategories(CancellationToken cancellationToken)
    {
        Plugin plugin = Plugin.Instance;
        List<Category> categories = await xtreamClient.GetSeriesCategoryAsync(plugin.Creds, cancellationToken).ConfigureAwait(false);
        return Ok(categories.Select(CreateCategoryResponse));
    }

    /// <summary>
    /// Get all Series streams for the given category.
    /// </summary>
    /// <param name="categoryId">The category for which to fetch the streams.</param>
    /// <param name="cancellationToken">The cancellation token for cancelling requests.</param>
    /// <returns>An enumerable containing the streams.</returns>
    [Authorize(Policy = "RequiresElevation")]
    [HttpGet("SeriesCategories/{categoryId}")]
    public async Task<ActionResult<IEnumerable<StreamInfo>>> GetSeriesStreams(int categoryId, CancellationToken cancellationToken)
    {
        Plugin plugin = Plugin.Instance;
        List<Series> series = await xtreamClient.GetSeriesByCategoryAsync(
          plugin.Creds,
          categoryId,
          cancellationToken).ConfigureAwait(false);
        return Ok(series.Select(CreateItemResponse));
    }

    /// <summary>
    /// Get all configured TV channels.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token for cancelling requests.</param>
    /// <returns>An enumerable containing the streams.</returns>
    [Authorize(Policy = "RequiresElevation")]
    [HttpGet("LiveTv")]
    public async Task<ActionResult<IEnumerable<StreamInfo>>> GetLiveTvChannels(CancellationToken cancellationToken)
    {
        IEnumerable<StreamInfo> streams = await Plugin.Instance.StreamService.GetLiveStreams(cancellationToken).ConfigureAwait(false);
        var channels = streams.Select(CreateChannelResponse).ToList();
        return Ok(channels);
    }

    /// <summary>
    /// Get the Cloudflare WARP routing status.
    /// </summary>
    /// <returns>The WARP runtime status.</returns>
    [Authorize(Policy = "RequiresElevation")]
    [HttpGet("WarpStatus")]
    public ActionResult<WarpStatusResponse> GetWarpStatus()
    {
        WarpStatus status = warpService.Status;
        return Ok(new WarpStatusResponse()
        {
            Enabled = Plugin.Instance.Configuration.UseWarp,
            State = status.State,
            Mode = status.Mode ?? string.Empty,
            Message = status.Message ?? string.Empty,
        });
    }

    /// <summary>
    /// Relay a provider stream through the plugin.
    /// </summary>
    /// <param name="token">The signed relay token.</param>
    /// <param name="cancellationToken">The cancellation token for cancelling requests.</param>
    /// <returns>A task representing the relay operation.</returns>
    [AllowAnonymous]
    [HttpGet("Relay/stream/{token}")]
    public Task RelayStreamAsync(string token, CancellationToken cancellationToken)
    {
        if (!relayTokenService.TryReadStreamToken(token, out RelayStreamTarget? target) || target is null)
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }

        string url = StreamService.BuildStreamUrl(
            Plugin.Instance.Configuration,
            target.Type,
            target.Id,
            target.Extension,
            target.Start,
            target.DurationMinutes);
        return RelayAsync(url, "stream", cancellationToken);
    }

    /// <summary>
    /// Relay a provider URL through the plugin. Used for artwork and for HLS playlist entries.
    /// </summary>
    /// <param name="token">The encrypted relay token.</param>
    /// <param name="cancellationToken">The cancellation token for cancelling requests.</param>
    /// <returns>A task representing the relay operation.</returns>
    [AllowAnonymous]
    [HttpGet("Relay/url/{token}")]
    public Task RelayUrlAsync(string token, CancellationToken cancellationToken)
    {
        if (!relayTokenService.TryReadUrlToken(token, out string? providerUrl) || providerUrl is null)
        {
            Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }

        return RelayAsync(providerUrl, "url", cancellationToken);
    }

    private async Task RelayAsync(string url, string kind, CancellationToken cancellationToken)
    {
        const int MaxRedirects = 5;
        HttpMethod method = HttpMethods.IsHead(Request.Method) ? HttpMethod.Head : HttpMethod.Get;
        Uri currentUri = new(url);
        HttpResponseMessage? response = null;
        int redirects = 0;
        while (response is null)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                HttpClient client;
                try
                {
                    client = httpClientProvider.GetClient();
                }
                catch (WarpUnavailableException ex)
                {
                    logger.LogWarning("Relay for {Kind} is unavailable: {Message}", kind, ex.Message);
                    Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                    return;
                }

                using CancellationTokenSource headerTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                headerTimeout.CancelAfter(RelayHeaderTimeout);
                using HttpRequestMessage request = RelayHttp.CreateUpstreamRequest(method, Request.Headers, currentUri);
                try
                {
                    HttpResponseMessage candidate = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerTimeout.Token).ConfigureAwait(false);
                    if (RelayHttp.IsRedirectStatus(candidate.StatusCode) && candidate.Headers.Location is not null)
                    {
                        Uri? next = candidate.Headers.Location.IsAbsoluteUri
                            ? candidate.Headers.Location
                            : new Uri(currentUri, candidate.Headers.Location);
                        candidate.Dispose();
                        if (!RelayHttp.IsHttpUri(next) || redirects >= MaxRedirects)
                        {
                            logger.LogWarning("Relay {Kind} received an unsupported redirect.", kind);
                            Response.StatusCode = StatusCodes.Status502BadGateway;
                            return;
                        }

                        redirects++;
                        currentUri = next;
                        break;
                    }

                    response = candidate;
                    break;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    logger.LogWarning("Relay {Kind} request timed out waiting for the provider response.", kind);
                    Response.StatusCode = StatusCodes.Status504GatewayTimeout;
                    return;
                }
                catch (HttpRequestException ex)
                {
                    logger.LogWarning("Relay {Kind} request failed: {Message}", kind, ex.Message);
                    Response.StatusCode = StatusCodes.Status502BadGateway;
                    return;
                }
                catch (ObjectDisposedException) when (attempt == 0)
                {
                    // The client was retired between GetClient and SendAsync; retry once with a fresh client.
                }
                catch (ObjectDisposedException ex)
                {
                    logger.LogWarning("Relay {Kind} request failed: {Message}", kind, ex.Message);
                    Response.StatusCode = StatusCodes.Status502BadGateway;
                    return;
                }
            }
        }

        using (response)
        {
            Uri finalUri = response.RequestMessage?.RequestUri ?? currentUri;
            string? mediaType = response.Content.Headers.ContentType?.MediaType;
            if (method == HttpMethod.Head)
            {
                RelayHttp.CopyResponseHeaders(response, Response);
                return;
            }

            if (response.IsSuccessStatusCode && RelayHttp.IsDashManifest(finalUri, mediaType))
            {
                logger.LogWarning(
                    "Relay {Kind} received a DASH manifest, which cannot be rewritten for the relay; refusing to pass provider URLs to the client.",
                    kind);
                Response.StatusCode = StatusCodes.Status502BadGateway;
                return;
            }

            if (response.IsSuccessStatusCode && RelayHttp.IsHlsPlaylist(finalUri, mediaType))
            {
                await RelayHlsAsync(response, finalUri, kind, null, null, cancellationToken).ConfigureAwait(false);
                return;
            }

            Stream upstream;
            byte[] prefix = new byte[SniffBufferSize];
            int prefixLength = 0;
            using (CancellationTokenSource sniffTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                sniffTimeout.CancelAfter(RelayHeaderTimeout);
                try
                {
                    upstream = await response.Content.ReadAsStreamAsync(sniffTimeout.Token).ConfigureAwait(false);
                    while (prefixLength < prefix.Length)
                    {
                        int read = await upstream.ReadAsync(prefix.AsMemory(prefixLength), sniffTimeout.Token).ConfigureAwait(false);
                        if (read == 0)
                        {
                            break;
                        }

                        prefixLength += read;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (OperationCanceledException)
                {
                    logger.LogWarning("Relay {Kind} timed out waiting for the provider stream body.", kind);
                    Response.StatusCode = StatusCodes.Status504GatewayTimeout;
                    return;
                }
                catch (Exception ex) when (ex is IOException or HttpRequestException or InvalidDataException)
                {
                    logger.LogDebug("Relay {Kind} failed to open the provider stream: {Message}", kind, ex.Message);
                    Response.StatusCode = StatusCodes.Status502BadGateway;
                    return;
                }
            }

            await using (upstream.ConfigureAwait(false))
            {
                try
                {
                    ReadOnlySpan<byte> sniff = prefix.AsSpan(0, prefixLength);
                    if (response.IsSuccessStatusCode && RelayHttp.IsDashManifestPrefix(sniff))
                    {
                        logger.LogWarning(
                            "Relay {Kind} received a DASH or XML manifest, which cannot be rewritten for the relay; refusing to pass provider URLs to the client.",
                            kind);
                        Response.StatusCode = StatusCodes.Status502BadGateway;
                        return;
                    }

                    if (response.IsSuccessStatusCode && RelayHttp.IsHlsPlaylistPrefix(sniff))
                    {
                        await RelayHlsAsync(response, finalUri, kind, prefix[..prefixLength], upstream, cancellationToken).ConfigureAwait(false);
                        return;
                    }

                    RelayHttp.CopyResponseHeaders(response, Response);
                    IHttpResponseBodyFeature? bodyFeature = HttpContext.Features.Get<IHttpResponseBodyFeature>();
                    bodyFeature?.DisableBuffering();
                    if (prefixLength > 0)
                    {
                        await Response.Body.WriteAsync(prefix.AsMemory(0, prefixLength), cancellationToken).ConfigureAwait(false);
                    }

                    await upstream.CopyToAsync(Response.Body, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // The client closed the connection.
                }
                catch (Exception ex) when (ex is IOException or HttpRequestException or InvalidDataException)
                {
                    logger.LogDebug("Relay {Kind} stream ended with an I/O error: {Message}", kind, ex.Message);
                    if (!Response.HasStarted)
                    {
                        Response.StatusCode = StatusCodes.Status502BadGateway;
                    }
                }
            }
        }
    }

    private async Task RelayHlsAsync(
        HttpResponseMessage response,
        Uri playlistUri,
        string kind,
        byte[]? prefix,
        Stream? existingStream,
        CancellationToken cancellationToken)
    {
        string playlist;
        using (CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            timeout.CancelAfter(RelayHeaderTimeout);
            try
            {
                using MemoryStream buffer = new();
                if (prefix is { Length: > 0 })
                {
                    await buffer.WriteAsync(prefix, timeout.Token).ConfigureAwait(false);
                }

                Stream stream = existingStream ?? await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                try
                {
                    byte[] chunk = new byte[8192];
                    while (true)
                    {
                        int read = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false);
                        if (read == 0)
                        {
                            break;
                        }

                        await AppendPlaylistChunkAsync(buffer, chunk, read).ConfigureAwait(false);
                    }
                }
                finally
                {
                    if (existingStream is null)
                    {
                        await stream.DisposeAsync().ConfigureAwait(false);
                    }
                }

                playlist = Encoding.UTF8.GetString(buffer.ToArray());
            }
            catch (InvalidOperationException ex)
            {
                logger.LogWarning("Relay {Kind} failed to buffer the HLS playlist: {Message}", kind, ex.Message);
                Response.StatusCode = StatusCodes.Status502BadGateway;
                return;
            }
            catch (Exception ex) when ((ex is IOException or HttpRequestException or InvalidDataException or OperationCanceledException)
                && !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("Relay {Kind} failed to read the HLS playlist: {Message}", kind, ex.Message);
                Response.StatusCode = StatusCodes.Status502BadGateway;
                return;
            }
        }

        string rewritten;
        try
        {
            rewritten = RelayHttp.RewriteHlsPlaylist(playlist, playlistUri, uri => relayService.GetRelayUrl(uri));
        }
        catch (InvalidOperationException ex)
        {
            logger.LogWarning("Relay {Kind} cannot rewrite the HLS playlist for the relay: {Message}", kind, ex.Message);
            Response.StatusCode = StatusCodes.Status502BadGateway;
            return;
        }

        byte[] body = Encoding.UTF8.GetBytes(rewritten);
        Response.StatusCode = (int)response.StatusCode;
        string contentType = response.Content.Headers.ContentType?.ToString() ?? string.Empty;
        Response.ContentType = contentType.Length == 0 || contentType.StartsWith("application/octet-stream", StringComparison.OrdinalIgnoreCase)
            ? "application/vnd.apple.mpegurl"
            : contentType;
        Response.ContentLength = body.Length;
        await Response.Body.WriteAsync(body, cancellationToken).ConfigureAwait(false);
    }

    private static async Task AppendPlaylistChunkAsync(MemoryStream buffer, byte[] chunk, int count)
    {
        if (buffer.Length + count > MaxPlaylistBytes)
        {
            throw new InvalidOperationException(string.Create(
                CultureInfo.InvariantCulture,
                $"The HLS playlist exceeds {MaxPlaylistBytes} bytes."));
        }

        await buffer.WriteAsync(chunk.AsMemory(0, count)).ConfigureAwait(false);
    }
}
