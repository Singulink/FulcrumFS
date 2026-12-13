using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace FulcrumFS;

// AddFileRepo: the options bound from configuration and set in code, checked when the application starts; one instance for the class and both
// interfaces; and the dispose of that instance by the service provider.
[PrefixTestClass]
public sealed class FileRepoServiceCollectionExtensionsTests
{
    public required TestContext TestContext { get; set; }

    [TestMethod]
    public async Task AddFileRepo_RegistersOneInstance_AsTheClassAndBothInterfaces_WithTheBoundOptionsFrozen()
    {
        var owners = new RepoOwnerTestHarness();
        var configuration = Configuration(new() {
            ["Repo:BaseDirectory"] = owners.BaseDirectory.PathDisplay,
            ["Repo:MinimumFormatVersion"] = "Latest",
            ["Repo:FileIdMode"] = "Sequential",
            ["Repo:MinimumFreeSpace"] = "0",
        });

        var services = new ServiceCollection().AddFileRepo(configuration.GetSection("Repo").Bind);
        services.Configure<FileRepoOptions>(o => o.DeletedFileRemoval = DeletedFileRemoval.Manual);

        await using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IStartupValidator>().Validate();

        var repo = provider.GetRequiredService<FileRepo>();

        provider.GetRequiredService<IFileRepo>().ShouldBeSameAs(repo);
        provider.GetRequiredService<IReadOnlyFileRepo>().ShouldBeSameAs(repo);

        repo.Options.ShouldBeSameAs(provider.GetRequiredService<IOptions<FileRepoOptions>>().Value);
        repo.Options.IsFrozen.ShouldBeTrue();
        (repo.BaseDirectory, repo.FileIdMode, repo.Options.DeletedFileRemoval).ShouldBe((owners.BaseDirectory, FileIdMode.Sequential, DeletedFileRemoval.Manual));

        // It is not opened until something opens it.
        repo.Owner.IsLockHeld.ShouldBeFalse();
    }

    [TestMethod]
    public void AddFileRepo_CalledTwice_KeepsOneRegistrationOfEach_AndAppliesBothConfigurations()
    {
        var owners = new RepoOwnerTestHarness();
        var services = new ServiceCollection();

        services.AddFileRepo(o => {
            o.BaseDirectory = owners.BaseDirectory;
            o.MinimumFormatVersion = RepoFormatVersion.Version3;
        });

        services.AddFileRepo(o => o.DeletedFileRemoval = DeletedFileRemoval.AtCommit);

        services.Count(s => s.ServiceType == typeof(FileRepo)).ShouldBe(1);
        services.Count(s => s.ServiceType == typeof(IFileRepo)).ShouldBe(1);
        services.Count(s => s.ServiceType == typeof(IReadOnlyFileRepo)).ShouldBe(1);
        services.Count(s => s.ServiceType == typeof(IValidateOptions<FileRepoOptions>)).ShouldBe(1);

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IStartupValidator>().Validate();

        var options = provider.GetRequiredService<IOptions<FileRepoOptions>>().Value;
        (options.BaseDirectory, options.MinimumFormatVersion, options.DeletedFileRemoval)
            .ShouldBe((owners.BaseDirectory, RepoFormatVersion.Version3, DeletedFileRemoval.AtCommit));
    }

    [TestMethod]
    public void AddFileRepo_WithoutARemovalRule_StopsTheApplicationAtStart()
    {
        var configuration = Configuration(new() {
            ["Repo:BaseDirectory"] = new RepoOwnerTestHarness().BaseDirectory.PathDisplay,
            ["Repo:MinimumFormatVersion"] = "Latest",
        });

        using var provider = new ServiceCollection().AddFileRepo(configuration.GetSection("Repo").Bind).BuildServiceProvider();

        var error = Should.Throw<OptionsValidationException>(provider.GetRequiredService<IStartupValidator>().Validate);

        error.OptionsType.ShouldBe(typeof(FileRepoOptions));
        error.Failures.ShouldHaveSingleItem().ShouldStartWith("FileRepoOptions.DeletedFileRemoval is not set.");
    }

    [TestMethod]
    public void AddFileRepo_WithMissingKeys_StopsTheApplicationAtStart_ListingEveryRequiredOption()
    {
        var configuration = Configuration(new() { ["Repo:HealthCheckInterval"] = "00:00:30" });

        using var provider = new ServiceCollection().AddFileRepo(configuration.GetSection("Repo").Bind).BuildServiceProvider();

        var error = Should.Throw<OptionsValidationException>(provider.GetRequiredService<IStartupValidator>().Validate);

        error.Failures.Count().ShouldBe(3);
        error.Failures.ElementAt(0).ShouldStartWith("FileRepoOptions.BaseDirectory is not set.");
        error.Failures.ElementAt(1).ShouldStartWith("FileRepoOptions.MinimumFormatVersion must be set");
        error.Failures.ElementAt(2).ShouldStartWith("FileRepoOptions.DeletedFileRemoval is not set.");
    }

    [TestMethod]
    public void AddFileRepo_WithALeftoverDeleteModeKey_StopsTheApplicationAtStart_NamingTheNewOption()
    {
        var configuration = Configuration(new() {
            ["Repo:BaseDirectory"] = new RepoOwnerTestHarness().BaseDirectory.PathDisplay,
            ["Repo:MinimumFormatVersion"] = "Latest",
            ["Repo:DeleteMode"] = "Immediate",
        });

        var services = new ServiceCollection().AddFileRepo(configuration.GetSection("Repo").Bind);
        services.Configure<FileRepoOptions>(o => o.DeletedFileRemoval = DeletedFileRemoval.AtCommit);

        using var provider = services.BuildServiceProvider();

        Should.Throw<TargetInvocationException>(provider.GetRequiredService<IStartupValidator>().Validate)
            .InnerException.ShouldBeOfType<NotSupportedException>().Message.ShouldStartWith("FileRepoOptions.DeleteMode is no longer supported");
    }

    [TestMethod]
    public async Task AddFileRepo_TheProviderDisposesTheRepository_WhichGivesTheLockUp()
    {
        var owners = new RepoOwnerTestHarness();

        var services = new ServiceCollection().AddFileRepo(o => {
            o.BaseDirectory = owners.BaseDirectory;
            o.MinimumFormatVersion = RepoFormatVersion.Latest;
            o.DeletedFileRemoval = DeletedFileRemoval.Manual;
            o.Housekeeping = HousekeepingSchedule.Manual;
            o.MinimumFreeSpace = 0;
        });

        FileRepo repo;

        await using (var provider = services.BuildServiceProvider())
        {
            repo = provider.GetRequiredService<FileRepo>();
            provider.GetRequiredService<IFileRepo>();
            provider.GetRequiredService<IReadOnlyFileRepo>();

            await repo.EnsureCreatedAsync(TestContext.CancellationToken);
            repo.Owner.IsLockHeld.ShouldBeTrue();
        }

        (repo.Owner.IsDisposed, repo.Owner.IsLockHeld).ShouldBe((true, false));
        await FileRepoTestHarness.ShouldOpenInAnotherInstanceAsync(owners);
    }

    private static IConfigurationRoot Configuration(Dictionary<string, string?> values) => new ConfigurationBuilder().AddInMemoryCollection(values).Build();
}
