namespace FulcrumFS.Remote;

/// <summary>
/// The versions of the contract of one role that a service speaks, from the oldest to the newest.
/// </summary>
internal sealed record RemoteServerContract(int MinVersion, int MaxVersion);
