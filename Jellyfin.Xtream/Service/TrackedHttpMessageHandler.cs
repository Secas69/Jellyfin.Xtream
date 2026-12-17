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
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Xtream.Service;

/// <summary>
/// A delegating handler that tracks active responses so a retired HTTP client is disposed only after all
/// in-flight responses have been disposed. This keeps active streams and recordings alive across configuration
/// changes and proxy restarts.
/// </summary>
internal sealed class TrackedHttpMessageHandler : DelegatingHandler
{
    private readonly object _lock = new();
    private int _active;
    private bool _retired;
    private Action? _onDrained;

    /// <summary>
    /// Initializes a new instance of the <see cref="TrackedHttpMessageHandler"/> class.
    /// </summary>
    /// <param name="innerHandler">The inner handler.</param>
    public TrackedHttpMessageHandler(HttpMessageHandler innerHandler)
        : base(innerHandler)
    {
    }

    /// <summary>
    /// Marks the handler as retired and invokes the callback when no active responses remain. The callback
    /// runs immediately when no response is active.
    /// </summary>
    /// <param name="onDrained">The callback that disposes the owning client.</param>
    public void Retire(Action onDrained)
    {
        bool drainNow;
        lock (_lock)
        {
            if (_retired)
            {
                return;
            }

            _retired = true;
            if (_active == 0)
            {
                drainNow = true;
            }
            else
            {
                _onDrained = onDrained;
                drainNow = false;
            }
        }

        if (drainNow)
        {
            onDrained();
        }
    }

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_retired, this);
            _active++;
        }

        bool leaseTransferred = false;
        try
        {
            HttpResponseMessage response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
            response.Content = new LeaseHttpContent(response.Content, ReleaseLease);
            leaseTransferred = true;
            return response;
        }
        finally
        {
            if (!leaseTransferred)
            {
                ReleaseLease();
            }
        }
    }

    private void ReleaseLease()
    {
        Action? onDrained = null;
        lock (_lock)
        {
            _active--;
            if (_retired && _active == 0)
            {
                onDrained = _onDrained;
                _onDrained = null;
            }
        }

        onDrained?.Invoke();
    }

    private sealed class LeaseHttpContent : HttpContent
    {
        private readonly HttpContent _inner;
        private readonly Action _release;
        private int _released;

        public LeaseHttpContent(HttpContent inner, Action release)
        {
            _inner = inner;
            _release = release;
            foreach (KeyValuePair<string, IEnumerable<string>> header in inner.Headers)
            {
                Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            return _inner.CopyToAsync(stream);
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            return _inner.CopyToAsync(stream, cancellationToken);
        }

        protected override bool TryComputeLength(out long length)
        {
            long? contentLength = _inner.Headers.ContentLength;
            length = contentLength ?? 0;
            return contentLength.HasValue;
        }

        protected override Task<Stream> CreateContentReadStreamAsync()
        {
            return _inner.ReadAsStreamAsync();
        }

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
        {
            return _inner.ReadAsStreamAsync(cancellationToken);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
                if (Interlocked.Exchange(ref _released, 1) == 0)
                {
                    _release();
                }
            }

            base.Dispose(disposing);
        }
    }
}
