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
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Xtream.Service;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Model.LiveTv;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Xtream.Tests;

public class RecordingServiceTests
{
    private static TimerInfo CreateTimer()
    {
        return new TimerInfo
        {
            Id = "timer-1",
            Name = "Match of the Day",
            ChannelId = Guid.NewGuid().ToString(),
            StartDate = new DateTime(2026, 12, 16, 20, 15, 30, DateTimeKind.Local),
            EndDate = new DateTime(2026, 12, 16, 21, 45, 30, DateTimeKind.Local),
            Status = RecordingStatus.New,
            PrePaddingSeconds = 120,
            PostPaddingSeconds = 60,
            Tags = [],
            Genres = [],
        };
    }

    [Fact]
    public void RecordingNameAppendsLocalStartForPlainProgram()
    {
        TimerInfo timer = CreateTimer();

        string name = RecordingService.GetRecordingName(timer);

        Assert.Equal("Match of the Day 2026_12_16_20_15_30", name);
    }

    [Fact]
    public void RecordingNameUsesSeasonEpisodeAndEpisodeTitleForSeries()
    {
        TimerInfo timer = CreateTimer();
        timer.IsProgramSeries = true;
        timer.SeasonNumber = 2;
        timer.EpisodeNumber = 7;
        timer.EpisodeTitle = "The Return";

        Assert.Equal("Match of the Day S02E07 - The Return", RecordingService.GetRecordingName(timer));
    }

    [Fact]
    public void RecordingNameUsesDateForSeriesWithoutSeasonEpisode()
    {
        TimerInfo timer = CreateTimer();
        timer.IsProgramSeries = true;

        Assert.Equal("Match of the Day 2026_12_16_20_15_30", RecordingService.GetRecordingName(timer));
    }

    [Fact]
    public void RecordingNameAppendsProductionYearForMovie()
    {
        TimerInfo timer = CreateTimer();
        timer.IsMovie = true;
        timer.ProductionYear = 1999;

        Assert.Equal("Match of the Day (1999)", RecordingService.GetRecordingName(timer));
    }

    [Fact]
    public void RecordingFileNameSanitizesAndTrims()
    {
        TimerInfo timer = CreateTimer();
        timer.Name = "  A/B: C";

        string fileName = RecordingService.GetRecordingFileName(timer, name => name.Replace('/', '_').Replace(':', '_'));

        Assert.Equal("A_B_ C 2026_12_16_20_15_30", fileName);
    }

    [Fact]
    public void UniqueFileNamingAddsIncreasingSuffix()
    {
        string path = Path.Combine("recordings", "Show.ts");
        HashSet<string> existing = new(StringComparer.Ordinal)
        {
            path,
            Path.Combine("recordings", "Show - 1.ts"),
        };

        string unique = RecordingService.EnsureFileUnique(path, existing.Contains);

        Assert.Equal(Path.Combine("recordings", "Show - 2.ts"), unique);
    }

    [Fact]
    public void UniqueFileNamingKeepsPathWhenAbsent()
    {
        string path = Path.Combine("recordings", "Show.ts");

        Assert.Equal(path, RecordingService.EnsureFileUnique(path, _ => false));
    }

    [Fact]
    public void UniqueFileNamingStartsAtRequestedSuffix()
    {
        string path = Path.Combine("recordings", "Show.ts");

        Assert.Equal(Path.Combine("recordings", "Show - 2.ts"), RecordingService.EnsureFileUnique(path, _ => false, 2));
        Assert.Equal(path, RecordingService.GetIndexedFilePath(path, 0));
        Assert.Equal(Path.Combine("recordings", "Show - 3.ts"), RecordingService.GetIndexedFilePath(path, 3));
    }

    [Fact]
    public void NormalizeToUtcConvertsLocalAndTreatsUnspecifiedAsUtc()
    {
        DateTime local = new(2026, 12, 16, 20, 15, 30, DateTimeKind.Local);
        DateTime normalizedLocal = RecordingService.NormalizeToUtc(local);
        Assert.Equal(DateTimeKind.Utc, normalizedLocal.Kind);
        Assert.Equal(local.ToUniversalTime(), normalizedLocal);

        DateTime unspecified = new(2026, 12, 16, 20, 15, 30, DateTimeKind.Unspecified);
        DateTime normalizedUnspecified = RecordingService.NormalizeToUtc(unspecified);
        Assert.Equal(DateTimeKind.Utc, normalizedUnspecified.Kind);
        Assert.Equal(unspecified.Ticks, normalizedUnspecified.Ticks);
    }

