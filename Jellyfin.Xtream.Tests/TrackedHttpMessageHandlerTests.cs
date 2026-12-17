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
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Xtream.Service;
using Xunit;

namespace Jellyfin.Xtream.Tests;

public class TrackedHttpMessageHandlerTests
{
    [Fact]
    public async Task Retire_DisposesImmediatelyWithoutActiveResponses()
    {
        using TrackedHttpMessageHandler handler = new(new StubHandler());
        bool drained = false;

        handler.Retire(() => drained = true);

        Assert.True(drained);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Retire_DefersDisposalUntilResponseIsDisposed()
    {
        using TrackedHttpMessageHandler handler = new(new StubHandler());
        using HttpClient client = new(handler);
        bool drained = false;

        HttpResponseMessage response = await client.GetAsync("https://provider.example/stream", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
        handler.Retire(() => drained = true);
        Assert.False(drained);

        byte[] body = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal([1, 2, 3], body);
        response.Dispose();
        Assert.True(drained);
    }

    [Fact]
    public async Task SendAsync_AfterRetire_ThrowsObjectDisposedException()
    {
        using TrackedHttpMessageHandler handler = new(new StubHandler());
        handler.Retire(() => { });

        using HttpClient client = new(handler);

        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.GetAsync("https://provider.example/stream"));
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            ByteArrayContent content = new([1, 2, 3]);
            content.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
            HttpResponseMessage response = new(HttpStatusCode.OK) { Content = content };
            return Task.FromResult(response);
        }
    }
}
