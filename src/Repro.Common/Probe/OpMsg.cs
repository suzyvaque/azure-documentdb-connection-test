using System.Buffers.Binary;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;

namespace Repro.Common.Probe;

/// <summary>Minimal OP_MSG (opcode 2013) encoder/decoder: one kind-0 section per message.</summary>
public static class OpMsg
{
    public const int OpCode = 2013;
    private static int _requestId;

    public static byte[] Encode(BsonDocument command, int? requestId = null)
    {
        var body = command.ToBson();
        var len = 16 + 4 + 1 + body.Length;
        var buf = new byte[len];
        var span = buf.AsSpan();
        BinaryPrimitives.WriteInt32LittleEndian(span[0..], len);
        BinaryPrimitives.WriteInt32LittleEndian(span[4..], requestId ?? Interlocked.Increment(ref _requestId));
        BinaryPrimitives.WriteInt32LittleEndian(span[8..], 0);
        BinaryPrimitives.WriteInt32LittleEndian(span[12..], OpCode);
        BinaryPrimitives.WriteUInt32LittleEndian(span[16..], 0);
        span[20] = 0;
        body.CopyTo(span[21..]);
        return buf;
    }

    /// <summary>Decodes a full message (header included) and returns the kind-0 body.</summary>
    public static BsonDocument Decode(ReadOnlySpan<byte> message)
    {
        var len = BinaryPrimitives.ReadInt32LittleEndian(message);
        var opCode = BinaryPrimitives.ReadInt32LittleEndian(message[12..]);
        if (opCode != OpCode) throw new InvalidDataException($"Unexpected opCode {opCode}.");
        var pos = 20;
        while (pos < len)
        {
            var kind = message[pos++];
            var size = BinaryPrimitives.ReadInt32LittleEndian(message[pos..]);
            if (kind == 0) return BsonSerializer.Deserialize<BsonDocument>(message.Slice(pos, size).ToArray());
            pos += size;
        }
        throw new InvalidDataException("OP_MSG without a kind-0 section.");
    }

    public static async Task<BsonDocument> RoundTripAsync(Stream stream, BsonDocument command, CancellationToken ct)
    {
        var req = Encode(command);
        await stream.WriteAsync(req, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);

        var header = new byte[4];
        await ReadExactAsync(stream, header, ct).ConfigureAwait(false);
        var len = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (len < 21 || len > 48 * 1024 * 1024) throw new InvalidDataException($"Bad message length {len}.");
        var msg = new byte[len];
        header.CopyTo(msg, 0);
        await ReadExactAsync(stream, msg.AsMemory(4), ct).ConfigureAwait(false);
        return Decode(msg);
    }

    private static async Task ReadExactAsync(Stream s, Memory<byte> buf, CancellationToken ct)
    {
        var read = 0;
        while (read < buf.Length)
        {
            var n = await s.ReadAsync(buf[read..], ct).ConfigureAwait(false);
            if (n == 0) throw new EndOfStreamException("Server closed the connection.");
            read += n;
        }
    }
}
