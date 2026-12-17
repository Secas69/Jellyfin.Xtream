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
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MediaBrowser.Common.Net;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Xtream.Service;

/// <summary>
/// A live stream implementation that can be restreamed.
/// </summary>
public class Restream : ILiveStream, IDirectStreamProvider, IDisposable
{
    /// <summary>
    /// The global constant for the restream tuner host.
    /// </summary>
    public const string TunerHost = "Xtream-Restream";

    /// <summary>The size of a single MPEG-TS packet.</summary>
    private const int TsPacketSize = 188;

    /// <summary>The 33-bit MPEG-TS PCR base wraps at this modulus (~26.5 h @ 90 kHz).</summary>
    private const long PcrModulus = 1L << 33;

    /// <summary>
    /// A backward PCR step larger than this is a genuine source discontinuity, not reconnect
    /// overlap — a reconnect can only overlap by ≤60 s (+ lead/backoff).
    /// </summary>
    private const long DiscontinuityGuardPcrTicks = 10L * 60 * 90000; // 10 min @ 90 kHz

    /// <summary>
    /// Release the overlap trim if no PCR at all was seen within this many trimmed bytes: a real TS
    /// carries a PCR at least every 100 ms, so a PCR-less feed is identified almost immediately and
    /// passed through untrimmed (there is nothing to gate on).
    /// </summary>
    private const long TrimNoPcrProbeBytes = 2L * 1024 * 1024;

    /// <summary>
    /// Give up trimming once the trimmed span itself covers more than this much PCR time — the
    /// plausible reconnect overlap is ≤~67 s, so a longer span means the overlap model is wrong and
    /// passing data through beats eating live content. Time-based on purpose: a byte cap is wrong
    /// for high-bitrate channels (60 s of 12 Mbps is ~90 MB).
    /// </summary>
    private const long TrimWindowPcrTicks = 90L * 90000; // 90 s @ 90 kHz

    /// <summary>A reconnect that delivered (post-trim) less than this re-served only old content — it was barren.</summary>
    private const long BarrenThresholdBytes = TsPacketSize * 1000L; // ~188 KB ≈ 0.2 s

    /// <summary>Cap on the forward skip escalation applied after consecutive barren reconnects.</summary>
    private const int MaxBarrenSkipMinutes = 5;

    /// <summary>Stop reconnecting a plain live stream after this many barren reconnects without a URL factory to skip ahead.</summary>
    private const int MaxBarrenReconnectsWithoutSkip = 3;

    /// <summary>Give up TS alignment past this many sync-less bytes and degrade to a raw copy.</summary>
    private const long RawPassthroughThresholdBytes = 1024 * 1024;

    /// <summary>
    /// A connection that delivered at least this much fresh content ended on the provider's normal
    /// chunk rhythm — reconnect almost immediately. Below it, the reconnect was (near-)futile and
    /// deserves a real backoff so a dead upstream can't spin a tight loop.
    /// </summary>
    private const long HealthyConnectionBytes = 2L * 1024 * 1024;

    /// <summary>Cap on the accumulated skip baseline, bounding total drift from the reconnect alignment per session.</summary>
    private static readonly TimeSpan MaxSkipBaseline = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan ResponseHeaderTimeout = TimeSpan.FromSeconds(30);

    /// <summary>How far the media clock may run ahead of wall-clock before pacing kicks in (start-up buffer).</summary>
    private static readonly TimeSpan PacingLead = TimeSpan.FromSeconds(5);

    private static readonly HttpStatusCode[] _redirects = [
        HttpStatusCode.MultipleChoices,
        HttpStatusCode.Moved,
        HttpStatusCode.MovedPermanently,
        HttpStatusCode.PermanentRedirect,
        HttpStatusCode.Redirect,
    ];

    private readonly WrappedBufferStream _buffer;
    private readonly XtreamHttpClientProvider _httpClientProvider;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _tokenSource;
    private readonly CancellationToken _token;
    private readonly UpstreamConnectionSlot _connectionSlot;
    private readonly string _url;
    private readonly Func<TimeSpan, string>? _urlProvider;
    private readonly bool _pace;
    private readonly TimeSpan _startupPriming;

    private volatile Task? _copyTask;
    private Stream? _inputStream;
    private HttpResponseMessage? _response;
    private int _openState;
    private volatile bool _handedOut;
    private volatile bool _openFailed;
    private volatile bool _disposed;

