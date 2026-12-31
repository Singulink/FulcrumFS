using System.Text;
using FulcrumFS.Backup;
using FulcrumFS.Utilities;

namespace FulcrumFS;

[PrefixTestClass]
public sealed class Crc32CTests
{
    [TestMethod]
    public void Compute_CheckValueOfTheAlgorithm()
    {
        // The check value of CRC-32/ISCSI in the catalogue of parametrised CRC algorithms.
        Crc32C.Compute("123456789"u8).ShouldBe(0xE3069283u);

        // The same digits under the other polynomial of the code, which this must not be taken for.
        Crc32.Compute("123456789"u8).ShouldBe(0xCBF43926u);
    }

    // The vectors of RFC 3720, appendix B.4, which prints the bytes of a checksum in the order they are sent, the lowest first.
    [TestMethod]
    public void Compute_VectorsOfRfc3720()
    {
        byte[] ascending = [.. Enumerable.Range(0, 32).Select(i => (byte)i)];

        Crc32C.Compute(new byte[32]).ShouldBe(0x8A9136AAu);
        Crc32C.Compute([.. Enumerable.Repeat((byte)0xFF, 32)]).ShouldBe(0x62A8AB43u);
        Crc32C.Compute(ascending).ShouldBe(0x46DD794Eu);
        Crc32C.Compute([.. ascending.Reverse()]).ShouldBe(0x113FDB5Cu);

        byte[] readCommand = Convert.FromHexString("01C000000000000000000000000000001400000000000400000000140000001828000000000000000200000000000000");
        Crc32C.Compute(readCommand).ShouldBe(0xD9963A56u);
    }

    [TestMethod]
    public void Compute_Nothing_IsZeroAndTheDefaultValue()
    {
        Crc32C.Compute([]).ShouldBe(0u);
        default(Crc32C).Value.ShouldBe(0u);
    }

    [TestMethod]
    public void Append_InPiecesOfAnySize_GivesTheChecksumOfTheWhole()
    {
        byte[] data = new byte[100];
        new Random(1).NextBytes(data);
        uint expected = Crc32C.Compute(data);

        // Against the definition of the algorithm, one bit at a time.
        expected.ShouldBe(ComputeByBits(data));

        for (int size = 1; size <= data.Length; size++)
        {
            var crc = default(Crc32C);

            for (int i = 0; i < data.Length; i += size)
                crc.Append(data.AsSpan(i, Math.Min(size, data.Length - i)));

            crc.Value.ShouldBe(expected, $"pieces of {size} bytes");
        }
    }

    [TestMethod]
    public void Copy_GoesOnByItself()
    {
        var first = default(Crc32C);
        first.Append("1234"u8);
        var second = first;

        first.Append("56789"u8);
        second.Append("x"u8);

        first.Value.ShouldBe(0xE3069283u);
        second.Value.ShouldBe(Crc32C.Compute(Encoding.ASCII.GetBytes("1234x")));
    }

    private static uint ComputeByBits(byte[] data)
    {
        uint crc = 0xFFFFFFFF;

        foreach (byte b in data)
        {
            crc ^= b;

            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 1) is not 0 ? (crc >> 1) ^ 0x82F63B78 : crc >> 1;
        }

        return ~crc;
    }
}
