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
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace Jellyfin.Xtream.Service;

/// <summary>
/// HTTP helpers for the plugin relay endpoints: request/response header forwarding and HLS playlist rewriting.
/// </summary>
internal static partial class RelayHttp
{
    private static readonly byte[] Utf8Bom = [0xEF, 0xBB, 0xBF];
    private static readonly string[] ForwardedRequestHeaders = ["Range", "If-Range", "If-None-Match", "If-Modified-Since"];
    private static readonly string[] CopiedResponseHeaders =
    [
        "Accept-Ranges",
        "Content-Range",
        "ETag",
        "Last-Modified",
        "Cache-Control",
        "Expires",
        "Content-Disposition",
    ];

    /// <summary>
    /// Creates the upstream request for a relay call, forwarding only the safe range and cache headers.
    /// </summary>
    /// <param name="method">The HTTP method (GET or HEAD).</param>
    /// <param name="requestHeaders">The incoming request headers.</param>
    /// <param name="uri">The provider URL.</param>
    /// <returns>The upstream request message.</returns>
    public static HttpRequestMessage CreateUpstreamRequest(HttpMethod method, IHeaderDictionary requestHeaders, Uri uri)
    {
        HttpRequestMessage request = new(method, uri);
        foreach (string header in ForwardedRequestHeaders)
        {
            if (requestHeaders.TryGetValue(header, out StringValues values) && values.Count > 0)
            {
                request.Headers.TryAddWithoutValidation(header, values.ToArray());
            }
        }

        return request;
    }

    /// <summary>
    /// Copies the status code and the media-relevant response headers from an upstream response.
    /// </summary>
    /// <param name="upstream">The upstream response.</param>
    /// <param name="response">The Jellyfin response to fill.</param>
    public static void CopyResponseHeaders(HttpResponseMessage upstream, HttpResponse response)
    {
        response.StatusCode = (int)upstream.StatusCode;
        if (upstream.Content.Headers.ContentType is not null)
        {
            response.ContentType = upstream.Content.Headers.ContentType.ToString();
        }

        if (upstream.Content.Headers.ContentLength is long contentLength)
        {
            response.ContentLength = contentLength;
        }

        foreach (string header in CopiedResponseHeaders)
        {
            if (upstream.Headers.TryGetValues(header, out IEnumerable<string>? headerValues))
            {
                response.Headers[header] = string.Join(", ", headerValues);
            }
            else if (upstream.Content.Headers.TryGetValues(header, out IEnumerable<string>? contentValues))
            {
                response.Headers[header] = string.Join(", ", contentValues);
            }
        }
    }

