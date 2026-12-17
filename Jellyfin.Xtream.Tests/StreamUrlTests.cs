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
using Jellyfin.Xtream.Configuration;
using Jellyfin.Xtream.Service;
using Xunit;

namespace Jellyfin.Xtream.Tests;

public class StreamUrlTests
{
    private static PluginConfiguration CreateConfiguration() => new()
    {
        BaseUrl = "https://provider.example",
        Username = "user",
        Password = "secret",
    };

    [Fact]
    public void BuildStreamUrl_Live()
    {
        string url = StreamService.BuildStreamUrl(CreateConfiguration(), StreamType.Live, 12);

        Assert.Equal("https://provider.example/user/secret/12", url);
    }

    [Fact]
    public void BuildStreamUrl_VodWithExtension()
    {
        string url = StreamService.BuildStreamUrl(CreateConfiguration(), StreamType.Vod, 42, "mp4");

        Assert.Equal("https://provider.example/movie/user/secret/42.mp4", url);
    }

    [Fact]
    public void BuildStreamUrl_Series()
    {
        string url = StreamService.BuildStreamUrl(CreateConfiguration(), StreamType.Series, 7, "mkv");

        Assert.Equal("https://provider.example/series/user/secret/7.mkv", url);
    }

    [Fact]
    public void BuildStreamUrl_Catchup()
    {
        DateTime start = new(2026, 12, 16, 20, 15, 0, DateTimeKind.Unspecified);

        string url = StreamService.BuildStreamUrl(CreateConfiguration(), StreamType.CatchUp, 3, null, start, 90);

        Assert.Equal(
            "https://provider.example/streaming/timeshift.php?username=user&password=secret&stream=3&start=2026-12-16:20-15&duration=90",
            url);
    }
}
