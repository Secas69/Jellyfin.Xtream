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
using System.Linq;
using Jellyfin.Xtream.Service;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Xtream.Tests;

public class RelayTokenServiceTests
{
    private static RelayTokenService Create(byte seedStart = 0)
    {
        byte[] key = Enumerable.Range(seedStart, 32).Select(i => (byte)i).ToArray();
        return new RelayTokenService(NullLogger<RelayTokenService>.Instance, key);
    }

    [Fact]
    public void StreamToken_RoundTripsVod()
    {
        RelayTokenService service = Create();

        string token = service.CreateStreamToken(StreamType.Vod, 42, "mp4", null, 0);

        Assert.True(service.TryReadStreamToken(token, out RelayStreamTarget? target));
        Assert.NotNull(target);
        Assert.Equal(StreamType.Vod, target!.Type);
        Assert.Equal(42, target.Id);
        Assert.Equal("mp4", target.Extension);
        Assert.Null(target.Start);
        Assert.Equal(0, target.DurationMinutes);
    }

    [Fact]
    public void StreamToken_RoundTripsCatchup()
    {
        RelayTokenService service = Create();
        DateTime start = new(2026, 12, 16, 20, 15, 0, DateTimeKind.Utc);

        string token = service.CreateStreamToken(StreamType.CatchUp, 7, null, start, 90);

        Assert.True(service.TryReadStreamToken(token, out RelayStreamTarget? target));
        Assert.NotNull(target);
        Assert.Equal(StreamType.CatchUp, target!.Type);
        Assert.Equal(7, target.Id);
        Assert.Null(target.Extension);
        Assert.Equal(start, target.Start);
        Assert.Equal(90, target.DurationMinutes);
    }

    [Fact]
    public void StreamToken_SanitizesUnsafeExtension()
    {
        RelayTokenService service = Create();

        string token = service.CreateStreamToken(StreamType.Vod, 1, "mp4/../x", null, 0);

        Assert.True(service.TryReadStreamToken(token, out RelayStreamTarget? target));
        Assert.NotNull(target);
        Assert.Null(target!.Extension);
    }

    [Fact]
    public void StreamToken_RejectsNonPositiveId()
    {
        RelayTokenService service = Create();

        Assert.Throws<ArgumentOutOfRangeException>(() => service.CreateStreamToken(StreamType.Vod, 0, null, null, 0));
    }

    [Fact]
    public void UrlToken_RoundTripsHttpUrl()
    {
        RelayTokenService service = Create();
        const string url = "https://provider.example/logo.png?token=abc";

        Assert.True(service.TryCreateUrlToken(url, out string token));
        Assert.True(service.TryReadUrlToken(token, out string? decoded));
        Assert.Equal(url, decoded);
    }

    [Fact]
    public void UrlToken_DoesNotExposeTheProviderUrl()
    {
        RelayTokenService service = Create();
        const string url = "https://secret-provider.example/live/segment.ts?credentials=abc";

        Assert.True(service.TryCreateUrlToken(url, out string token));
        Assert.DoesNotContain("secret-provider", token, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("credentials", token, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("/relative/logo.png")]
    [InlineData("ftp://provider.example/logo.png")]
    [InlineData("")]
    public void UrlToken_RejectsUnsupportedUrls(string url)
    {
        RelayTokenService service = Create();

        Assert.False(service.TryCreateUrlToken(url, out string token));
        Assert.Equal(string.Empty, token);
    }

    [Fact]
    public void UrlToken_WithDifferentKey_IsRejected()
    {
        Assert.True(Create().TryCreateUrlToken("https://provider.example/logo.png", out string token));

        Assert.False(Create(1).TryReadUrlToken(token, out string? url));
        Assert.Null(url);
    }

    [Fact]
    public void Token_WithTamperedPayload_IsRejected()
    {
        RelayTokenService service = Create();
        string token = service.CreateStreamToken(StreamType.Vod, 42, null, null, 0);
        char replacement = token[0] == 'A' ? 'B' : 'A';
        string tampered = replacement + token[1..];

        Assert.False(service.TryReadStreamToken(tampered, out RelayStreamTarget? target));
        Assert.Null(target);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-token")]
    [InlineData("abc.def")]
    [InlineData("!!!")]
    public void Token_Malformed_IsRejected(string token)
    {
        RelayTokenService service = Create();

        Assert.False(service.TryReadStreamToken(token, out RelayStreamTarget? streamTarget));
        Assert.Null(streamTarget);
        Assert.False(service.TryReadUrlToken(token, out string? url));
        Assert.Null(url);
    }

    [Fact]
    public void UrlToken_IsNotAStreamToken()
    {
        RelayTokenService service = Create();
        Assert.True(service.TryCreateUrlToken("https://provider.example/logo.png", out string token));

        Assert.False(service.TryReadStreamToken(token, out RelayStreamTarget? target));
        Assert.Null(target);
    }

    [Fact]
    public void StreamToken_IsNotAUrlToken()
    {
        RelayTokenService service = Create();
        string token = service.CreateStreamToken(StreamType.Vod, 42, null, null, 0);

        Assert.False(service.TryReadUrlToken(token, out string? url));
        Assert.Null(url);
    }
}
