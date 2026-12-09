namespace RemoteControlHost;

/// <summary>Short, fixed-size history for NACK recovery; never retransmits stale video indefinitely.</summary>
public sealed class RtpRecoveryBuffer
{
    public sealed record Packet(ushort Sequence, uint Timestamp, int Marker, int PayloadType, byte[] Payload, long SentAt);
    private readonly Packet?[] packets = new Packet[2048];
    private readonly byte[] attempts = new byte[2048];
    private readonly object gate = new();
    private long budgetStart;
    private int budgetUsed;
    public void Store(Packet packet)
    {
        lock (gate) { var slot = packet.Sequence % packets.Length; packets[slot] = packet; attempts[slot] = 0; }
    }
    public Packet? Recover(ushort sequence, long now)
    {
        lock (gate)
        {
            if (now - budgetStart >= 1000) { budgetStart = now; budgetUsed = 0; }
            var slot = sequence % packets.Length;
            var packet = packets[slot];
            if (packet?.Sequence != sequence || now - packet.SentAt is < 0 or > 500 || attempts[slot] >= 2 || budgetUsed >= 200) return null;
            attempts[slot]++; budgetUsed++; return packet;
        }
    }
}
