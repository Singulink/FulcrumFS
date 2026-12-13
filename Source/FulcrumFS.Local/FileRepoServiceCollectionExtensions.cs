using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace FulcrumFS;

/// <summary>
/// Extension methods for registering a <see cref="FileRepo"/> in an <see cref="IServiceCollection"/>.
/// </summary>
public static class FileRepoServiceCollectionExtensions
{
    /// <summary>
    /// Registers a <see cref="FileRepo"/> as a singleton, created from the <see cref="FileRepoOptions"/> of the options system, and as the
    /// <see cref="IFileRepo"/> and <see cref="IReadOnlyFileRepo"/> of the application.
    /// </summary>
    /// <param name="services">The service collection to add the services to.</param>
    /// <param name="configure">An optional action to configure options. <see cref="FileRepoOptions.BaseDirectory"/>,
    /// <see cref="FileRepoOptions.MinimumFormatVersion"/> and <see cref="FileRepoOptions.DeletedFileRemoval"/> must be set, here or, for the first two,
    /// through configuration.</param>
    /// <returns>The service collection.</returns>
    /// <remarks>
    /// <para>
    /// The options are validated when the application starts and frozen when the repository is created, the first time one of these services is resolved.
    /// The application fails to start if the options are not valid, such as when a required option is not set. The <see cref="OptionsValidationException"/>
    /// lists every problem. A <c>DeleteMode</c> key that is left in the configuration makes binding the options throw (see
    /// <see cref="FileRepoOptions.DeleteMode"/>).</para>
    /// <para>
    /// <see cref="FileRepoOptions.DeletedFileRemoval"/>, <see cref="FileRepoOptions.Housekeeping"/>,
    /// <see cref="FileRepoOptions.IsDefiniteDatabaseCommitFailure"/> and <see cref="FileRepoOptions.IndeterminateFileResolver"/> are set in code, in
    /// <paramref name="configure"/> or in a <c>Configure</c> of the options system: a configuration binder does not set them. A resolver that needs services
    /// of the application is set in a <c>Configure</c> that takes them, and opens its own scope for each call.</para>
    /// <para>
    /// A service that is already registered is kept, so calling this again only adds <paramref name="configure"/>. The repository is not opened: its first
    /// operation opens it, or the application calls <see cref="FileRepo.EnsureCreatedAsync(CancellationToken)"/> or
    /// <see cref="FileRepo.EnsureInitializedAsync(CancellationToken)"/> itself. The service provider disposes the repository when it is disposed, which
    /// waits for a housekeeping run that is under way: dispose the provider asynchronously.</para>
    /// </remarks>
    public static IServiceCollection AddFileRepo(this IServiceCollection services, Action<FileRepoOptions>? configure = null)
    {
        services.AddOptions<FileRepoOptions>().ValidateOnStart();

        if (configure is not null)
            services.Configure(configure);

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<FileRepoOptions>, FileRepoOptionsValidator>());
        services.TryAddSingleton(provider => new FileRepo(provider.GetRequiredService<IOptions<FileRepoOptions>>().Value));
        services.TryAddSingleton<IFileRepo>(provider => provider.GetRequiredService<FileRepo>());
        services.TryAddSingleton<IReadOnlyFileRepo>(provider => provider.GetRequiredService<FileRepo>());

        return services;
    }

    // SEAM (slice A4.10): AddReadOnlyFileRepo(services, configure), which registers a read-only FileRepo as a singleton and as the IReadOnlyFileRepo of the
    // application.
}
