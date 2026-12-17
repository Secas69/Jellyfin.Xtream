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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.LiveTv;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream.Service;

/// <summary>
/// A minimal DVR implementation for the Xtream Live TV service.
/// Jellyfin only performs recordings for its internal EmbyTV service, so a third-party
/// <see cref="ILiveTvService"/> has to persist its own timers, schedule them, capture the
/// stream to a file and hand the result to the library. This service does exactly that for
/// single (one-off) recordings, reusing Jellyfin's configured Live TV recording folder.
/// </summary>
public sealed class RecordingService : IDisposable
{
    private const int BufferSize = 81920;

    private const int MaxFileCreationAttempts = 3;

    private const int TsPacketSize = 188;

    private static readonly TimeSpan HealthyConnection = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan SlotRetryInterval = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan SlotWaitGrace = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ResponseHeaderTimeout = TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static readonly HttpStatusCode[] _redirects =
    [
        HttpStatusCode.MultipleChoices,
        HttpStatusCode.Moved,
        HttpStatusCode.MovedPermanently,
        HttpStatusCode.PermanentRedirect,
        HttpStatusCode.Redirect,
    ];

    private readonly ILogger<RecordingService> _logger;
    private readonly XtreamHttpClientProvider _httpClientProvider;
    private readonly IConfigurationManager _configurationManager;
    private readonly ILibraryManager _libraryManager;
    private readonly ILibraryMonitor _libraryMonitor;
    private readonly IProviderManager _providerManager;
    private readonly IFileSystem _fileSystem;

    private readonly object _timersLock = new();
    private readonly ConcurrentDictionary<string, Timer> _systemTimers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _activeRecordings = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _timerGenerations = new(StringComparer.OrdinalIgnoreCase);
    private readonly string _dataPath;

    private List<TimerInfo>? _timers;
    private long _nextGeneration;
    private volatile bool _stopping;

    /// <summary>
    /// Initializes a new instance of the <see cref="RecordingService"/> class.
    /// </summary>
    /// <param name="logger">Instance of the <see cref="ILogger{RecordingService}"/> interface.</param>
    /// <param name="httpClientProvider">Instance of the <see cref="XtreamHttpClientProvider"/> class.</param>
    /// <param name="configurationManager">Instance of the <see cref="IConfigurationManager"/> interface.</param>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="libraryMonitor">Instance of the <see cref="ILibraryMonitor"/> interface.</param>
    /// <param name="providerManager">Instance of the <see cref="IProviderManager"/> interface.</param>
    /// <param name="fileSystem">Instance of the <see cref="IFileSystem"/> interface.</param>
    public RecordingService(
        ILogger<RecordingService> logger,
        XtreamHttpClientProvider httpClientProvider,
        IConfigurationManager configurationManager,
        ILibraryManager libraryManager,
        ILibraryMonitor libraryMonitor,
        IProviderManager providerManager,
        IFileSystem fileSystem)
    {
        _logger = logger;
        _httpClientProvider = httpClientProvider;
        _configurationManager = configurationManager;
        _libraryManager = libraryManager;
        _libraryMonitor = libraryMonitor;
        _providerManager = providerManager;
        _fileSystem = fileSystem;
        _dataPath = Path.Combine(configurationManager.CommonApplicationPaths.DataPath, "xtream", "timers.json");
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="RecordingService"/> class with a custom timer store path.
    /// </summary>
    /// <param name="logger">Instance of the <see cref="ILogger{RecordingService}"/> interface.</param>
    /// <param name="dataPath">The path of the timer store file.</param>
    internal RecordingService(
        ILogger<RecordingService> logger,
        string dataPath)
    {
        _logger = logger;
        _httpClientProvider = null!;
        _configurationManager = null!;
        _libraryManager = null!;
        _libraryMonitor = null!;
        _providerManager = null!;
        _fileSystem = null!;
        _dataPath = dataPath;
    }

    private string DefaultRecordingPath
    {
        get
        {
            string? path = null;
            try
            {
                path = _configurationManager.GetConfiguration<LiveTvOptions>("livetv").RecordingPath;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Unable to read the Live TV configuration; falling back to the default recording path.");
            }

            return string.IsNullOrWhiteSpace(path)
                ? Path.Combine(_configurationManager.CommonApplicationPaths.DataPath, "livetv", "recordings")
                : path;
        }
    }

    /// <summary>
    /// Gets all persisted timers.
    /// </summary>
    /// <returns>A snapshot of the currently scheduled timers.</returns>
    public IReadOnlyList<TimerInfo> GetAllTimers()
    {
        lock (_timersLock)
        {
            EnsureLoaded();
            return _timers.ToList();
        }
    }

    /// <summary>
    /// Creates and schedules a new timer, returning its generated identifier.
    /// </summary>
    /// <param name="info">The timer to create.</param>
    /// <returns>The identifier assigned to the timer.</returns>
    public string CreateTimer(TimerInfo info)
    {
        NormalizeCollections(info);
        NormalizeDates(info);

        if (string.IsNullOrEmpty(info.Id))
        {
            info.Id = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        }

        info.Status = RecordingStatus.New;

        lock (_timersLock)
        {
            EnsureLoaded();
            _timers.RemoveAll(t => string.Equals(t.Id, info.Id, StringComparison.OrdinalIgnoreCase));
            _timers.Add(info);
            Save();
            ScheduleTimerLocked(info);
        }

        _logger.LogInformation(
            "Created recording timer {Id} for channel {ChannelId} from {StartDate} to {EndDate}",
            info.Id,
            info.ChannelId,
            info.StartDate,
            info.EndDate);

        return info.Id;
    }

    /// <summary>
    /// Updates an existing timer and reschedules it.
    /// </summary>
    /// <param name="info">The updated timer.</param>
    public void UpdateTimer(TimerInfo info)
    {
        NormalizeCollections(info);
        NormalizeDates(info);

        bool updated;
        lock (_timersLock)
        {
            EnsureLoaded();
            int index = _timers.FindIndex(t => string.Equals(t.Id, info.Id, StringComparison.OrdinalIgnoreCase));
            updated = index != -1;
            if (updated)
            {
                _timers[index] = info;
                Save();
                ScheduleTimerLocked(info);
            }
        }

        if (!updated)
        {
            _logger.LogWarning("Tried to update unknown timer {Id}", info.Id);
        }
    }

    /// <summary>
    /// Cancels a timer and stops the associated recording if it is currently running.
    /// </summary>
    /// <param name="timerId">The identifier of the timer to cancel.</param>
    public void CancelTimer(string timerId)
    {
        RemoveTimer(timerId);

        if (_activeRecordings.TryGetValue(timerId, out CancellationTokenSource? cts))
        {
            _logger.LogInformation("Cancelling active recording for timer {Id}", timerId);
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The recording already finished; nothing to cancel.
            }
        }
    }

