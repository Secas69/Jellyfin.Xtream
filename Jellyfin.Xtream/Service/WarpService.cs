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
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream.Service;

/// <summary>
/// Downloads, registers and supervises the usque client that routes provider traffic through Cloudflare WARP
/// and exposes it as a local SOCKS5 proxy.
/// </summary>
public sealed class WarpService : IHostedService, IDisposable
{
    /// <summary>
    /// The pinned usque release version.
    /// </summary>
    public const string UsqueVersion = "5.0.0";

    private const string TraceUrl = "https://www.cloudflare.com/cdn-cgi/trace";
    private const string TraceWarpMarker = "warp=on";
    private const string L4Mode = "l4-socks";
    private const string Http2Mode = "socks-h2";

    // SHA-256 values from https://github.com/Diniboy1123/usque/releases/download/v5.0.0/checksums.txt
    private static readonly Dictionary<(string Os, string Arch), string> AssetHashes = new()
    {
        [("linux", "amd64")] = "5a59df1db181e4bb3b8f362534c033d5a547477656c231b6bea906b01ce7be72",
        [("linux", "arm64")] = "8139041c0eaf372c2dd5408c3be0bfee56b736d50aba4d03ef1856b135783531",
        [("windows", "amd64")] = "0d0f9d9083386a3e73922839d9ade8bcdd1347d12534a5b944e1850865484dd3",
        [("windows", "arm64")] = "8c20edf97429bc94991bacb95f8569d3869a3b840078b7d1bcce5b6a2ba924f7",
    };

    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan HealthInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan HealthTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan RegistrationTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan InitialRetryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan StableProcessDuration = TimeSpan.FromMinutes(5);

    private readonly ILogger<WarpService> _logger;
    private readonly string _warpDirectory;
    private readonly string _usqueDirectory;
    private readonly string _binaryPath;
    private readonly string _configPath;
    private readonly string _pidPath;
    private readonly object _operationLock = new();
    private readonly SemaphoreSlim _wakeSignal = new(0, 1);

    private CancellationTokenSource? _lifetimeCts;
#pragma warning disable CA2213 // The operation CTS is owned and disposed by the loop iteration that created it.
    private CancellationTokenSource? _operationCts;
#pragma warning restore CA2213
    private Task? _workerTask;
    private volatile Process? _process;
    private int _proxyPort;
    private int _healthFailures;
    private DateTime _lastHealthCheck = DateTime.MinValue;
    private DateTime _processStartedAt = DateTime.MinValue;
    private TimeSpan _retryDelay = InitialRetryDelay;
    private volatile WarpStatus _status = WarpStatus.Disabled;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="WarpService"/> class.
    /// </summary>
    /// <param name="configurationManager">Instance of the <see cref="IConfigurationManager"/> interface.</param>
    /// <param name="logger">Instance of the <see cref="ILogger"/> interface.</param>
    public WarpService(IConfigurationManager configurationManager, ILogger<WarpService> logger)
    {
        _logger = logger;
        _warpDirectory = Path.Combine(configurationManager.CommonApplicationPaths.DataPath, "xtream", "warp");
        _usqueDirectory = Path.Combine(_warpDirectory, "usque-" + UsqueVersion);
        _binaryPath = Path.Combine(_usqueDirectory, OperatingSystem.IsWindows() ? "usque.exe" : "usque");
        _configPath = Path.Combine(_warpDirectory, "config.json");
        _pidPath = Path.Combine(_warpDirectory, "usque.pid");
    }

    /// <summary>
    /// Gets the current WARP runtime status.
    /// </summary>
    public WarpStatus Status => _status;

    /// <summary>
    /// Gets the local SOCKS5 proxy port while the tunnel is ready, otherwise null.
    /// </summary>
    public int? ProxyPort
    {
        get
        {
            int port = Volatile.Read(ref _proxyPort);
            return port == 0 ? null : port;
        }
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_workerTask is not null)
        {
            return Task.CompletedTask;
        }

