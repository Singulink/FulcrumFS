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
    /// through configuration, unless <see cref="FileRepoOptions.ReadOnly"/> is set, which needs only the base directory.</param>
    /// <returns>The service collection.</returns>
    /// <remarks>
    /// <para>
    /// The options are validated when the application starts and frozen when the repository is created, the first time one of these services is resolved.
    /// The application fails to start if the options are not valid, such as when a required option is not set. The <see cref="OptionsValidationException"/>
    /// lists every problem. A <c>DeleteMode</c> key that is left in the configuration makes binding the options throw (see
    /// <see cref="FileRepoOptions.DeleteMode"/>).</para>
    /// <para>
    /// With <see cref="FileRepoOptions.ReadOnly"/> set, by a host that decides from its configuration, the repository is read-only, and the
    /// <see cref="IFileRepo"/> refuses every member that writes. A process that only reads registers its repository with
    /// <see cref="AddReadOnlyFileRepo"/> instead, which does not register it as an <see cref="IFileRepo"/>.</para>
    /// <para>
    /// <see cref="FileRepoOptions.DeletedFileRemoval"/>, <see cref="FileRepoOptions.Housekeeping"/>,
    /// <see cref="FileRepoOptions.IsDefiniteDatabaseCommitFailure"/> and <see cref="FileRepoOptions.IndeterminateFileResolver"/> are set in code, in
    /// <paramref name="configure"/> or in a <c>Configure</c> of the options system, and so are the backup services (see
    /// <see cref="FileRepoOptions.UseBackupServices"/>): a configuration binder does not set them. A resolver or a provider of backup targets that needs
    /// services of the application is set in a <c>Configure</c> that takes them, and opens its own scope for each call.</para>
    /// <para>
    /// A service that is already registered is kept, so calling this again only adds <paramref name="configure"/>. The repository is not opened: its first
    /// operation opens it, or the application calls <see cref="FileRepo.EnsureCreatedAsync(CancellationToken)"/> or
    /// <see cref="FileRepo.EnsureInitializedAsync(CancellationToken)"/> itself. The service provider disposes the repository when it is disposed, which
    /// waits for a housekeeping run that is under way: dispose the provider asynchronously.</para>
    /// </remarks>
    public static IServiceCollection AddFileRepo(this IServiceCollection services, Action<FileRepoOptions>? configure = null)
    {
        NoteRegistration(services, isReadOnly: false);
        services.AddOptions<FileRepoOptions>().ValidateOnStart();

        if (configure is not null)
            services.Configure(configure);

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<FileRepoOptions>, FileRepoOptionsValidator>());
        services.TryAddSingleton(provider => new FileRepo(provider.GetRequiredService<IOptions<FileRepoOptions>>().Value));
        services.TryAddSingleton<IFileRepo>(provider => provider.GetRequiredService<FileRepo>());
        services.TryAddSingleton<IReadOnlyFileRepo>(provider => provider.GetRequiredService<FileRepo>());

        return services;
    }

    /// <summary>
    /// Registers a <see cref="FileRepo"/> that is opened read-only as a singleton, created from the <see cref="FileRepoOptions"/> of the options system,
    /// and as the <see cref="IReadOnlyFileRepo"/> of the application.
    /// </summary>
    /// <param name="services">The service collection to add the services to.</param>
    /// <param name="configure">An optional action to configure options. <see cref="FileRepoOptions.BaseDirectory"/> must be set, here or through
    /// configuration, and no other option is required or read.</param>
    /// <returns>The service collection.</returns>
    /// <remarks>
    /// <para>
    /// The repository is read-only (see <see cref="FileRepo.OpenReadOnly"/>): it takes no lock, writes nothing and never upgrades the repository, so
    /// it never competes with the instance that owns the repository, in this process or another. <see cref="FileRepoOptions.ReadOnly"/> is set after
    /// every other configuration of the options, whatever the configuration says. The repository is not registered as an <see cref="IFileRepo"/>.</para>
    /// <para>
    /// The options are validated when the application starts, as <see cref="AddFileRepo"/> validates them, and frozen when the repository is created,
    /// the first time one of these services is resolved. The application fails to start if the base directory is not set. A leftover
    /// <c>MinimumFormatVersion</c> key of <c>Version1</c> or <c>Version2</c>, or a <c>DeleteMode</c> key, makes binding the options throw: remove it.
    /// </para>
    /// <para>
    /// A service that is already registered is kept, so calling this again only adds <paramref name="configure"/>. The two registrations share the
    /// <see cref="FileRepo"/> and its options, so one container holds either this or <see cref="AddFileRepo"/>, never both: the second of the two
    /// throws an <see cref="InvalidOperationException"/>. The repository is not
    /// opened: its first operation opens it, or the application calls <see cref="FileRepo.EnsureInitializedAsync(CancellationToken)"/> itself. The
    /// service provider disposes it when it is disposed.</para>
    /// </remarks>
    public static IServiceCollection AddReadOnlyFileRepo(this IServiceCollection services, Action<FileRepoOptions>? configure = null)
    {
        NoteRegistration(services, isReadOnly: true);
        services.AddOptions<FileRepoOptions>().ValidateOnStart();

        if (configure is not null)
            services.Configure(configure);

        // A post-configuration runs after every configuration, those registered later included, and before the validation.
        services.PostConfigure<FileRepoOptions>(static options => options.ReadOnly = true);

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<FileRepoOptions>, FileRepoOptionsValidator>());
        services.TryAddSingleton(provider => new FileRepo(provider.GetRequiredService<IOptions<FileRepoOptions>>().Value));
        services.TryAddSingleton<IReadOnlyFileRepo>(provider => provider.GetRequiredService<FileRepo>());

        return services;
    }

    // The two registrations share the FileRepo and its options, so the second of them would change what the first registered without a word: the
    // read-only one makes the other's repository read-only. Which of them a collection holds is noted in it, and the other is refused.
    private static void NoteRegistration(IServiceCollection services, bool isReadOnly)
    {
        foreach (var service in services)
        {
            if (service.ImplementationInstance is not Registration noted)
                continue;

            if (noted.IsReadOnly != isReadOnly)
            {
                throw new InvalidOperationException(
                    $"{nameof(AddFileRepo)} and {nameof(AddReadOnlyFileRepo)} cannot both be called on one service collection: they register the " +
                    $"same {nameof(FileRepo)} with the same options. Call one of them.");
            }

            return;
        }

        services.AddSingleton(new Registration(isReadOnly));
    }

    private sealed record Registration(bool IsReadOnly);
}