    /// <summary>
    /// Loads the persisted timers and (re)arms a system timer for each of them.
    /// Intended to be called once on startup.
    /// </summary>
    public void Initialize()
    {
        _stopping = false;

        try
        {
            Directory.CreateDirectory(DefaultRecordingPath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to create the recording directory.");
        }

        lock (_timersLock)
        {
            EnsureLoaded();
            List<TimerInfo> all = _timers.ToList();
            _logger.LogInformation("Restarting {Count} Xtream recording timer(s)", all.Count);
            foreach (TimerInfo timer in all)
            {
                ScheduleTimerLocked(timer);
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        // Mark stopping before cancelling so an interrupted recording keeps its persisted timer for
        // the next startup instead of completing it and removing it as finished.
        _stopping = true;

        // Stop any in-flight recordings so their files, sockets and tasks are released.
        List<CancellationTokenSource> active = _activeRecordings.Values.ToList();
        foreach (CancellationTokenSource cts in active)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The recording already finished.
            }
        }

        List<Timer> timers;
        lock (_timersLock)
        {
            timers = _systemTimers.Values.ToList();
            _systemTimers.Clear();
            _timerGenerations.Clear();
        }

        foreach (Timer timer in timers)
        {
            timer.Dispose();
        }
    }

    /// <summary>
    /// Serializes timers to the bytes stored in the timer file.
    /// </summary>
    /// <param name="timers">The timers to serialize.</param>
    /// <returns>The UTF-8 JSON bytes.</returns>
    internal static byte[] SerializeTimers(IReadOnlyList<TimerInfo> timers)
    {
        return JsonSerializer.SerializeToUtf8Bytes(timers, JsonOptions);
    }

    /// <summary>
    /// Deserializes timers from the timer file bytes.
    /// </summary>
    /// <param name="bytes">The UTF-8 JSON bytes.</param>
    /// <returns>The timers, or null when the data was null.</returns>
    internal static List<TimerInfo>? DeserializeTimers(byte[] bytes)
    {
        return JsonSerializer.Deserialize<List<TimerInfo>>(bytes, JsonOptions);
    }

    /// <summary>
    /// Returns the slot description used for the connection limiter.
    /// </summary>
    /// <param name="timer">The recording timer.</param>
    /// <returns>A human-readable description.</returns>
    internal static string GetRecordingSlotDescription(TimerInfo timer)
    {
        return "Recording: " + timer.Name;
    }

    /// <summary>
    /// Returns the base recording file name without sanitization.
    /// </summary>
    /// <param name="info">The recording timer.</param>
    /// <returns>The recording name.</returns>
    internal static string GetRecordingName(TimerInfo info)
    {
        string name = info.Name;

        if (info.IsProgramSeries)
        {
            if (info.SeasonNumber.HasValue && info.EpisodeNumber.HasValue)
            {
                name += string.Format(
                    CultureInfo.InvariantCulture,
                    " S{0}E{1}",
                    info.SeasonNumber.Value.ToString("00", CultureInfo.InvariantCulture),
                    info.EpisodeNumber.Value.ToString("00", CultureInfo.InvariantCulture));
            }
            else
            {
                name += " " + GetDateString(info.StartDate);
            }

            if (!string.IsNullOrWhiteSpace(info.EpisodeTitle))
            {
                name += " - " + info.EpisodeTitle;
            }
        }
        else if (info.IsMovie && info.ProductionYear is not null)
        {
            name += " (" + info.ProductionYear.Value.ToString(CultureInfo.InvariantCulture) + ")";
        }
        else
        {
            name += " " + GetDateString(info.StartDate);
        }

        return name;
    }

    /// <summary>
    /// Returns the date suffix used in recording names.
    /// </summary>
    /// <param name="date">The start date.</param>
    /// <returns>The formatted local date.</returns>
    internal static string GetDateString(DateTime date)
        => NormalizeToUtc(date).ToLocalTime().ToString("yyyy_MM_dd_HH_mm_ss", CultureInfo.InvariantCulture);

    /// <summary>
    /// Converts a date time value to UTC, treating unspecified values as UTC.
    /// </summary>
    /// <param name="value">The date time value.</param>
    /// <returns>The value in UTC.</returns>
    internal static DateTime NormalizeToUtc(DateTime value)
    {
        return value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        };
    }