        _lifetimeCts = new CancellationTokenSource();
        CancellationToken token = _lifetimeCts.Token;
        _workerTask = Task.Run(() => RunLoopAsync(token), CancellationToken.None);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        CancellationTokenSource? lifetime = _lifetimeCts;
        if (lifetime is null)
        {
            return;
        }

        await lifetime.CancelAsync().ConfigureAwait(false);
        CancelActiveOperation();
        Task? worker = _workerTask;
        if (worker is not null)
        {
            try
            {
                await worker.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Shutdown timeout; the process is cleaned up below.
            }
        }

        CleanupProcess();
        SetStatus(WarpStatus.Disabled);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _lifetimeCts?.Cancel();
            CancelActiveOperation();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }

        CleanupProcess();
        _lifetimeCts?.Dispose();
        _lifetimeCts = null;
        _wakeSignal.Dispose();
        _status = WarpStatus.Disabled;
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Wakes the runtime loop and cancels any in-flight startup after a configuration change.
    /// </summary>
    public void NotifyConfigurationChanged()
    {
        CancelActiveOperation();
        try
        {
            _wakeSignal.Release();
        }
        catch (SemaphoreFullException)
        {
            // A wake-up is already pending.
        }
        catch (ObjectDisposedException)
        {
            // Service is shutting down.
        }
    }

    /// <summary>
    /// Resolves the pinned usque release asset for a platform.
    /// </summary>
    /// <param name="os">The operating system name (linux or windows).</param>
    /// <param name="arch">The architecture name (amd64 or arm64).</param>
    /// <param name="asset">The release asset file name.</param>
    /// <param name="sha256">The expected SHA-256 of the asset.</param>
    /// <returns>True when the platform is supported.</returns>
    internal static bool TryGetAsset(string os, string arch, out string asset, out string sha256)
    {
        asset = string.Empty;
        sha256 = string.Empty;
        if (!AssetHashes.TryGetValue((os, arch), out string? hash))
        {
            return false;
        }

        asset = string.Create(CultureInfo.InvariantCulture, $"usque_{UsqueVersion}_{os}_{arch}.zip");
        sha256 = hash;
        return true;
    }

    /// <summary>
    /// Verifies an usque release archive and atomically installs its contents into the target directory.
    /// </summary>
    /// <param name="zipPath">The path of the downloaded archive.</param>
    /// <param name="expectedHash">The expected SHA-256 of the archive.</param>
    /// <param name="targetDirectory">The directory to install the extracted files into.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>A task representing the installation.</returns>
    internal static async Task InstallArchiveAsync(
        string zipPath,
        string expectedHash,
        string targetDirectory,
        CancellationToken cancellationToken)
    {
        string actualHash = await ComputeSha256Async(zipPath, cancellationToken).ConfigureAwait(false);
        if (!actualHash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The downloaded usque archive failed SHA-256 verification.");
        }

        string temporaryDirectory = targetDirectory + ".tmp";
        if (Directory.Exists(temporaryDirectory))
        {
            Directory.Delete(temporaryDirectory, true);
        }

        Directory.CreateDirectory(temporaryDirectory);
        try
        {
            await ZipFile.ExtractToDirectoryAsync(zipPath, temporaryDirectory, true, cancellationToken).ConfigureAwait(false);
            if (Directory.Exists(targetDirectory))
            {
                Directory.Delete(targetDirectory, true);
            }

            Directory.Move(temporaryDirectory, targetDirectory);
        }
        catch
        {
            try
            {
                if (Directory.Exists(temporaryDirectory))
                {
                    Directory.Delete(temporaryDirectory, true);
                }
            }
            catch (IOException)
            {
                // Best effort cleanup.
            }

            throw;
        }
    }

    internal static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        using FileStream stream = File.OpenRead(path);
        byte[] hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    private static bool IsWarpEnabled()
    {
        try
        {
            return Plugin.Instance.Configuration.UseWarp;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static bool IsValidConfigFile(string path)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private static async Task<bool> IsPortOpenAsync(int port, CancellationToken cancellationToken)
    {
        try
        {
            using TcpClient client = new();
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(1));
            await client.ConnectAsync(IPAddress.Loopback, port, timeout.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    private static int AllocatePort()
    {
        using TcpListener listener = new(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static (string Os, string Arch) GetPlatform()
    {
        string os = OperatingSystem.IsLinux() ? "linux"
            : OperatingSystem.IsWindows() ? "windows"
            : throw new PlatformNotSupportedException($"Cloudflare WARP routing is not supported on this operating system: {RuntimeInformation.OSDescription}");
        string arch = RuntimeInformation.OSArchitecture switch
        {
            Architecture.X64 => "amd64",
            Architecture.Arm64 => "arm64",
            var other => throw new PlatformNotSupportedException($"Cloudflare WARP routing is not supported on this architecture: {other}"),
        };
        return (os, arch);
    }

    private void CancelActiveOperation()
    {
        lock (_operationLock)
        {
            try
            {
                _operationCts?.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Operation already finished.
            }
        }
    }

    private async Task<bool> WaitForWakeOrTimeoutAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            return await _wakeSignal.WaitAsync(delay, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    private async Task RunLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            if (!IsWarpEnabled())
            {
                if (_process is not null || !string.Equals(_status.State, WarpStatus.Disabled.State, StringComparison.Ordinal))
                {
                    CleanupProcess();
                    SetStatus(WarpStatus.Disabled);
                    _logger.LogInformation("Cloudflare WARP routing is disabled.");
                }

                _retryDelay = InitialRetryDelay;
                await WaitForWakeOrTimeoutAsync(PollInterval, cancellationToken).ConfigureAwait(false);
                continue;
            }

            using CancellationTokenSource operation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            lock (_operationLock)
            {
                _operationCts = operation;
            }

            try
            {
                if (!IsWarpEnabled())
                {
                    await WaitForWakeOrTimeoutAsync(PollInterval, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                if (_process is null)
                {
                    await StartProxyAsync(operation.Token).ConfigureAwait(false);
                }
                else
                {
                    await MonitorProxyAsync(operation.Token).ConfigureAwait(false);
                }

                await WaitForWakeOrTimeoutAsync(PollInterval, cancellationToken).ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException) when (operation.IsCancellationRequested)
            {
                // A configuration change interrupted this iteration. Keep a healthy tunnel; drop a partial start.
                if (!IsWarpEnabled() || !string.Equals(_status.State, "ready", StringComparison.Ordinal))
                {
                    CleanupProcess();
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning("Cloudflare WARP is not available: {Message}", ex.Message);
                CleanupProcess();
                SetStatus(new WarpStatus("error", null, ex.Message));
                bool woken = await WaitForWakeOrTimeoutAsync(_retryDelay, cancellationToken).ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                if (!woken && IsWarpEnabled())
                {
                    double nextSeconds = Math.Min(MaxRetryDelay.TotalSeconds, _retryDelay.TotalSeconds * 2);
                    _retryDelay = TimeSpan.FromSeconds(nextSeconds);
                }
            }
            finally
            {
                lock (_operationLock)
                {
                    if (ReferenceEquals(_operationCts, operation))
                    {
                        _operationCts = null;
                    }
                }
            }
        }

        CleanupProcess();
        SetStatus(WarpStatus.Disabled);
    }

    private async Task StartProxyAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_warpDirectory);
        await EnsureBinaryAsync(cancellationToken).ConfigureAwait(false);
        await EnsureRegisteredAsync(cancellationToken).ConfigureAwait(false);
        CleanupStaleProcess();

        Exception? lastError = null;
        for (int attempt = 0; attempt < 2; attempt++)
        {
            SetStatus(new WarpStatus("starting", null, "Starting the WARP tunnel."));
            int port = AllocatePort();
            try
            {
                string mode;
                try
                {
                    mode = await StartProxyProcessAsync(L4Mode, port, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    _logger.LogWarning("usque l4-socks mode failed ({Message}); falling back to HTTP/2 over TCP.", ex.Message);
                    CleanupProcess();
                    mode = await StartProxyProcessAsync(Http2Mode, port, cancellationToken).ConfigureAwait(false);
                }

                _healthFailures = 0;
                _lastHealthCheck = DateTime.UtcNow;
                _processStartedAt = DateTime.UtcNow;
                Volatile.Write(ref _proxyPort, port);
                SetStatus(new WarpStatus("ready", mode, "The WARP tunnel is ready."));
                _logger.LogInformation("Cloudflare WARP tunnel is ready on 127.0.0.1:{Port} using mode {Mode}.", port, mode);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                lastError = ex;
                CleanupProcess();
            }
        }

        throw new InvalidOperationException(
            string.Create(
                CultureInfo.InvariantCulture,
                $"The Cloudflare WARP tunnel could not be started: {lastError?.Message ?? "unknown startup failure"}"),
            lastError ?? new InvalidOperationException("Unknown startup failure."));
    }

    private async Task MonitorProxyAsync(CancellationToken cancellationToken)
    {
        Process? process = _process;
        if (process is null || process.HasExited)
        {
            throw new InvalidOperationException("The usque process exited.");
        }

        int port = Volatile.Read(ref _proxyPort);
        if (port == 0)
        {
            throw new InvalidOperationException("The local WARP proxy port is not available.");
        }

        if (_processStartedAt != DateTime.MinValue
            && DateTime.UtcNow - _processStartedAt >= StableProcessDuration
            && _retryDelay != InitialRetryDelay)
        {
            _retryDelay = InitialRetryDelay;
        }

        DateTime now = DateTime.UtcNow;
        if (now - _lastHealthCheck < HealthInterval)
        {
            return;
        }

        _lastHealthCheck = now;
        if (await IsPortOpenAsync(port, cancellationToken).ConfigureAwait(false)
            && await CheckHealthAsync(port, cancellationToken).ConfigureAwait(false))
        {
            _healthFailures = 0;
            return;
        }

        _healthFailures++;
        _logger.LogWarning("Cloudflare WARP health check failed ({Failures}/2).", _healthFailures);
        if (_healthFailures >= 2)
        {
            throw new InvalidOperationException("The Cloudflare WARP health check failed repeatedly.");
        }
    }

    private async Task<bool> CheckHealthAsync(int port, CancellationToken cancellationToken)
    {
        try
        {
            using SocketsHttpHandler handler = new()
            {
                UseProxy = true,
                Proxy = new WebProxy(new Uri(string.Create(CultureInfo.InvariantCulture, $"socks5://127.0.0.1:{port}"))),
                ConnectTimeout = TimeSpan.FromSeconds(10),
            };
            using HttpClient client = new(handler) { Timeout = Timeout.InfiniteTimeSpan };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Jellyfin.Xtream/" + (Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown"));
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(HealthTimeout);
            string body = await client.GetStringAsync(TraceUrl, timeout.Token).ConfigureAwait(false);
            return body.Contains(TraceWarpMarker, StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug("Cloudflare WARP health check error: {Message}", ex.Message);
            return false;
        }
    }

    private async Task EnsureBinaryAsync(CancellationToken cancellationToken)
    {
        if (File.Exists(_binaryPath) && new FileInfo(_binaryPath).Length > 0)
        {
            EnsureExecutable();
            return;
        }

        (string os, string arch) = GetPlatform();
        if (!TryGetAsset(os, arch, out string asset, out string expectedHash))
        {
            throw new PlatformNotSupportedException($"usque {UsqueVersion} has no release asset for {os}/{arch}.");
        }

        SetStatus(new WarpStatus("preparing", null, $"Downloading usque {UsqueVersion}."));
        string url = string.Create(
            CultureInfo.InvariantCulture,
            $"https://github.com/Diniboy1123/usque/releases/download/v{UsqueVersion}/{asset}");
        _logger.LogInformation("Downloading usque {Version} from the pinned GitHub release.", UsqueVersion);
        Directory.CreateDirectory(_warpDirectory);

        string zipPath = Path.Combine(_warpDirectory, asset + ".part");
        try
        {
            using SocketsHttpHandler handler = new()
            {
                UseProxy = false,
                ConnectTimeout = TimeSpan.FromSeconds(20),
            };
            using HttpClient client = new(handler) { Timeout = TimeSpan.FromMinutes(5) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Jellyfin.Xtream/" + (Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown"));
            using CancellationTokenSource downloadTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            downloadTimeout.CancelAfter(DownloadTimeout);
            try
            {
                using HttpResponseMessage response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, downloadTimeout.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                using FileStream file = File.Create(zipPath);
                await response.Content.CopyToAsync(file, downloadTimeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("Downloading the usque release archive timed out.");
            }

            await InstallArchiveAsync(zipPath, expectedHash, _usqueDirectory, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (File.Exists(zipPath))
            {
                File.Delete(zipPath);
            }
        }

        if (!File.Exists(_binaryPath) || new FileInfo(_binaryPath).Length == 0)
        {
            throw new InvalidOperationException("The usque binary is missing after extracting the release archive.");
        }

        EnsureExecutable();
        _logger.LogInformation("usque {Version} verified and extracted.", UsqueVersion);
    }

    private void EnsureExecutable()
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                _binaryPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
    }

    private async Task EnsureRegisteredAsync(CancellationToken cancellationToken)
    {
        if (File.Exists(_configPath) && new FileInfo(_configPath).Length > 0)
        {
            if (IsValidConfigFile(_configPath))
            {
                TightenConfigPermissions();
                return;
            }

            _logger.LogWarning("The usque configuration file is invalid; registering a new device.");
            File.Delete(_configPath);
        }

        SetStatus(new WarpStatus("registering", null, "Registering a free Cloudflare WARP device."));
        _logger.LogInformation("Registering a free Cloudflare WARP device for usque.");
        string[] args = ["register", "--accept-tos", "-c", _configPath, "-n", "jellyfin-xtream"];
        int exitCode;
        try
        {
            exitCode = await RunProcessAsync(_binaryPath, args, RegistrationTimeout, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            TryDeleteConfigFile();
            throw;
        }

        if (exitCode != 0 || !File.Exists(_configPath) || new FileInfo(_configPath).Length == 0 || !IsValidConfigFile(_configPath))
        {
            TryDeleteConfigFile();
            throw new InvalidOperationException(string.Create(
                CultureInfo.InvariantCulture,
                $"usque registration failed with exit code {exitCode}. Retry later if Cloudflare rate limits registrations."));
        }

        TightenConfigPermissions();
        _logger.LogInformation("Cloudflare WARP device registration completed.");
    }

    private void TryDeleteConfigFile()
    {
        try
        {
            if (File.Exists(_configPath))
            {
                File.Delete(_configPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug("Unable to remove the partial usque configuration: {Message}", ex.Message);
        }
    }

    private void TightenConfigPermissions()
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(_configPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    private async Task<string> StartProxyProcessAsync(string mode, int port, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_warpDirectory);
        string portText = port.ToString(CultureInfo.InvariantCulture);
        string[] args = mode == L4Mode
            ? ["l4-socks", "-b", "127.0.0.1", "-p", portText, "-c", _configPath]
            : ["socks", "--http2", "-b", "127.0.0.1", "-p", portText, "-c", _configPath, "-l"];

        ProcessStartInfo startInfo = new(_binaryPath)
        {
            WorkingDirectory = _warpDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        Queue<string> recent = new();
        void OnLine(string? line)
        {
            if (line is null)
            {
                return;
            }

            lock (recent)
            {
                recent.Enqueue(line);
                while (recent.Count > 20)
                {
                    recent.Dequeue();
                }
            }

            _logger.LogDebug("usque ({Mode}): {Line}", mode, line);
        }

        Process process = new() { StartInfo = startInfo };
        process.OutputDataReceived += (_, e) => OnLine(e.Data);
        process.ErrorDataReceived += (_, e) => OnLine(e.Data);
        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException("Could not start the usque process.");
        }

        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        _process = process;
        WritePidFile(process.Id);

        DateTime deadline = DateTime.UtcNow + StartupTimeout;
        DateTime lastHealthAttempt = DateTime.MinValue;
        bool portOpen = false;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (process.HasExited)
            {
                int exitCode = process.ExitCode;
                LogRecentLines(mode, recent);
                CleanupProcess();
                throw new InvalidOperationException(string.Create(
                    CultureInfo.InvariantCulture,
                    $"usque {mode} exited with code {exitCode} during startup."));
            }

            if (!portOpen)
            {
                portOpen = await IsPortOpenAsync(port, cancellationToken).ConfigureAwait(false);
            }

            if (portOpen && DateTime.UtcNow - lastHealthAttempt >= TimeSpan.FromSeconds(2))
            {
                lastHealthAttempt = DateTime.UtcNow;
                if (await CheckHealthAsync(port, cancellationToken).ConfigureAwait(false))
                {
                    return mode;
                }
            }

            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        }

        LogRecentLines(mode, recent);
        CleanupProcess();
        throw new TimeoutException(string.Create(
            CultureInfo.InvariantCulture,
            $"usque {mode} did not become ready within {StartupTimeout.TotalSeconds:F0} seconds."));
    }

    private void LogRecentLines(string mode, Queue<string> lines)
    {
        lock (lines)
        {
            foreach (string line in lines)
            {
                _logger.LogDebug("usque ({Mode}) startup output: {Line}", mode, line);
            }
        }
    }

    private async Task<int> RunProcessAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        ProcessStartInfo startInfo = new(fileName)
        {
            WorkingDirectory = _warpDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using Process process = new() { StartInfo = startInfo };
        void OnLine(object sender, DataReceivedEventArgs e)
        {
            if (e.Data is not null)
            {
                _logger.LogDebug("usque: {Line}", e.Data);
            }
        }

        process.OutputDataReceived += OnLine;
        process.ErrorDataReceived += OnLine;
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        using CancellationTokenSource timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            await process.WaitForExitAsync(timeoutSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            KillProcess(process);
            throw;
        }
        catch (OperationCanceledException)
        {
            KillProcess(process);
            throw new TimeoutException("The usque command did not finish in time.");
        }

        return process.ExitCode;
    }

    private void CleanupStaleProcess()
    {
        if (!File.Exists(_pidPath))
        {
            return;
        }

        try
        {
            string text = File.ReadAllText(_pidPath).Trim();
            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int pid))
            {
                try
                {
                    using Process existing = Process.GetProcessById(pid);
                    if (!existing.HasExited && existing.ProcessName.Contains("usque", StringComparison.OrdinalIgnoreCase))
                    {
                        _logger.LogInformation("Stopping a stale usque process from a previous run.");
                        KillProcess(existing);
                    }
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                    // Process no longer exists or cannot be inspected.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException)
        {
            _logger.LogDebug("Unable to read the usque pid file: {Message}", ex.Message);
        }
        finally
        {
            try
            {
                File.Delete(_pidPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug("Unable to remove the usque pid file: {Message}", ex.Message);
            }
        }
    }

    private void WritePidFile(int pid)
    {
        try
        {
            File.WriteAllText(_pidPath, pid.ToString(CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug("Unable to write the usque pid file: {Message}", ex.Message);
        }
    }

    private void CleanupProcess()
    {
        Process? process = _process;
        _process = null;
        Volatile.Write(ref _proxyPort, 0);
        _processStartedAt = DateTime.MinValue;
        if (process is not null)
        {
            KillProcess(process);
            process.Dispose();
        }

        try
        {
            if (File.Exists(_pidPath))
            {
                File.Delete(_pidPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug("Unable to remove the usque pid file: {Message}", ex.Message);
        }
    }

    private void KillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            _logger.LogDebug("Unable to stop the usque process: {Message}", ex.Message);
        }
    }

    private void SetStatus(WarpStatus status)
    {
        _status = status;
    }
}
