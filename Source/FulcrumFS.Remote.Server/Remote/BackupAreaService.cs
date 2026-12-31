using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace FulcrumFS.Remote;

/// <summary>
/// The work on the areas for backups that no request starts. The scheduled trim of their chains belongs here. For now it only logs which areas there are.
/// </summary>
internal sealed partial class BackupAreaService(BackupAreas areas, ILogger<BackupAreaService> logger) : BackgroundService
{
    /// <inheritdoc/>
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        foreach (var area in areas.All)
            LogArea(area.Name, area.Directory.PathDisplay, area.MinimumRetention, area.QuotaBytes);

        return Task.CompletedTask;
    }

    [LoggerMessage(
        LogLevel.Information, "Accepting backups in the area '{Area}' at '{Directory}' (minimum retention: {MinimumRetention}, quota in bytes: {QuotaBytes}).")]
    private partial void LogArea(string area, string directory, TimeSpan? minimumRetention, long? quotaBytes);
}
