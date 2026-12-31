using System.Buffers.Binary;
using System.Numerics;

namespace FulcrumFS.Backup;

/// <summary>
/// Computes a CRC-32C checksum (the Castagnoli polynomial, as iSCSI and ext4 use it) of content that arrives in pieces. The default value is the checksum
/// of nothing, and is where a computation starts.
/// </summary>
/// <remarks>
/// Change sets, manifests, <c>chain.info</c>, the checksum markers of a chain (the plan's 10.6) and the contract of a backup target
/// (<see cref="BackupContent"/>) use it. It is another polynomial than the <c>Crc32</c> of <c>FulcrumFS.Local</c>, which is only for the delete journals of
/// format version 2. A copy of the value holds the checksum up to that point and can be continued on its own.
/// </remarks>
internal struct Crc32C
{
    /// <summary>
    /// The number of hex digits a checksum is written with.
    /// </summary>
    public const int HexLength = 8;

    // The checksum of what was appended so far, with the final inversion applied, so that the default value is right for no content.
    private uint _value;

    /// <summary>
    /// Gets the checksum of everything that was appended so far.
    /// </summary>
    public readonly uint Value => _value;

    /// <summary>
    /// Computes the checksum of the specified data.
    /// </summary>
    public static uint Compute(ReadOnlySpan<byte> data)
    {
        var crc = default(Crc32C);
        crc.Append(data);
        return crc.Value;
    }

    /// <summary>
    /// Continues the checksum with the data that follows what was appended before.
    /// </summary>
    public void Append(ReadOnlySpan<byte> data)
    {
        uint crc = ~_value;

        while (data.Length >= sizeof(ulong))
        {
            crc = BitOperations.Crc32C(crc, BinaryPrimitives.ReadUInt64LittleEndian(data));
            data = data[sizeof(ulong)..];
        }

        foreach (byte b in data)
            crc = BitOperations.Crc32C(crc, b);

        _value = ~crc;
    }
}
