using System.Buffers.Binary;
using System.Text;
using FulcrumFS.Backup;

namespace FulcrumFS;

// What the tests of the change sets, the manifests and the other files of the backup share.
internal static class BackupTestSupport
{
    public const string IdText = "7c1e0a52-3f5b-4a86-9d0e-2b6c8f1a4e73";
    public const string PreviousIdText = "5b0d93c4-8e17-4f2a-b6d3-90c1e7a2f458";

    public static readonly ChangeSetReference Reference = new(42, Guid.Parse(IdText));
    public static readonly ChangeSetReference Previous = new(41, Guid.Parse(PreviousIdText));

    public static readonly BackupRunTimes Times = new(
        new DateTime(2026, 11, 11, 1, 59, 51, DateTimeKind.Utc),
        new DateTime(2026, 11, 11, 1, 59, 58, DateTimeKind.Utc),
        new DateTime(2026, 11, 11, 2, 0, 0, DateTimeKind.Utc),
        BackupTimeValidation.ReferenceSource);

    // A file whose shard and whose first eight digits are the ones given.
    public static Guid MakeFile(ushort shard, uint start = 0)
    {
        Span<byte> bytes = stackalloc byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, start);
        BinaryPrimitives.WriteUInt16BigEndian(bytes[4..], shard);
        bytes[6] = 0x70;
        bytes[8] = 0x80;

        return new Guid(bytes, bigEndian: true);
    }

    // The bytes of a change set or a manifest with the trailer that belongs to what is before it, so that a test of a refusal does not meet the
    // checksum first.
    public static byte[] WithTrailer(string content, long count)
    {
        byte[] bytes = Encoding.Latin1.GetBytes(content);
        return [.. bytes, .. Encoding.ASCII.GetBytes($"END {count} {Crc32C.Compute(bytes):x8}\n")];
    }

    // The content of a chain.info with the checksum that belongs to it, in the place of the one that it ends with if it has one, so that a test of a refusal
    // does not meet the checksum first.
    public static byte[] WithChecksum(byte[] content)
    {
        int lastLine = content.AsSpan().TrimEnd((byte)'\n').LastIndexOf((byte)'\n') + 1;
        byte[] body = content.AsSpan(lastLine).StartsWith("crc32c="u8) ? content[..lastLine] : content;

        if (body is [.., not (byte)'\n'])
            body = [.. body, (byte)'\n'];

        return [.. body, .. Encoding.ASCII.GetBytes($"crc32c={Crc32C.Compute(body):x8}\n")];
    }

    public static byte[] WithChecksum(string content) => WithChecksum(Encoding.UTF8.GetBytes(content));

    // A stream that gives what it holds in pieces of at most a number of bytes and cannot seek, as one from a network does.
    public sealed class PieceStream(byte[] content, int pieceLength) : Stream
    {
        private int _position;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            int length = Math.Min(Math.Min(count, pieceLength), content.Length - _position);
            content.AsSpan(_position, length).CopyTo(buffer.AsSpan(offset));
            _position += length;

            return length;
        }

        public override void Flush() => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new IOException("Nothing is written to this stream.");
    }
}
