using System.Collections.Frozen;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace FulcrumFS.Remote;

/// <summary>
/// The keys of the service, of all its roles.
/// </summary>
internal sealed class RemoteServerKeys
{
    private const string SchemePrefix = "Bearer ";

    // What the secret of an unknown key is compared with, so that the answer takes as long as for a known one.
    private static readonly byte[] _noHash = new byte[SHA256.HashSizeInBytes];

    private readonly FrozenDictionary<string, RemoteServerKeyEntry> _keys;

    public RemoteServerKeys(IOptions<RemoteServerOptions> options)
    {
        // The options were validated, so nothing here fails.
        _keys = GetBackupKeys(options.Value.Backups).ToFrozenDictionary(k => k.Id, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Gets all keys.
    /// </summary>
    public IEnumerable<RemoteServerKeyEntry> All => _keys.Values;

    /// <summary>
    /// Gets the check of a secret against a hash, which tests replace to see that it is made.
    /// </summary>
    internal Func<ReadOnlySpan<char>, ReadOnlySpan<byte>, bool> MatchesSecret { get; init; } = RemoteKeySecret.Matches;

    /// <summary>
    /// Finds the key that a request has in its <c>Authorization</c> header and checks its secret.
    /// </summary>
    /// <param name="authorization">The values of the header.</param>
    /// <param name="key">The key, or <see langword="null"/> if it is refused.</param>
    /// <param name="refusal">Why it is refused.</param>
    /// <param name="knownId">The ID in the header if a key has it, also when the secret is wrong. An ID that is not known is not given out: it can be a secret
    /// that was put in the wrong place.</param>
    public bool TryAuthenticate(
        StringValues authorization, [NotNullWhen(true)] out RemoteServerKeyEntry? key, out RemoteKeyRefusal refusal, out string? knownId)
    {
        key = null;
        knownId = null;

        if (authorization.Count is 0)
        {
            refusal = RemoteKeyRefusal.Missing;
            return false;
        }

        refusal = RemoteKeyRefusal.Malformed;

        if (authorization.Count > 1 || authorization[0] is not { } header || !header.StartsWith(SchemePrefix, StringComparison.OrdinalIgnoreCase))
            return false;

        var text = header.AsSpan(SchemePrefix.Length).Trim(' ');
        int idLength = text.IndexOf('.');

        if (idLength is < 1 or > RemoteName.MaxLength || !RemoteKeySecret.HasValidForm(text[(idLength + 1)..]))
            return false;

        _keys.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(text[..idLength], out var entry);
        bool isSecretRight = MatchesSecret(text[(idLength + 1)..], entry?.SecretHash ?? _noHash);

        if (entry is null)
        {
            refusal = RemoteKeyRefusal.UnknownId;
            return false;
        }

        knownId = entry.Id;

        if (!isSecretRight)
        {
            refusal = RemoteKeyRefusal.WrongSecret;
            return false;
        }

        key = entry;
        return true;
    }

    private static IEnumerable<RemoteServerKeyEntry> GetBackupKeys(RemoteServerBackupsOptions? options)
    {
        if (options is null)
            yield break;

        foreach (var (areaName, area) in options.Areas)
        {
            foreach (var key in area.Keys)
            {
                RemoteKeySecret.TryParseHash(key.SecretHash, out byte[]? hash);
                RemoteServerRightNames.TryParse(key.Rights, out var rights, out _);

                yield return new RemoteServerKeyEntry(RemoteName.Normalize(key.Id!), hash!, BackupArea.GetScope(areaName), rights);
            }
        }
    }
}