    // Reconnect-overlap state. A minute-granular restart can re-serve up to ~60 s of content
    // already written to the buffer; written again, it reaches the demuxer as a timestamp rewind
    // that freezes video and replays audio. We track the last media clock actually delivered and
    // trim reconnected input until it passes that point; reconnects that deliver nothing new
    // (stuck on the same provider chunk) escalate a forward skip instead of looping forever on a
    // frozen playlist, and a skip that finally delivers is folded into _skipBaseline so later
    // reconnects don't re-request (and re-trim) the skipped span.
    //
    // The clock is the video PES DTS (PTS fallback), NOT the PCR: these provider feeds carry no
    // usable PCR (the PCR pacing path already falls back to the byte ceiling for the same reason),
    // and a PCR-gated trim simply never arms. Video PES headers exist on every frame and the DTS
    // is monotone per stream, which is exactly what the gate needs. Same 90 kHz units as PCR.
    private long _lastDeliveredClock = -1;
    private bool _trimOverlap;
    private long _trimmedBytes;
    private long _trimFirstClock = -1;
    private bool _trimSawClock;
    private int _barrenReconnects;
    private TimeSpan _skipBaseline = TimeSpan.Zero;
    private long _deliveredThisConnection;

    /// <summary>
    /// Initializes a new instance of the <see cref="Restream"/> class.
    /// </summary>
    /// <param name="appHost">Instance of the <see cref="IServerApplicationHost"/> interface.</param>
    /// <param name="httpClientProvider">Instance of the <see cref="XtreamHttpClientProvider"/> class.</param>
    /// <param name="logger">Instance of the <see cref="ILogger"/> interface.</param>
    /// <param name="mediaSource">The media which must be restreamed.</param>
    /// <param name="urlProvider">
    /// Optional factory returning a fresh upstream URL whenever the restream reconnects after an
    /// upstream EOF. The <see cref="TimeSpan"/> argument is a forward skip to add to that start: it
    /// stays zero in normal operation and grows by a minute per barren reconnect (a restart that
    /// re-served only already-delivered content), so a dead provider chunk is skipped instead of
    /// looped on. When null the original <see cref="MediaSourceInfo.Path"/> is reused on every
    /// reconnect.
    /// </param>
    /// <param name="pace">
    /// When true, the upstream is throttled to ~1x real time using the MPEG-TS PCR clock. Required for
    /// feeds the provider delivers as a fast download rather than a paced live stream — without pacing
    /// the consumer races to the end and the stream stops after a few seconds.
    /// </param>
    /// <param name="startupPriming">
    /// How long the buffer fills before <see cref="Open"/> returns and the consumer starts. The
    /// deliberate delay creates a standing cushion that absorbs upstream reconnect dead-air (the
    /// provider drops the connection every few tens of seconds under load, and re-serving its
    /// backlog takes seconds during which nothing fresh arrives). Playback starts — and stays —
    /// that far behind the real live edge. <see cref="TimeSpan.Zero"/> disables priming.
    /// </param>
    /// <param name="acquireConnection">
    /// Optional callback that reserves a concurrent-stream slot before the first upstream connection is
    /// opened (see <see cref="StreamLimiter"/>). It receives the <see cref="UniqueId"/> and throws
    /// <see cref="StreamLimitReachedException"/> when the limit is reached. Null disables limiting.
    /// </param>
    public Restream(IServerApplicationHost appHost, XtreamHttpClientProvider httpClientProvider, ILogger logger, MediaSourceInfo mediaSource, Func<TimeSpan, string>? urlProvider = null, bool pace = false, TimeSpan startupPriming = default, Func<string, CancellationToken, Task<IDisposable>>? acquireConnection = null)
    {
        _httpClientProvider = httpClientProvider;
        _logger = logger;
        _urlProvider = urlProvider;
        _pace = pace;
        _startupPriming = startupPriming;
        MediaSource = mediaSource;

        // 64 MiB: must hold the consumer's ~20 MiB standing delay buffer (WrappedBufferReadStream
        // deep preroll, which absorbs upstream reconnect dead-air) PLUS headroom for FFmpeg stalls
        // and the provider's post-reconnect delivery bursts before the writer laps the reader.
        _buffer = new WrappedBufferStream(64 * 1024 * 1024);
        _tokenSource = new CancellationTokenSource();
        _token = _tokenSource.Token;

        OriginalStreamId = MediaSource.Id;
        UniqueId = Guid.NewGuid().ToString();
        string uniqueId = UniqueId;
        _connectionSlot = new UpstreamConnectionSlot(acquireConnection is null ? null : ct => acquireConnection(uniqueId, ct));

        _url = MediaSource.Path;
        string path = $"/LiveTv/LiveStreamFiles/{UniqueId}/stream.ts";
        MediaSource.Path = appHost.GetSmartApiUrl(IPAddress.Any) + path;
        MediaSource.EncoderPath = appHost.GetApiUrlForLocalAccess() + path;
        MediaSource.Protocol = MediaProtocol.Http;
    }

    /// <inheritdoc />
    public int ConsumerCount { get; set; }

    /// <inheritdoc />
    public string OriginalStreamId { get; set; }

    /// <inheritdoc />
    public string TunerHostId => TunerHost;

    /// <inheritdoc />
    public bool EnableStreamSharing => true;

