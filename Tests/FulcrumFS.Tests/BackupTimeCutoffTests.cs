using FulcrumFS.Backup;

namespace FulcrumFS;

// The margins of recorded times, by which a trim and the choice of the runs of a restore go.
[PrefixTestClass]
public sealed class BackupTimeCutoffTests
{
    private const BackupTimeValidation SystemClock = BackupTimeValidation.SystemClock;
    private const BackupTimeValidation ReferenceSource = BackupTimeValidation.ReferenceSource;

    private static readonly DateTime _time = new(2026, 11, 11, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime _first = DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc);
    private static readonly DateTime _last = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc);

    [TestMethod]
    public void Time_IsIncludedUpToTheMoment_LessAnHourUnlessTheSystemClockValidatedIt()
    {
        var cutoff = new BackupTimeCutoff(_time, TimeSpan.FromHours(3));
        var moment = _time.AddHours(-3);

        cutoff.IsEmpty.ShouldBeFalse();
        cutoff.Includes(moment, SystemClock).ShouldBeTrue();
        cutoff.Includes(moment.AddTicks(1), SystemClock).ShouldBeFalse();
        cutoff.Includes(moment.AddHours(-1), ReferenceSource).ShouldBeTrue();
        cutoff.Includes(moment.AddHours(-1).AddTicks(1), ReferenceSource).ShouldBeFalse();
        cutoff.IncludesOfUnknownClock(moment.AddHours(-1)).ShouldBeTrue();
        cutoff.IncludesOfUnknownClock(moment.AddHours(-1).AddTicks(1)).ShouldBeFalse();
    }

    [TestMethod]
    public void MomentBeforeEveryTime_IncludesNone()
    {
        BackupTimeCutoff[] cutoffs = [default, new(_first, TimeSpan.FromTicks(1)), new(_first, TimeSpan.MaxValue), new(_last, TimeSpan.MaxValue)];

        foreach (var cutoff in cutoffs)
        {
            cutoff.IsEmpty.ShouldBeTrue();
            cutoff.Includes(_first, SystemClock).ShouldBeFalse();
            cutoff.Includes(_first, ReferenceSource).ShouldBeFalse();
            cutoff.IncludesOfUnknownClock(_first).ShouldBeFalse();
        }

        // Only the times of the system clock can be as early as that.
        foreach (var (distance, isIncluded) in ((TimeSpan, bool)[])[(TimeSpan.FromTicks(1), false), (TimeSpan.Zero, true)])
        {
            var cutoff = new BackupTimeCutoff(_first.AddHours(1), distance);
            cutoff.IsEmpty.ShouldBeFalse();
            cutoff.Includes(_first, SystemClock).ShouldBeTrue();
            cutoff.Includes(_first, ReferenceSource).ShouldBe(isIncluded);
            cutoff.IncludesOfUnknownClock(_first).ShouldBe(isIncluded);
        }
    }
}