    [Fact]
    public void PurgeTerminalTimersRemovesFinishedTimers()
    {
        TimerInfo completed = CreateTimer();
        completed.Id = "completed";
        completed.Status = RecordingStatus.Completed;
        TimerInfo cancelled = CreateTimer();
        cancelled.Id = "cancelled";
        cancelled.Status = RecordingStatus.Cancelled;
        TimerInfo error = CreateTimer();
        error.Id = "error";
        error.Status = RecordingStatus.Error;
        TimerInfo scheduled = CreateTimer();
        scheduled.Id = "scheduled";
        scheduled.Status = RecordingStatus.New;
        TimerInfo inProgress = CreateTimer();
        inProgress.Id = "in-progress";
        inProgress.Status = RecordingStatus.InProgress;
        List<TimerInfo> timers = [completed, cancelled, error, scheduled, inProgress];

        int purged = RecordingService.PurgeTerminalTimers(timers);

        Assert.Equal(3, purged);
        Assert.Equal(2, timers.Count);
        Assert.Contains(timers, t => t.Id == "scheduled");
        Assert.Contains(timers, t => t.Id == "in-progress");
    }

    [Theory]
    [InlineData(RecordingStatus.New, false)]
    [InlineData(RecordingStatus.InProgress, false)]
    [InlineData(RecordingStatus.Completed, true)]
    [InlineData(RecordingStatus.Cancelled, true)]
    [InlineData(RecordingStatus.Error, true)]
    public void TerminalStatusMatchesFinishedStates(RecordingStatus status, bool expected)
    {
        Assert.Equal(expected, RecordingService.IsTerminalStatus(status));
    }

    [Fact]
    public void TimersRoundTripThroughJson()
    {
        TimerInfo timer = CreateTimer();
        timer.IsProgramSeries = true;
        timer.SeasonNumber = 1;
        timer.EpisodeNumber = 3;
        timer.EpisodeTitle = "Episode";
        timer.Tags = ["Kids", "Sports"];
        timer.Genres = ["Sport"];

        byte[] bytes = RecordingService.SerializeTimers([timer]);
        List<TimerInfo>? restored = RecordingService.DeserializeTimers(bytes);

        Assert.NotNull(restored);
        TimerInfo copy = Assert.Single(restored);
        Assert.Equal(timer.Id, copy.Id);
        Assert.Equal(timer.Name, copy.Name);
        Assert.Equal(timer.ChannelId, copy.ChannelId);
        Assert.Equal(timer.StartDate, copy.StartDate);
        Assert.Equal(timer.EndDate, copy.EndDate);
        Assert.Equal(timer.Status, copy.Status);
        Assert.Equal(timer.PrePaddingSeconds, copy.PrePaddingSeconds);
        Assert.Equal(timer.PostPaddingSeconds, copy.PostPaddingSeconds);
        Assert.Equal(timer.IsProgramSeries, copy.IsProgramSeries);
        Assert.Equal(timer.SeasonNumber, copy.SeasonNumber);
        Assert.Equal(timer.EpisodeNumber, copy.EpisodeNumber);
        Assert.Equal(timer.EpisodeTitle, copy.EpisodeTitle);
        Assert.Equal(timer.Tags, copy.Tags);
        Assert.Equal(timer.Genres, copy.Genres);
    }

    [Fact]
    public void SlotDescriptionNamesTheProgram()
    {
        TimerInfo timer = CreateTimer();

        Assert.Equal("Recording: Match of the Day", RecordingService.GetRecordingSlotDescription(timer));
    }

    [Fact]
    public void RecordingNfoHasEncodedTitleAndLocksMetadata()
    {
        TimerInfo timer = CreateTimer();
        timer.Name = "A & B";
        timer.StartDate = new DateTime(2026, 12, 16, 20, 15, 0, DateTimeKind.Utc);

        string nfo = RecordingService.BuildRecordingNfo(timer, TimeZoneInfo.Utc);

        Assert.Contains("<title>A &amp; B &#183; 16/12/2026 20:15</title>", nfo);
        Assert.Contains("<lockdata>true</lockdata>", nfo);
    }

