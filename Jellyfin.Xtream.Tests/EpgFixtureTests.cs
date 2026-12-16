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

using Jellyfin.Xtream.Client.Models;
using Newtonsoft.Json;
using Xunit;

namespace Jellyfin.Xtream.Tests;

/// <summary>
/// Tests the provider data handling of EPG entries, audio metadata and episode run times.
/// </summary>
public class EpgFixtureTests
{
    [Fact]
    public void EpgInfo_NumericId_IsKept()
    {
        EpgInfo epg = JsonConvert.DeserializeObject<EpgInfo>("{\"id\":\"1234\"}")!;

        Assert.Equal("1234", epg.RawId);
        Assert.Equal(1234, epg.Id);
    }

    [Fact]
    public void EpgInfo_HexId_IsHashedStable()
    {
        EpgInfo first = JsonConvert.DeserializeObject<EpgInfo>("{\"id\":\"6ae0d9df220c7\"}")!;
        EpgInfo second = JsonConvert.DeserializeObject<EpgInfo>("{\"id\":\"6ae0d9df220c7\"}")!;
        EpgInfo other = JsonConvert.DeserializeObject<EpgInfo>("{\"id\":\"6ae0d9df220c8\"}")!;

        Assert.Equal(first.Id, second.Id);
        Assert.NotEqual(first.Id, other.Id);
    }

    [Fact]
    public void EpgInfo_MissingId_UsesStartAndTitle()
    {
        // start_timestamp is unix seconds, title is base64 encoded in the Xtream API.
        EpgInfo first = JsonConvert.DeserializeObject<EpgInfo>(
            "{\"start_timestamp\":1792944000,\"title\":\"RXZlbmluZyBOZXdz\"}")!;
        EpgInfo second = JsonConvert.DeserializeObject<EpgInfo>(
            "{\"start_timestamp\":1792944000,\"title\":\"RXZlbmluZyBOZXdz\"}")!;
        EpgInfo other = JsonConvert.DeserializeObject<EpgInfo>(
            "{\"start_timestamp\":1792944000,\"title\":\"TGF0ZSBTaG93\"}")!;

        Assert.Equal(first.Id, second.Id);
        Assert.NotEqual(first.Id, other.Id);
    }

    [Fact]
    public void VodInfo_SingleAudioObject_IsReadAsList()
    {
        VodInfo info = JsonConvert.DeserializeObject<VodInfo>(
            "{\"audio\":{\"index\":1,\"codec_name\":\"aac\",\"channels\":2}}")!;

        Assert.NotNull(info.Audio);
        AudioInfo audio = Assert.Single(info.Audio!);
        Assert.Equal("aac", audio.CodecName);
        Assert.Equal(2, audio.Channels);
    }

    [Fact]
    public void VodInfo_AudioArray_IsReadCompletely()
    {
        VodInfo info = JsonConvert.DeserializeObject<VodInfo>(
            "{\"audio\":[{\"index\":1,\"codec_name\":\"aac\",\"channels\":2},{\"index\":2,\"codec_name\":\"ac3\",\"channels\":6}]}")!;

        Assert.NotNull(info.Audio);
        Assert.Equal(2, info.Audio!.Count);
        Assert.Contains(info.Audio!, a => a.CodecName == "ac3" && a.Channels == 6);
    }

    [Fact]
    public void EpisodeInfo_NullAudio_IsEmptyList()
    {
        EpisodeInfo info = JsonConvert.DeserializeObject<EpisodeInfo>("{\"audio\":null}")!;

        Assert.NotNull(info.Audio);
        Assert.Empty(info.Audio!);
    }

    [Fact]
    public void SeriesInfo_NullEpisodeRunTime_IsNull()
    {
        SeriesInfo info = JsonConvert.DeserializeObject<SeriesInfo>("{\"episode_run_time\":null}")!;

        Assert.Null(info.EpisodeRunTime);
    }

    [Fact]
    public void SeriesInfo_NumericEpisodeRunTime_IsKept()
    {
        SeriesInfo info = JsonConvert.DeserializeObject<SeriesInfo>("{\"episode_run_time\":45}")!;

        Assert.Equal(45, info.EpisodeRunTime);
    }
}
