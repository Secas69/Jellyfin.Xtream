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
using System.Net;
using System.Net.Http;
using System.Threading;
using Jellyfin.Xtream.Service;
using Xunit;

namespace Jellyfin.Xtream.Tests;

public class XtreamHttpClientProviderTests
{
    [Fact]
    public void CreateHandler_Direct_DisablesProxy()
    {
        using SocketsHttpHandler handler = XtreamHttpClientProvider.CreateHandler(null);

        Assert.False(handler.UseProxy);
        Assert.Null(handler.Proxy);
        Assert.True(handler.AllowAutoRedirect);
        Assert.Equal(DecompressionMethods.All, handler.AutomaticDecompression);
    }

    [Theory]
    [InlineData(40123)]
    [InlineData(13180)]
    public void CreateHandler_Proxy_UsesSocks5LoopbackPort(int port)
    {
        using SocketsHttpHandler handler = XtreamHttpClientProvider.CreateHandler(port);

        Assert.True(handler.UseProxy);
        WebProxy proxy = Assert.IsType<WebProxy>(handler.Proxy);
        Assert.Equal(new Uri($"socks5://127.0.0.1:{port}"), proxy.Address);
    }

    [Fact]
    public void CreateClient_DefaultUserAgent_UsesPluginProduct()
    {
        using HttpClient client = XtreamHttpClientProvider.CreateClient(null, string.Empty);

        Assert.Equal(Timeout.InfiniteTimeSpan, client.Timeout);
        Assert.Contains(client.DefaultRequestHeaders.UserAgent, value => value.Product?.Name == "Jellyfin.Xtream");
    }

    [Fact]
    public void CreateClient_CustomUserAgent_IsApplied()
    {
        using HttpClient client = XtreamHttpClientProvider.CreateClient(40123, "Custom/1.0");

        Assert.Equal("Custom/1.0", client.DefaultRequestHeaders.UserAgent.ToString());
    }
}
