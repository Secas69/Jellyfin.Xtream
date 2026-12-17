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
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using Jellyfin.Xtream.Service;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace Jellyfin.Xtream.Tests;

public class RelayHttpTests
{
    [Fact]
    public void CreateUpstreamRequest_ForwardsRangeHeadersAndSkipsCredentials()
    {
        DefaultHttpContext context = new();
        context.Request.Headers.Range = "bytes=0-99";
        context.Request.Headers.IfRange = "\"etag\"";
        context.Request.Headers.IfNoneMatch = "\"etag\"";
        context.Request.Headers.IfModifiedSince = "Wed, 16 Dec 2026 00:00:00 GMT";
        context.Request.Headers.Authorization = "Bearer secret";
        context.Request.Headers.Cookie = "session=secret";
        context.Request.Headers.AcceptEncoding = "gzip";

        using HttpRequestMessage request = RelayHttp.CreateUpstreamRequest(
            HttpMethod.Get,
            context.Request.Headers,
            new Uri("https://provider.example/stream.ts"));

        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal(new Uri("https://provider.example/stream.ts"), request.RequestUri);
        Assert.Equal("bytes=0-99", request.Headers.Range?.ToString());
        Assert.True(request.Headers.TryGetValues("If-Range", out var ifRange));
        Assert.Equal("\"etag\"", ifRange.Single());
        Assert.True(request.Headers.TryGetValues("If-None-Match", out _));
        Assert.True(request.Headers.TryGetValues("If-Modified-Since", out _));
        Assert.False(request.Headers.Contains("Authorization"));
        Assert.False(request.Headers.Contains("Cookie"));
        Assert.False(request.Headers.Contains("Accept-Encoding"));
    }

    [Fact]
    public void CopyResponseHeaders_CopiesStatusAndMediaHeaders()
    {
        DefaultHttpContext context = new();
        using HttpResponseMessage upstream = new(HttpStatusCode.PartialContent)
        {
            Content = new StreamContent(new MemoryStream()),
        };
        upstream.Content.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
        upstream.Content.Headers.ContentLength = 100;
        upstream.Content.Headers.ContentRange = new ContentRangeHeaderValue(0, 99, 200);
        upstream.Content.Headers.LastModified = new DateTimeOffset(2026, 12, 16, 0, 0, 0, TimeSpan.Zero);
        upstream.Headers.ETag = new EntityTagHeaderValue("\"abc\"");
        upstream.Headers.AcceptRanges.Add("bytes");
        upstream.Headers.CacheControl = new CacheControlHeaderValue { MaxAge = TimeSpan.FromSeconds(60) };

        RelayHttp.CopyResponseHeaders(upstream, context.Response);

        Assert.Equal(206, context.Response.StatusCode);
        Assert.Equal("video/mp4", context.Response.ContentType);
        Assert.Equal(100, context.Response.ContentLength);
        Assert.Equal("bytes 0-99/200", context.Response.Headers["Content-Range"].ToString());
        Assert.Equal("\"abc\"", context.Response.Headers["ETag"].ToString());
        Assert.Equal("bytes", context.Response.Headers["Accept-Ranges"].ToString());
        Assert.Equal("max-age=60", context.Response.Headers["Cache-Control"].ToString());
        Assert.NotEqual(string.Empty, context.Response.Headers["Last-Modified"].ToString());
    }

    [Theory]
    [InlineData("https://provider.example/live/index.m3u8", "application/vnd.apple.mpegurl", true)]
    [InlineData("https://provider.example/live/stream", "application/x-mpegURL", true)]
    [InlineData("https://provider.example/movie/1.mp4", "video/mp4", false)]
    public void IsHlsPlaylist_DetectsPlaylists(string url, string mediaType, bool expected)
    {
        Assert.Equal(expected, RelayHttp.IsHlsPlaylist(new Uri(url), mediaType));
    }

    [Theory]
    [InlineData("https://provider.example/manifest.mpd", "application/dash+xml", true)]
    [InlineData("https://provider.example/movie/1.mp4", "video/mp4", false)]
    public void IsDashManifest_DetectsManifests(string url, string mediaType, bool expected)
    {
        Assert.Equal(expected, RelayHttp.IsDashManifest(new Uri(url), mediaType));
    }

