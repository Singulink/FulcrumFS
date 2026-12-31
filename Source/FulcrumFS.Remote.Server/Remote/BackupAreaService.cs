using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FulcrumFS.Remote;

/// <summary>
/// The work on the areas for backups that no request starts. The scheduled trim of their chains belongs here. For now it only logs which areas
/// there are and which keys reach them.
/// </summary>
internal sealed partial class BackupAreaService(BackupAreas areas, RemoteServerKeys keys, ILogger<BackupAreaService> logger) : BackgroundService
{
    /// <inheritdoc/>
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        foreach (var area in areas.All)
            LogArea(area.Name, area.Directory.PathDisplay, area.MinimumRetention, area.QuotaBytes, GetKeysText(area));

        return Task.CompletedTask;
    }

    private string GetKeysText(BackupArea area)
    {
        var texts = keys.All.Where(k => k.Scope == BackupArea.GetScope(area.Name)).OrderBy(k => k.Id, StringComparer.Ordinal)
            .Select(k => $"{k.Id} ({string.Join(", ", RemoteServerRightNames.GetNames(k.Rights))})").ToList();

        return texts.Count > 0 ? string.Join(", ", texts) : "none";
    }

    [LoggerMessage(
        LogLevel.Information,
        "Accepting backups in the area '{Area}' at '{Directory}' (minimum retention: {MinimumRetention}, quota in bytes: {QuotaBytes}). Its keys, until the " +
        "service is started again: {Keys}.")]
    private partial void LogArea(string area, string directory, TimeSpan? minimumRetention, long? quotaBytes, string keys);
}