    /// <summary>
    /// Checks whether the response is an HLS playlist.
    /// </summary>
    /// <param name="uri">The final response URI.</param>
    /// <param name="mediaType">The response media type.</param>
    /// <returns>True for HLS playlists.</returns>
    public static bool IsHlsPlaylist(Uri uri, string? mediaType)
    {
        return (!string.IsNullOrEmpty(mediaType) && mediaType.Contains("mpegurl", StringComparison.OrdinalIgnoreCase))
            || uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Checks whether the first bytes of a response form the HLS playlist signature.
    /// </summary>
    /// <param name="prefix">The response prefix bytes.</param>
    /// <returns>True when the prefix starts with the HLS playlist tag.</returns>
    public static bool IsHlsPlaylistPrefix(ReadOnlySpan<byte> prefix)
    {
        ReadOnlySpan<byte> tag = "#EXTM3U"u8;
        ReadOnlySpan<byte> rest = TrimPreamble(prefix);
        return rest.Length >= tag.Length && rest[..tag.Length].SequenceEqual(tag);
    }

    /// <summary>
    /// Checks whether the first bytes of a response look like a DASH manifest or a generic XML document.
    /// </summary>
    /// <param name="prefix">The response prefix bytes.</param>
    /// <returns>True when the prefix starts with an XML declaration or an MPD element.</returns>
    public static bool IsDashManifestPrefix(ReadOnlySpan<byte> prefix)
    {
        ReadOnlySpan<byte> rest = TrimPreamble(prefix);
        return StartsWithAsciiIgnoreCase(rest, "<?xml"u8)
            || StartsWithAsciiIgnoreCase(rest, "<!--"u8)
            || StartsWithAsciiIgnoreCase(rest, "<!doctype"u8)
            || StartsWithAsciiIgnoreCase(rest, "<MPD"u8);
    }

    /// <summary>
    /// Checks whether a status code is a redirect that the handler did not follow automatically.
    /// </summary>
    /// <param name="statusCode">The response status code.</param>
    /// <returns>True for redirect status codes.</returns>
    public static bool IsRedirectStatus(HttpStatusCode statusCode)
    {
        return statusCode is HttpStatusCode.MultipleChoices
            or HttpStatusCode.Moved
            or HttpStatusCode.MovedPermanently
            or HttpStatusCode.Redirect
            or HttpStatusCode.RedirectMethod
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;
    }

    /// <summary>
    /// Checks whether a URI is an absolute HTTP or HTTPS URI.
    /// </summary>
    /// <param name="uri">The URI to check.</param>
    /// <returns>True for absolute HTTP(S) URIs.</returns>
    public static bool IsHttpUri(Uri? uri)
    {
        return uri is { IsAbsoluteUri: true }
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
    }

    /// <summary>
    /// Checks whether the response is a DASH manifest.
    /// </summary>
    /// <param name="uri">The final response URI.</param>
    /// <param name="mediaType">The response media type.</param>
    /// <returns>True for DASH manifests.</returns>
    public static bool IsDashManifest(Uri uri, string? mediaType)
    {
        return (!string.IsNullOrEmpty(mediaType) && mediaType.Contains("dash+xml", StringComparison.OrdinalIgnoreCase))
            || uri.AbsolutePath.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Rewrites every URI in an HLS playlist so that variants, segments, maps and keys are fetched through the
    /// plugin relay instead of directly from the provider.
    /// </summary>
    /// <param name="playlist">The playlist text.</param>
    /// <param name="playlistUri">The final playlist URI used to resolve relative references.</param>
    /// <param name="urlRewriter">Returns the relay URL for an absolute provider URL, or null to keep it.</param>
    /// <returns>The rewritten playlist.</returns>
    public static string RewriteHlsPlaylist(string playlist, Uri playlistUri, Func<string, string?> urlRewriter)
    {
        string normalized = playlist.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        if (normalized.StartsWith('\uFEFF'))
        {
            normalized = normalized[1..];
        }

        bool endsWithNewline = normalized.EndsWith('\n');
        List<string> lines = normalized.Split('\n').ToList();
        if (endsWithNewline)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        StringBuilder output = new(normalized.Length + 256);
        for (int i = 0; i < lines.Count; i++)
        {
            if (i > 0)
            {
                output.Append('\n');
            }

            string line = lines[i].Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (!line.StartsWith('#'))
            {
                output.Append(RewriteUri(line.Trim(), playlistUri, urlRewriter));
                continue;
            }

            if (line.Contains("URI=", StringComparison.OrdinalIgnoreCase))
            {
                output.Append(UriAttributeRegex().Replace(line, match =>
                {
                    Group valueGroup = match.Groups["q"].Success ? match.Groups["q"] : match.Groups["u"];
                    string attributeValue = valueGroup.Value;
                    string rewritten = RewriteUri(attributeValue, playlistUri, urlRewriter);
                    if (rewritten == attributeValue)
                    {
                        return match.Value;
                    }

                    int relativeStart = valueGroup.Index - match.Index;
                    return match.Value[..relativeStart]
                        + rewritten
                        + match.Value[(relativeStart + valueGroup.Length)..];
                }));
            }
            else
            {
                output.Append(line);
            }
        }

        if (endsWithNewline)
        {
            output.Append('\n');
        }

        return output.ToString();
    }

    private static ReadOnlySpan<byte> TrimPreamble(ReadOnlySpan<byte> prefix)
    {
        if (prefix.StartsWith(Utf8Bom))
        {
            prefix = prefix[Utf8Bom.Length..];
        }

        while (!prefix.IsEmpty && (prefix[0] == (byte)' ' || prefix[0] == (byte)'\t' || prefix[0] == (byte)'\r' || prefix[0] == (byte)'\n'))
        {
            prefix = prefix[1..];
        }

        return prefix;
    }

    private static bool StartsWithAsciiIgnoreCase(ReadOnlySpan<byte> span, ReadOnlySpan<byte> value)
    {
        if (span.Length < value.Length)
        {
            return false;
        }

        for (int i = 0; i < value.Length; i++)
        {
            byte left = span[i];
            byte right = value[i];
            if (left >= (byte)'a' && left <= (byte)'z')
            {
                left -= 32;
            }

            if (right >= (byte)'a' && right <= (byte)'z')
            {
                right -= 32;
            }

            if (left != right)
            {
                return false;
            }
        }

        return true;
    }

    private static string RewriteUri(string value, Uri playlistUri, Func<string, string?> urlRewriter)
    {
        if (!Uri.TryCreate(playlistUri, value, out Uri? resolved) || !resolved.IsAbsoluteUri)
        {
            if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("An HLS playlist URI cannot be resolved for the relay.");
            }

            return value;
        }

        if (resolved.Scheme != Uri.UriSchemeHttp && resolved.Scheme != Uri.UriSchemeHttps)
        {
            // Non-HTTP URIs such as data: keys do not contact the provider.
            return value;
        }

        return urlRewriter(resolved.AbsoluteUri)
            ?? throw new InvalidOperationException("An HLS playlist URI cannot be relayed.");
    }

    [GeneratedRegex("URI=(?:\"(?<q>[^\"]+)\"|(?<u>[^\",\\s]+))", RegexOptions.IgnoreCase)]
    private static partial Regex UriAttributeRegex();
}
