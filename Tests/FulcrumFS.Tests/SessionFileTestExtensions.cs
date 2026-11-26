namespace FulcrumFS;

internal static class SessionFileTestExtensions
{
    // Writes a new random session ID and returns it, as an owner does at each take: the owner makes the ID itself, so that it knows it when the
    // write fails.
    public static Guid WriteNew(this SessionFile session)
    {
        var sessionId = Guid.NewGuid();
        session.Write(sessionId);

        return sessionId;
    }

    // Reads the session ID by the path of the file, which is the only read an owner makes: at an ownership check. A take reads nothing.
    public static bool TryRead(this SessionFile session, out Guid sessionId)
    {
        return SessionFile.ReadByPath(session.File, out sessionId) is SessionIdRead.Id;
    }
}
