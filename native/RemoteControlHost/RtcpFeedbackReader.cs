using System.Buffers.Binary;

namespace RemoteControlHost;

/// <summary>RFC 4585 compound/reduced-size RTCP: all NACK FCIs and PLI for the selected video SSRC.</summary>
public static class RtcpFeedbackReader
{
    // Call only on authenticated, decrypted SRTCP. Never on unverified network bytes.
    public static void Read(ReadOnlySpan<byte> compound, uint videoSsrc, Action<ushort> nack, Action pli)
    {
        if (compound.Length > 65536) return;
        while (compound.Length >= 4)
        {
            if (compound[0] >> 6 != 2) return;
            var size = (BinaryPrimitives.ReadUInt16BigEndian(compound.Slice(2, 2)) + 1) * 4;
            if (size > compound.Length) return;
            var packet = compound[..size];
            if ((packet[0] & 0x20) != 0)
            {
                var padding = packet[^1];
                if (size != compound.Length || padding == 0 || padding > size - 4) return;
                packet = packet[..^padding];
            }
            if (packet.Length >= 12 && BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(8, 4)) == videoSsrc)
            {
                var format = packet[0] & 31;
                if (packet[1] == 205 && format == 1 && packet.Length >= 16 && packet.Length % 4 == 0)
                {
                    for (var offset = 12; offset < packet.Length; offset += 4)
                    {
                        var sequence = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset, 2));
                        var mask = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset + 2, 2));
                        nack(sequence);
                        for (var bit = 0; bit < 16; bit++)
                            if ((mask & (1 << bit)) != 0) nack(unchecked((ushort)(sequence + bit + 1)));
                    }
                }
                else if (packet[1] == 206 && format == 1 && packet.Length == 12) pli();
            }
            compound = compound[size..];
        }
    }
}
