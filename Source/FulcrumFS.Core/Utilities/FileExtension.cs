using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace FulcrumFS.Utilities;

/// <summary>
/// Utility class for handling file extensions.
/// </summary>
public static class FileExtension
{
    /// <summary>
    /// Returns a validated and normalized file extension from the given extension string. Extension must either be empty or start with a dot (e.g.,
    /// <c>".jpg"</c>, <c>".png"</c>), and must be well-formed text: an extension that holds an unpaired surrogate is not valid.
    /// </summary>
    /// <param name="extension">The extension to normalize. If <see langword="null"/> or empty, an empty string is returned.</param>
    [return: NotNullIfNotNull(nameof(extension))]
    public static string Normalize(string? extension)
    {
        if (string.IsNullOrEmpty(extension))
            return string.Empty;

        if (!PathFormat.Universal.IsValidExtension(extension) || !IsWellFormed(extension))
            throw new ArgumentException("Invalid file extension.", nameof(extension));

        return extension.ToLowerInvariant();
    }

    /// <summary>
    /// Checks if the given file extension is valid and normalized.
    /// </summary>
    public static bool IsValidAndNormalized(string extension) => IsValidAndNormalized(extension.AsSpan());

    /// <summary>
    /// Checks if the given file extension is valid and normalized: every character of it is its own lower case.
    /// </summary>
    /// <remarks>
    /// This is for the extension of a file that is there already. It accepts one that holds an unpaired surrogate, which repositories took in format version 2
    /// and <see cref="Normalize(string?)"/> refuses for a new file. Any other that it accepts is returned unchanged by that method.
    /// </remarks>
    public static bool IsValidAndNormalized(ReadOnlySpan<char> extension)
    {
        if (!PathFormat.Universal.IsValidExtension(extension)) return false;
        if (extension.ContainsAnyInRange('A', 'Z')) return false;

        int nonAsciiIndex = extension.IndexOfAnyInRange((char)0x0080, (char)0xFFFF);
        return nonAsciiIndex < 0 || IsLowerCase(extension[nonAsciiIndex..]);
    }

    private static bool IsLowerCase(ReadOnlySpan<char> text)
    {
        while (text.Length > 0)
        {
            // An unpaired surrogate has no other case.
            if (Rune.DecodeFromUtf16(text, out var rune, out int length) is OperationStatus.Done && Rune.ToLowerInvariant(rune) != rune)
                return false;

            text = text[length..];
        }

        return true;
    }

    private static bool IsWellFormed(ReadOnlySpan<char> text)
    {
        while (text.Length > 0)
        {
            if (Rune.DecodeFromUtf16(text, out _, out int length) is not OperationStatus.Done)
                return false;

            text = text[length..];
        }

        return true;
    }
}