    [Fact]
    public void ShutdownKeepsActiveTimerAndResetsStatusForRestart()
    {
        string dataPath = CreateTempTimersPath();
        try
        {
            using (RecordingService service = new(NullLogger<RecordingService>.Instance, dataPath))
            {
                TimerInfo timer = CreateFutureTimer();
                string id = service.CreateTimer(timer);
                service.UpdateTimerInternal(ToStatus(timer, RecordingStatus.InProgress), 1);
                Assert.Equal(RecordingStatus.InProgress, Assert.Single(service.GetAllTimers()).Status);

                service.Dispose();
                Assert.True(service.KeepTimerForRestart(id, 1));
                Assert.Equal(RecordingStatus.New, Assert.Single(service.GetAllTimers()).Status);
            }

            using (RecordingService restarted = new(NullLogger<RecordingService>.Instance, dataPath))
            {
                TimerInfo persisted = Assert.Single(restarted.GetAllTimers());
                Assert.Equal("timer-1", persisted.Id);
                Assert.Equal(RecordingStatus.New, persisted.Status);
            }
        }
        finally
        {
            Cleanup(dataPath);
        }
    }

    [Fact]
    public void KeepTimerForRestartDoesNotTouchNewerTimer()
    {
        string dataPath = CreateTempTimersPath();
        try
        {
            using RecordingService service = new(NullLogger<RecordingService>.Instance, dataPath);
            TimerInfo timer = CreateFutureTimer();
            string id = service.CreateTimer(timer);
            TimerInfo newer = CreateFutureTimer();
            newer.Name = "Updated";
            service.UpdateTimer(newer);
            service.UpdateTimerInternal(ToStatus(newer, RecordingStatus.InProgress), 2);

            Assert.True(service.KeepTimerForRestart(id, 1));

            TimerInfo stored = Assert.Single(service.GetAllTimers());
            Assert.Equal("Updated", stored.Name);
            Assert.Equal(RecordingStatus.InProgress, stored.Status);
        }
        finally
        {
            Cleanup(dataPath);
        }
    }

    [Fact]
    public void StaleTimerUpdateDoesNotOverwriteNewerTimer()
    {
        string dataPath = CreateTempTimersPath();
        try
        {
            using RecordingService service = new(NullLogger<RecordingService>.Instance, dataPath);
            TimerInfo stale = CreateFutureTimer();
            service.CreateTimer(stale);
            TimerInfo newer = CreateFutureTimer();
            newer.Name = "Newer";
            newer.EndDate = DateTime.UtcNow.AddHours(2);
            service.UpdateTimer(newer);

            stale.Status = RecordingStatus.Completed;
            stale.Name = "Stale";
            service.UpdateTimerInternal(stale, 1);

            TimerInfo stored = Assert.Single(service.GetAllTimers());
            Assert.Equal("Newer", stored.Name);
            Assert.Equal(newer.EndDate, stored.EndDate);
            Assert.Equal(RecordingStatus.New, stored.Status);

            service.UpdateTimerInternal(ToStatus(newer, RecordingStatus.InProgress), 2);
            stored = Assert.Single(service.GetAllTimers());
            Assert.Equal("Newer", stored.Name);
            Assert.Equal(newer.EndDate, stored.EndDate);
            Assert.Equal(RecordingStatus.InProgress, stored.Status);
        }
        finally
        {
            Cleanup(dataPath);
        }
    }

    [Fact]
    public void TryBeginRecordingRejectsTimerChangedDuringSlotWait()
    {
        string dataPath = CreateTempTimersPath();
        try
        {
            using RecordingService service = new(NullLogger<RecordingService>.Instance, dataPath);
            TimerInfo original = CreateFutureTimer();
            service.CreateTimer(original);
            TimerInfo updated = CreateFutureTimer();
            updated.Name = "Updated";
            service.UpdateTimer(updated);

            Assert.Null(service.TryBeginRecording(original, 1));

            TimerInfo stored = Assert.Single(service.GetAllTimers());
            Assert.Equal("Updated", stored.Name);
            Assert.Equal(RecordingStatus.New, stored.Status);
        }
        finally
        {
            Cleanup(dataPath);
        }
    }