    /// <inheritdoc />
    public MediaSourceInfo MediaSource { get; set; }

    /// <inheritdoc />
    public string UniqueId { get; init; }

    /// <summary>
    /// Reduces a stream url to scheme, host and port, so it can be logged without credentials.
    /// </summary>
    /// <param name="url">The url to redact.</param>
    /// <returns>The redacted url, or null when the url has no absolute form.</returns>
    internal static string? RedactUrl(string? url)
    {
        if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
        {
            return null;
        }

        // Provider stream urls carry the credentials in their path, query or userinfo; keep the host only.
        UriBuilder builder = new UriBuilder(uri)
        {
            UserName = string.Empty,
            Password = string.Empty,
        };
        return builder.Uri.GetLeftPart(UriPartial.Authority);
    }

    /// <inheritdoc />
    public async Task Open(CancellationToken openCancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (Interlocked.CompareExchange(ref _openState, 1, 0) != 0)
        {
            _logger.LogWarning("Restream for channel {ChannelId} is already open.", MediaSource.Id);
            return;
        }

        _openFailed = false;
        try
        {
            using CancellationTokenSource linkedTokenSource = CancellationTokenSource.CreateLinkedTokenSource(openCancellationToken, _token);
            CancellationToken initialToken = linkedTokenSource.Token;

            // Reserve a concurrent-stream slot first: when the limit is reached this throws and no connection is opened.
            await _connectionSlot.EnsureAsync(initialToken).ConfigureAwait(true);

            // A Dispose during slot acquisition cancels the restream token; do not open an upstream connection then.
            ObjectDisposedException.ThrowIf(_disposed, this);
            initialToken.ThrowIfCancellationRequested();

            // pace=true → throttled feed (paced to 1x); pace=false → plain live. Logged so an unpaced
            // channel is distinguishable from a broken trim in the logs.
            _logger.LogInformation("Starting restream for channel {ChannelId} (pace={Pace}).", MediaSource.Id, _pace);

            // Await the first connection so the buffer starts filling before Open returns; later
            // upstream EOFs are handled in the background by ConnectAndPump's continuation.
            await ConnectAndPumpAsync(initialToken).ConfigureAwait(true);

            ObjectDisposedException.ThrowIf(_disposed, this);
            initialToken.ThrowIfCancellationRequested();

            // Prime the buffer before letting the consumer start: the provider keeps streaming during
            // the wait, so playback begins with a standing cushion of that many seconds and an upstream
            // drop shorter than the cushion never reaches the player. The zap takes correspondingly
            // longer — the client shows a loader for it.
            if (_startupPriming > TimeSpan.Zero)
            {
                _logger.LogInformation(
                    "Priming restream buffer for channel {ChannelId} for {Seconds:F0}s before playback.",
                    MediaSource.Id,
                    _startupPriming.TotalSeconds);

                // Let cancellation propagate so the caller disposes the restream and releases its slot.
                await Task.Delay(_startupPriming, initialToken).ConfigureAwait(true);

                ObjectDisposedException.ThrowIf(_disposed, this);
                initialToken.ThrowIfCancellationRequested();
            }
        }
        catch
        {
            // Every failure before hand-out releases the slot and resets the open state consistently.
            _openFailed = true;
            CloseUpstream();
            _connectionSlot.Release();
            Volatile.Write(ref _openState, 0);
            throw;
        }
    }

    /// <summary>
    /// Marks the restream as handed out to a consumer. Must be called after the consumer count was incremented.
    /// </summary>
    public void MarkHandedOut() => _handedOut = true;

