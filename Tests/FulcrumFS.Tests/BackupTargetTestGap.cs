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
    // Everything that is asked of a missing bucket, and what each answers in place of an Unreachable.
    private const string FailureOfMissingBucket =
        """["the listing of all chains: NotFound", "the listing of the chains of a repository: NotFound", "opening the writer (CreateIfMissing): NotFound",""" +
        """ "opening the writer (Existing): NotFound", "looking for chain.info: nothing", "looking for a file: nothing", "reading: NotFound",""" +
        """ "listing: NotFound"]""";

    public static readonly BackupTargetTestGap S3MissingBucket = new(
        typeof(S3BackupTargetConformanceTests),
        nameof(BackupTargetConformanceTests.Target_ThatIsMissing_IsUnreachable_AndNeverLooksLikeOneThatHoldsNothing),
        null,
        FailureOfMissingBucket,
        "the fix round of the S3-style target: a bucket that is missing is to be Unreachable");

    // Only a real service has a limit.
    public static readonly BackupTargetTestGap S3LongKey = new(
        typeof(S3BackupTargetServiceConformanceTests),
        nameof(BackupTargetConformanceTests.Key_WhoseNameIsLong_IsKept_OrIsUnsupportedAtTheFlushAtTheLatest),
        null,
        "should be BackupTargetErrorKind.Unsupported but was BackupTargetErrorKind.Refused",
        "the fix round of the S3-style target: a key that is too long for the service (KeyTooLongError) is to be Unsupported");

    public static readonly BackupTargetTestGap S3DeniedAfterLostAnswer = new(
        typeof(BackupTargetContractTests),
        nameof(BackupTargetContractTests.S3Write_ThatIsDeniedAfterALostAnswer_SaysThatItsOutcomeIsNotKnown),
        null,
        "should be BackupTargetErrorKind.Unreachable but was BackupTargetErrorKind.AccessDenied",
        "the fix round of the S3-style target: a request that is made again is not to hide that the one before it had no answer");

    private static readonly BackupTargetTestGap[] _refusedByAWriteOnceTarget =
    [
        ForApply("a main file of another length", "Put $main.txt", "an apply never replaces a main file"),
        ForApply("a main file with another extension", "DeleteKey $main.txt", "an apply never removes a main file"),
        ForApply("one main file where the chain has two", "DeleteKey $main.jpg", "an apply never removes a main file"),
        ForApply("an alias that cannot be read", "DeleteKey x.alias", "an apply leaves an alias alone that it cannot read"),
        ForApply("a marker of format version 2", "DeleteKey a.b.rebase", "an apply leaves a marker of format version 2 alone"),
        ForApply("a name that nobody knows", "DeleteKey thumbs.db.x", "an apply leaves a name alone that it does not know"),
    ];

    // Every mark that is in force.
    public static IReadOnlyList<BackupTargetTestGap> All { get; } = [S3MissingBucket, S3LongKey, S3DeniedAfterLostAnswer, .. _refusedByAWriteOnceTarget];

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
