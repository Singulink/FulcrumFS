using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace FulcrumFS;

// AddFileRepo: the options bound from configuration and set in code, checked when the application starts; one instance for the class and both
// interfaces; and the dispose of that instance by the service provider. AddReadOnlyFileRepo: the same for a read-only instance, which is registered
// as the class and the read-only interface alone, and is read-only whatever the configuration says.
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

    // AddReadOnlyFileRepo

    [TestMethod]
    public async Task AddReadOnlyFileRepo_RegistersOneReadOnlyInstance_AsTheClassAndTheReadOnlyInterface_ButNotAsIFileRepo()
    {
        var owners = new RepoOwnerTestHarness();
        FileId fileId;

        await using (var owner = await FileRepoTestHarness.CreateAsync(owners))
            fileId = FileRepoFetchTestHarness.CreateFile(owner);

        // The configuration says it is not read-only, and a configuration registered afterwards says so too: neither counts.
        var configuration = Configuration(new() {
            ["Repo:BaseDirectory"] = owners.BaseDirectory.PathDisplay,
            ["Repo:ReadOnly"] = "false",
        });

        var services = new ServiceCollection().AddReadOnlyFileRepo(configuration.GetSection("Repo").Bind);
        services.Configure<FileRepoOptions>(o => o.ReadOnly = false);

        FileRepo repo;

        await using (var provider = services.BuildServiceProvider())
        {
            provider.GetRequiredService<IStartupValidator>().Validate();

            repo = provider.GetRequiredService<FileRepo>();
            provider.GetRequiredService<IReadOnlyFileRepo>().ShouldBeSameAs(repo);
            provider.GetService<IFileRepo>().ShouldBeNull();

            (repo.IsReadOnly, repo.Options.IsFrozen).ShouldBe((true, true));
            repo.Options.ShouldBeSameAs(provider.GetRequiredService<IOptions<FileRepoOptions>>().Value);

            // It reads without the lock, which an owner takes beside it.
            (await repo.GetAsync(fileId, TestContext.CancellationToken)).FileId.ShouldBe(fileId);
            await FileRepoTestHarness.ShouldOpenInAnotherInstanceAsync(owners);
        }

        // The provider disposed it.
        await Should.ThrowAsync<ObjectDisposedException>(async () => await repo.GetAsync(fileId, TestContext.CancellationToken));
    }

    // The two share the FileRepo and its options: the read-only registration would make the other's repository read-only without a word.
    [TestMethod]
    public void AddFileRepo_AndAddReadOnlyFileRepo_OnOneCollection_TheSecondIsRefused_InEitherOrder()
    {
        const string Message =
            "AddFileRepo and AddReadOnlyFileRepo cannot both be called on one service collection: they register the same FileRepo with the same " +
            "options. Call one of them.";

        var owned = new ServiceCollection().AddFileRepo();
        Should.Throw<InvalidOperationException>(() => owned.AddReadOnlyFileRepo()).Message.ShouldBe(Message);
        owned.AddFileRepo();

        var readOnly = new ServiceCollection().AddReadOnlyFileRepo();
        Should.Throw<InvalidOperationException>(() => readOnly.AddFileRepo()).Message.ShouldBe(Message);
        readOnly.AddReadOnlyFileRepo();

        // A repository interface that the application registers itself, as one that reaches a repository elsewhere, is no concern of either.
        new ServiceCollection().AddSingleton(Substitute()).AddReadOnlyFileRepo().Count(s => s.ServiceType == typeof(IFileRepo)).ShouldBe(1);

        static IFileRepo Substitute() => FileRepo.OpenReadOnly(DirectoryPath.GetAppBase().CombineDirectory("NoRepositoryHere"));
    }

    [TestMethod]
    public void AddReadOnlyFileRepo_CalledTwice_KeepsOneRegistrationOfEach_AndNeedsOnlyTheBaseDirectory()
    {
        var owners = new RepoOwnerTestHarness();
        var services = new ServiceCollection();

        services.AddReadOnlyFileRepo();
        services.AddReadOnlyFileRepo(o => o.BaseDirectory = owners.BaseDirectory);

        services.Count(s => s.ServiceType == typeof(FileRepo)).ShouldBe(1);
        services.Count(s => s.ServiceType == typeof(IReadOnlyFileRepo)).ShouldBe(1);
        services.Count(s => s.ServiceType == typeof(IFileRepo)).ShouldBe(0);
        services.Count(s => s.ServiceType == typeof(IValidateOptions<FileRepoOptions>)).ShouldBe(1);

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IStartupValidator>().Validate();

        var options = provider.GetRequiredService<IOptions<FileRepoOptions>>().Value;
        (options.BaseDirectory, options.ReadOnly, options.MinimumFormatVersion, options.DeletedFileRemoval)
            .ShouldBe((owners.BaseDirectory, true, RepoFormatVersion.Unspecified, null));
    }

    [TestMethod]
    public void AddReadOnlyFileRepo_WithoutABaseDirectory_StopsTheApplicationAtStart_WithThatProblemAlone()
    {
        using var provider = new ServiceCollection().AddReadOnlyFileRepo().BuildServiceProvider();

        var error = Should.Throw<OptionsValidationException>(provider.GetRequiredService<IStartupValidator>().Validate);

        error.OptionsType.ShouldBe(typeof(FileRepoOptions));
        error.Failures.ShouldHaveSingleItem().ShouldStartWith("FileRepoOptions.BaseDirectory is not set.");
    }

    [TestMethod]
    public void AddReadOnlyFileRepo_WithALeftoverMinimumFormatVersionOfVersion2_StopsTheApplicationAtStart_SayingToRemoveIt()
    {
        var configuration = Configuration(new() {
            ["Repo:BaseDirectory"] = new RepoOwnerTestHarness().BaseDirectory.PathDisplay,
            ["Repo:MinimumFormatVersion"] = "Version2",
        });

        using var provider = new ServiceCollection().AddReadOnlyFileRepo(configuration.GetSection("Repo").Bind).BuildServiceProvider();

        Should.Throw<TargetInvocationException>(provider.GetRequiredService<IStartupValidator>().Validate)
            .InnerException.ShouldBeOfType<ArgumentOutOfRangeException>().Message
            .ShouldContain("A read-only instance does not use this option: remove it there.");
    }

    private static IConfigurationRoot Configuration(Dictionary<string, string?> values) => new ConfigurationBuilder().AddInMemoryCollection(values).Build();
}
