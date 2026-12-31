namespace FulcrumFS.Remote;

/// <summary>
/// A key that the service knows.
/// </summary>
/// <param name="Id">The ID, in lower case, which no other key of the service has.</param>
/// <param name="SecretHash">The SHA-256 hash of its secret.</param>
/// <param name="Scope">What the key reaches: the scope of one area for backups (see <see cref="BackupArea.GetScope"/>).</param>
/// <param name="Rights">What the key can do there.</param>
internal sealed record RemoteServerKeyEntry(string Id, byte[] SecretHash, string Scope, RemoteServerRights Rights)
{
    /// <summary>
    /// Gets an ID of the client that stays the same for as long as the key has its name and its area, such as <c>backups/group-a/node1</c>. No client of
    /// another key has it. It is not secret.
    /// </summary>
    public string UserId { get; } = $"{Scope}/{Id}";
}
