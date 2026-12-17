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

namespace Jellyfin.Xtream.Service;

/// <summary>
/// A snapshot of the Cloudflare WARP runtime state.
/// </summary>
/// <param name="State">The lifecycle state: disabled, preparing, registering, starting, ready or error.</param>
/// <param name="Mode">The active usque proxy mode when ready, otherwise null.</param>
/// <param name="Message">A human-readable detail or error message.</param>
public sealed record WarpStatus(string State, string? Mode, string? Message)
{
    /// <summary>
    /// Gets the status used while WARP routing is disabled.
    /// </summary>
    public static WarpStatus Disabled { get; } = new("disabled", null, "Cloudflare WARP routing is disabled.");
}
