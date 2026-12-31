using System.Text;

namespace FulcrumFS.Backup;

/// <summary>
/// The content of the object that holds the lease of a chain (the plan's 10.11): who holds it, and whether that writer has given it up.
/// </summary>
/// <remarks>
/// It is a <c>key=value</c> text like the other files of the backup. <c>given-up</c> is only there if it is true.
/// <code>
/// version=1
/// writer=c2a97f0e-61d4-4b1f-8a35-7e0d9b42c6f8
/// given-up=true
/// nonce=0f8fad5bd9cb469fa16570867728950e
/// </code>
/// <b>The nonce is a new random value in every write.</b> The tag of an object is made from its content on many services, and whoever wants the lease watches
/// the tag: a renewal that wrote the same content again would look like none. The holder knows each of its writes by it.
/// </remarks>
/// <param name="WriterId">The ID of the writer, which it has made for itself.</param>
/// <param name="IsGivenUp">Whether the writer has given the lease up, so that anybody can have it at once.</param>
internal readonly record struct S3LeaseContent(Guid WriterId, bool IsGivenUp)
{
    private const string VersionLine = "version=1";
    private const string WriterKey = "writer=";
    private const string GivenUpLine = "given-up=true";
    private const string NonceKey = "nonce=";

    /// <summary>
    /// Gets the random value of the write, or an empty one if the content that was parsed has none.
    /// </summary>
    public Guid Nonce { get; private init; } = Guid.NewGuid();

    /// <summary>
    /// Returns the content as it is written.
    /// </summary>
    public byte[] GetBytes()
    {
        string givenUpLine = IsGivenUp ? GivenUpLine + "\n" : string.Empty;
        return Encoding.UTF8.GetBytes($"{VersionLine}\n{WriterKey}{WriterId:D}\n{givenUpLine}{NonceKey}{Nonce:N}\n");
    }

    /// <summary>
    /// Parses the content. One that cannot be read is that of a writer that nobody knows, which holds the lease for as long as it changes.
    /// </summary>
    public static S3LeaseContent Parse(ReadOnlySpan<byte> bytes)
    {
        string[] lines = Encoding.UTF8.GetString(bytes).Split('\n');

        if (lines is not [VersionLine, var writer, ..] || !writer.StartsWith(WriterKey, StringComparison.Ordinal) ||
            !BackupText.TryParseId(writer.AsSpan(WriterKey.Length), out var writerId))
        {
            return default;
        }

        string? nonceLine = lines[2..].FirstOrDefault(l => l.StartsWith(NonceKey, StringComparison.Ordinal));
        _ = Guid.TryParseExact(nonceLine?[NonceKey.Length..], "N", out var nonce);

        return new(writerId, lines[2..].Contains(GivenUpLine)) { Nonce = nonce };
    }
}
