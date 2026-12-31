namespace FulcrumFS.Backup;

/// <summary>
/// What a change set says of one file: the one line about the file itself, if there is one, and the variants that its <c>V</c> lines name.
/// </summary>
/// <param name="FileGuid">The <see cref="FileId.Guid"/> of the file.</param>
/// <param name="Kind">The kind of the line about the file itself, or <see langword="null"/> if only variants of it have changed.</param>
/// <param name="VariantIds">The normalized IDs of the variants that have changed, or <see langword="null"/> for none.</param>
internal sealed record BackupChangedFile(Guid FileGuid, ChangeSetLineKind? Kind, IReadOnlyCollection<string>? VariantIds)
{
    /// <summary>
    /// Reads a change set file by file, in its order.
    /// </summary>
    /// <param name="changeSet">The file of the change set.</param>
    /// <exception cref="InvalidDataException">The change set is damaged, which can show only at the end.</exception>
    /// <exception cref="IOException">The file could not be read.</exception>
    public static IEnumerable<BackupChangedFile> ReadAll(IAbsoluteFilePath changeSet)
    {
        using var stream = BackupWorkFiles.OpenRead(changeSet);
        using var reader = ChangeSetReader.Open(stream);

        bool hasLine = reader.TryRead(out var line);

        while (hasLine)
        {
            var fileGuid = line.FileGuid;
            ChangeSetLineKind? kind = null;
            List<string>? variantIds = null;

            do
            {
                if (line.VariantId is { } variantId)
                    (variantIds ??= []).Add(variantId);
                else
                    kind = line.Kind;

                hasLine = reader.TryRead(out line);
            }
            while (hasLine && line.FileGuid == fileGuid);

            yield return new BackupChangedFile(fileGuid, kind, variantIds);
        }
    }
}