    /// <summary>
    /// Returns whether the maximum wait time for a free recording stream slot has elapsed.
    /// </summary>
    /// <param name="waitStartedUtc">The UTC time the slot wait started.</param>
    /// <param name="nowUtc">The current UTC time.</param>
    /// <returns>True when the wait exceeded the grace period.</returns>
    internal static bool IsSlotWaitExpired(DateTime waitStartedUtc, DateTime nowUtc)
        => nowUtc - waitStartedUtc > SlotWaitGrace;

    /// <summary>
    /// Returns the delay before re-evaluating a timer that fired while a recording with the same
    /// identifier was still running.
    /// </summary>
    /// <param name="timer">The recording timer.</param>
    /// <param name="nowUtc">The current UTC time.</param>
    /// <returns>The delay until the next check.</returns>
    internal static TimeSpan GetActiveRetryDelay(TimerInfo timer, DateTime nowUtc)
    {
        TimeSpan untilEnd = GetRecordingEndUtc(timer) - nowUtc;
        return untilEnd > SlotRetryInterval ? untilEnd : SlotRetryInterval;
    }

    /// <summary>
    /// Returns whether a recording status is terminal and its timer should not be kept.
    /// </summary>
    /// <param name="status">The recording status.</param>
    /// <returns>True when the status is terminal.</returns>
    internal static bool IsTerminalStatus(RecordingStatus status)
        => status is RecordingStatus.Completed or RecordingStatus.Cancelled or RecordingStatus.Error;

    /// <summary>
    /// Removes all timers with a terminal recording status from a list.
    /// </summary>
    /// <param name="timers">The timers to purge.</param>
    /// <returns>The number of removed timers.</returns>
    internal static int PurgeTerminalTimers(List<TimerInfo> timers)
        => timers.RemoveAll(t => IsTerminalStatus(t.Status));

    /// <summary>
    /// Builds the sanitized base recording file name.
    /// </summary>
    /// <param name="info">The recording timer.</param>
    /// <param name="getValidFilename">Sanitizes a file name for the current file system.</param>
    /// <returns>The trimmed, sanitized base name.</returns>
    internal static string GetRecordingFileName(TimerInfo info, Func<string, string> getValidFilename)
    {
        return getValidFilename(GetRecordingName(info)).Trim();
    }

    /// <summary>
    /// Returns <paramref name="path"/> with a numeric suffix when a file already exists.
    /// </summary>
    /// <param name="path">The desired path.</param>
    /// <param name="fileExists">Checks whether a path exists.</param>
    /// <returns>A path that does not exist yet.</returns>
    internal static string EnsureFileUnique(string path, Func<string, bool> fileExists)
        => EnsureFileUnique(path, fileExists, 0);

    /// <summary>
    /// Returns <paramref name="path"/> with a numeric suffix when a file already exists, starting
    /// the suffix search at <paramref name="startIndex"/>.
    /// </summary>
    /// <param name="path">The desired path.</param>
    /// <param name="fileExists">Checks whether a path exists.</param>
    /// <param name="startIndex">The first numeric suffix to consider.</param>
    /// <returns>A path that does not exist yet.</returns>
    internal static string EnsureFileUnique(string path, Func<string, bool> fileExists, int startIndex)
    {
        int index = Math.Max(startIndex, 0);
        string result = GetIndexedFilePath(path, index);
        while (fileExists(result))
        {
            index++;
            result = GetIndexedFilePath(path, index);
        }

        return result;
    }

    /// <summary>
    /// Returns the candidate recording file path for a numeric suffix.
    /// </summary>
    /// <param name="path">The base path.</param>
    /// <param name="index">The numeric suffix, zero for the base path.</param>
    /// <returns>The candidate path.</returns>
    internal static string GetIndexedFilePath(string path, int index)
    {
        string parent = Path.GetDirectoryName(path) ?? throw new InvalidOperationException("Invalid recording path.");
        if (index <= 0)
        {
            return path;
        }

        string name = Path.GetFileNameWithoutExtension(path);
        string extension = Path.GetExtension(path);
        return Path.Combine(parent, name + " - " + index.ToString(CultureInfo.InvariantCulture) + extension);
    }

    /// <summary>
    /// Builds the XML content of the sidecar NFO.
    /// </summary>
    /// <param name="timer">The recording timer.</param>
    /// <param name="timeZone">The time zone the timer start is displayed in.</param>
    /// <returns>The NFO XML document.</returns>
    internal static string BuildRecordingNfo(TimerInfo timer, TimeZoneInfo timeZone)
    {
        DateTime start = TimeZoneInfo.ConvertTimeFromUtc(NormalizeToUtc(timer.StartDate), timeZone);
        string title = string.Format(
            CultureInfo.InvariantCulture,
            "{0} · {1:dd/MM/yyyy HH:mm}",
            timer.Name,
            start);
        return "<?xml version=\"1.0\" encoding=\"utf-8\" standalone=\"yes\"?>\n<movie>\n  <title>"
            + WebUtility.HtmlEncode(title)
            + "</title>\n  <lockdata>true</lockdata>\n</movie>\n";
    }