    private async Task<HttpResponseMessage> GetUpstreamResponseAsync(
        Uri url,
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource headerTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        headerTimeout.CancelAfter(ResponseHeaderTimeout);
        for (int attempt = 0; ; attempt++)
        {
            HttpClient client = _httpClientProvider.GetClient();
            try
            {
                return await client
                    .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, headerTimeout.Token)
                    .ConfigureAwait(true);
            }
            catch (ObjectDisposedException) when (attempt == 0 && !cancellationToken.IsCancellationRequested)
            {
                // The client was retired between GetClient and the request; retry once with a fresh client.
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("Timed out waiting for the upstream response headers.");
            }
        }
    }

    /// <summary>
    /// Connects to the (possibly re-aligned) upstream URL and starts copying it into the shared buffer.
    /// When the upstream ends, the continuation reconnects automatically for live streams so the
    /// consumer never sees an EOF; non-infinite streams (VOD/series) end normally.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    private async Task ConnectAndPumpAsync(CancellationToken cancellationToken)
    {
        string channelId = MediaSource.Id;
        _deliveredThisConnection = 0;
        _trimmedBytes = 0;
        _trimFirstClock = -1;
        _trimSawClock = false;
        string url = _urlProvider?.Invoke(_skipBaseline + TimeSpan.FromMinutes(_barrenReconnects)) ?? _url;

        // Response stream is disposed manually when the connection ends (see CloseUpstream).
        HttpResponseMessage response = await GetUpstreamResponseAsync(new Uri(url), cancellationToken).ConfigureAwait(true);
        Stream input;
        try
        {
            _logger.LogDebug("Stream for channel {ChannelId} using url {Url}", channelId, RedactUrl(url));

            // Handle a manual redirect in the case of a HTTPS to HTTP downgrade.
            if (_redirects.Contains(response.StatusCode))
            {
                Uri? location = response.Headers.Location;
                _logger.LogDebug(
                    "Stream for channel {ChannelId} redirected to url {Url}",
                    channelId,
                    location is null ? null : RedactUrl(location.ToString()));
                if (location is not null)
                {
                    response.Dispose();
                    response = await GetUpstreamResponseAsync(location, cancellationToken).ConfigureAwait(true);
                }
            }

            input = await response.Content.ReadAsStreamAsync(CancellationToken.None).ConfigureAwait(false);
            if (_disposed || _token.IsCancellationRequested)
            {
                await input.DisposeAsync().ConfigureAwait(false);
                response.Dispose();
                throw new OperationCanceledException(_token);
            }

            Interlocked.Exchange(ref _response, response)?.Dispose();
            Stream? previousInput = Interlocked.Exchange(ref _inputStream, input);
            if (previousInput is not null)
            {
                await previousInput.DisposeAsync().ConfigureAwait(false);
            }
        }
        catch
        {
            response.Dispose();
            throw;
        }

        // Both paced and plain live go through the same packet-scanning loop: providers can re-serve
        // backlog on plain live reconnects too, so the overlap trim must run on both paths. Pacing
        // itself stays for paced feeds only.
#pragma warning disable CA2025 // Cancellation is requested before the upstream stream is disposed to end a stuck copy.
        Task pump = CopyLoopAsync(input, _buffer, _token);
#pragma warning restore CA2025
        _copyTask = pump.ContinueWith(
                OnUpstreamEnded,
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default);
    }

    /// <summary>
    /// Copies the MPEG-TS upstream into the buffer, scanning packets for the trim/clock machinery on
    /// every path, and — for paced feeds only (<c>_pace</c>) — throttling to ~1x real time using the
    /// stream's PCR clock. Paced feeds are delivered as a fast download; without pacing the consumer
    /// (FFmpeg) races to the end and the stream stops after seconds, and the ring buffer overruns
    /// ("Reader cannot keep up"). Plain live feeds are already paced by the provider, but still need
    /// the packet scan: their reconnects re-serve backlog that must be trimmed. A stream that turns
    /// out not to be MPEG-TS falls back to raw passthrough.
    /// </summary>
    /// <param name="input">The upstream content stream.</param>
    /// <param name="output">The shared restream buffer.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    private async Task CopyLoopAsync(Stream input, Stream output, CancellationToken cancellationToken)
    {
        // Anti-race ceiling: never deliver faster than ~1.25x the declared bitrate. This alone keeps the
        // stream from racing even when the PCR clock is unusable (some feeds have no/garbled PCR),
        // so the window can't be drained in minutes.
        long bitrateBits = MediaSource.Bitrate > 0 ? MediaSource.Bitrate.Value : 8_000_000;
        double targetBytesPerSecond = (bitrateBits / 8.0) * 1.25;
        double leadSeconds = PacingLead.TotalSeconds;

        byte[] buf = new byte[TsPacketSize * 512]; // ~94 KiB, whole TS packets
        int leftover = 0;
        bool aligned = false;
        bool rawPassthrough = false;
        long unalignedScanned = 0;

        // Fine 1x pacing from the PCR clock when present: accumulate only "clean" PCR deltas (paced
        // streams splice timelines, so a backward/huge jump is ignored rather than re-based in a loop).
        long lastPcr = -1;
        double mediaElapsedSeconds = 0;
        const long MaxPcrDelta = 10 * 90000; // 10s in 90 kHz units; bigger = treat as a discontinuity
        long bytesDelivered = 0;
        Stopwatch clock = Stopwatch.StartNew();

        while (!cancellationToken.IsCancellationRequested)
        {
            int read = await input.ReadAsync(buf.AsMemory(leftover, buf.Length - leftover), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break; // upstream EOF
            }

            int available = leftover + read;

            // Parachute for a stream that is not MPEG-TS at all: without it the aligner below would
            // stash-and-rescan forever and never write a byte. Restream inputs are TS in practice,
            // so this only exists to degrade into a dumb copy instead of a silent stall.
            if (rawPassthrough)
            {
                await output.WriteAsync(buf.AsMemory(0, available), cancellationToken).ConfigureAwait(false);
                bytesDelivered += available;
                _deliveredThisConnection += available;
                leftover = 0;
                continue;
            }

            int start = 0;

            // Align to the first TS sync byte once (real streams start aligned, so this is usually a no-op).
            if (!aligned)
            {
                int sync = FindSync(buf, available);
                if (sync < 0)
                {
                    unalignedScanned += available;
                    if (unalignedScanned > RawPassthroughThresholdBytes)
                    {
                        _logger.LogWarning(
                            "Restream for channel {ChannelId} found no TS sync in {Bytes} bytes; falling back to raw passthrough (no trim/pacing).",
                            MediaSource.Id,
                            unalignedScanned);
                        rawPassthrough = true;
                        _trimOverlap = false;
                        await output.WriteAsync(buf.AsMemory(0, available), cancellationToken).ConfigureAwait(false);
                        bytesDelivered += available;
                        _deliveredThisConnection += available;
                        leftover = 0;
                        continue;
                    }

                    leftover = Math.Min(available, TsPacketSize * 2);
                    Array.Copy(buf, available - leftover, buf, 0, leftover);
                    continue;
                }

                start = sync;
                aligned = true;
            }

            int packets = (available - start) / TsPacketSize;
            int end = start + (packets * TsPacketSize);

            // Post-reconnect overlap trim: drop packets until the clock passes the last delivered one,
            // so the re-served span never reaches the demuxer as a timestamp rewind. All comparisons
            // are modular in 33-bit clock space so a wrap mid-overlap doesn't defeat the gate. Escape
            // hatches: a backward step too large to be overlap is a genuine source discontinuity
            // (pass through); a trimmed span longer than any plausible overlap means the model is
            // wrong (pass through); a feed with no clock at all cannot be gated (pass through).
            int writeFrom = start;
            if (_trimOverlap)
            {
                writeFrom = end;
                for (int i = start; i < end; i += TsPacketSize)
                {
                    long mediaClock = TryReadVideoClock(buf, i);
                    bool release = false;
                    if (mediaClock >= 0)
                    {
                        _trimSawClock = true;
                        if (_trimFirstClock < 0)
                        {
                            _trimFirstClock = mediaClock;
                        }

                        long aheadOfDelivered = PcrDistance(_lastDeliveredClock, mediaClock);
                        release = aheadOfDelivered > 0 || -aheadOfDelivered > DiscontinuityGuardPcrTicks
                            || PcrDistance(_trimFirstClock, mediaClock) > TrimWindowPcrTicks;
                    }
                    else if (!_trimSawClock && _trimmedBytes + (i - start) >= TrimNoPcrProbeBytes)
                    {
                        release = true;
                    }

                    if (release)
                    {
                        writeFrom = i;
                        _trimOverlap = false;
                        _logger.LogInformation(
                            "Restream for channel {ChannelId} trimmed {Bytes} bytes of reconnect overlap.",
                            MediaSource.Id,
                            _trimmedBytes + (i - start));
                        break;
                    }
                }

                _trimmedBytes += (_trimOverlap ? end : writeFrom) - start;
            }

            // Over the delivered span: accumulate clean PCR deltas for pacing (no sleeping here;
            // pacing is applied per chunk below), and remember the last delivered video PES clock
            // for reconnect-overlap trimming (these feeds often carry no usable PCR).
            for (int i = writeFrom; i < end; i += TsPacketSize)
            {
                long deliveredClock = TryReadVideoClock(buf, i);
                if (deliveredClock >= 0)
                {
                    _lastDeliveredClock = deliveredClock;
                }

                long pcr = TryReadPcr(buf, i);
                if (pcr < 0)
                {
                    continue;
                }

                if (lastPcr >= 0)
                {
                    long delta = pcr - lastPcr;
                    if (delta > 0 && delta <= MaxPcrDelta)
                    {
                        mediaElapsedSeconds += delta / 90000.0;
                    }
                }

                lastPcr = pcr;
            }

            if (end > writeFrom)
            {
                await output.WriteAsync(buf.AsMemory(writeFrom, end - writeFrom), cancellationToken).ConfigureAwait(false);
                bytesDelivered += end - writeFrom;
                _deliveredThisConnection += end - writeFrom;
            }

            leftover = available - end;
            if (leftover > 0)
            {
                Array.Copy(buf, end, buf, 0, leftover);
            }

            // Pace (paced feeds only): sleep if we are ahead by the media clock (PCR, exact 1x)
            // OR by the byte ceiling (anti-race fallback). Whichever says we are further ahead wins.
            // Plain live feeds are paced by the provider; throttling them would starve the consumer.
            if (_pace)
            {
                double elapsed = clock.Elapsed.TotalSeconds;
                double pcrAhead = mediaElapsedSeconds > 0
                    ? mediaElapsedSeconds - elapsed - leadSeconds
                    : double.NegativeInfinity;
                double byteAhead = (bytesDelivered / targetBytesPerSecond) - elapsed - leadSeconds;
                double ahead = Math.Max(pcrAhead, byteAhead);
                if (ahead > 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(ahead), cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>
    /// Signed shortest distance from one clock to another in modular 33-bit clock space: positive
    /// when <paramref name="to"/> is ahead of <paramref name="from"/>, correct across the wrap.
    /// </summary>
    /// <param name="from">The reference clock (90 kHz units).</param>
    /// <param name="to">The clock to compare (90 kHz units).</param>
    /// <returns>The signed distance in 90 kHz units.</returns>
    internal static long PcrDistance(long from, long to)
    {
        long diff = (to - from) & (PcrModulus - 1);
        if (diff > PcrModulus >> 1)
        {
            diff -= PcrModulus;
        }

        return diff;
    }

    /// <summary>Finds the offset of the first TS packet boundary (three sync bytes 188 apart).</summary>
    /// <param name="b">The buffer.</param>
    /// <param name="length">The number of valid bytes in the buffer.</param>
    /// <returns>The sync offset, or -1 when none is found yet.</returns>
    internal static int FindSync(byte[] b, int length)
    {
        for (int i = 0; i + (TsPacketSize * 2) < length; i++)
        {
            if (b[i] == 0x47 && b[i + TsPacketSize] == 0x47 && b[i + (TsPacketSize * 2)] == 0x47)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// Reads the 90 kHz media clock from a video PES header starting in the TS packet at the given
    /// offset: the DTS when present (monotone per stream — ideal gate clock), the PTS otherwise.
    /// Returns -1 when the packet doesn't start a video PES with a timestamp. Used for the
    /// reconnect-overlap trim because these provider feeds carry no usable PCR.
    /// </summary>
    /// <param name="b">The buffer.</param>
    /// <param name="o">The packet offset.</param>
    /// <returns>The DTS/PTS in 90 kHz units, or -1.</returns>
    internal static long TryReadVideoClock(byte[] b, int o)
    {
        if (b[o] != 0x47)
        {
            return -1; // not aligned on a sync byte
        }

        if ((b[o + 1] & 0x80) != 0)
        {
            return -1; // transport_error_indicator set
        }

        if ((b[o + 1] & 0x40) == 0)
        {
            return -1; // not a payload_unit_start packet — no PES header here
        }

        int adaptationFieldControl = (b[o + 3] >> 4) & 0x3;
        if (adaptationFieldControl == 0 || adaptationFieldControl == 2)
        {
            return -1; // no payload
        }

        int payload = o + 4;
        if (adaptationFieldControl == 3)
        {
            int adaptationFieldLength = b[o + 4];
            payload += 1 + adaptationFieldLength;
        }

        // Full PES header with both timestamps needs up to 19 bytes.
        if (payload + 19 > o + TsPacketSize)
        {
            return -1;
        }

        if (b[payload] != 0x00 || b[payload + 1] != 0x00 || b[payload + 2] != 0x01)
        {
            return -1; // no PES start code
        }

        int streamId = b[payload + 3];
        if (streamId < 0xE0 || streamId > 0xEF)
        {
            return -1; // not a video elementary stream
        }

        int ptsDtsFlags = (b[payload + 7] >> 6) & 0x3;
        if ((ptsDtsFlags & 0x2) == 0)
        {
            return -1; // no PTS
        }

        // PTS sits at +9; when the DTS is present it follows at +14 — prefer it (monotone).
        int p = ptsDtsFlags == 0x3 ? payload + 14 : payload + 9;
        return (((long)b[p] >> 1) & 0x7) << 30
            | (long)b[p + 1] << 22
            | (((long)b[p + 2] >> 1) & 0x7F) << 15
            | (long)b[p + 3] << 7
            | (((long)b[p + 4] >> 1) & 0x7F);
    }

    /// <summary>Reads the 90 kHz PCR base from a TS packet at the given offset, or -1 when absent.</summary>
    /// <param name="b">The buffer.</param>
    /// <param name="o">The packet offset.</param>
    /// <returns>The PCR base in 90 kHz units, or -1.</returns>
    internal static long TryReadPcr(byte[] b, int o)
    {
        if (b[o] != 0x47)
        {
            return -1; // not aligned on a sync byte
        }

        if ((b[o + 1] & 0x80) != 0)
        {
            return -1; // transport_error_indicator set — don't trust anything in this packet
        }

        int adaptationFieldControl = (b[o + 3] >> 4) & 0x3;
        if (adaptationFieldControl != 2 && adaptationFieldControl != 3)
        {
            return -1; // no adaptation field
        }

        int adaptationFieldLength = b[o + 4];
        if (adaptationFieldLength < 7)
        {
            return -1; // a PCR needs the flags byte + 6 PCR bytes
        }

        int flags = b[o + 5];
        if ((flags & 0x10) == 0)
        {
            return -1; // PCR flag not set
        }

        return ((long)b[o + 6] << 25)
            | ((long)b[o + 7] << 17)
            | ((long)b[o + 8] << 9)
            | ((long)b[o + 9] << 1)
            | ((long)(b[o + 10] >> 7) & 0x1);
    }

    /// <summary>
    /// Runs when the upstream copy finishes. Reconnects (after a short backoff) for live streams that
    /// were not deliberately closed, otherwise lets the stream end.
    /// </summary>
    /// <param name="task">The completed copy task.</param>
    private void OnUpstreamEnded(Task task)
    {
        _logger.LogInformation("Restream upstream for channel {ChannelId} finished with state {Status}", MediaSource.Id, task.Status);
        CloseUpstream();

        // Before Open has returned nobody can consume yet, so ConsumerCount is still zero during startup
        // priming; only treat zero consumers as abandonment once the stream has been handed out.
        // The last guard stops an abandoned stream from looping forever.
        if (_disposed || _token.IsCancellationRequested || _openFailed || !MediaSource.IsInfiniteStream || (_handedOut && ConsumerCount <= 0))
        {
            // The stream ends here (closed, finite or abandoned), so its upstream slot is no longer held.
            CompleteAndReleaseSlot();
            return;
        }

        // Barren-reconnect escalation: a connection that cleanly EOF'd having trimmed plenty but
        // delivered essentially nothing re-served only already-delivered content — the restart is
        // stuck at/behind a provider chunk boundary. Each barren round widens the forward skip when a
        // URL factory is available, so we lose up to a minute of content instead of freezing the
        // playlist forever. Without a URL factory there is no forward skip to apply: stop reconnecting
        // after a few consecutive barren rounds instead of looping forever on the same content.
        // Transport failures (fault, empty body) are NOT barren: they retry at the same start and the
        // overlap trim absorbs whatever the next healthy connection re-serves.
        bool cleanEof = task.Status == TaskStatus.RanToCompletion;
        bool reservedOldContent = _trimmedBytes >= BarrenThresholdBytes;
        if (cleanEof && reservedOldContent && _deliveredThisConnection < BarrenThresholdBytes)
        {
            _barrenReconnects = Math.Min(_barrenReconnects + 1, MaxBarrenSkipMinutes);
            if (_urlProvider is null && _barrenReconnects >= MaxBarrenReconnectsWithoutSkip)
            {
                _logger.LogWarning(
                    "Restream for channel {ChannelId} reconnect was barren {Count} times in a row and no URL factory can skip ahead; ending the stream.",
                    MediaSource.Id,
                    _barrenReconnects);
                CompleteAndReleaseSlot();
                return;
            }

            if (_urlProvider is not null)
            {
                _logger.LogWarning(
                    "Restream for channel {ChannelId} reconnect was barren ({Bytes} bytes delivered); next start skips +{Minutes} min.",
                    MediaSource.Id,
                    _deliveredThisConnection,
                    _barrenReconnects);
            }
            else
            {
                _logger.LogWarning(
                    "Restream for channel {ChannelId} reconnect was barren ({Bytes} bytes delivered); retrying the same URL ({Count} of {Limit}).",
                    MediaSource.Id,
                    _deliveredThisConnection,
                    _barrenReconnects,
                    MaxBarrenReconnectsWithoutSkip);
            }
        }
        else if (_deliveredThisConnection >= BarrenThresholdBytes && _barrenReconnects > 0)
        {
            // The escalated start finally delivered: the content timeline now runs the skipped
            // span ahead of the aligned start, permanently. Fold the skip into the baseline so
            // later reconnects don't re-request — and have to re-trim — the skipped minutes on
            // every reconnect for the rest of the session.
            if (_urlProvider is not null)
            {
                TimeSpan folded = _skipBaseline + TimeSpan.FromMinutes(_barrenReconnects);
                _skipBaseline = folded < MaxSkipBaseline ? folded : MaxSkipBaseline;
                _logger.LogInformation(
                    "Restream for channel {ChannelId} folded barren skip into baseline; reconnect starts now offset by {Baseline}.",
                    MediaSource.Id,
                    _skipBaseline);
            }

            _barrenReconnects = 0;
        }

        _ = ReconnectAsync();
    }

    /// <summary>
    /// Reconnects the upstream after a short delay, retrying until the consumer disconnects. Keeps the
    /// shared buffer alive so the client keeps reading across the gap instead of hitting an EOF.
    /// </summary>
    private async Task ReconnectAsync()
    {
        if (_disposed || _token.IsCancellationRequested || _openFailed || !MediaSource.IsInfiniteStream || (_handedOut && ConsumerCount <= 0))
        {
            CompleteAndReleaseSlot();
            return;
        }

        try
        {
            // Adaptive backoff: after a healthy connection the EOF is just the provider's chunk
            // rhythm, and every idle millisecond here is dead-air draining the consumer's delay
            // buffer — reconnect almost immediately. Only a (near-)futile connection waits, so an
            // upstream that EOFs instantly can't spin a tight loop. Field data: reconnects every
            // ~40 s with a fixed 2 s backoff + backlog re-download produced multi-second playback
            // stalls at every single drop.
            TimeSpan backoff = _deliveredThisConnection >= HealthyConnectionBytes
                ? TimeSpan.FromMilliseconds(250)
                : TimeSpan.FromSeconds(2);
            await Task.Delay(backoff, _token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            CompleteAndReleaseSlot();
            return;
        }

        if (_disposed || _token.IsCancellationRequested || _openFailed || (_handedOut && ConsumerCount <= 0))
        {
            CompleteAndReleaseSlot();
            return;
        }

        try
        {
            _logger.LogInformation("Reconnecting restream upstream for channel {ChannelId}.", MediaSource.Id);

            // Arm the overlap trim for the reconnected input (only once something was delivered;
            // there is nothing to overlap with on a virgin buffer). NOT gated on _pace: plain live
            // reconnects re-serve provider backlog too. The per-connection trim state resets in
            // ConnectAndPumpAsync. Logged so a trim that never arms is visible.
            _trimOverlap = _lastDeliveredClock >= 0;
            if (!_trimOverlap)
            {
                _logger.LogWarning(
                    "Restream for channel {ChannelId} reconnecting WITHOUT overlap trim: no video clock seen yet.",
                    MediaSource.Id);
            }
            else
            {
                _logger.LogInformation(
                    "Restream for channel {ChannelId} arming overlap trim at clock {Clock}.",
                    MediaSource.Id,
                    _lastDeliveredClock);
            }

            await ConnectAndPumpAsync(_token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Consumer disconnected or the restream was disposed during reconnect.
            CloseUpstream();
            CompleteAndReleaseSlot();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Restream reconnect failed for channel {ChannelId}; retrying.", MediaSource.Id);
            _ = ReconnectAsync();
        }
    }

    /// <summary>
    /// Closes and disposes the current upstream stream and its HTTP response, if any.
    /// </summary>
    private void CloseUpstream()
    {
        try
        {
            Interlocked.Exchange(ref _inputStream, null)?.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error closing upstream for channel {ChannelId}", MediaSource.Id);
        }

        try
        {
            Interlocked.Exchange(ref _response, null)?.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Error disposing upstream response for channel {ChannelId}", MediaSource.Id);
        }
    }

    /// <inheritdoc />
    public async Task Close()
    {
        try
        {
            if (!_disposed)
            {
                try
                {
                    await _tokenSource.CancelAsync().ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    // Dispose already cancelled the token.
                }
            }

            Task? copyTask = _copyTask;
            if (copyTask is not null)
            {
                await copyTask.ConfigureAwait(false);
            }
        }
        finally
        {
            CloseUpstream();
            CompleteAndReleaseSlot();
        }
    }

    /// <inheritdoc />
    public Stream GetStream()
    {
        if (Volatile.Read(ref _inputStream) == null)
        {
            _logger.LogWarning("Restream for channel {ChannelId} was not opened.", MediaSource.Id);
            _ = OpenInBackgroundAsync();
        }

        _logger.LogInformation("Opening restream {Count} for channel {ChannelId}.", ConsumerCount, MediaSource.Id);
        return new WrappedBufferReadStream(_buffer);
    }

    /// <summary>
    /// Runs the fallback <see cref="Open"/> call and logs any failure instead of leaving it unobserved.
    /// </summary>
    private async Task OpenInBackgroundAsync()
    {
        try
        {
            await Open(CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The fire-and-forget fallback must observe and log every failure instead of leaving it unobserved.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _logger.LogError(ex, "Restream open failed for channel {ChannelId}.", MediaSource.Id);
        }
    }

    /// <summary>
    /// Marks the shared buffer completed and releases the upstream connection slot.
    /// </summary>
    private void CompleteAndReleaseSlot()
    {
        _buffer.MarkCompleted();
        _connectionSlot.Release();
    }

    /// <summary>
    /// Disposes the fields.
    /// </summary>
    /// <param name="disposing">Whether or not to dispose.</param>
    protected virtual void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                _tokenSource.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed by a concurrent caller.
            }

            CloseUpstream();
            _buffer.MarkCompleted();
            _connectionSlot.Release();
            _buffer.Dispose();
            _tokenSource.Dispose();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        // Implement IDisposable.
        // Do not make this method virtual.
        // A derived class should not be able to override this method.
        Dispose(true);
        // This object will be cleaned up by the Dispose method.
        // Therefore, you should call GC.SuppressFinalize to
        // take this object off the finalization queue
        // and prevent finalization code for this object
        // from executing a second time.
        GC.SuppressFinalize(this);
    }
}
