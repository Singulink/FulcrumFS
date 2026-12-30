namespace FulcrumFS.Benchmarks;

/// <summary>
/// Something is wrong with what the program was asked to do. The message is shown without a stack trace.
/// </summary>
internal sealed class UsageException(string message) : Exception(message);
