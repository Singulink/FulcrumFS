using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Options;
using Singulink.Net.Http.Api.Service;

namespace FulcrumFS.Remote.Host;

/// <summary>
/// The web application that is the FulcrumFS service. The endpoints of all its roles come from <c>MapFulcrumFSRemoteServer</c>, so an application that has a
/// host of its own can do the same.
/// </summary>
internal static class RemoteHost
{
    /// <summary>
    /// Creates the application from the usual sources of configuration: <c>appsettings.json</c> in the current directory, the environment and the arguments.
    /// </summary>
    /// <param name="args">The arguments of the program.</param>
    /// <param name="configure">Changes the builder before the application is built, for the tests.</param>
    /// <remarks>
    /// <para>
    /// <b>The configuration is read once, here.</b> No file of it is watched, so every change needs a restart, the revocation of a key and a renewed certificate
    /// included. A restart ends the leases of all clients: each backup pass that is under way fails with <c>LeaseLost</c> and is made again at its next run.
    /// </para>
    /// <para>
    /// <b>The server</b> is configured in the section <c>Kestrel</c>: the addresses in <c>Endpoints</c>, the certificates in <c>Certificates</c>, and the limits
    /// in <c>Limits</c>, such as <c>MaxConcurrentConnections</c>, <c>MaxRequestBodySize</c> and <c>MaxRequestHeadersTotalSize</c>. A setting that is not known
    /// directly in the section or in <c>Limits</c> is an error, and so is a limit whose value is empty. Without addresses it listens on
    /// <c>http://localhost:5000</c>.</para>
    /// <para>
    /// <b>TLS:</b> the service does not start if other machines can reach one of its addresses without TLS, unless the setting <c>AllowWithoutTls</c> is
    /// <c>true</c>. The addresses are checked before it listens, and again when it does. The setting is for a proxy on another machine that ends TLS,
    /// over a network that nobody else can read. It is off by default.</para>
    /// <para>
    /// <b>The log:</b> the service writes no key to it at any level. Kestrel would, at the level <c>Debug</c>: it logs a malformed header line as a whole, which
    /// can be the one with the key. So the category <c>Microsoft.AspNetCore.Server.Kestrel.BadRequests</c> stays at <c>Information</c>, whatever
    /// <c>Logging:LogLevel</c> says. A level for one kind of log alone, such as <c>Logging:Console:LogLevel</c>, goes before that: one below <c>Information</c>
    /// there gets the keys into that log.</para>
    /// </remarks>
    /// <exception cref="OptionsValidationException">The configuration of the service is not valid.</exception>
    /// <exception cref="RemoteHostException">The configuration of the host is not valid.</exception>
    /// <exception cref="InvalidDataException">A file of the configuration cannot be read.</exception>
    public static WebApplication Create(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        // First, since an argument without a value takes the next one for it.
        var builder = WebApplication.CreateBuilder(["--hostBuilder:reloadConfigOnChange=false", .. args]);

        // The limits and the switches. Kestrel itself reads only the addresses and the certificates from the section.
        builder.Services.Configure<KestrelServerOptions>(options => UseKestrelSection(() => BindServer(builder.Configuration.GetSection("Kestrel"), options)));

        // Takes the place of the default, which reads the addresses again when the configuration changes.
        builder.WebHost.ConfigureKestrel((context, options) => options.Configure(context.Configuration.GetSection("Kestrel"), reloadOnChange: false));

        // For the malformed header lines (see the remarks).
        builder.Logging.AddFilter("Microsoft.AspNetCore.Server.Kestrel.BadRequests", LogLevel.Information);

        builder.Services.AddFulcrumFSRemoteServer(builder.Configuration);
        builder.Services.AddApiExceptionHandler();
        builder.Services.AddHealthChecks();
        builder.Services.AddHostedService<RemoteHostTlsCheck>();

        // The service has no sessions. TODO: with version 7.1.0 of the library this becomes AddIdempotencyKeys, without a type.
        builder.Services.AddIdempotencyKeys<ISessionToken>(
            o => o.RequesterResolver = async context => await RemoteServerAccess.GetUserIdAsync(context).ConfigureAwait(false));

        configure?.Invoke(builder);

        var app = builder.Build();

        app.UseApiResponseHandling();
        app.UseIdempotencyKeys();
        app.MapHealthChecks("/health");
        app.MapFulcrumFSRemoteServer();

        CheckServer(app);

        return app;
    }

