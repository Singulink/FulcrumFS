using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace FulcrumFS.Remote;

/// <summary>
/// The secret of a key, which is <see cref="SizeInBytes"/> random bytes as Base64Url text, and its hash in the configuration.
/// </summary>
/// <remarks>
/// The hash is one round of SHA-256 over the text. A slow hash with a salt, such as those for passwords, makes it expensive to guess what people choose. No one
/// can guess 256 random bits, however fast the hash is, and the hash is computed for every request. A secret of any other form is refused before it is hashed, so
/// a secret that an operator thought up does not work, whatever its hash is.
/// </remarks>
internal static class RemoteKeySecret
{
    /// <summary>
    /// The number of random bytes of a secret.
    /// </summary>
    public const int SizeInBytes = 32;

    /// <summary>
    /// The number of characters of a secret.
    /// </summary>
    public const int Length = 43;

    private const string HashPrefix = "sha256:";

    /// <summary>
    /// Returns <see langword="true"/> if the text has the form of a secret.
    /// </summary>
    public static bool HasValidForm(ReadOnlySpan<char> secret) => secret.Length is Length && Base64Url.IsValid(secret, out int size) && size is SizeInBytes;

    /// <summary>
    /// Returns the hash of a secret as the configuration has it.
    /// </summary>
    public static string GetHashText(string secret) => HashPrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    /// <summary>
    /// Reads a hash from the configuration.
    /// </summary>
    public static bool TryParseHash(string? text, [NotNullWhen(true)] out byte[]? hash)
    {
        hash = null;

        if (text is null || text.Length != HashPrefix.Length + (SHA256.HashSizeInBytes * 2) || !text.StartsWith(HashPrefix, StringComparison.Ordinal))
            return false;

        byte[] bytes = new byte[SHA256.HashSizeInBytes];

        if (Convert.FromHexString(text.AsSpan(HashPrefix.Length), bytes, out _, out _) is not System.Buffers.OperationStatus.Done)
            return false;

        hash = bytes;
        return true;
    }

    /// <summary>
    /// Returns <see langword="true"/> if a secret of a valid form has the hash. The time that it takes does not depend on where they differ.
    /// </summary>
    public static bool Matches(ReadOnlySpan<char> secret, ReadOnlySpan<byte> hash)
    {
        Span<byte> bytes = stackalloc byte[Length];
        Span<byte> actualHash = stackalloc byte[SHA256.HashSizeInBytes];

        int count = Encoding.ASCII.GetBytes(secret, bytes);
        SHA256.HashData(bytes[..count], actualHash);

        return CryptographicOperations.FixedTimeEquals(actualHash, hash);
    }
}