    private static void NormalizeCollections(TimerInfo info)
    {
        // TimerInfo exposes computed getters (IsKids/IsSports/IsNews) that read Tags without a
        // null guard, so a timer arriving with null collections would throw on serialization.
        info.Tags ??= [];
        info.Genres ??= [];
    }

    private static void NormalizeDates(TimerInfo info)
    {
        info.StartDate = NormalizeToUtc(info.StartDate);
        info.EndDate = NormalizeToUtc(info.EndDate);
    }

    private static DateTime GetRecordingStartUtc(TimerInfo timer)
        => NormalizeToUtc(timer.StartDate).AddSeconds(-timer.PrePaddingSeconds);

    private static DateTime GetRecordingEndUtc(TimerInfo timer)
        => NormalizeToUtc(timer.EndDate).AddSeconds(timer.PostPaddingSeconds);

    [MemberNotNull(nameof(_timers))]
    private void EnsureLoaded()
    {
        if (_timers is not null)
        {
            return;
        }

        List<TimerInfo>? loaded = null;
        if (File.Exists(_dataPath))
        {
            try
            {
                byte[] bytes = File.ReadAllBytes(_dataPath);
                loaded = DeserializeTimers(bytes);
                if (loaded is null)
                {
                    _logger.LogError("Error deserializing {Path}, data was null", _dataPath);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error deserializing {Path}", _dataPath);
            }
        }

        loaded ??= [];
        foreach (TimerInfo timer in loaded)
        {
            NormalizeCollections(timer);
            NormalizeDates(timer);
        }

        int purged = PurgeTerminalTimers(loaded);
        _timers = loaded;
        if (purged > 0)
        {
            _logger.LogInformation("Removed {Count} terminal recording timer(s) from persisted state.", purged);
            Save();
        }
    }

    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_dataPath) ?? throw new InvalidOperationException("Invalid data path."));
        byte[] bytes = SerializeTimers(_timers!);
        string tempPath = _dataPath + ".tmp";
        File.WriteAllBytes(tempPath, bytes);
        File.Move(tempPath, _dataPath, overwrite: true);
    }

    internal void UpdateTimerInternal(TimerInfo info, long generation)
    {
        lock (_timersLock)
        {
            EnsureLoaded();
            int index = _timers.FindIndex(t => string.Equals(t.Id, info.Id, StringComparison.OrdinalIgnoreCase));
            if (index == -1)
            {
                // The timer was cancelled while the recording was running; do not resurrect it.
                return;
            }

            if (!_timerGenerations.TryGetValue(info.Id, out long currentGeneration)
                || currentGeneration != generation)
            {
                // A newer timer update replaced this entry; leave the newer entry alone.
                return;
            }

            // Only persist the status of the current entry so stale timer fields never overwrite an update.
            _timers[index].Status = info.Status;
            Save();
        }
    }

    private void RemoveTimer(string id)
    {
        Timer? timerToDispose = null;
        lock (_timersLock)
        {
            EnsureLoaded();
            _timerGenerations.Remove(id);
            _systemTimers.TryRemove(id, out timerToDispose);
            if (_timers.RemoveAll(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase)) > 0)
            {
                Save();
            }
        }

        timerToDispose?.Dispose();
    }

    private void RemoveTimerLocked(string id)
    {
        _timerGenerations.Remove(id);
        if (_systemTimers.TryRemove(id, out Timer? timer))
        {
            timer.Dispose();
        }

        if (_timers!.RemoveAll(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase)) > 0)
        {
            Save();
        }
    }

    private bool RemoveTimerIfGeneration(string id, long generation)
    {
        Timer? timerToDispose = null;
        bool removed = false;
        lock (_timersLock)
        {
            EnsureLoaded();
            if (!_timerGenerations.TryGetValue(id, out long current) || current != generation)
            {
                return false;
            }

            _timerGenerations.Remove(id);
            _systemTimers.TryRemove(id, out timerToDispose);
            removed = _timers.RemoveAll(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase)) > 0;
            if (removed)
            {
                Save();
            }
        }

        timerToDispose?.Dispose();
        return removed;
    }

    private void ScheduleTimerLocked(TimerInfo item)
    {
        if (_systemTimers.TryRemove(item.Id, out Timer? previous))
        {
            previous.Dispose();
        }

        _timerGenerations.Remove(item.Id);

        if (IsTerminalStatus(item.Status))
        {
            RemoveTimerLocked(item.Id);
            return;
        }

        DateTime now = DateTime.UtcNow;
        if (GetRecordingEndUtc(item) <= now)
        {
            _logger.LogWarning("Recording timer {Id} is in the past and will be removed.", item.Id);
            RemoveTimerLocked(item.Id);
            return;
        }

        DateTime startUtc = GetRecordingStartUtc(item);
        long generation = ++_nextGeneration;
        _timerGenerations[item.Id] = generation;

        if (startUtc <= now)
        {
            // Fire on the thread pool so we never block the caller (timer creation or startup re-arm).
            _ = Task.Run(() => OnTimerFiredAsync(item.Id, generation));
            return;
        }

        TimeSpan dueTime = startUtc - now;
        try
        {
            Timer timer = new(OnSystemTimerCallback, new TimerFireState(item.Id, generation), dueTime, Timeout.InfiniteTimeSpan);
            _systemTimers[item.Id] = timer;
            _logger.LogInformation(
                "Recording timer {Id} ({Name}) will fire in {Minutes} minute(s).",
                item.Id,
                item.Name,
                dueTime.TotalMinutes.ToString("F1", CultureInfo.InvariantCulture));
        }
        catch (ArgumentOutOfRangeException ex)
        {
            _logger.LogError(ex, "Recording timer {Id} is scheduled too far in the future to be armed.", item.Id);
            RemoveTimerLocked(item.Id);
        }
    }

    private void OnSystemTimerCallback(object? state)
    {
        if (state is TimerFireState fire)
        {
            _ = OnTimerFiredAsync(fire.TimerId, fire.Generation);
        }
    }

    private async Task OnTimerFiredAsync(string timerId, long generation)
    {
        TimerInfo? timer = null;
        Timer? timerToDispose = null;
        bool rearmed = false;
        lock (_timersLock)
        {
            EnsureLoaded();
            if (_timerGenerations.TryGetValue(timerId, out long current) && current == generation)
            {
                TimerInfo? candidate = _timers.FirstOrDefault(t => string.Equals(t.Id, timerId, StringComparison.OrdinalIgnoreCase));
                if (candidate is null || IsTerminalStatus(candidate.Status))
                {
                    _timerGenerations.Remove(timerId);
                    _systemTimers.TryRemove(timerId, out timerToDispose);
                }
                else if (_activeRecordings.ContainsKey(timerId))
                {
                    // Keep the generation and re-arm so a later fire re-evaluates the timer once the
                    // active recording ends instead of leaving the persisted timer unarmed.
                    rearmed = TryArmRetryTimerLocked(candidate, generation);
                }
                else
                {
                    timer = candidate;
                    _systemTimers.TryRemove(timerId, out timerToDispose);
                }
            }
        }

        if (timerToDispose is not null)
        {
            await timerToDispose.DisposeAsync().ConfigureAwait(false);
        }

        if (rearmed)
        {
            return;
        }

        if (timer is null)
        {
            return;
        }

        try
        {
            await RecordAsync(timer, generation).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unhandled error while recording timer {Id}", timerId);
            RemoveTimerIfGeneration(timerId, generation);
        }
    }

    internal bool TryArmRetryTimerLocked(TimerInfo timer, long generation)
    {
        if (!_timerGenerations.TryGetValue(timer.Id, out long current) || current != generation)
        {
            // A newer timer update armed its own system timer; leave it alone.
            return false;
        }

        if (_systemTimers.TryRemove(timer.Id, out Timer? previous))
        {
            previous.Dispose();
        }

        TimeSpan dueTime = GetActiveRetryDelay(timer, DateTime.UtcNow);
        try
        {
            _systemTimers[timer.Id] = new Timer(OnSystemTimerCallback, new TimerFireState(timer.Id, generation), dueTime, Timeout.InfiniteTimeSpan);
            _logger.LogInformation(
                "Recording timer {Id} already has an active recording; re-evaluated in {Minutes} minute(s).",
                timer.Id,
                dueTime.TotalMinutes.ToString("F1", CultureInfo.InvariantCulture));
            return true;
        }
        catch (ArgumentOutOfRangeException ex)
        {
            _logger.LogError(ex, "Recording timer {Id} could not be re-armed while a recording is active.", timer.Id);
            return false;
        }
    }

    internal TimerInfo? TryBeginRecording(TimerInfo timer, long generation)
    {
        lock (_timersLock)
        {
            EnsureLoaded();
            if (!_timerGenerations.TryGetValue(timer.Id, out long currentGeneration)
                || currentGeneration != generation)
            {
                return null;
            }

            TimerInfo? current = _timers.FirstOrDefault(t => string.Equals(t.Id, timer.Id, StringComparison.OrdinalIgnoreCase));
            if (current is null || IsTerminalStatus(current.Status))
            {
                return null;
            }

            DateTime now = DateTime.UtcNow;
            if (GetRecordingEndUtc(current) <= now)
            {
                _logger.LogWarning("Recording timer {Id} expired while waiting for a stream slot.", current.Id);
                return null;
            }

            if (GetRecordingStartUtc(current) > now)
            {
                // The timer is no longer due (for example after a clock change); schedule it again.
                ScheduleTimerLocked(current);
                return null;
            }

            current.Status = RecordingStatus.InProgress;
            UpdateTimerInternal(current, generation);
            return current;
        }
    }

    internal bool KeepTimerForRestart(string timerId, long generation)
    {
        lock (_timersLock)
        {
            EnsureLoaded();
            TimerInfo? entry = _timers.FirstOrDefault(t => string.Equals(t.Id, timerId, StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                return true;
            }

            if (IsTerminalStatus(entry.Status))
            {
                return false;
            }

            bool generationMatches = _timerGenerations.TryGetValue(timerId, out long current)
                ? current == generation
                : _stopping;
            if (!generationMatches)
            {
                // A newer timer update exists; leave it untouched.
                return true;
            }

            if (entry.Status != RecordingStatus.New)
            {
                entry.Status = RecordingStatus.New;
                Save();
            }

            return true;
        }
    }

    private async Task RecordAsync(TimerInfo timer, long generation)
    {
        using CancellationTokenSource cts = new();
        if (!_activeRecordings.TryAdd(timer.Id, cts))
        {
            _logger.LogInformation("Recording for timer {Id} is already running.", timer.Id);
            lock (_timersLock)
            {
                EnsureLoaded();
                TimerInfo? current = _timers.FirstOrDefault(t => string.Equals(t.Id, timer.Id, StringComparison.OrdinalIgnoreCase));
                if (current is not null && !IsTerminalStatus(current.Status))
                {
                    TryArmRetryTimerLocked(current, generation);
                }
            }

            return;
        }

        TimerInfo? rearmTimer = null;
        bool interruptedByShutdown = false;
        try
        {
            bool startAllowed = false;
            bool expired = false;
            lock (_timersLock)
            {
                EnsureLoaded();
                if (_timerGenerations.TryGetValue(timer.Id, out long currentGeneration)
                    && currentGeneration == generation
                    && _timers.FirstOrDefault(t => string.Equals(t.Id, timer.Id, StringComparison.OrdinalIgnoreCase)) is { } currentTimer
                    && !IsTerminalStatus(currentTimer.Status))
                {
                    DateTime now = DateTime.UtcNow;
                    if (GetRecordingEndUtc(currentTimer) <= now)
                    {
                        expired = true;
                    }
                    else if (GetRecordingStartUtc(currentTimer) > now)
                    {
                        rearmTimer = currentTimer;
                    }
                    else
                    {
                        timer = currentTimer;
                        startAllowed = true;
                    }
                }
            }

            if (expired)
            {
                _logger.LogWarning("Recording timer {Id} expired before it could start.", timer.Id);
                return;
            }

            if (!startAllowed)
            {
                if (rearmTimer is not null)
                {
                    _logger.LogInformation("Recording timer {Id} is not due yet; re-arming.", rearmTimer.Id);
                }
                else
                {
                    _logger.LogInformation("Discarding stale start of recording timer {Id}", timer.Id);
                }

                return;
            }

            if (!TryGetStreamId(timer.ChannelId, out int streamId))
            {
                _logger.LogError("Recording timer {Id} has an unsupported channel id {ChannelId}.", timer.Id, timer.ChannelId);
                return;
            }

            string url;
            try
            {
                url = StreamService.BuildStreamUrl(Plugin.Instance.Configuration, StreamType.Live, streamId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unable to resolve the stream for recording timer {Id}.", timer.Id);
                return;
            }

            IDisposable? slot;
            try
            {
                slot = await AcquireRecordingSlotAsync(timer, cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                interruptedByShutdown = _stopping;
                // Cancelled while waiting for a stream slot; CancelTimer already removed the timer.
                _logger.LogInformation("Recording timer {Id} was cancelled while waiting for a stream slot.", timer.Id);
                return;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error acquiring a stream slot for recording timer {Id}.", timer.Id);
                return;
            }

            if (slot is null)
            {
                _logger.LogError(
                    "Recording timer {Id} ({Name}) was skipped: no stream slot became available within {Minutes} minute(s).",
                    timer.Id,
                    timer.Name,
                    SlotWaitGrace.TotalMinutes.ToString("F0", CultureInfo.InvariantCulture));
                return;
            }

            using (slot)
            {
                TimerInfo? startedTimer = TryBeginRecording(timer, generation);
                if (startedTimer is null)
                {
                    _logger.LogInformation("Recording timer {Id} changed or is no longer due after waiting for a stream slot; skipping.", timer.Id);
                    return;
                }

                timer = startedTimer;

                string? recordingPath = null;
                try
                {
                    string path;
                    FileStream output;
                    try
                    {
                        (path, output) = CreateRecordingFile(timer);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Unable to create the recording file for timer {Id}.", timer.Id);
                        return;
                    }

                    recordingPath = path;
                    _libraryMonitor.ReportFileSystemChangeBeginning(path);
                    await using (output.ConfigureAwait(false))
                    {
                        try
                        {
                            TimeSpan duration = GetRecordingEndUtc(timer) - DateTime.UtcNow;
                            if (duration <= TimeSpan.Zero)
                            {
                                // The window elapsed while we were setting up; nothing left to capture.
                                throw new OperationCanceledException("The recording window has already elapsed.");
                            }

                            _logger.LogInformation(
                                "Beginning recording of timer {Id} for {Minutes} minute(s) to {Path}",
                                timer.Id,
                                duration.TotalMinutes.ToString("F1", CultureInfo.InvariantCulture),
                                path);

                            WriteRecordingNfo(timer, path);
                            await RecordStreamToFileAsync(url, output, path, duration, cts.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            if (_stopping)
                            {
                                interruptedByShutdown = true;
                                _logger.LogInformation("Recording of timer {Id} interrupted by shutdown; keeping the timer for restart.", timer.Id);
                            }
                            else
                            {
                                // Reaching the requested duration or a manual cancellation is the normal way for an
                                // infinite live recording to stop; any captured bytes are kept.
                                timer.Status = RecordingStatus.Completed;
                                _logger.LogInformation("Recording of timer {Id} completed: {Path}", timer.Id, path);
                            }
                        }
                        catch (Exception ex)
                        {
                            timer.Status = RecordingStatus.Error;
                            _logger.LogError(ex, "Error recording timer {Id} to {Path}", timer.Id, path);
                        }
                    }

                    DeleteFileIfEmpty(path);
                    TriggerRefresh(path);

                    if (!File.Exists(path))
                    {
                        DeleteNfo(path);
                    }
                }
                finally
                {
                    if (recordingPath is not null)
                    {
                        _libraryMonitor.ReportFileSystemChangeComplete(recordingPath, false);
                    }
                }
            }
        }
        finally
        {
            // A finished, cancelled or failed timer is no longer a scheduled recording: keeping it made
            // it show as still "scheduled" in clients until the next server restart.
            _activeRecordings.TryRemove(timer.Id, out _);
            if (!_stopping && rearmTimer is not null)
            {
                lock (_timersLock)
                {
                    EnsureLoaded();
                    if (_timerGenerations.TryGetValue(rearmTimer.Id, out long current) && current == generation)
                    {
                        ScheduleTimerLocked(rearmTimer);
                    }
                }
            }

            if (interruptedByShutdown || _stopping)
            {
                if (!KeepTimerForRestart(timer.Id, generation))
                {
                    RemoveTimerIfGeneration(timer.Id, generation);
                }
            }
            else
            {
                RemoveTimerIfGeneration(timer.Id, generation);
            }
        }
    }

    private async Task<IDisposable?> AcquireRecordingSlotAsync(TimerInfo timer, CancellationToken cancellationToken)
    {
        string key = "recording-" + timer.Id;
        string description = GetRecordingSlotDescription(timer);
        DateTime waitStarted = DateTime.UtcNow;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                return await StreamConnectionLimiter.AcquireAsync(_logger, key, description, cancellationToken).ConfigureAwait(false);
            }
            catch (StreamLimitReachedException)
            {
                if (IsSlotWaitExpired(waitStarted, DateTime.UtcNow))
                {
                    return null;
                }

                _logger.LogInformation(
                    "Recording timer {Id} ({Name}) is waiting for a free stream slot; retrying in {Seconds} second(s).",
                    timer.Id,
                    timer.Name,
                    SlotRetryInterval.TotalSeconds.ToString("F0", CultureInfo.InvariantCulture));
                await Task.Delay(SlotRetryInterval, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Records the live stream at <paramref name="url"/> into <paramref name="output"/> for
    /// <paramref name="duration"/>. IPTV providers close the connection every few minutes (and whenever
    /// another connection of the same account reconnects): each time, the stream is reopened and the
    /// recording goes on in the same file, until the duration has elapsed.
    /// </summary>
    private async Task RecordStreamToFileAsync(string url, FileStream output, string targetFile, TimeSpan duration, CancellationToken cancellationToken)
    {
        // The live stream is infinite, so the recording is bounded by its duration. Reaching it raises an
        // OperationCanceledException, which the caller handles as the normal end of a recording.
        using CancellationTokenSource durationSource = new(duration);
        using CancellationTokenSource linkedSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, durationSource.Token);
        CancellationToken token = linkedSource.Token;

        try
        {
            int attempt = 0;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                DateTime connectedAt = DateTime.UtcNow;
                await CopyLiveStreamAsync(url, targetFile, output, token).ConfigureAwait(false);
                await AlignAndFlushOutputAsync(output).ConfigureAwait(false);

                // Accounts are capped in simultaneous connections: a recording that reconnects at once
                // after being evicted would fight the viewer (or another recording) every second. Only
                // a connection that held for a while counts as healthy; otherwise wait longer each time.
                bool held = DateTime.UtcNow - connectedAt >= HealthyConnection;
                attempt = held ? 0 : attempt + 1;
                int delaySeconds = held ? 1 : Math.Min(5 * attempt, 60);
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), token).ConfigureAwait(false);
            }
        }
        finally
        {
            // Reaching the duration or a manual cancellation is a normal stop; trim the last partial
            // transport packet and flush the buffered data without a cancelled token. A cleanup failure
            // must not mask the original fatal exception.
            await TryAlignAndFlushOutputAsync(output, targetFile).ConfigureAwait(false);
        }
    }

    private static bool IsUpstreamStreamError(Exception ex, CancellationToken token)
        => ex is HttpRequestException or IOException or InvalidDataException or WarpUnavailableException or ObjectDisposedException
            || (ex is OperationCanceledException && !token.IsCancellationRequested);

    internal async Task TryAlignAndFlushOutputAsync(Stream output, string targetFile)
    {
        try
        {
            await AlignAndFlushOutputAsync(output).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unable to align and flush recording {Path} during cleanup.", targetFile);
        }
    }

    private static async Task AlignAndFlushOutputAsync(Stream output)
    {
        // A cut may leave half a transport packet behind: drop it so the file stays aligned.
        long aligned = output.Length - (output.Length % TsPacketSize);
        if (aligned != output.Length)
        {
            output.SetLength(aligned);
            output.Seek(0, SeekOrigin.End);
        }

        await output.FlushAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private async Task CopyLiveStreamAsync(string url, string targetFile, Stream output, CancellationToken cancellationToken)
    {
        HttpResponseMessage? response = null;
        try
        {
            HttpClient client = _httpClientProvider.GetClient();
            using CancellationTokenSource headerTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            headerTimeout.CancelAfter(ResponseHeaderTimeout);
            response = await client
                .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, headerTimeout.Token)
                .ConfigureAwait(false);

            // Handle a manual redirect in the case of a HTTPS to HTTP downgrade (same as Restream).
            if (_redirects.Contains(response.StatusCode) && response.Headers.Location is not null)
            {
                Uri location = response.Headers.Location;
                response.Dispose();
                client = _httpClientProvider.GetClient();
                response = await client
                    .GetAsync(location, HttpCompletionOption.ResponseHeadersRead, headerTimeout.Token)
                    .ConfigureAwait(false);
            }

            // An error page must not end up in the recording.
            response.EnsureSuccessStatusCode();
        }
        catch (Exception ex) when (IsUpstreamStreamError(ex, cancellationToken))
        {
            // The timeout case is an HTTP timeout, not the end of the recording.
            response?.Dispose();
            _logger.LogWarning("Recording upstream for {Path} failed ({Message}); reconnecting.", targetFile, ex.Message);
            return;
        }
        catch
        {
            response?.Dispose();
            throw;
        }

        using (response)
        {
            Stream input;
            try
            {
                input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsUpstreamStreamError(ex, cancellationToken))
            {
                _logger.LogWarning("Recording upstream for {Path} failed ({Message}); reconnecting.", targetFile, ex.Message);
                return;
            }

            await using (input.ConfigureAwait(false))
            {
                byte[] buffer = new byte[BufferSize];
                while (true)
                {
                    int read;
                    try
                    {
                        read = await input.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (IsUpstreamStreamError(ex, cancellationToken))
                    {
                        _logger.LogWarning("Recording upstream for {Path} failed ({Message}); reconnecting.", targetFile, ex.Message);
                        return;
                    }

                    if (read == 0)
                    {
                        _logger.LogInformation("Recording upstream for {Path} ended; reconnecting.", targetFile);
                        return;
                    }

                    // Local file write failures are intentionally not caught here: they are fatal
                    // and must not trigger an upstream reconnect loop.
                    await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>
    /// Writes a sidecar NFO naming the recording and locking its metadata. Without it the recordings
    /// library matches the file name against movie databases ("LIGUE 1+ 1 2026_11_16" became a film).
    /// </summary>
    private void WriteRecordingNfo(TimerInfo timer, string recordingPath)
    {
        try
        {
            string xml = BuildRecordingNfo(timer, TimeZoneInfo.Local);
            File.WriteAllText(Path.ChangeExtension(recordingPath, ".nfo"), xml);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not write the NFO of recording {Path}", recordingPath);
        }
    }

    private void DeleteNfo(string recordingPath)
    {
        try
        {
            File.Delete(Path.ChangeExtension(recordingPath, ".nfo"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not delete the NFO of recording {Path}", recordingPath);
        }
    }

    private static bool TryGetStreamId(string channelId, out int streamId)
    {
        streamId = 0;
        if (!Guid.TryParse(channelId, out Guid guid))
        {
            return false;
        }

        StreamService.FromGuid(guid, out int prefix, out int id, out int _, out int _);
        if (prefix != StreamService.LiveTvPrefix)
        {
            return false;
        }

        streamId = id;
        return true;
    }

    private string GetRecordingPath(TimerInfo timer)
    {
        string fileName = GetRecordingFileName(timer, _fileSystem.GetValidFilename);
        return Path.Combine(DefaultRecordingPath, fileName + ".ts");
    }

    private (string Path, FileStream Stream) CreateRecordingFile(TimerInfo timer)
    {
        string basePath = GetRecordingPath(timer);
        Directory.CreateDirectory(Path.GetDirectoryName(basePath) ?? throw new InvalidOperationException("Invalid recording path."));
        for (int attempt = 0; ; attempt++)
        {
            string candidate = EnsureFileUnique(basePath, File.Exists, attempt);
            try
            {
                FileStream stream = new(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.Read, BufferSize, FileOptions.Asynchronous);
                return (candidate, stream);
            }
            catch (IOException) when (attempt < MaxFileCreationAttempts - 1)
            {
                // Another recording may have taken the name between the existence check and CreateNew.
            }
        }
    }

    private void TriggerRefresh(string path)
    {
        BaseItem? item = GetAffectedBaseItem(Path.GetDirectoryName(path));
        if (item is null)
        {
            _logger.LogWarning(
                "Recorded file {Path} is not inside a Jellyfin library. Make sure Live TV DVR is enabled; the file will be imported once the recordings library exists and is scanned.",
                path);
            return;
        }

        _logger.LogInformation("Refreshing recording parent {Path}", item.Path);
        _providerManager.QueueRefresh(
            item.Id,
            new MetadataRefreshOptions(new DirectoryService(_fileSystem))
            {
                RefreshPaths =
                [
                    path,
                    Path.GetDirectoryName(path)!,
                    Path.GetDirectoryName(Path.GetDirectoryName(path))!,
                ],
            },
            RefreshPriority.High);
    }

    private BaseItem? GetAffectedBaseItem(string? path)
    {
        BaseItem? item = null;
        string? parentPath = Path.GetDirectoryName(path);
        while (item is null && !string.IsNullOrEmpty(path))
        {
            item = _libraryManager.FindByPath(path, null);
            path = Path.GetDirectoryName(path);
        }

        if (item is not null
            && item.GetType() == typeof(Folder)
            && string.Equals(item.Path, parentPath, StringComparison.OrdinalIgnoreCase))
        {
            BaseItem parentItem = item.GetParent();
            if (parentItem is not null and not AggregateFolder)
            {
                item = parentItem;
            }
        }

        return item;
    }

    private void DeleteFileIfEmpty(string path)
    {
        try
        {
            FileInfo file = new(path);
            if (file.Exists && file.Length == 0)
            {
                _logger.LogWarning("Recording produced an empty file; deleting {Path}", path);
                file.Delete();
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unable to delete empty recording {Path}", path);
        }
    }

    private sealed class TimerFireState(string timerId, long generation)
    {
        public string TimerId { get; } = timerId;

        public long Generation { get; } = generation;
    }
}
