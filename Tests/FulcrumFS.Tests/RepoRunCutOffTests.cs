namespace FulcrumFS;

// The one thing a removal rule gives a run, and when a finished record is due by it.
[PrefixTestClass]
public sealed class RepoRunCutOffTests
{
    private static readonly DateTime _time = new(2026, 11, 11, 2, 0, 4, DateTimeKind.Utc);

    [TestMethod]
    public void DefaultValue_ReleasesNothing()
    {
        RepoRunCutOff cutOff = default;

        cutOff.IsNone.ShouldBeTrue();
        cutOff.IsEverything.ShouldBeFalse();
        cutOff.Instant.ShouldBeNull();
        cutOff.ShouldBe(RepoRunCutOff.None);

        cutOff.IsDue(DateTime.MinValue).ShouldBeFalse();
        cutOff.IsDue(_time).ShouldBeFalse();
        cutOff.CanHoldDueRecord(DateTime.MinValue).ShouldBeFalse();
        cutOff.CanHoldDueRecord(_time.Date).ShouldBeFalse();
    }

    [TestMethod]
    public void Everything_MakesEveryRecordDue_WithNoComparisonOfTimes()
    {
        var cutOff = RepoRunCutOff.Everything;

        cutOff.IsEverything.ShouldBeTrue();
        cutOff.IsNone.ShouldBeFalse();
        cutOff.Instant.ShouldBeNull();

        cutOff.IsDue(DateTime.MinValue).ShouldBeTrue();
        cutOff.IsDue(DateTime.MaxValue).ShouldBeTrue();
        cutOff.CanHoldDueRecord(DateTime.MaxValue.Date).ShouldBeTrue();

        // No clock has a say in it.
        cutOff.NotAfter(DateTime.MinValue).ShouldBe(RepoRunCutOff.Everything);
    }

    [TestMethod]
    public void Record_IsDueWhenTheTimeInItsNamePlusOneSecondIsNotAfterTheCutOff()
    {
        // A name holds its time cut down to the second, so a record named with a second was written at any moment of it.
        RepoRunCutOff.At(_time.AddSeconds(1)).IsDue(_time).ShouldBeTrue();
        RepoRunCutOff.At(_time.AddSeconds(2)).IsDue(_time).ShouldBeTrue();
        RepoRunCutOff.At(_time.AddDays(30)).IsDue(_time).ShouldBeTrue();

        RepoRunCutOff.At(_time).IsDue(_time).ShouldBeFalse();
        RepoRunCutOff.At(_time.AddMilliseconds(999)).IsDue(_time).ShouldBeFalse();
        RepoRunCutOff.At(_time.AddTicks(TimeSpan.TicksPerSecond - 1)).IsDue(_time).ShouldBeFalse();
        RepoRunCutOff.At(_time.AddSeconds(-1)).IsDue(_time).ShouldBeFalse();
    }

    [TestMethod]
    public void Instant_AtTheEdgesOfTime_DoesNotOverflow()
    {
        RepoRunCutOff.At(DateTime.MinValue).IsDue(DateTime.MinValue).ShouldBeFalse();
        RepoRunCutOff.At(DateTime.MaxValue).IsDue(DateTime.MaxValue).ShouldBeFalse();
        RepoRunCutOff.At(DateTime.MaxValue).IsDue(DateTime.MaxValue.AddSeconds(-1)).ShouldBeTrue();
        RepoRunCutOff.At(DateTime.MinValue.AddSeconds(1)).IsDue(DateTime.MinValue).ShouldBeTrue();
    }

    [TestMethod]
    public void DayFolder_CanHoldADueRecord_UpToTheCutOffDay()
    {
        var cutOff = RepoRunCutOff.At(_time);

        // Before the cut-off day everything is due, on it each name's time decides, and after it nothing is.
        cutOff.CanHoldDueRecord(_time.Date.AddDays(-30)).ShouldBeTrue();
        cutOff.CanHoldDueRecord(_time.Date.AddDays(-1)).ShouldBeTrue();
        cutOff.CanHoldDueRecord(_time.Date).ShouldBeTrue();
        cutOff.CanHoldDueRecord(_time.Date.AddDays(1)).ShouldBeFalse();

        // Everything in a folder before the cut-off day is due, to its last second.
        cutOff.IsDue(_time.Date.AddTicks(-TimeSpan.TicksPerSecond)).ShouldBeTrue();
    }

    [TestMethod]
    public void InstantLaterThanNow_IsTakenAsNow()
    {
        var now = _time;

        RepoRunCutOff.At(now.AddHours(1)).NotAfter(now).Instant.ShouldBe(now);
        RepoRunCutOff.At(now).NotAfter(now).Instant.ShouldBe(now);
        RepoRunCutOff.At(now.AddHours(-1)).NotAfter(now).Instant.ShouldBe(now.AddHours(-1));
        RepoRunCutOff.None.NotAfter(now).IsNone.ShouldBeTrue();
    }

    [TestMethod]
    public void Instant_IsHeldInUtc()
    {
        var unspecified = new DateTime(2026, 11, 11, 2, 0, 4, DateTimeKind.Unspecified);
        var local = _time.ToLocalTime();

        RepoRunCutOff.At(unspecified).Instant.ShouldBe(_time);
        RepoRunCutOff.At(local).Instant.ShouldBe(_time);
        RepoRunCutOff.At(local).Instant!.Value.Kind.ShouldBe(DateTimeKind.Utc);
    }

    [TestMethod]
    public void CutOffs_AreEqualByWhatTheyRelease()
    {
        (RepoRunCutOff.At(_time) == RepoRunCutOff.At(_time)).ShouldBeTrue();
        (RepoRunCutOff.At(_time) != RepoRunCutOff.At(_time.AddTicks(1))).ShouldBeTrue();
        (RepoRunCutOff.None != RepoRunCutOff.Everything).ShouldBeTrue();
        RepoRunCutOff.At(_time).GetHashCode().ShouldBe(RepoRunCutOff.At(_time).GetHashCode());
        RepoRunCutOff.At(_time).Equals((object)RepoRunCutOff.At(_time)).ShouldBeTrue();

        RepoRunCutOff.None.ToString().ShouldBe("None");
        RepoRunCutOff.Everything.ToString().ShouldBe("Everything");
        RepoRunCutOff.At(_time).ToString().ShouldBe("2026-11-11T02:00:04.0000000Z");
    }
}
