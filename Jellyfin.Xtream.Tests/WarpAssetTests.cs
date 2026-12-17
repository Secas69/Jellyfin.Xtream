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

using Jellyfin.Xtream.Service;
using Xunit;

namespace Jellyfin.Xtream.Tests;

public class WarpAssetTests
{
    [Theory]
    [InlineData("linux", "amd64", "usque_5.0.0_linux_amd64.zip", "5a59df1db181e4bb3b8f362534c033d5a547477656c231b6bea906b01ce7be72")]
    [InlineData("linux", "arm64", "usque_5.0.0_linux_arm64.zip", "8139041c0eaf372c2dd5408c3be0bfee56b736d50aba4d03ef1856b135783531")]
    [InlineData("windows", "amd64", "usque_5.0.0_windows_amd64.zip", "0d0f9d9083386a3e73922839d9ade8bcdd1347d12534a5b944e1850865484dd3")]
    [InlineData("windows", "arm64", "usque_5.0.0_windows_arm64.zip", "8c20edf97429bc94991bacb95f8569d3869a3b840078b7d1bcce5b6a2ba924f7")]
    public void TryGetAsset_ResolvesPinnedAsset(string os, string arch, string expectedAsset, string expectedHash)
    {
        Assert.True(WarpService.TryGetAsset(os, arch, out string asset, out string hash));
        Assert.Equal(expectedAsset, asset);
        Assert.Equal(expectedHash, hash);
    }

    [Theory]
    [InlineData("freebsd", "amd64")]
    [InlineData("linux", "x86")]
    [InlineData("linux", "arm")]
    public void TryGetAsset_UnsupportedPlatform_ReturnsFalse(string os, string arch)
    {
        Assert.False(WarpService.TryGetAsset(os, arch, out string asset, out string hash));
        Assert.Equal(string.Empty, asset);
        Assert.Equal(string.Empty, hash);
    }
}
