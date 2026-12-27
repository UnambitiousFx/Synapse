using System.Buffers.Binary;
using System.Security.Cryptography;

namespace UnambitiousFx.Synapse.Outbox.DynamoDb;

/// <summary>
///     The identity of an entry: a version 7 UUID whose last byte is its shard. The key of an entry can therefore be
///     computed from its id alone, whatever the number of shards is now, and the entries of a shard sort by age.
/// </summary>
internal static class OutboxId
{
    public static Guid Create(DateTimeOffset createdAt, int shard)
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        BinaryPrimitives.WriteInt64BigEndian(bytes, createdAt.ToUnixTimeMilliseconds() << 16);

        // The fraction of the millisecond, which RFC 9562 (6.2, method 3) allows in place of random bits, keeps the
        // events stored by one request in order.
        var fraction = (int)(createdAt.UtcTicks % TimeSpan.TicksPerMillisecond * 4096 / TimeSpan.TicksPerMillisecond);
        BinaryPrimitives.WriteUInt16BigEndian(bytes[6..], (ushort)(0x7000 | fraction));
        bytes[8] = (byte)(0x80 | (bytes[8] & 0x3F));
        bytes[15] = (byte)shard;
        return new Guid(bytes, bigEndian: true);
    }

    public static int GetShard(Guid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes, bigEndian: true, out _);
        return bytes[15];
    }

    public static DateTimeOffset GetCreatedAt(Guid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes, bigEndian: true, out _);
        return DateTimeOffset.FromUnixTimeMilliseconds(BinaryPrimitives.ReadInt64BigEndian(bytes) >> 16);
    }
}
