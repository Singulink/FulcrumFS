using System.Buffers;
using System.IO.Compression;

namespace FulcrumFS;

#pragma warning disable SA1601 // Partial elements should be documented

/// <content>
/// Contains the implementations of ZIP-based <see cref="FileFormat"/> instances. All of these formats are ZIP archives distinguished by the presence (or
/// content) of specific entries.
/// </content>
public abstract partial class FileFormat
{
    private static readonly byte[] _zipLocalHeaderSig = [0x50, 0x4B, 0x03, 0x04];
    private static readonly byte[] _zipEmptySig = [0x50, 0x4B, 0x05, 0x06];

    private static async ValueTask<(ZipArchive? Archive, FileFormatValidationResult Result)> TryOpenZipAsync(Stream stream, string typeName, CancellationToken cancellationToken)
    {
        byte[] sig = await StreamSignatureUtils.ReadHeaderAsync(stream, 4, cancellationToken).ConfigureAwait(false);

        if (!StreamSignatureUtils.StartsWith(sig, _zipLocalHeaderSig) && !StreamSignatureUtils.StartsWith(sig, _zipEmptySig))
            return (null, FileFormatValidationResult.Invalid($"File does not have a valid ZIP signature (required for {typeName})."));

        stream.Position = 0;

        try
        {
            return (new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true), FileFormatValidationResult.Success);
        }
        catch (InvalidDataException ex)
        {
            return (null, FileFormatValidationResult.Invalid($"File is not a valid ZIP archive (required for {typeName}): {ex.Message}"));
        }
    }

    private static bool HasEntry(ZipArchive archive, string entryName)
    {
        foreach (var entry in archive.Entries)
        {
            if (string.Equals(entry.FullName, entryName, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private sealed class ZipFileFormat : FileFormat
    {
        public override string Name => "ZIP";

        public override IReadOnlyList<string> Extensions { get; } = [".zip"];

        public override async ValueTask<FileFormatValidationResult> ValidateAsync(Stream stream, CancellationToken cancellationToken)
        {
            var (archive, result) = await TryOpenZipAsync(stream, Name, cancellationToken).ConfigureAwait(false);
            if (archive is null)
                return result;

            using (archive)
            {
                // Accessing Entries forces central directory parse, validating archive structure.
                _ = archive.Entries.Count;
            }

            return FileFormatValidationResult.Success;
        }
    }

    private sealed class OpenXmlFileFormat(string name, string extension, string requiredEntry, string? requiredContentType = null) : FileFormat
    {
        // Real '[Content_Types].xml' entries are a few KB (a workbook with ten thousand parts has one of around 1-2 MB), so a longer one is not genuine. The
        // limit counts characters, of which UTF-8 never has more than the bytes inflated.
        private const int MaxContentTypesLength = 64 * 1024 * 1024;

        public override string Name { get; } = name;

        public override IReadOnlyList<string> Extensions { get; } = [extension];

        public override async ValueTask<FileFormatValidationResult> ValidateAsync(Stream stream, CancellationToken cancellationToken)
        {
            var (archive, result) = await TryOpenZipAsync(stream, Name, cancellationToken).ConfigureAwait(false);
            if (archive is null)
                return result;

            using (archive)
            {
                var contentTypesEntry = archive.GetEntry("[Content_Types].xml");

                if (contentTypesEntry is null)
                    return FileFormatValidationResult.Invalid($"ZIP archive is missing required '[Content_Types].xml' entry (required for {Name}).");

                if (!HasEntry(archive, requiredEntry))
                    return FileFormatValidationResult.Invalid($"ZIP archive is missing required '{requiredEntry}' entry (required for {Name}).");

                if (requiredContentType is not null)
                {
                    var entryStream = contentTypesEntry.Open();
                    await using (entryStream.ConfigureAwait(false))
                    using (var reader = new StreamReader(entryStream, System.Text.Encoding.UTF8))
                    {
                        return await ValidateContentTypesAsync(reader, requiredContentType, cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            return FileFormatValidationResult.Success;
        }

        // Reads the entry through a fixed-size buffer, carrying the tail of each read over so a content type straddling two reads is still found. The entry is
        // read to its end even after a match, so a damaged one still fails in the ZIP reader.
        private async ValueTask<FileFormatValidationResult> ValidateContentTypesAsync(
            StreamReader reader,
            string contentType,
            CancellationToken cancellationToken)
        {
            char[] buffer = ArrayPool<char>.Shared.Rent(16 * 1024);

            try
            {
                bool found = false;
                long totalRead = 0;
                int carried = 0;
                int read;

                while ((read = await reader.ReadAsync(buffer.AsMemory(carried), cancellationToken).ConfigureAwait(false)) > 0)
                {
                    totalRead += read;

                    if (totalRead > MaxContentTypesLength)
                        return FileFormatValidationResult.Invalid($"ZIP archive's '[Content_Types].xml' is too large (over 64 MB) to be valid for {Name}.");

                    int filled = carried + read;
                    found = found || buffer.AsSpan(0, filled).Contains(contentType, StringComparison.OrdinalIgnoreCase);

                    carried = Math.Min(contentType.Length - 1, filled);
                    buffer.AsSpan(filled - carried, carried).CopyTo(buffer);
                }

                if (!found)
                {
                    return FileFormatValidationResult.Invalid(
                        $"ZIP archive's '[Content_Types].xml' does not declare content type '{contentType}' (required for {Name}).");
                }

                return FileFormatValidationResult.Success;
            }
            finally
            {
                ArrayPool<char>.Shared.Return(buffer);
            }
        }
    }

    private sealed class MimetypeZipFileFormat(string name, string extension, string expectedMimetype) : FileFormat
    {
        // Far longer than any media type, so a longer entry cannot hold the expected one.
        private const int MaxMimetypeLength = 256;

        public override string Name { get; } = name;

        public override IReadOnlyList<string> Extensions { get; } = [extension];

        public override async ValueTask<FileFormatValidationResult> ValidateAsync(Stream stream, CancellationToken cancellationToken)
        {
            var (archive, result) = await TryOpenZipAsync(stream, Name, cancellationToken).ConfigureAwait(false);
            if (archive is null)
                return result;

            using (archive)
            {
                var mimetypeEntry = archive.GetEntry("mimetype");

                if (mimetypeEntry is null)
                    return FileFormatValidationResult.Invalid($"ZIP archive is missing required 'mimetype' entry (required for {Name}).");

                // One character more than the limit is read to tell an entry at the limit from a longer one.
                char[] buffer = new char[MaxMimetypeLength + 1];
                int length;
                var entryStream = mimetypeEntry.Open();
                await using (entryStream.ConfigureAwait(false))
                using (var reader = new StreamReader(entryStream, System.Text.Encoding.ASCII))
                {
                    length = await reader.ReadBlockAsync(buffer, cancellationToken).ConfigureAwait(false);
                }

                if (length > MaxMimetypeLength)
                {
                    return FileFormatValidationResult.Invalid(
                        $"File's 'mimetype' entry is longer than {MaxMimetypeLength} characters, so it cannot be '{expectedMimetype}' for {Name}.");
                }

                string mimetype = new string(buffer, 0, length).Trim();

                if (mimetype != expectedMimetype)
                    return FileFormatValidationResult.Invalid($"File's mimetype '{mimetype}' does not match expected '{expectedMimetype}' for {Name}.");
            }

            return FileFormatValidationResult.Success;
        }
    }
}
