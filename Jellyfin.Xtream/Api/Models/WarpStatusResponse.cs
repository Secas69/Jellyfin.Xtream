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

namespace Jellyfin.Xtream.Api.Models;

/// <summary>
/// A response model for the Cloudflare WARP routing status.
/// </summary>
public class WarpStatusResponse
{
    /// <summary>
    /// Gets or sets a value indicating whether WARP routing is enabled in the configuration.
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Gets or sets the WARP lifecycle state.
    /// </summary>
    public string State { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the active usque proxy mode.
    /// </summary>
    public string Mode { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the human-readable status or error message.
    /// </summary>
    public string Message { get; set; } = string.Empty;
}
