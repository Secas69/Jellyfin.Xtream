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
using System.IO.Compression;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Xtream.Service;
using Xunit;

namespace Jellyfin.Xtream.Tests;

public class WarpArchiveTests
{
    private static string CreateArchive(string directory)
    {
        string zipPath = Path.Combine(directory, "usque.zip");
        using ZipArchive archive = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        ZipArchiveEntry entry = archive.CreateEntry("usque");
        using StreamWriter writer = new(entry.Open());
        writer.Write("binary");
        return zipPath;
    }

    [Fact]
    public async Task InstallArchiveAsync_VerifiesHashAndInstallsFiles()
    {
        string directory = Path.Combine(Path.GetTempPath(), "warp-archive-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string zipPath = CreateArchive(directory);
            string hash = await WarpService.ComputeSha256Async(zipPath, CancellationToken.None);
            string target = Path.Combine(directory, "usque-5.0.0");

            await WarpService.InstallArchiveAsync(zipPath, hash, target, CancellationToken.None);

            Assert.True(File.Exists(Path.Combine(target, "usque")));
            Assert.False(Directory.Exists(target + ".tmp"));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task InstallArchiveAsync_WrongHash_RejectsAndKeepsExistingInstallation()
    {
        string directory = Path.Combine(Path.GetTempPath(), "warp-archive-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string zipPath = CreateArchive(directory);
            string target = Path.Combine(directory, "usque-5.0.0");
            Directory.CreateDirectory(target);
            string marker = Path.Combine(target, "marker");
            await File.WriteAllTextAsync(marker, "keep");

            await Assert.ThrowsAsync<InvalidOperationException>(
                () => WarpService.InstallArchiveAsync(zipPath, new string('0', 64), target, CancellationToken.None));

            Assert.True(File.Exists(marker));
            Assert.False(Directory.Exists(target + ".tmp"));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task ComputeSha256Async_MatchesKnownDigest()
    {
        string directory = Path.Combine(Path.GetTempPath(), "warp-archive-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            string file = Path.Combine(directory, "data.txt");
            await File.WriteAllTextAsync(file, "hello");
            string hash = await WarpService.ComputeSha256Async(file, CancellationToken.None);

            Assert.Equal("2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824", hash);
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }
}
