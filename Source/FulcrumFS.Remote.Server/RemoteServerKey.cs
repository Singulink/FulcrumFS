using System.Buffers.Text;
using System.Security.Cryptography;

namespace FulcrumFS;

/// <summary>
/// Represents a new key for a client of a FulcrumFS service, with what the client gets of it and what the configuration of the service gets.
/// </summary>
/// <remarks>
/// The secret is 256 random bits. The service has only its hash, so a key that is lost cannot be shown again: make a new one and replace the hash.
/// </remarks>
public sealed class RemoteServerKey
{
    private RemoteServerKey(string id, string secret, RemoteServerRights rights)
    {
        Id = id;
        Key = $"{id}.{secret}";
        SecretHash = RemoteKeySecret.GetHashText(secret);

        // The ID, the hash and the names of the rights have no character that JSON escapes.
        string rightNames = string.Join(", ", RemoteServerRightNames.GetNames(rights).Select(n => $"\"{n}\""));
        ConfigurationEntry = $$"""{ "Id": "{{id}}", "SecretHash": "{{SecretHash}}", "Rights": [ {{rightNames}} ] }""";
    }

    /// <summary>
    /// Gets the ID of the key, in lower case.
    /// </summary>
    public string Id { get; }

    /// <summary>
    /// Gets the key as the client gets it: the ID, a dot and the secret. Whoever has it can do what the key can.
    /// </summary>
    public string Key { get; }

    /// <summary>
    /// Gets the hash of the secret, for <see cref="RemoteServerKeyOptions.SecretHash"/>.
    /// </summary>
    public string SecretHash { get; }

    /// <summary>
    /// Gets the entry for the list of keys in the configuration of the service, as JSON. It does not have the secret.
    /// </summary>
    public string ConfigurationEntry { get; }

    /// <summary>
    /// Makes a new key.
    /// </summary>
    /// <param name="id">The ID of the key (see <see cref="RemoteServerKeyOptions.Id"/>).</param>
    /// <param name="rights">The names of its rights (see <see cref="RemoteServerKeyOptions.Rights"/>). There must be at least one.</param>
    /// <exception cref="ArgumentException">The ID is not valid, there are no rights, or one is not known.</exception>
    public static RemoteServerKey Create(string id, params IReadOnlyList<string> rights)
    {
        if (RemoteName.GetProblem(id) is { } idProblem)
            throw new ArgumentException($"The ID of the key {idProblem}.");

        if (RemoteKeySecret.HasValidForm(id))
            throw new ArgumentException("The ID of the key has the form of a secret.");

        if (!RemoteServerRightNames.TryParse(rights, out var parsedRights, out string? rightsProblem))
            throw new ArgumentException($"The rights of the key are not valid: {rightsProblem}.");

        string secret = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(RemoteKeySecret.SizeInBytes));
        return new RemoteServerKey(RemoteName.Normalize(id), secret, parsedRights);
    }

    /// <summary>
    /// Returns the ID of the key, and not its secret.
    /// </summary>
    public override string ToString() => Id;
}