    [Fact]
    public void TryBeginRecordingRejectsTerminalTimer()
    {
        string dataPath = CreateTempTimersPath();
        try
        {
            using RecordingService service = new(NullLogger<RecordingService>.Instance, dataPath);
            TimerInfo timer = CreateFutureTimer();
            service.CreateTimer(timer);
            service.UpdateTimerInternal(ToStatus(timer, RecordingStatus.Cancelled), 1);

            Assert.Null(service.TryBeginRecording(timer, 1));
        }
        finally
        {
            Cleanup(dataPath);
        }
    }

    [Fact]
    public void RetryArmKeepsGenerationAndRejectsStaleUpdate()
    {
        string dataPath = CreateTempTimersPath();
        try
        {
            using RecordingService service = new(NullLogger<RecordingService>.Instance, dataPath);
            TimerInfo timer = CreateFutureTimer();
            service.CreateTimer(timer);

            Assert.True(service.TryArmRetryTimerLocked(timer, 1));

            TimerInfo newer = CreateFutureTimer();
            newer.StartDate = DateTime.UtcNow.AddMinutes(12);
            service.UpdateTimer(newer);

            Assert.False(service.TryArmRetryTimerLocked(timer, 1));
            Assert.True(service.TryArmRetryTimerLocked(newer, 2));
        }
        finally
        {
            Cleanup(dataPath);
        }
    }

    [Fact]
    public void ActiveRetryDelayUsesEndDateWithLowerBound()
    {
        DateTime now = new(2026, 12, 16, 20, 0, 0, DateTimeKind.Utc);
        TimerInfo timer = CreateFutureTimer();
        timer.EndDate = now.AddMinutes(3);
        timer.PostPaddingSeconds = 0;

        Assert.Equal(TimeSpan.FromMinutes(3), RecordingService.GetActiveRetryDelay(timer, now));

        timer.EndDate = now.AddSeconds(-10);
        Assert.Equal(TimeSpan.FromSeconds(5), RecordingService.GetActiveRetryDelay(timer, now));
    }

    [Fact]
    public void SlotWaitExpiryIsMeasuredFromWaitStart()
    {
        DateTime waitStarted = new(2026, 12, 16, 20, 0, 0, DateTimeKind.Utc);

        Assert.False(RecordingService.IsSlotWaitExpired(waitStarted, waitStarted.AddMinutes(4)));
        Assert.False(RecordingService.IsSlotWaitExpired(waitStarted, waitStarted.AddMinutes(5)));
        Assert.True(RecordingService.IsSlotWaitExpired(waitStarted, waitStarted.AddMinutes(5).AddSeconds(1)));
    }

    [Fact]
    public async Task CleanupFlushFailureDoesNotPropagate()
    {
        string dataPath = CreateTempTimersPath();
        try
        {
            using RecordingService service = new(NullLogger<RecordingService>.Instance, dataPath);
            using FailingFlushStream stream = new();

            await service.TryAlignAndFlushOutputAsync(stream, "recording.ts");
        }
        finally
        {
            Cleanup(dataPath);
        }
    }

    private static TimerInfo CreateFutureTimer()
    {
        TimerInfo timer = CreateTimer();
        DateTime now = DateTime.UtcNow;
        timer.StartDate = now.AddMinutes(10);
        timer.EndDate = now.AddMinutes(20);
        return timer;
    }

    private static TimerInfo ToStatus(TimerInfo timer, RecordingStatus status)
    {
        timer.Status = status;
        return timer;
    }

    private static string CreateTempTimersPath()
    {
        string directory = Path.Combine(
            AppContext.BaseDirectory,
            "recording-tests",
            Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));
        return Path.Combine(directory, "timers.json");
    }

    private static void Cleanup(string dataPath)
    {
        string? directory = Path.GetDirectoryName(dataPath);
        if (directory is not null && Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class FailingFlushStream : MemoryStream
    {
        public override Task FlushAsync(CancellationToken cancellationToken)
            => Task.FromException(new IOException("flush failed"));
    }
}
