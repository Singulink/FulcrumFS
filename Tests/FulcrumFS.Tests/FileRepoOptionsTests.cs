using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using FulcrumFS.Journal;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace FulcrumFS;

[PrefixTestClass]
public sealed class FileRepoOptionsTests
{
    private const string BaseDirectoryNotSet = "FileRepoOptions.BaseDirectory is not set. It is required, and has no default.";

    private const string FormatVersionNotSet =
        "FileRepoOptions.MinimumFormatVersion must be set to Version3 or Latest. Either one upgrades a repository of format version 1 or 2 in place when it " +
        "is opened, after which FulcrumFS 2.x cannot open it; FileRepo.DryRunUpgrade reports what the upgrade would do without changing anything.";

    private const string RemovalNotSet =
        "FileRepoOptions.DeletedFileRemoval is not set. It is required, has no default, and is set in code: DeletedFileRemoval.After(delay), " +
        "OnceBackedUp(getLastBackupStart), AtCommit or Manual.";

    private const string Frozen = "The FileRepoOptions are in use by a FileRepo, so they can no longer be changed.";

    private const string DeleteModeReplaced =
        "FileRepoOptions.DeleteMode is no longer supported: remove it, from the configuration as well, and set FileRepoOptions.DeletedFileRemoval in code " +
        "to DeletedFileRemoval.After(delay), OnceBackedUp(getLastBackupStart), AtCommit or Manual.";

    private static readonly IAbsoluteDirectoryPath _appDir = DirectoryPath.GetAppBase();

    private static int _counter;

    public required TestContext TestContext { get; set; }

    // ---------------------------------------------------------------------------------------------------------------
    // Defaults and constructors
    // ---------------------------------------------------------------------------------------------------------------

    [TestMethod]
    public void New_RequiredOptionsReadAsUnset_EveryOtherOptionHasItsDefault()
    {
        // Options bound from configuration are created without the required members, as here.
        var options = Activator.CreateInstance<FileRepoOptions>();

        options.BaseDirectory.ShouldBeNull();
        options.MinimumFormatVersion.ShouldBe(RepoFormatVersion.Unspecified);
        options.DeletedFileRemoval.ShouldBeNull();

        options.ReadOnly.ShouldBeFalse();
        options.FileIdMode.ShouldBe(FileIdMode.Secure);
        options.Housekeeping.Interval.ShouldBe(TimeSpan.FromMinutes(15));
        options.HealthCheckInterval.ShouldBe(TimeSpan.FromSeconds(15));
        options.MaxAccessWaitOrRetryTime.ShouldBe(TimeSpan.FromSeconds(8));
        options.MaxDatabaseCommitTime.ShouldBe(TimeSpan.FromMinutes(30));
        options.MaxTransactionIdleTime.ShouldBe(TimeSpan.FromHours(24));
        options.MinimumFreeSpace.ShouldBe(256L * 1024 * 1024);
        options.IsDefiniteDatabaseCommitFailure.ShouldBeNull();
        options.IndeterminateFileResolver.ShouldBeNull();
        options.IsFrozen.ShouldBeFalse();

        // The default schedule of every instance is the same.
        Activator.CreateInstance<FileRepoOptions>().Housekeeping.ToString().ShouldBe(options.Housekeeping.ToString());
    }

    [TestMethod]
    [DataRow(RepoFormatVersion.Version3)]
    [DataRow(RepoFormatVersion.Latest)]
    public void Constructor_SetsTheRequiredOptions_AndLeavesTheOthersAtTheirDefaults(RepoFormatVersion formatVersion)
    {
        var repoDir = NewRepoDir();
        var options = new FileRepoOptions(repoDir, formatVersion, DeletedFileRemoval.AtCommit);

        options.BaseDirectory.ShouldBe(repoDir);
        options.MinimumFormatVersion.ShouldBe(formatVersion);
        options.DeletedFileRemoval.ShouldBeSameAs(DeletedFileRemoval.AtCommit);

        options.ReadOnly.ShouldBeFalse();
        options.FileIdMode.ShouldBe(FileIdMode.Secure);
        options.Housekeeping.Interval.ShouldBe(TimeSpan.FromMinutes(15));
        options.IsFrozen.ShouldBeFalse();
        options.Validate();

        // An object initializer sets the same three.
        var initialized = new FileRepoOptions {
            BaseDirectory = repoDir,
            MinimumFormatVersion = formatVersion,
            DeletedFileRemoval = DeletedFileRemoval.Manual,
        };

        initialized.Validate();
        initialized.DeletedFileRemoval.ShouldBeSameAs(DeletedFileRemoval.Manual);
    }

    [TestMethod]
    public void Constructor_RejectsEachBadArgument_NamingTheParameter()
    {
        var repoDir = NewRepoDir();

        Should.Throw<ArgumentNullException>(() => new FileRepoOptions(null!, RepoFormatVersion.Version3, DeletedFileRemoval.Manual))
            .ParamName.ShouldBe("baseDirectory");
        Should.Throw<ArgumentNullException>(() => new FileRepoOptions(repoDir, RepoFormatVersion.Version3, null!)).ParamName.ShouldBe("deletedFileRemoval");

        RepoFormatVersion[] versions = [RepoFormatVersion.Unspecified, RepoFormatVersion.Version1, RepoFormatVersion.Version2, (RepoFormatVersion)4];

        foreach (var version in versions)
        {
            Should.Throw<ArgumentOutOfRangeException>(() => new FileRepoOptions(repoDir, version, DeletedFileRemoval.Manual))
                .ParamName.ShouldBe("minimumFormatVersion");
        }

        foreach (var (name, _) in UnfriendlyNames)
        {
            var dir = _appDir.CombineDirectory(name, PathOptions.None);
            Should.Throw<ArgumentException>(() => new FileRepoOptions(dir, RepoFormatVersion.Version3, DeletedFileRemoval.Manual))
                .ParamName.ShouldBe("baseDirectory");
        }
    }