    [Fact]
    public void RewriteHlsPlaylist_RewritesSegmentsMapsAndKeys()
    {
        const string playlist = "#EXTM3U\n"
            + "#EXT-X-KEY:METHOD=AES-128,URI=\"key.bin\"\n"
            + "#EXT-X-MAP:URI=\"init.mp4\"\n"
            + "#EXTINF:6,\n"
            + "seg1.ts\n"
            + "https://cdn.example/seg2.ts?sig=abc\n";
        Uri playlistUri = new("https://provider.example/live/index.m3u8");

        string rewritten = RelayHttp.RewriteHlsPlaylist(playlist, playlistUri, url => "relay(" + url + ")");

        Assert.Equal(
            "#EXTM3U\n"
            + "#EXT-X-KEY:METHOD=AES-128,URI=\"relay(https://provider.example/live/key.bin)\"\n"
            + "#EXT-X-MAP:URI=\"relay(https://provider.example/live/init.mp4)\"\n"
            + "#EXTINF:6,\n"
            + "relay(https://provider.example/live/seg1.ts)\n"
            + "relay(https://cdn.example/seg2.ts?sig=abc)\n",
            rewritten);
    }

    [Fact]
    public void RewriteHlsPlaylist_KeepsNonHttpUris()
    {
        const string playlist = "#EXTM3U\n#EXT-X-KEY:METHOD=AES-128,URI=\"data:application/octet-stream;base64,AAAA\"\n";

        string rewritten = RelayHttp.RewriteHlsPlaylist(playlist, new Uri("https://provider.example/live/index.m3u8"), _ => null);

        Assert.Equal(playlist, rewritten);
    }

    [Fact]
    public void RewriteHlsPlaylist_ThrowsForUnrelayableHttpUri()
    {
        const string playlist = "#EXTM3U\nhttps://provider.example/segment.ts\n";

        Assert.Throws<InvalidOperationException>(
            () => RelayHttp.RewriteHlsPlaylist(playlist, new Uri("https://provider.example/live/index.m3u8"), _ => null));
    }

    [Fact]
    public void RewriteHlsPlaylist_HandlesUtf8BomAndLowercaseUriAttribute()
    {
        const string playlist = "\uFEFF#EXTM3U\n#EXT-X-KEY:METHOD=AES-128,uri=\"key.bin\"\nseg1.ts\n";

        string rewritten = RelayHttp.RewriteHlsPlaylist(playlist, new Uri("https://provider.example/live/index.m3u8"), url => "relay:" + url);

        Assert.StartsWith("#EXTM3U\n", rewritten, StringComparison.Ordinal);
        Assert.Contains("uri=\"relay:https://provider.example/live/key.bin\"", rewritten, StringComparison.Ordinal);
        Assert.Contains("relay:https://provider.example/live/seg1.ts", rewritten, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("#EXTM3U", true)]
    [InlineData("\uFEFF#EXTM3U", true)]
    [InlineData(" \r\n#EXTM3U", true)]
    [InlineData("#EXTINF:6,", false)]
    [InlineData("", false)]
    public void IsHlsPlaylistPrefix_DetectsPlaylistSignature(string prefix, bool expected)
    {
        bool result = RelayHttp.IsHlsPlaylistPrefix(System.Text.Encoding.UTF8.GetBytes(prefix));

        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("<?xml version=\"1.0\"?><MPD>", true)]
    [InlineData("\uFEFF<MPD>", true)]
    [InlineData("<mpd>", true)]
    [InlineData("<!-- generated -->\n<MPD>", true)]
    [InlineData("<!DOCTYPE MPD>", true)]
    [InlineData("                    <MPD>", true)]
    [InlineData("#EXTM3U", false)]
    [InlineData("", false)]
    public void IsDashManifestPrefix_DetectsManifestSignature(string prefix, bool expected)
    {
        bool result = RelayHttp.IsDashManifestPrefix(System.Text.Encoding.UTF8.GetBytes(prefix));

        Assert.Equal(expected, result);
    }

    [Fact]
    public void RewriteHlsPlaylist_TrimsLeadingWhitespace()
    {
        const string playlist = "  #EXTM3U\r\n  #EXTINF:6,\r\n  seg.ts\r\n";

        string rewritten = RelayHttp.RewriteHlsPlaylist(playlist, new Uri("https://provider.example/live/index.m3u8"), url => "relay(" + url + ")");

        Assert.Equal("#EXTM3U\n#EXTINF:6,\nrelay(https://provider.example/live/seg.ts)\n", rewritten);
    }

    [Fact]
    public void RewriteHlsPlaylist_RewritesUnquotedAttribute()
    {
        const string playlist = "#EXTM3U\n#EXT-X-KEY:METHOD=AES-128,uri=key.bin\n";

        string rewritten = RelayHttp.RewriteHlsPlaylist(playlist, new Uri("https://provider.example/live/index.m3u8"), url => "relay:" + url);

        Assert.Contains("uri=relay:https://provider.example/live/key.bin", rewritten, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://provider.example/a", true)]
    [InlineData("http://provider.example/a", true)]
    [InlineData("file:///etc/passwd", false)]
    public void IsHttpUri_ValidatesScheme(string url, bool expected)
    {
        Assert.Equal(expected, RelayHttp.IsHttpUri(new Uri(url)));
    }
}
