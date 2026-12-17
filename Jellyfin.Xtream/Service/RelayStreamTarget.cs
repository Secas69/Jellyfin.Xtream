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

namespace Jellyfin.Xtream.Service;

/// <summary>
/// The provider stream described by a signed relay token.
/// </summary>
/// <param name="Type">The stream type.</param>
/// <param name="Id">The Xtream stream identifier.</param>
/// <param name="Extension">The optional container extension.</param>
/// <param name="Start">The optional catch-up start time.</param>
/// <param name="DurationMinutes">The catch-up duration in minutes.</param>
public sealed record RelayStreamTarget(StreamType Type, int Id, string? Extension, DateTime? Start, int DurationMinutes);
