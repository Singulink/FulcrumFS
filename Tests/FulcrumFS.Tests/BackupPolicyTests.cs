namespace FulcrumFS;

[PrefixTestClass]
public sealed class BackupPolicyTests
{
    private static readonly TimeSpan _retention = TimeSpan.FromDays(90);

    [TestMethod]
    public void New_HasTheDefaults()
    {
        var policy = new BackupPolicy(_retention, "local");

        policy.Retention.ShouldBe(_retention);
        policy.Targets.ShouldBe([new BackupPolicyTarget("local")]);
        policy.TimeValidation.ShouldBe(BackupTimeValidation.ReferenceSource);
        policy.AllowedClockOffset.ShouldBe(TimeSpan.FromMinutes(5));
    }

    [TestMethod]
    public void Targets_AreOrderedByIdAndLowered()
    {
        var policy = new BackupPolicy(_retention, "Offsite", "b_2", "a-1", "LOCAL", "b-2");

        policy.Targets.Select(t => t.Id).ShouldBe(["a-1", "b-2", "b_2", "local", "offsite"]);
    }

    [TestMethod]
    public void Equality_DoesNotDependOnTheOrderOrTheCaseOfTheTargets()
    {
        var policy = new BackupPolicy(_retention, "a", "b", "c");

        AssertEqual(policy, new BackupPolicy(_retention, "c", "A", "b"));
        AssertEqual(policy, new BackupPolicy(_retention, new BackupPolicyTarget("b"), new BackupPolicyTarget("C"), new BackupPolicyTarget("a")));
        AssertEqual(policy, new BackupPolicy(_retention, "x") with { Targets = [new("c"), new("b"), new("a")] });
        AssertEqual(policy, policy with { });

        static void AssertEqual(BackupPolicy x, BackupPolicy y)
        {
            y.ShouldBe(x);
            (x == y).ShouldBeTrue();
            y.GetHashCode().ShouldBe(x.GetHashCode());
        }
    }

    [TestMethod]
    public void Equality_DependsOnEveryValue()
    {
        var policy = new BackupPolicy(_retention, "a", "b");

        BackupPolicy[] others =
        [
            new(_retention, "a"),
            new(_retention, "a", "c"),
            new(_retention, "a", "b", "c"),
            policy with { Retention = _retention + TimeSpan.FromTicks(1) },
            policy with { TimeValidation = BackupTimeValidation.SystemClock },
            policy with { Targets = [new("a"), new("b") { Content = BackupTargetContent.DeletedFilesOnly }] },
            policy with { AllowedClockOffset = TimeSpan.FromMinutes(6) },
        ];

        foreach (var other in others)
            other.ShouldNotBe(policy);
    }

    [TestMethod]
    public void TargetContent_IsAllFilesByDefault_AndPartOfTheEquality()
    {
        var target = new BackupPolicyTarget("a");
        var deletedOnly = target with { Content = BackupTargetContent.DeletedFilesOnly };

        target.Content.ShouldBe(BackupTargetContent.AllFiles);
        target.ShouldBe(new BackupPolicyTarget("A") { Content = BackupTargetContent.AllFiles });
        deletedOnly.Id.ShouldBe("a");
        deletedOnly.ShouldNotBe(target);
        deletedOnly.ShouldBe(new BackupPolicyTarget("A") { Content = BackupTargetContent.DeletedFilesOnly });

        Should.Throw<ArgumentOutOfRangeException>(() => target with { Content = (BackupTargetContent)2 });

        // Such targets make a policy by themselves, and one ID is one target whatever it holds.
        var policy = new BackupPolicy(_retention, deletedOnly);
        policy.ShouldBe(new BackupPolicy(_retention, deletedOnly with { }));
        policy.ShouldNotBe(new BackupPolicy(_retention, target));
        Should.Throw<ArgumentException>(() => new BackupPolicy(_retention, target, deletedOnly));
    }

    [TestMethod]
    public void Targets_AreCopied()
    {
        var targets = new List<BackupPolicyTarget> { new("b"), new("a") };
        var policy = new BackupPolicy(_retention, "x") with { Targets = targets };

        targets.Clear();

        policy.Targets.Count.ShouldBe(2);
        (policy.Targets as IList<BackupPolicyTarget>)?.IsReadOnly.ShouldBeTrue();
    }

    [TestMethod]
    public void Targets_NoneOrNullOrTheSameTwice_AreRefused()
    {
        var policy = new BackupPolicy(_retention, "a");

        Should.Throw<ArgumentException>(() => policy with { Targets = [] });
        Should.Throw<ArgumentException>(() => policy with { Targets = [new("a"), null!] });
        Should.Throw<ArgumentException>(() => new BackupPolicy(_retention, "a", "b", "A")).Message.ShouldContain("'a'");
    }

    [TestMethod]
    public void Limits()
    {
        var policy = new BackupPolicy(TimeSpan.FromDays(1), "a");

        (policy with { Retention = TimeSpan.MaxValue }).Retention.ShouldBe(TimeSpan.MaxValue);
        Should.Throw<ArgumentOutOfRangeException>(() => new BackupPolicy(TimeSpan.FromDays(1) - TimeSpan.FromTicks(1), "a"));
        Should.Throw<ArgumentOutOfRangeException>(() => policy with { Retention = TimeSpan.FromDays(-90) });

        (policy with { AllowedClockOffset = TimeSpan.FromSeconds(1) }).AllowedClockOffset.ShouldBe(TimeSpan.FromSeconds(1));
        (policy with { AllowedClockOffset = TimeSpan.FromHours(1) }).AllowedClockOffset.ShouldBe(TimeSpan.FromHours(1));
        Should.Throw<ArgumentOutOfRangeException>(() => policy with { AllowedClockOffset = TimeSpan.FromSeconds(1) - TimeSpan.FromTicks(1) });
        Should.Throw<ArgumentOutOfRangeException>(() => policy with { AllowedClockOffset = TimeSpan.FromHours(1) + TimeSpan.FromTicks(1) });

        Should.Throw<ArgumentOutOfRangeException>(() => policy with { TimeValidation = (BackupTimeValidation)2 });
    }

    [TestMethod]
    [DataRow("a")]
    [DataRow("0")]
    [DataRow("-")]
    [DataRow("_")]
    [DataRow("abcdefghijklmnopqrstuvwxyz0123456789-_abcdefghijklmnopqrstuvwxyz")]
    public void TargetId_Valid(string id)
    {
        new BackupPolicyTarget(id).Id.ShouldBe(id);
        new BackupPolicyTarget(id.ToUpperInvariant()).ShouldBe(new BackupPolicyTarget(id));
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(" ")]
    [DataRow("a b")]
    [DataRow("a.b")]
    [DataRow("a.base")]
    [DataRow("a/b")]
    [DataRow("..")]
    [DataRow("a,b")]
    [DataRow("é")]
    [DataRow("a\n")]

    // The Kelvin sign, whose lower case is an ASCII k.
    [DataRow("\u212A")]
    [DataRow("abcdefghijklmnopqrstuvwxyz0123456789-_abcdefghijklmnopqrstuvwxyz0")]
    public void TargetId_Invalid(string id)
    {
        Should.Throw<ArgumentException>(() => new BackupPolicyTarget(id));
        Should.Throw<ArgumentException>(() => new BackupPolicyTarget("a") { Id = id });
        Should.Throw<ArgumentException>(() => new BackupPolicy(_retention, id));
    }
}
