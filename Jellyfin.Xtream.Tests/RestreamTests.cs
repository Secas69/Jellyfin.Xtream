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
using Jellyfin.Xtream.Service;
using Xunit;

namespace Jellyfin.Xtream.Tests;

public class RestreamTests
{
    private const int TsPacketSize = 188;
    private const long PcrModulus = 1L << 33;

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(0, 12345, 12345)]
    [InlineData(12345, 0, -12345)]
    [InlineData(PcrModulus - 100, 100, 200)]
    [InlineData(100, PcrModulus - 100, -200)]
    [InlineData(0, PcrModulus - 1, -1)]
    [InlineData(PcrModulus - 1, 0, 1)]
    public void PcrDistance_IsModularIn33BitSpace(long from, long to, long expected)
    {
        Assert.Equal(expected, Restream.PcrDistance(from, to));
    }

    [Fact]
    public void FindSync_FindsFirstPacketBoundary()
    {
        byte[] buffer = new byte[(TsPacketSize * 3) + 20];
        buffer[10] = 0x47;
        buffer[10 + TsPacketSize] = 0x47;
        buffer[10 + (2 * TsPacketSize)] = 0x47;

        Assert.Equal(10, Restream.FindSync(buffer, buffer.Length));
    }

    [Fact]
    public void FindSync_ReturnsMinusOneWithoutThreeSyncBytes()
    {
        byte[] buffer = new byte[TsPacketSize * 3];
        buffer[10] = 0x47;
        buffer[10 + TsPacketSize] = 0x47;

        Assert.Equal(-1, Restream.FindSync(buffer, buffer.Length));
    }

    [Fact]
    public void TryReadVideoClock_ReadsPtsWhenNoDts()
    {
        const long pts = 0x1_2345_6789;
        byte[] packet = CreateVideoPesPacket();
        packet[4 + 7] = 0x80; // PTS only
        WriteTimestamp(packet, 4 + 9, pts, isDts: false);

        Assert.Equal(pts, Restream.TryReadVideoClock(packet, 0));
    }

    [Fact]
    public void TryReadVideoClock_PrefersDtsOverPts()
    {
        const long pts = 111111;
        const long dts = 222222;
        byte[] packet = CreateVideoPesPacket();
        packet[4 + 7] = 0xC0; // PTS and DTS present
        WriteTimestamp(packet, 4 + 9, pts, isDts: false);
        WriteTimestamp(packet, 4 + 14, dts, isDts: true);

        Assert.Equal(dts, Restream.TryReadVideoClock(packet, 0));
    }

    [Fact]
    public void TryReadVideoClock_RejectsNonVideoOrUntimestampedPackets()
    {
        byte[] packet = CreateVideoPesPacket();
        packet[4 + 7] = 0x00; // no PTS/DTS
        Assert.Equal(-1, Restream.TryReadVideoClock(packet, 0));

        packet = CreateVideoPesPacket();
        packet[4 + 3] = 0xC0; // audio stream
        packet[4 + 7] = 0x80;
        WriteTimestamp(packet, 4 + 9, 12345, isDts: false);
        Assert.Equal(-1, Restream.TryReadVideoClock(packet, 0));

        packet = CreateVideoPesPacket();
        packet[0] = 0x00; // not a TS sync byte
        Assert.Equal(-1, Restream.TryReadVideoClock(packet, 0));
    }

    [Fact]
    public void TryReadPcr_ReadsPcrBase()
    {
        const long pcrBase = 0x1_2345_6789;
        byte[] packet = new byte[TsPacketSize];
        packet[0] = 0x47;
        packet[3] = 0x20; // adaptation field only
        packet[4] = 7;
        packet[5] = 0x10; // PCR flag
        packet[6] = (byte)((pcrBase >> 25) & 0xFF);
        packet[7] = (byte)((pcrBase >> 17) & 0xFF);
        packet[8] = (byte)((pcrBase >> 9) & 0xFF);
        packet[9] = (byte)((pcrBase >> 1) & 0xFF);
        packet[10] = (byte)((pcrBase & 0x1) << 7);

        Assert.Equal(pcrBase, Restream.TryReadPcr(packet, 0));
    }

    [Fact]
    public void CompletedBufferReadReturnsZero()
    {
        using WrappedBufferStream buffer = new(4096);
        WrappedBufferReadStream reader = new(buffer);
        buffer.MarkCompleted();

        Assert.Equal(0, reader.Read(new byte[16], 0, 16));
    }

    [Fact]
    public void CompletedBufferDrainsRemainingDataThenReturnsZero()
    {
        using WrappedBufferStream buffer = new(4096);
        byte[] packet = new byte[TsPacketSize];
        buffer.Write(packet, 0, packet.Length);
        WrappedBufferReadStream reader = new(buffer);

        byte[] output = new byte[TsPacketSize * 2];
        Assert.Equal(TsPacketSize, reader.Read(output, 0, output.Length));

        buffer.MarkCompleted();
        Assert.Equal(0, reader.Read(output, 0, output.Length));
    }

    private static byte[] CreateVideoPesPacket()
    {
        byte[] packet = new byte[TsPacketSize];
        packet[0] = 0x47;
        packet[1] = 0x40; // payload_unit_start_indicator
        packet[3] = 0x10; // payload only
        packet[4] = 0x00;
        packet[5] = 0x00;
        packet[6] = 0x01; // PES start code
        packet[4 + 3] = 0xE0; // video stream
        packet[4 + 7] = 0x80; // PTS only
        packet[4 + 8] = 0x05; // PES header data length
        return packet;
    }

    private static void WriteTimestamp(byte[] packet, int offset, long value, bool isDts)
    {
        byte prefix = isDts ? (byte)0x30 : (byte)0x20;
        packet[offset] = (byte)(prefix | (((value >> 30) & 0x07) << 1) | 0x01);
        packet[offset + 1] = (byte)((value >> 22) & 0xFF);
        packet[offset + 2] = (byte)((((value >> 15) & 0x7F) << 1) | 0x01);
        packet[offset + 3] = (byte)((value >> 7) & 0xFF);
        packet[offset + 4] = (byte)(((value & 0x7F) << 1) | 0x01);
    }
}
