namespace FulcrumFS.Remote.Host;

/// <summary>
/// The service cannot start for a reason that the operator can change, which the message says in full.
/// </summary>
internal sealed class RemoteHostException(string message) : Exception(message)
{
    /// <summary>
    /// Returns the message alone. The stack trace would hide it in the log, where the host of the application writes this.
    /// </summary>
    public override string ToString() => Message;
}
