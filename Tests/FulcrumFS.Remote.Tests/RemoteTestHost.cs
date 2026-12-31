using FulcrumFS.Remote.Host;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace FulcrumFS.Remote;

/// <summary>
/// The host program's application in the process of the test, with two areas and, beside its own endpoints, one for each right that exists only in tests.
/// </summary>
internal sealed class RemoteTestHost : IAsyncDisposable
{
    public const string ReadPath = "/backups/group-a/test-read";
    public const string WritePath = "/backups/group-a/test-write";

    private readonly RemoteTestDirectory _directory;

    private RemoteTestHost(RemoteTestDirectory directory)
    {
        _directory = directory;
        DirectoryOfA = directory.Create("a");
        DirectoryOfB = directory.Create("b");
    }

    /// <summary>
    /// Gets the key of the area <c>group-a</c> that can write.
    /// </summary>
    public RemoteServerKey Writer { get; } = RemoteServerKey.Create("writer-a", "backup-write");

    /// <summary>
    /// Gets the key of the area <c>group-a</c> that can only read.
    /// </summary>
    public RemoteServerKey Reader { get; } = RemoteServerKey.Create("reader-a", "backup-read");

    /// <summary>
    /// Gets the key of the area <c>group-b</c>, which can write there.
    /// </summary>
    public RemoteServerKey WriterOfB { get; } = RemoteServerKey.Create("writer-b", "backup-write");

    public string DirectoryOfA { get; }

    public string DirectoryOfB { get; }

    public CapturedLogs Logs { get; } = new();

    public WebApplication App { get; private set; } = null!;

    public HttpClient Client { get; private set; } = null!;

    /// <summary>
    /// Starts the application.
    /// </summary>
    /// <param name="map">Maps more endpoints.</param>
    /// <param name="useKestrel">Whether the application listens on a free port of the loopback address, and not on the server for tests.</param>
    public static async Task<RemoteTestHost> StartAsync(Action<WebApplication>? map = null, bool useKestrel = false)
    {
        var host = new RemoteTestHost(new RemoteTestDirectory());

        try
        {
            host.App = RemoteHost.Create([], builder => {
                builder.Configuration.AddInMemoryCollection(host.GetSettings());
                builder.Logging.ClearProviders();
                builder.Logging.SetMinimumLevel(LogLevel.Trace);
                builder.Logging.AddFilter(null, LogLevel.Trace);
                builder.Logging.AddProvider(host.Logs);

                if (useKestrel)
                    builder.WebHost.UseUrls("http://127.0.0.1:0");
                else
                    builder.WebHost.UseTestServer();
            });

            BackupEndpoints.MapGroup(host.App, RemoteServerRights.BackupRead).MapGet("/test-read", Describe);
            BackupEndpoints.MapGroup(host.App, RemoteServerRights.BackupWrite).MapGet("/test-write", Describe);
            map?.Invoke(host.App);

            await host.App.StartAsync();
            host.Client = useKestrel ? new HttpClient { BaseAddress = new Uri(host.App.Urls.Single()) } : host.App.GetTestClient();

            return host;
        }
        catch
        {
            await host.DisposeAsync();
            throw;
        }

        static async Task<string> Describe(BackupArea area, RemoteServerAccess access, HttpContext context) =>
            $"{area.Name} {access.KeyId} {await RemoteServerAccess.GetUserIdAsync(context)}";
    }

    /// <summary>
    /// Sends a <c>GET</c> request with an <c>Authorization</c> header, or without one if the value is <see langword="null"/>.
    /// </summary>
    public async Task<RemoteTestResponse> GetAsync(string path, string? authorization = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);

        if (authorization is not null)
            request.Headers.TryAddWithoutValidation("Authorization", authorization).ShouldBeTrue();

        using var response = await Client.SendAsync(request);

        return new RemoteTestResponse(
            (int)response.StatusCode, await response.Content.ReadAsStringAsync(), response.Headers.WwwAuthenticate.ToString());
    }

    public async ValueTask DisposeAsync()
    {
        Client?.Dispose();

        if (App is not null)
            await App.DisposeAsync();

        _directory.Dispose();
    }

    private Dictionary<string, string?> GetSettings()
    {
        var settings = new Dictionary<string, string?> {
            ["Backups:Areas:group-a:Directory"] = DirectoryOfA,
            ["Backups:Areas:group-a:MinimumRetention"] = "30.00:00:00",
            ["Backups:Areas:group-a:QuotaBytes"] = "4000000000000",
            ["Backups:Areas:Group-B:Directory"] = DirectoryOfB,
        };

        AddKey("group-a", 0, Writer, "backup-write");
        AddKey("group-a", 1, Reader, "backup-read");
        AddKey("Group-B", 0, WriterOfB, "backup-write");

        return settings;

        void AddKey(string area, int index, RemoteServerKey key, string right)
        {
            string path = $"Backups:Areas:{area}:Keys:{index}";
            settings[$"{path}:Id"] = key.Id;
            settings[$"{path}:SecretHash"] = key.SecretHash;
            settings[$"{path}:Rights:0"] = right;
        }
    }
}

internal sealed record RemoteTestResponse(int Status, string Body, string Challenge);
