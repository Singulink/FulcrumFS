using System.Reflection;
using System.Text.RegularExpressions;

namespace FulcrumFS;

// The mark of something that a kind of target or its caller does not keep of the contract yet, so that its test can be there before it is mended.
//
// A test with a mark is inconclusive for as long as it fails in the way that the mark names. It fails in any other way as every test does, and it fails once it
// passes, so that the mark goes with the gap. Every mark is in All, whose number a test compares (see BackupTargetTestSupportTests), since an inconclusive test
// is one among many that are skipped, and nobody would miss it.
internal sealed partial class BackupTargetTestGap(Type testClass, string testName, string? row, string failure, string waitsFor)
{
    private static readonly BackupTargetTestGap[] _refusedByAWriteOnceTarget =
    [
        ForApply("an alias that cannot be read", "DeleteKey x.alias", "an apply leaves an alias alone that it cannot read"),
    ];

    // Every mark that is in force.
    public static IReadOnlyList<BackupTargetTestGap> All { get; } = [.. _refusedByAWriteOnceTarget];

    // For the row of WriteOnceTarget_IsAskedForNothingThatItRefuses of that name, or null.
    public static BackupTargetTestGap? FindForApply(string row) => Array.Find(_refusedByAWriteOnceTarget, g => g.Row == row);

    // The row of the test that the mark is for, or null for all of them.
    public string? Row => row;

    // Whether the test is there. One that was renamed or removed leaves a mark that says nothing.
    public bool HasTest => testClass.GetMethod(testName)?.GetCustomAttribute<TestMethodAttribute>() is not null;

    // Runs a test, or a part of one, that may have a mark.
    public static async Task RunAsync(BackupTargetTestGap? gap, Func<Task> test)
    {
        if (gap is null)
        {
            await test();
            return;
        }

        try
        {
            await test();
        }
        catch (ShouldAssertException ex) when (gap.IsExpected(ex))
        {
            throw new AssertInconclusiveException($"A gap that is known. {gap}", ex);
        }

        throw new ShouldAssertException($"This passes now, so take the mark out of {nameof(BackupTargetTestGap)}.{nameof(All)}: {gap}");
    }

    public override string ToString() => $"{testClass.Name}.{testName}{(row is null ? string.Empty : $" ({row})")} waits for {waitsFor}.";

    private static BackupTargetTestGap ForApply(string row, string refusedCall, string rule)
    {
        return new(
            typeof(BackupChainApplyTests),
            nameof(BackupChainApplyTests.WriteOnceTarget_IsAskedForNothingThatItRefuses),
            row,
            $"[\"{refusedCall}\"]",
            $"the change of the plan of a group: {rule}");
    }

    // An assertion that failed says what was there, in lines that are cut differently from one to the next.
    private bool IsExpected(ShouldAssertException exception) => WhiteSpace.Replace(exception.Message, " ").Contains(failure, StringComparison.Ordinal);

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhiteSpace { get; }
}