    [TestMethod]
    public void Sealed_RequiredReferenceOptionsAreAnnotatedAsNullWhileUnset_AndTakeNoNull()
    {
        typeof(FileRepoOptions).IsSealed.ShouldBeTrue();

        foreach (string name in (string[])[nameof(FileRepoOptions.BaseDirectory), nameof(FileRepoOptions.DeletedFileRemoval)])
        {
            var property = typeof(FileRepoOptions).GetProperty(name).ShouldNotBeNull();
            var info = new NullabilityInfoContext().Create(property);
            info.ReadState.ShouldBe(NullabilityState.Nullable);
            info.WriteState.ShouldBe(NullabilityState.NotNull);
        }

        var options = Activator.CreateInstance<FileRepoOptions>();
        Should.Throw<ArgumentNullException>(() => options.BaseDirectory = null!).ParamName.ShouldBe("value");
        Should.Throw<ArgumentNullException>(() => options.DeletedFileRemoval = null!).ParamName.ShouldBe("value");
        Should.Throw<ArgumentNullException>(() => options.Housekeeping = null!).ParamName.ShouldBe("value");
        options.BaseDirectory.ShouldBeNull();
        options.DeletedFileRemoval.ShouldBeNull();
        options.Housekeeping.ShouldNotBeNull();
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Ranges
    // ---------------------------------------------------------------------------------------------------------------

    [TestMethod]
    [DataRow(nameof(FileRepoOptions.HealthCheckInterval), 1, 24 * 60 * 60)]
    [DataRow(nameof(FileRepoOptions.MaxAccessWaitOrRetryTime), 1, 60)]
    [DataRow(nameof(FileRepoOptions.MaxDatabaseCommitTime), 1, 7 * 24 * 60 * 60)]
    [DataRow(nameof(FileRepoOptions.MaxTransactionIdleTime), 60, 7 * 24 * 60 * 60)]
    public void TimeOptions_TakeBothEndsOfTheirRange_AndRejectJustOutsideIt(string name, int minSeconds, int maxSeconds)
    {
        var (get, set) = TimeOption(name);
        var min = TimeSpan.FromSeconds(minSeconds);
        var max = TimeSpan.FromSeconds(maxSeconds);

        var options = Activator.CreateInstance<FileRepoOptions>();
        var before = get(options);

        foreach (var value in (TimeSpan[])[min - TimeSpan.FromTicks(1), max + TimeSpan.FromTicks(1), TimeSpan.Zero, -min, TimeSpan.MaxValue])
        {
            var ex = Should.Throw<ArgumentOutOfRangeException>(() => set(options, value));

            // The message names the option, which is all that says which key of a configuration was wrong.
            (ex.ParamName, ex.ActualValue).ShouldBe(("value", value));
            ex.Message.ShouldStartWith($"FileRepoOptions.{name} must be between {(minSeconds is 60 ? "1 minute" : "1 second")} and ");
        }

        // A rejected value leaves the option as it was.
        get(options).ShouldBe(before);

        set(options, min);
        get(options).ShouldBe(min);

        set(options, max);
        get(options).ShouldBe(max);
    }

    [TestMethod]
    public void MinimumFreeSpace_TakesZeroAndAnyPositiveValue_AndRejectsANegativeOne()
    {
        var options = Activator.CreateInstance<FileRepoOptions>();

        Should.Throw<ArgumentOutOfRangeException>(() => options.MinimumFreeSpace = -1).ParamName.ShouldBe("value");
        Should.Throw<ArgumentOutOfRangeException>(() => options.MinimumFreeSpace = long.MinValue);
        options.MinimumFreeSpace.ShouldBe(256L * 1024 * 1024);

        options.MinimumFreeSpace = 0;
        options.MinimumFreeSpace.ShouldBe(0);

        options.MinimumFreeSpace = long.MaxValue;
        options.MinimumFreeSpace.ShouldBe(long.MaxValue);
    }

    [TestMethod]
    public void FileIdMode_TakesEachDefinedMode_AndRejectsAnUndefinedOne()
    {
        var options = Activator.CreateInstance<FileRepoOptions>();

        Should.Throw<ArgumentOutOfRangeException>(() => options.FileIdMode = (FileIdMode)2);
        options.FileIdMode.ShouldBe(FileIdMode.Secure);

        options.FileIdMode = FileIdMode.Sequential;
        options.FileIdMode.ShouldBe(FileIdMode.Sequential);

        options.FileIdMode = FileIdMode.Secure;
        options.FileIdMode.ShouldBe(FileIdMode.Secure);
    }

    [TestMethod]
    public void OptionsSetInCode_TakeEachShape()
    {
        var options = Activator.CreateInstance<FileRepoOptions>();
        Func<CancellationToken, ValueTask<DateTimeOffset?>> lastBackup = _ => ValueTask.FromResult<DateTimeOffset?>(null);
        Func<Exception, bool> classifier = _ => false;
        var resolver = IndeterminateFileResolver.Create((_, _) => ValueTask.FromResult(IndeterminateResolution.Keep));

        DeletedFileRemoval[] removals = [
            DeletedFileRemoval.After(TimeSpan.FromDays(7)),
            DeletedFileRemoval.OnceBackedUp(lastBackup),
            DeletedFileRemoval.AtCommit,
            DeletedFileRemoval.Manual,
        ];

        foreach (var removal in removals)
        {
            options.DeletedFileRemoval = removal;
            options.DeletedFileRemoval.ShouldBeSameAs(removal);
        }

        options.Housekeeping = HousekeepingSchedule.Manual;
        options.Housekeeping.ShouldBeSameAs(HousekeepingSchedule.Manual);

        var every = HousekeepingSchedule.Every(TimeSpan.FromDays(7));
        options.Housekeeping = every;
        options.Housekeeping.ShouldBeSameAs(every);

        options.IsDefiniteDatabaseCommitFailure = classifier;
        options.IsDefiniteDatabaseCommitFailure.ShouldBeSameAs(classifier);
        options.IsDefiniteDatabaseCommitFailure = null;
        options.IsDefiniteDatabaseCommitFailure.ShouldBeNull();

        options.IndeterminateFileResolver = resolver;
        options.IndeterminateFileResolver.ShouldBeSameAs(resolver);
        options.IndeterminateFileResolver = null;
        options.IndeterminateFileResolver.ShouldBeNull();

        options.ReadOnly = true;
        options.ReadOnly.ShouldBeTrue();
    }

    [TestMethod]
    public void BaseDirectory_UnfriendlyNamesAreRejected_FriendlyAccepted()
    {
        var friendly = NewRepoDir();
        var options = new FileRepoOptions(friendly, RepoFormatVersion.Version3, DeletedFileRemoval.Manual);

        foreach (var (name, error) in UnfriendlyNames)
        {
            var dir = _appDir.CombineDirectory(name, PathOptions.None);
            string message = $"FileRepoOptions.BaseDirectory '{dir.PathDisplay}' must be a path with friendly names: {error}";

            var ex = Should.Throw<ArgumentException>(() => options.BaseDirectory = dir);
            ex.ParamName.ShouldBe("value");
            ex.Message.ShouldStartWith(message);

            ex = Should.Throw<ArgumentException>(() => new FileRepoOptions(dir, RepoFormatVersion.Version3, DeletedFileRemoval.Manual));
            ex.ParamName.ShouldBe("baseDirectory");
            ex.Message.ShouldStartWith(message);
        }

        // A rejected value leaves the options as they were.
        options.BaseDirectory.ShouldBe(friendly);

        var other = NewRepoDir();
        options.BaseDirectory = other;
        options.BaseDirectory.ShouldBe(other);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // The minimum format version
    // ---------------------------------------------------------------------------------------------------------------

    [TestMethod]
    public void RepoFormatVersion_Version3IsTheLastVersion_TheOneTheInfoFileSupports_AndLatestOrdersAboveIt()
    {
        ((int)RepoFormatVersion.Version3).ShouldBe(3);
        Enum.GetValues<RepoFormatVersion>().ShouldBe(
            [RepoFormatVersion.Unspecified, RepoFormatVersion.Version1, RepoFormatVersion.Version2, RepoFormatVersion.Version3, RepoFormatVersion.Latest]);
        Enum.GetValues<RepoFormatVersion>().Max().ShouldBe(RepoFormatVersion.Latest);

        InfoFile.SupportedVersion.ShouldBe((int)RepoFormatVersion.Version3);
    }

    [TestMethod]
    [DataRow(RepoFormatVersion.Version3)]
    [DataRow(RepoFormatVersion.Latest)]
    public void MinimumFormatVersion_TakesVersion3AndLatest(RepoFormatVersion formatVersion)
    {
        var options = Activator.CreateInstance<FileRepoOptions>();

        options.MinimumFormatVersion = formatVersion;
        options.MinimumFormatVersion.ShouldBe(formatVersion);

        var other = formatVersion is RepoFormatVersion.Version3 ? RepoFormatVersion.Latest : RepoFormatVersion.Version3;
        options.MinimumFormatVersion = other;
        options.MinimumFormatVersion.ShouldBe(other);
    }

    [TestMethod]
    [DataRow(RepoFormatVersion.Version1)]
    [DataRow(RepoFormatVersion.Version2)]
    public void MinimumFormatVersion_EarlierVersionsAreRejected_WithAMessageThatSaysWhatToDo(RepoFormatVersion formatVersion)
    {
        string message =
            $"FileRepoOptions.MinimumFormatVersion cannot be {formatVersion}. This version of FulcrumFS creates repositories of format version 3, " +
            "and opens a repository of format version 1 or 2 with full access only by upgrading it to format version 3 in place, after which " +
            "FulcrumFS 2.x cannot open it. Set it to Version3 or Latest to allow that upgrade, or keep using FulcrumFS 2.x for a repository that " +
            "has to stay at its format version.";

        var unset = Activator.CreateInstance<FileRepoOptions>();
        var ex = Should.Throw<ArgumentOutOfRangeException>(() => unset.MinimumFormatVersion = formatVersion);
        ex.ParamName.ShouldBe("value");
        ex.ActualValue.ShouldBe(formatVersion);
        ex.Message.ShouldStartWith(message);
        ex.Message.ShouldContain("A read-only instance does not use this option: remove it there.");
        unset.MinimumFormatVersion.ShouldBe(RepoFormatVersion.Unspecified);

        var set = new FileRepoOptions(NewRepoDir(), RepoFormatVersion.Latest, DeletedFileRemoval.Manual);
        Should.Throw<ArgumentOutOfRangeException>(() => set.MinimumFormatVersion = formatVersion).Message.ShouldStartWith(message);
        set.MinimumFormatVersion.ShouldBe(RepoFormatVersion.Latest);

        Should.Throw<ArgumentOutOfRangeException>(() => new FileRepoOptions(NewRepoDir(), formatVersion, DeletedFileRemoval.Manual))
            .Message.ShouldStartWith(message);
    }

    [TestMethod]
    public void MinimumFormatVersion_UnspecifiedAndUndefinedValuesAreRejected_ExceptAsTheValueItAlreadyHas()
    {
        var unset = Activator.CreateInstance<FileRepoOptions>();

        // A configuration binder writes back the value it read for a missing key, which leaves the version not set.
        unset.MinimumFormatVersion = RepoFormatVersion.Unspecified;
        unset.MinimumFormatVersion.ShouldBe(RepoFormatVersion.Unspecified);

        var options = new FileRepoOptions(NewRepoDir(), RepoFormatVersion.Version3, DeletedFileRemoval.Manual);

        // So does it for one that is set.
        options.MinimumFormatVersion = RepoFormatVersion.Version3;
        options.MinimumFormatVersion.ShouldBe(RepoFormatVersion.Version3);

        foreach (var version in (RepoFormatVersion[])[RepoFormatVersion.Unspecified, (RepoFormatVersion)4, (RepoFormatVersion)(-1)])
        {
            var ex = Should.Throw<ArgumentOutOfRangeException>(() => options.MinimumFormatVersion = version);
            ex.ParamName.ShouldBe("value");
            ex.Message.ShouldStartWith("FileRepoOptions.MinimumFormatVersion must be Version3 or Latest.");

            if (version is not RepoFormatVersion.Unspecified)
                Should.Throw<ArgumentOutOfRangeException>(() => unset.MinimumFormatVersion = version);
        }

        options.MinimumFormatVersion.ShouldBe(RepoFormatVersion.Version3);
        unset.MinimumFormatVersion.ShouldBe(RepoFormatVersion.Unspecified);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // The obsolete delete mode
    // ---------------------------------------------------------------------------------------------------------------

    [TestMethod]
    public void DeleteMode_IsHiddenAndObsoleteAsAWarning()
    {
        var property = typeof(FileRepoOptions).GetProperty("DeleteMode").ShouldNotBeNull();

        var obsolete = property.GetCustomAttribute<ObsoleteAttribute>().ShouldNotBeNull();
        obsolete.IsError.ShouldBeFalse();
        obsolete.Message.ShouldNotBeNull().ShouldContain("DeletedFileRemoval");

        property.GetCustomAttribute<EditorBrowsableAttribute>().ShouldNotBeNull().State.ShouldBe(EditorBrowsableState.Never);
    }

    [TestMethod]
    public void DeleteMode_ReadsAsNoMember_TakesThatValueBack_AndThrowsForEveryOther_NamingTheNewOption()
    {
#pragma warning disable CS0618 // Type or member is obsolete
        var options = Activator.CreateInstance<FileRepoOptions>();
        var read = options.DeleteMode;
        Enum.IsDefined(read).ShouldBeFalse();

        // What a configuration binder writes back for a missing key.
        options.DeleteMode = read;
        options.DeleteMode.ShouldBe(read);

        foreach (var mode in (DeleteMode[])[.. Enum.GetValues<DeleteMode>(), (DeleteMode)42])
            Should.Throw<NotSupportedException>(() => options.DeleteMode = mode).Message.ShouldStartWith(DeleteModeReplaced);

        options.DeleteMode.ShouldBe(read);
#pragma warning restore CS0618
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Validation and freezing
    // ---------------------------------------------------------------------------------------------------------------

    [TestMethod]
    public void Validate_NothingSet_ListsTheThreeRequiredOptions_WithoutFreezing()
    {
        var options = Activator.CreateInstance<FileRepoOptions>();

        Should.Throw<InvalidOperationException>(options.Validate).Message.ShouldBe($"{BaseDirectoryNotSet} {FormatVersionNotSet} {RemovalNotSet}");
        options.GetProblems().ShouldBe([BaseDirectoryNotSet, FormatVersionNotSet, RemovalNotSet]);
        options.IsFrozen.ShouldBeFalse();

        // They can still be set, in any order, each taking its problem away.
        options.DeletedFileRemoval = DeletedFileRemoval.Manual;
        options.GetProblems().ShouldBe([BaseDirectoryNotSet, FormatVersionNotSet]);

        options.MinimumFormatVersion = RepoFormatVersion.Latest;
        Should.Throw<InvalidOperationException>(options.Validate).Message.ShouldBe(BaseDirectoryNotSet);

        options.BaseDirectory = NewRepoDir();
        options.GetProblems().ShouldBeEmpty();
        options.Validate();
        options.IsFrozen.ShouldBeFalse();
    }

    [TestMethod]
    public void Validate_EachRequiredOptionAlone_IsReportedAlone()
    {
        var noDirectory = Activator.CreateInstance<FileRepoOptions>();
        noDirectory.MinimumFormatVersion = RepoFormatVersion.Version3;
        noDirectory.DeletedFileRemoval = DeletedFileRemoval.Manual;
        Should.Throw<InvalidOperationException>(noDirectory.Validate).Message.ShouldBe(BaseDirectoryNotSet);

        var noVersion = Activator.CreateInstance<FileRepoOptions>();
        noVersion.BaseDirectory = NewRepoDir();
        noVersion.DeletedFileRemoval = DeletedFileRemoval.Manual;
        Should.Throw<InvalidOperationException>(noVersion.Validate).Message.ShouldBe(FormatVersionNotSet);

        var noRemoval = Activator.CreateInstance<FileRepoOptions>();
        noRemoval.BaseDirectory = NewRepoDir();
        noRemoval.MinimumFormatVersion = RepoFormatVersion.Version3;
        Should.Throw<InvalidOperationException>(noRemoval.Validate).Message.ShouldBe(RemovalNotSet);
    }

    [TestMethod]
    public void ReadOnly_NeedsOnlyTheBaseDirectory()
    {
        // From configuration: the two other required options are left unset.
        var options = Activator.CreateInstance<FileRepoOptions>();
        options.ReadOnly = true;

        Should.Throw<InvalidOperationException>(options.Validate).Message.ShouldBe(BaseDirectoryNotSet);
        options.GetProblems().ShouldBe([BaseDirectoryNotSet]);

        options.BaseDirectory = NewRepoDir();
        options.Validate();
        options.Freeze("options");

        options.IsFrozen.ShouldBeTrue();
        options.MinimumFormatVersion.ShouldBe(RepoFormatVersion.Unspecified);
        options.DeletedFileRemoval.ShouldBeNull();

        // In code, the constructor sets them all the same, and they are not read.
        var constructed = new FileRepoOptions(NewRepoDir(), RepoFormatVersion.Latest, DeletedFileRemoval.Manual) { ReadOnly = true };
        constructed.Validate();
    }

    [TestMethod]
    public void Freeze_ValidOptions_EverySetterThrows_NamingTheClass_AndTheValuesStay()
    {
        var repoDir = NewRepoDir();
        var options = new FileRepoOptions(repoDir, RepoFormatVersion.Version3, DeletedFileRemoval.AtCommit);

        options.Freeze("options");
        options.IsFrozen.ShouldBeTrue();
        options.Validate();

        Should.Throw<InvalidOperationException>(() => options.BaseDirectory = NewRepoDir()).Message.ShouldBe(Frozen);
        Should.Throw<InvalidOperationException>(() => options.MinimumFormatVersion = RepoFormatVersion.Latest).Message.ShouldBe(Frozen);
        Should.Throw<InvalidOperationException>(() => options.ReadOnly = true).Message.ShouldBe(Frozen);
        Should.Throw<InvalidOperationException>(() => options.FileIdMode = FileIdMode.Sequential).Message.ShouldBe(Frozen);
        Should.Throw<InvalidOperationException>(() => options.DeletedFileRemoval = DeletedFileRemoval.Manual).Message.ShouldBe(Frozen);
        Should.Throw<InvalidOperationException>(() => options.Housekeeping = HousekeepingSchedule.Manual).Message.ShouldBe(Frozen);
        Should.Throw<InvalidOperationException>(() => options.HealthCheckInterval = TimeSpan.FromSeconds(5)).Message.ShouldBe(Frozen);
        Should.Throw<InvalidOperationException>(() => options.MaxAccessWaitOrRetryTime = TimeSpan.FromSeconds(5)).Message.ShouldBe(Frozen);
        Should.Throw<InvalidOperationException>(() => options.MinimumFreeSpace = 0).Message.ShouldBe(Frozen);
        Should.Throw<InvalidOperationException>(() => options.MaxDatabaseCommitTime = TimeSpan.FromMinutes(5)).Message.ShouldBe(Frozen);
        Should.Throw<InvalidOperationException>(() => options.MaxTransactionIdleTime = TimeSpan.FromMinutes(5)).Message.ShouldBe(Frozen);
        Should.Throw<InvalidOperationException>(() => options.IsDefiniteDatabaseCommitFailure = _ => true).Message.ShouldBe(Frozen);
        Should.Throw<InvalidOperationException>(() => options.IndeterminateFileResolver = null).Message.ShouldBe(Frozen);

        // Writing back the value an option has throws as well, as any write does.
        Should.Throw<InvalidOperationException>(() => options.MinimumFormatVersion = RepoFormatVersion.Version3).Message.ShouldBe(Frozen);

#pragma warning disable CS0618 // Type or member is obsolete
        Should.Throw<InvalidOperationException>(() => options.DeleteMode = options.DeleteMode).Message.ShouldBe(Frozen);
        Should.Throw<NotSupportedException>(() => options.DeleteMode = DeleteMode.Immediate);
#pragma warning restore CS0618

        // Freezing again leaves them as they are.
        options.Freeze("other");
        options.BaseDirectory.ShouldBe(repoDir);
        options.MinimumFormatVersion.ShouldBe(RepoFormatVersion.Version3);
        options.DeletedFileRemoval.ShouldBeSameAs(DeletedFileRemoval.AtCommit);
        options.FileIdMode.ShouldBe(FileIdMode.Secure);
    }

    [TestMethod]
    public void Freeze_InvalidOptions_ThrowsNamingTheParameter_ListingEveryProblem_WithoutFreezing()
    {
        var options = Activator.CreateInstance<FileRepoOptions>();

        var ex = Should.Throw<ArgumentException>(() => options.Freeze("options"));
        ex.ParamName.ShouldBe("options");
        ex.Message.ShouldStartWith($"{BaseDirectoryNotSet} {FormatVersionNotSet} {RemovalNotSet}");
        options.IsFrozen.ShouldBeFalse();

        options.BaseDirectory = NewRepoDir();
        options.MinimumFormatVersion = RepoFormatVersion.Version3;

        ex = Should.Throw<ArgumentException>(() => options.Freeze("options"));
        ex.Message.ShouldStartWith(RemovalNotSet);
        ex.Message.ShouldNotContain("BaseDirectory");
        options.IsFrozen.ShouldBeFalse();

        options.DeletedFileRemoval = DeletedFileRemoval.Manual;
        options.Freeze("options");
        options.IsFrozen.ShouldBeTrue();
    }

    // ---------------------------------------------------------------------------------------------------------------
    // The validator
    // ---------------------------------------------------------------------------------------------------------------

    [TestMethod]
    public void Validator_ReportsEveryProblem_OfOptionsOfEveryName()
    {
        var validator = new FileRepoOptionsValidator();

        var result = validator.Validate("Media", Activator.CreateInstance<FileRepoOptions>());
        result.Failed.ShouldBeTrue();
        result.Failures.ShouldBe([BaseDirectoryNotSet, FormatVersionNotSet, RemovalNotSet]);

        var readOnly = Activator.CreateInstance<FileRepoOptions>();
        readOnly.ReadOnly = true;
        validator.Validate(null, readOnly).Failures.ShouldBe([BaseDirectoryNotSet]);

        readOnly.BaseDirectory = NewRepoDir();
        validator.Validate(null, readOnly).Succeeded.ShouldBeTrue();

        var valid = new FileRepoOptions(NewRepoDir(), RepoFormatVersion.Version3, DeletedFileRemoval.Manual);
        validator.Validate(Options.DefaultName, valid).Succeeded.ShouldBeTrue();
    }

    [TestMethod]
    public void Validator_InTheOptionsSystem_StartupFailsUntilTheRemovalRuleIsSetInCode()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> {
                ["Repo:BaseDirectory"] = NewRepoDir().PathDisplay,
                ["Repo:MinimumFormatVersion"] = "Latest",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddOptions<FileRepoOptions>().Configure(configuration.GetSection("Repo").Bind).ValidateOnStart();
        services.AddSingleton<IValidateOptions<FileRepoOptions>, FileRepoOptionsValidator>();

        using (var provider = services.BuildServiceProvider())
        {
            var ex = Should.Throw<OptionsValidationException>(provider.GetRequiredService<IStartupValidator>().Validate);
            ex.OptionsType.ShouldBe(typeof(FileRepoOptions));
            ex.Failures.ShouldBe([RemovalNotSet]);
        }

        services.Configure<FileRepoOptions>(o => o.DeletedFileRemoval = DeletedFileRemoval.After(TimeSpan.FromDays(7)));

        using (var provider = services.BuildServiceProvider())
        {
            provider.GetRequiredService<IStartupValidator>().Validate();

            var options = provider.GetRequiredService<IOptions<FileRepoOptions>>().Value;
            options.MinimumFormatVersion.ShouldBe(RepoFormatVersion.Latest);
            options.DeletedFileRemoval.ShouldNotBeNull().ToString().ShouldBe("After(7.00:00:00)");
            options.IsFrozen.ShouldBeFalse();
        }
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Configuration binding
    // ---------------------------------------------------------------------------------------------------------------

    [TestMethod]
    public void Binding_AFullSection_SetsEveryOptionThatCanBeBound()
    {
        var repoDir = NewRepoDir();

        var configuration = Configuration(new() {
            ["Repo:BaseDirectory"] = repoDir.PathDisplay,
            ["Repo:MinimumFormatVersion"] = "Version3",
            ["Repo:ReadOnly"] = "false",
            ["Repo:FileIdMode"] = "Sequential",
            ["Repo:HealthCheckInterval"] = "00:00:30",
            ["Repo:MaxAccessWaitOrRetryTime"] = "00:00:20",
            ["Repo:MaxDatabaseCommitTime"] = "02:00:00",
            ["Repo:MaxTransactionIdleTime"] = "2.00:00:00",
            ["Repo:MinimumFreeSpace"] = "1048576",
        });

        var options = configuration.GetSection("Repo").Get<FileRepoOptions>().ShouldNotBeNull();

        options.BaseDirectory.ShouldBe(repoDir);
        options.MinimumFormatVersion.ShouldBe(RepoFormatVersion.Version3);
        options.ReadOnly.ShouldBeFalse();
        options.FileIdMode.ShouldBe(FileIdMode.Sequential);
        options.HealthCheckInterval.ShouldBe(TimeSpan.FromSeconds(30));
        options.MaxAccessWaitOrRetryTime.ShouldBe(TimeSpan.FromSeconds(20));
        options.MaxDatabaseCommitTime.ShouldBe(TimeSpan.FromHours(2));
        options.MaxTransactionIdleTime.ShouldBe(TimeSpan.FromDays(2));
        options.MinimumFreeSpace.ShouldBe(1048576);

        // The removal rule comes from code.
        Should.Throw<InvalidOperationException>(options.Validate).Message.ShouldBe(RemovalNotSet);
        options.DeletedFileRemoval = DeletedFileRemoval.Manual;
        options.Validate();

        // The version by its number, and the other value it takes.
        configuration["Repo:MinimumFormatVersion"] = "3";
        configuration.GetSection("Repo").Get<FileRepoOptions>().ShouldNotBeNull().MinimumFormatVersion.ShouldBe(RepoFormatVersion.Version3);

        configuration["Repo:MinimumFormatVersion"] = "Latest";
        configuration.GetSection("Repo").Get<FileRepoOptions>().ShouldNotBeNull().MinimumFormatVersion.ShouldBe(RepoFormatVersion.Latest);
    }

    [TestMethod]
    public void Binding_MissingKeys_LeaveTheDefaults_AndTheRequiredOptionsUnset()
    {
        var configuration = Configuration(new() { ["Repo:HealthCheckInterval"] = "00:00:30" });

        // Binding reads the getters of the keys that are missing and writes the values back, which must not throw.
        var options = configuration.GetSection("Repo").Get<FileRepoOptions>().ShouldNotBeNull();
        options.HealthCheckInterval.ShouldBe(TimeSpan.FromSeconds(30));
        options.BaseDirectory.ShouldBeNull();
        options.MinimumFormatVersion.ShouldBe(RepoFormatVersion.Unspecified);
        options.DeletedFileRemoval.ShouldBeNull();
        options.FileIdMode.ShouldBe(FileIdMode.Secure);
        options.MaxAccessWaitOrRetryTime.ShouldBe(TimeSpan.FromSeconds(8));
        options.MaxDatabaseCommitTime.ShouldBe(TimeSpan.FromMinutes(30));
        options.MaxTransactionIdleTime.ShouldBe(TimeSpan.FromHours(24));
        options.MinimumFreeSpace.ShouldBe(256L * 1024 * 1024);
        options.Housekeeping.Interval.ShouldBe(TimeSpan.FromMinutes(15));

        Should.Throw<InvalidOperationException>(options.Validate).Message.ShouldBe($"{BaseDirectoryNotSet} {FormatVersionNotSet} {RemovalNotSet}");

        // Binding again, and binding a section that does not exist, change nothing.
        options.MinimumFormatVersion = RepoFormatVersion.Version3;
        configuration.GetSection("Repo").Bind(options);
        configuration.GetSection("None").Bind(options);
        options.MinimumFormatVersion.ShouldBe(RepoFormatVersion.Version3);
        options.HealthCheckInterval.ShouldBe(TimeSpan.FromSeconds(30));
    }

    [TestMethod]
    public void Binding_ALeftoverDeleteModeKey_Throws_NamingTheNewOption()
    {
        var configuration = Configuration(new() {
            ["Repo:BaseDirectory"] = NewRepoDir().PathDisplay,
            ["Repo:MinimumFormatVersion"] = "Latest",
            ["Repo:DeleteMode"] = "Immediate",
        });

        var ex = Should.Throw<TargetInvocationException>(() => configuration.GetSection("Repo").Get<FileRepoOptions>());
        ex.InnerException.ShouldBeOfType<NotSupportedException>().Message.ShouldStartWith(DeleteModeReplaced);

        var options = Activator.CreateInstance<FileRepoOptions>();
        ex = Should.Throw<TargetInvocationException>(() => configuration.GetSection("Repo").Bind(options));
        ex.InnerException.ShouldBeOfType<NotSupportedException>();

        // Every value of the version 2 option throws, the default one included.
        configuration["Repo:DeleteMode"] = "DeferredUntilClean";
        Should.Throw<TargetInvocationException>(() => configuration.GetSection("Repo").Get<FileRepoOptions>())
            .InnerException.ShouldBeOfType<NotSupportedException>();
    }

    [TestMethod]
    public void Binding_ALeftoverMarkerFileLoggingKey_IsIgnored()
    {
        var repoDir = NewRepoDir();

        var configuration = Configuration(new() {
            ["Repo:BaseDirectory"] = repoDir.PathDisplay,
            ["Repo:MinimumFormatVersion"] = "Latest",
            ["Repo:MarkerFileLogging"] = "None",
        });

        var options = configuration.GetSection("Repo").Get<FileRepoOptions>().ShouldNotBeNull();
        options.BaseDirectory.ShouldBe(repoDir);
        options.MinimumFormatVersion.ShouldBe(RepoFormatVersion.Latest);
        typeof(FileRepoOptions).GetProperty("MarkerFileLogging").ShouldBeNull();
    }

    [TestMethod]
    [DataRow("Version1")]
    [DataRow("Version2")]
    [DataRow("4")]
    public void Binding_AVersionTheOptionDoesNotTake_Throws(string value)
    {
        var configuration = Configuration(new() { ["Repo:MinimumFormatVersion"] = value });

        var ex = Should.Throw<TargetInvocationException>(() => configuration.GetSection("Repo").Get<FileRepoOptions>());
        ex.InnerException.ShouldBeOfType<ArgumentOutOfRangeException>().ParamName.ShouldBe("value");
    }

    [TestMethod]
    public void Binding_AValueOutOfRange_Throws()
    {
        var configuration = Configuration(new() { ["Repo:MaxDatabaseCommitTime"] = "8.00:00:00" });

        var ex = Should.Throw<TargetInvocationException>(() => configuration.GetSection("Repo").Get<FileRepoOptions>());
        ex.InnerException.ShouldBeOfType<ArgumentOutOfRangeException>();
    }

    [TestMethod]
    public void Binding_OptionsSetInCode_AreNotSetByAValue_AndASectionUnderAnUnsetOneThrows()
    {
        var configuration = Configuration(new() {
            ["Repo:DeletedFileRemoval"] = "AtCommit",
            ["Repo:Housekeeping"] = "Manual",
            ["Repo:IsDefiniteDatabaseCommitFailure"] = "true",
            ["Repo:IndeterminateFileResolver"] = "MyResolver",
        });

        // A value is ignored.
        var options = configuration.GetSection("Repo").Get<FileRepoOptions>().ShouldNotBeNull();
        options.DeletedFileRemoval.ShouldBeNull();
        options.Housekeeping.Interval.ShouldBe(TimeSpan.FromMinutes(15));
        options.IsDefiniteDatabaseCommitFailure.ShouldBeNull();
        options.IndeterminateFileResolver.ShouldBeNull();

        // The backup services have no setter, and a method sets them: whatever is under their name is ignored.
        configuration = Configuration(new() { ["Repo:BackupServices:TargetProvider"] = "MyProvider" });
        configuration.GetSection("Repo").Get<FileRepoOptions>().ShouldNotBeNull().BackupServices.ShouldBeNull();

        // A section under the schedule, which has a value, binds nothing into it.
        configuration = Configuration(new() { ["Repo:Housekeeping:Interval"] = "00:05:00" });
        configuration.GetSection("Repo").Get<FileRepoOptions>().ShouldNotBeNull().Housekeeping.Interval.ShouldBe(TimeSpan.FromMinutes(15));

        // A section under one that is not set fails: the binder cannot create it.
        string[] keys = ["Repo:DeletedFileRemoval:Kind", "Repo:IndeterminateFileResolver:MaxBlockSize", "Repo:IsDefiniteDatabaseCommitFailure:Method"];

        foreach (string key in keys)
        {
            configuration = Configuration(new() { [key] = "1" });
            Should.Throw<InvalidOperationException>(() => configuration.GetSection("Repo").Get<FileRepoOptions>());
        }
    }

    [TestMethod]
    public void Binding_OverOptionsSetInCode_KeepsWhatCodeSet()
    {
        var removal = DeletedFileRemoval.After(TimeSpan.FromDays(3));
        var schedule = HousekeepingSchedule.Every(TimeSpan.FromHours(1));
        Func<Exception, bool> classifier = _ => false;
        var resolver = IndeterminateFileResolver.Create((_, _) => ValueTask.FromResult(IndeterminateResolution.Keep));

        var options = Activator.CreateInstance<FileRepoOptions>();
        options.DeletedFileRemoval = removal;
        options.Housekeeping = schedule;
        options.IsDefiniteDatabaseCommitFailure = classifier;
        options.IndeterminateFileResolver = resolver;

        var configuration = Configuration(new() {
            ["Repo:BaseDirectory"] = NewRepoDir().PathDisplay,
            ["Repo:MinimumFormatVersion"] = "Latest",
            ["Repo:DeletedFileRemoval"] = "AtCommit",
            ["Repo:Housekeeping"] = "Manual",
        });

        configuration.GetSection("Repo").Bind(options);

        options.DeletedFileRemoval.ShouldBeSameAs(removal);
        options.Housekeeping.ShouldBeSameAs(schedule);
        options.IsDefiniteDatabaseCommitFailure.ShouldBeSameAs(classifier);
        options.IndeterminateFileResolver.ShouldBeSameAs(resolver);
        options.Validate();
    }

    [TestMethod]
    public void Binding_AReadOnlySection_NeedsOnlyTheBaseDirectory()
    {
        var configuration = Configuration(new() {
            ["Repo:BaseDirectory"] = NewRepoDir().PathDisplay,
            ["Repo:ReadOnly"] = "true",
        });

        var options = configuration.GetSection("Repo").Get<FileRepoOptions>().ShouldNotBeNull();
        options.ReadOnly.ShouldBeTrue();
        options.Validate();
    }

    [TestMethod]
    public void Binding_BaseDirectory_FriendlyIsSet_UnfriendlyThrows()
    {
        var repoDir = NewRepoDir();
        var configuration = Configuration(new() { ["Repo:BaseDirectory"] = repoDir.PathDisplay });

        var options = configuration.GetSection("Repo").Get<FileRepoOptions>().ShouldNotBeNull();
        options.BaseDirectory.ShouldBe(repoDir);

        // The binder reads the value with PathOptions.None, which keeps the trailing space, and the setter rejects it.
        var typo = _appDir.CombineDirectory(repoDir.Name + " ", PathOptions.None);
        configuration["Repo:BaseDirectory"] = typo.PathDisplay;

        var ex = Should.Throw<TargetInvocationException>(() => configuration.GetSection("Repo").Bind(options));
        ex.InnerException.ShouldBeOfType<ArgumentException>().Message
            .ShouldStartWith($"FileRepoOptions.BaseDirectory '{typo.PathDisplay}' must be a path with friendly names: Entry name ends with a space.");

        options.BaseDirectory.ShouldBe(repoDir);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // The internal options
    // ---------------------------------------------------------------------------------------------------------------

    [TestMethod]
    public void ToInternalOptions_CarryEveryOption_AndLeaveTheRestAtTheirDefaults()
    {
        var removal = DeletedFileRemoval.After(TimeSpan.FromDays(3));
        var schedule = HousekeepingSchedule.Every(TimeSpan.FromMinutes(5));
        Func<Exception, bool> classifier = _ => false;
        var resolver = IndeterminateFileResolver.Create((_, _) => ValueTask.FromResult(IndeterminateResolution.Keep));

        var options = new FileRepoOptions(NewRepoDir(), RepoFormatVersion.Version3, removal) {
            FileIdMode = FileIdMode.Sequential,
            Housekeeping = schedule,
            HealthCheckInterval = TimeSpan.FromSeconds(2),
            MaxAccessWaitOrRetryTime = TimeSpan.FromSeconds(3),
            MaxDatabaseCommitTime = TimeSpan.FromMinutes(4),
            MaxTransactionIdleTime = TimeSpan.FromMinutes(6),
            MinimumFreeSpace = 5,
            IsDefiniteDatabaseCommitFailure = classifier,
            IndeterminateFileResolver = resolver,
        };

        options.Freeze("options");

        var owner = options.ToRepoOwnerOptions();
        owner.RemovalRule.ShouldBeSameAs(removal);
        owner.Schedule.ShouldBeSameAs(schedule);
        owner.HealthCheckInterval.ShouldBe(TimeSpan.FromSeconds(2));
        owner.AccessWait.ShouldBe(TimeSpan.FromSeconds(3));
        owner.MinimumFreeSpace.ShouldBe(5);
        owner.IndeterminateFileResolver.ShouldBeSameAs(resolver);
        owner.AllowUpgrade.ShouldBeTrue();
        owner.Journal.ShouldNotBeNull().LongestDatabaseCommit.ShouldBe(TimeSpan.FromMinutes(4));
        owner.Journal.LongestTransactionIdle.ShouldBe(TimeSpan.FromMinutes(6));

        // What no public option gives keeps the internal default.
        var internalOwner = new RepoOwnerOptions { RemovalRule = removal, Schedule = schedule };
        owner.SessionStartWait.ShouldBe(internalOwner.SessionStartWait);
        owner.SessionStartCleanupWait.ShouldBe(internalOwner.SessionStartCleanupWait);
        owner.TakeRetryDelay.ShouldBe(internalOwner.TakeRetryDelay);

        var internalJournal = new JournalEngineOptions();
        owner.Journal.DeletionSpillThreshold.ShouldBe(internalJournal.DeletionSpillThreshold);
        owner.Journal.TotalDeletionSpillThreshold.ShouldBe(internalJournal.TotalDeletionSpillThreshold);
        owner.Journal.OwnershipRecheckInterval.ShouldBe(internalJournal.OwnershipRecheckInterval);

        owner.Validate();
        owner.Journal.Validate();

        var journal = options.ToJournalEngineOptions();
        journal.LongestDatabaseCommit.ShouldBe(TimeSpan.FromMinutes(4));
        journal.LongestTransactionIdle.ShouldBe(TimeSpan.FromMinutes(6));
        journal.DeletionSpillThreshold.ShouldBe(internalJournal.DeletionSpillThreshold);
        journal.TotalDeletionSpillThreshold.ShouldBe(internalJournal.TotalDeletionSpillThreshold);
        journal.OwnershipRecheckInterval.ShouldBe(internalJournal.OwnershipRecheckInterval);

        var transactions = options.ToRepoTransactionOptions();
        transactions.IsDefiniteDatabaseCommitFailure.ShouldBeSameAs(classifier);
        transactions.FileIdMode.ShouldBe(FileIdMode.Sequential);
    }

    [TestMethod]
    [DataRow(RepoFormatVersion.Version3)]
    [DataRow(RepoFormatVersion.Latest)]
    public void ToInternalOptions_FromTheDefaults_GiveThePublicDefaults_WhereTheyDifferFromTheInternalOnes(RepoFormatVersion formatVersion)
    {
        var options = new FileRepoOptions(NewRepoDir(), formatVersion, DeletedFileRemoval.Manual);
        options.Freeze("options");

        var owner = options.ToRepoOwnerOptions();
        owner.RemovalRule.ShouldBeSameAs(DeletedFileRemoval.Manual);
        owner.Schedule.Interval.ShouldBe(HousekeepingSchedule.DefaultInterval);
        owner.AccessWait.ShouldBe(TimeSpan.FromSeconds(8));
        owner.HealthCheckInterval.ShouldBe(TimeSpan.FromSeconds(15));
        owner.MinimumFreeSpace.ShouldBe(RepoOwnerOptions.DefaultMinimumFreeSpace);
        owner.IndeterminateFileResolver.ShouldBeNull();
        owner.AllowUpgrade.ShouldBeTrue();
        owner.Journal.ShouldNotBeNull().LongestDatabaseCommit.ShouldBe(new JournalEngineOptions().LongestDatabaseCommit);

        // The mode of file IDs is where the two defaults differ: the public one wins.
        new RepoTransactionOptions().FileIdMode.ShouldBe(FileIdMode.Sequential);

        var transactions = options.ToRepoTransactionOptions();
        transactions.FileIdMode.ShouldBe(FileIdMode.Secure);
        transactions.IsDefiniteDatabaseCommitFailure.ShouldBeNull();
    }

    [TestMethod]
    public void ToInternalOptions_OptionsNotFrozen_OrReadOnly_Throw()
    {
        var options = new FileRepoOptions(NewRepoDir(), RepoFormatVersion.Version3, DeletedFileRemoval.Manual);

        Should.Throw<InvalidOperationException>(options.ToRepoOwnerOptions);
        Should.Throw<InvalidOperationException>(options.ToRepoTransactionOptions);
        Should.Throw<InvalidOperationException>(options.ToJournalEngineOptions);

        var readOnly = Activator.CreateInstance<FileRepoOptions>();
        readOnly.BaseDirectory = NewRepoDir();
        readOnly.ReadOnly = true;
        readOnly.Freeze("options");

        Should.Throw<InvalidOperationException>(readOnly.ToRepoOwnerOptions);
        Should.Throw<InvalidOperationException>(readOnly.ToRepoTransactionOptions);
        Should.Throw<InvalidOperationException>(readOnly.ToJournalEngineOptions);
    }

    [TestMethod]
    public async Task ToInternalOptions_ComposeAnOwnerAndItsTransactions_ThatCreateARepositoryOfVersion3()
    {
        var repoDir = NewRepoDir();
        var options = new FileRepoOptions(repoDir, RepoFormatVersion.Latest, DeletedFileRemoval.Manual) { Housekeeping = HousekeepingSchedule.Manual };
        options.Freeze("options");

        await using var owner = new RepoOwner(options.BaseDirectory, TimeProvider.System, options.ToRepoOwnerOptions());
        var factory = new RepoTransactionFactory(owner, options.ToRepoTransactionOptions());

        await owner.OpenAsync(create: true, TestContext.CancellationToken);

        File.ReadAllText(repoDir.CombineFile(FileRepoPaths.InfoFileName, PathOptions.None).PathExport).ShouldStartWith("version=3\n");
        owner.RemovalRule.ShouldBeSameAs(DeletedFileRemoval.Manual);
        owner.Schedule.ShouldBeSameAs(HousekeepingSchedule.Manual);
        owner.AccessWait.ShouldBe(TimeSpan.FromSeconds(8));
        factory.Options.FileIdMode.ShouldBe(FileIdMode.Secure);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Helpers
    // ---------------------------------------------------------------------------------------------------------------

    // Names that PathOptions.NoUnfriendlyNames rejects, with the error that IsValidFor gives for them. Reserved device names are only unfriendly on Windows.
    private static (string Name, string Error)[] UnfriendlyNames => OperatingSystem.IsWindows()
        ? [("repo ", "Entry name ends with a space."), ("repo.", "Entry name ends with a dot."), ("CON", "Invalid reserved device name in entry name 'CON'.")]
        : [("repo ", "Entry name ends with a space."), ("repo.", "Entry name ends with a dot.")];

    private static (Func<FileRepoOptions, TimeSpan> Get, Action<FileRepoOptions, TimeSpan> Set) TimeOption(string name) => name switch
    {
        nameof(FileRepoOptions.HealthCheckInterval) => (o => o.HealthCheckInterval, (o, v) => o.HealthCheckInterval = v),
        nameof(FileRepoOptions.MaxAccessWaitOrRetryTime) => (o => o.MaxAccessWaitOrRetryTime, (o, v) => o.MaxAccessWaitOrRetryTime = v),
        nameof(FileRepoOptions.MaxDatabaseCommitTime) => (o => o.MaxDatabaseCommitTime, (o, v) => o.MaxDatabaseCommitTime = v),
        nameof(FileRepoOptions.MaxTransactionIdleTime) => (o => o.MaxTransactionIdleTime, (o, v) => o.MaxTransactionIdleTime = v),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    private static IConfigurationRoot Configuration(Dictionary<string, string?> values) => new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    private static IAbsoluteDirectoryPath NewRepoDir()
    {
        var dir = _appDir.CombineDirectory("RepoRoot_FileRepoOptions_" + Interlocked.Increment(ref _counter).ToString(CultureInfo.InvariantCulture));

        if (dir.Exists)
            dir.Delete(true);

        dir.Create();
        return dir;
    }
}
