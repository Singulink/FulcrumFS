using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Singulink.Net.Http.Api.Service;

namespace FulcrumFS;

/// <summary>
/// Extension methods for registering a FulcrumFS service in an <see cref="IServiceCollection"/>.
/// </summary>
public static class RemoteServerServiceCollectionExtensions
{
    /// <summary>
    /// Registers the FulcrumFS service with the roles that a configuration has sections for (see <see cref="RemoteServerOptions"/>).
    /// </summary>
    /// <param name="services">The service collection to add the services to.</param>
    /// <param name="configuration">The configuration that holds the sections <c>Backups</c> and <c>Repositories</c>, which can hold others.</param>
    /// <returns>The service collection.</returns>
    /// <remarks>
    /// <para>
    /// A key in the section <c>Backups</c> that is not known is an error, so that a misspelled limit is not left out without notice.</para>
    /// <para>
    /// The options are checked when the application starts, or when <see cref="RemoteServerEndpointRouteBuilderExtensions.MapFulcrumFSRemoteServer"/> is
    /// called, which is earlier. The <see cref="OptionsValidationException"/> lists every problem.</para>
    /// </remarks>
    public static IServiceCollection AddFulcrumFSRemoteServer(this IServiceCollection services, IConfiguration configuration)
    {
        return services.AddFulcrumFSRemoteServer(options => Bind(configuration, options));
    }

    /// <summary>
    /// Registers the FulcrumFS service with options that are set in code.
    /// </summary>
    /// <param name="services">The service collection to add the services to.</param>
    /// <param name="configure">An action that sets the options.</param>
    /// <returns>The service collection.</returns>
    /// <remarks>
    /// The options are checked as those of a configuration are. Calling this again adds the action, and the services once.
    /// </remarks>
    public static IServiceCollection AddFulcrumFSRemoteServer(this IServiceCollection services, Action<RemoteServerOptions> configure)
    {
        services.AddOptions<RemoteServerOptions>().Configure(configure).ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<RemoteServerOptions>, RemoteServerOptionsValidator>());

        services.AddApiResponseHandling();

        services.TryAddSingleton<BackupAreas>();
        services.TryAddSingleton<RemoteServerKeys>();
        services.TryAddSingleton<RemoteServerGate>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, BackupAreaService>());

        return services;
    }

    private static void Bind(IConfiguration configuration, RemoteServerOptions options)
    {
        // The role is refused whatever its section says, so what this version does not know in it is not looked at.
        BindSection(nameof(options.Repositories), s => s.Bind(options.Repositories ??= new()));
        BindSection(nameof(options.Backups), s => s.Bind(options.Backups ??= new(), b => b.ErrorOnUnknownConfiguration = true));

        void BindSection(string name, Action<IConfigurationSection> bind)
        {
            var section = configuration.GetSection(name);

            if (!section.Exists())
                return;

            try
            {
                bind(section);
            }
            catch (InvalidOperationException ex)
            {
                throw new OptionsValidationException(
                    Options.DefaultName, typeof(RemoteServerOptions), [$"The section '{section.Path}' cannot be read: {string.Join(' ', GetMessages(ex))}"]);
            }
        }

        // The binder names the key in the innermost exception.
        static IEnumerable<string> GetMessages(Exception ex)
        {
            for (var current = ex; current is not null; current = current.InnerException)
                yield return current.Message;
        }
    }
}