    // Finds what is wrong with the configuration of the server before it starts, when the host of the application would log it with a stack trace.
    private static void CheckServer(WebApplication app)
    {
        RemoteHostTlsCheck.IsAllowedWithoutTls(app.Configuration);

        foreach (var (key, value) in app.Configuration.GetSection("Kestrel").AsEnumerable())
        {
            bool isFile = ConfigurationPath.GetSectionKey(key).ToUpperInvariant() is "PATH" or "KEYPATH";

            if (isFile && !string.IsNullOrEmpty(value) && !File.Exists(Path.Combine(app.Environment.ContentRootPath, value)))
                throw new RemoteHostException($"{key}: The file '{value}' of a certificate does not exist, or cannot be reached.");
        }

        var options = app.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value;
        UseKestrelSection(() => options.ConfigurationLoader?.Load());

        RemoteHostTlsCheck.Check(RemoteHostTlsCheck.GetConfiguredAddresses(app.Configuration), app.Configuration);
    }

    // Binds what is in the section for the options, and refuses what neither they nor Kestrel read, so that a misspelled limit is not left out without notice.
    private static void BindServer(IConfigurationSection section, KestrelServerOptions options)
    {
        // Kestrel reads the first three itself. The switches are the options that are true or false, such as AddServerHeader.
        string[] names =
        [
            "Endpoints", "EndpointDefaults", "Certificates", nameof(options.Limits),
            .. typeof(KestrelServerOptions).GetProperties().Where(p => p.CanWrite && p.PropertyType == typeof(bool)).Select(p => p.Name),
        ];

        if (section.GetChildren().FirstOrDefault(s => !names.Contains(s.Key, StringComparer.OrdinalIgnoreCase)) is { } unknown)
            throw new InvalidOperationException($"There is no setting '{unknown.Path}'. The section can have {string.Join(", ", names)}.");

        var limitsSection = section.GetSection(nameof(options.Limits));

        // An empty value would be read as none, which is no limit.
        if (limitsSection.AsEnumerable().FirstOrDefault(s => s.Value is "") is { Key: { } emptyKey })
            throw new InvalidOperationException($"The value of '{emptyKey}' is empty.");

        section.Bind(options);
        limitsSection.Bind(options.Limits, o => o.ErrorOnUnknownConfiguration = true);

        // The binder does not set these two, since the properties of a rate cannot be written.
        options.Limits.MinRequestBodyDataRate = GetRate(nameof(options.Limits.MinRequestBodyDataRate), options.Limits.MinRequestBodyDataRate!);
        options.Limits.MinResponseDataRate = GetRate(nameof(options.Limits.MinResponseDataRate), options.Limits.MinResponseDataRate!);

        MinDataRate GetRate(string name, MinDataRate defaultRate)
        {
            if (!limitsSection.GetChildren().Any(s => s.Key.Equals(name, StringComparison.OrdinalIgnoreCase)))
                return defaultRate;

            var rate = limitsSection.GetSection(name);

            // Also null, which cannot be told from an empty object.
            if (!rate.GetChildren().Any())
                throw new InvalidOperationException($"'{rate.Path}' has neither {nameof(defaultRate.BytesPerSecond)} nor {nameof(defaultRate.GracePeriod)}.");

            return new MinDataRate(
                rate.GetValue(nameof(defaultRate.BytesPerSecond), defaultRate.BytesPerSecond),
                rate.GetValue(nameof(defaultRate.GracePeriod), defaultRate.GracePeriod));
        }
    }

    private static void UseKestrelSection(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            throw new RemoteHostException($"The section 'Kestrel' is not valid: {ex.Message}");
        }
    }
}
