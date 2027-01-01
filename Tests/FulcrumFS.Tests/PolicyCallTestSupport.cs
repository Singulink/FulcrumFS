using FulcrumFS.Backup;

namespace FulcrumFS;

// What the tests of the calls about the backup policy have in common: a call that is interrupted at a step, and an instance that has lost the repository there.
internal static class PolicyCallTestSupport
{
    // Interrupts the owner's work the first time that it comes to a step, with an exception that nothing is tried again for.
    public static void InterruptAt(RepoOwner owner, RepoOwnerStep where)
    {
        var previous = owner.StepHook;
        bool isDone = false;

        owner.StepHook = step =>
        {
            previous?.Invoke(step);

            if (step == where && !isDone)
            {
                isDone = true;
                throw new InterruptedException();
            }
        };
    }

    // Makes the first ownership check after a step fail, as with a lock handle that has died.
    public static void LoseAfter(RepoOwner owner, RepoOwnerStep where)
    {
        owner.StepHook = step =>
        {
            if (step == where)
            {
                owner.StepHook = null;
                RepoOwnerTestHarness.FailNextProbe(owner);
            }
        };
    }

    public static (bool IsAttached, bool IsDetaching) Flags(RepoLayout layout)
    {
        var info = layout.ReadInfoFile();
        return (info.IsBackupPolicyAttached, info.IsDetaching);
    }

    // The chains that the cursor and the base file of a target name.
    public static Guid? CursorChain(RepoLayout layout, string targetId)
    {
        var file = layout.Backup.GetCursorFile(targetId);
        return file.Exists ? BackupCursorFile.Parse(File.ReadAllBytes(file.PathExport)).File.ShouldNotBeNull().ChainId : null;
    }

    public static Guid? BaseChain(RepoLayout layout, string targetId)
    {
        var file = layout.Backup.GetBaseFile(targetId);
        return file.Exists ? BackupBaseFile.Parse(File.ReadAllBytes(file.PathExport)).File.ShouldNotBeNull().ChainId : null;
    }

    internal sealed class InterruptedException() : Exception("The work was interrupted.");
}
