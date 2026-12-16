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

using System.Collections.Generic;
using Jellyfin.Xtream.Client.Models;
using Jellyfin.Xtream.Service;
using Xunit;

namespace Jellyfin.Xtream.Tests;

/// <summary>
/// Tests that missing provider collections and credential-bearing urls are handled safely.
/// </summary>
public class ProviderNullGuardTests
{
    [Fact]
    public void ResolveEpisodes_NullEpisodes_ReturnsEmpty()
    {
        SeriesStreamInfo series = new() { Episodes = null! };

        Assert.Empty(StreamService.ResolveEpisodes(series, 1));
    }

    [Fact]
    public void ResolveEpisodes_NullBucket_FallsBackToEmpty()
    {
        SeriesStreamInfo series = new() { Episodes = new Dictionary<int, ICollection<Episode>> { [2] = null! } };

        Assert.Empty(StreamService.ResolveEpisodes(series, 2));
        Assert.Empty(StreamService.ResolveEpisodes(series, 3));
    }

    [Fact]
    public void GroupEpisodesBySeason_NullBucket_KeepsOtherSeasons()
    {
        SeriesStreamInfo series = new()
        {
            Episodes = new Dictionary<int, ICollection<Episode>>
            {
                [1] = null!,
                [2] = new List<Episode> { new() { EpisodeId = 7, Season = 2 } },
            },
        };

        Dictionary<int, List<Episode>> grouped = StreamService.GroupEpisodesBySeason(series);

        Assert.Equal([2], grouped.Keys);
        Assert.Equal(7, grouped[2][0].EpisodeId);
    }

    [Theory]
    [InlineData("http://provider.example:8080/live/user/pass/1234.ts", "http://provider.example:8080")]
    [InlineData("http://provider.example/live/user/pass/1234.ts", "http://provider.example")]
    [InlineData("https://user:pass@provider.example/stream?id=1", "https://provider.example")]
    [InlineData("http://provider.example:8080/user/pass/1234", "http://provider.example:8080")]
    public void RedactUrl_KeepsOnlySchemeHostAndPort(string url, string expected)
    {
        Assert.Equal(expected, Restream.RedactUrl(url));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a url")]
    public void RedactUrl_InvalidUrl_ReturnsNull(string? url)
    {
        Assert.Null(Restream.RedactUrl(url));
    }
}
