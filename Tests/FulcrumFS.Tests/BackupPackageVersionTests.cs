using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text;
using FulcrumFS.Backup;

namespace FulcrumFS;

// The check that a package has the version of the shared one, which the constructor of BackupTarget makes for the package of the target, and which
// FileRepoBackupServices and FileRepoBackup make for the package that works on the targets.
[PrefixTestClass]
public sealed class BackupPackageVersionTests
{
    // The commit after the plus sign is no part of the version: in a development tree only some of the projects may have been built again since the last one.
    [TestMethod]
    [DataRow("3.0.0", "3.0.0")]
    [DataRow("3.0.0+63dd503", "3.0.0+18ff8a7")]
    [DataRow("3.0.0-beta.2+63dd503", "3.0.0-beta.2")]
    public void SameVersion_IsAccepted(string version, string sharedVersion)
    {
        Should.NotThrow(() => BackupPackageVersion.ThrowIfDifferent("FulcrumFS.S3", version, "FulcrumFS", sharedVersion));
    }

    [TestMethod]
    [DataRow("3.0.1", "3.0.0")]
    [DataRow("3.0.0", "3.0.1")]
    [DataRow("3.0.0-beta.1", "3.0.0-beta.2")]
    [DataRow("3.0.0-beta.1+63dd503", "3.0.0+63dd503")]
    public void OtherVersion_IsRefused_WithBothVersionsAndWhatToDo(string version, string sharedVersion)
    {
        string message = Should.Throw<InvalidOperationException>(
            () => BackupPackageVersion.ThrowIfDifferent("FulcrumFS.S3", version, "FulcrumFS", sharedVersion)).Message;

        message.ShouldContain($"'FulcrumFS.S3' has the version {version.Split('+')[0]},");
        message.ShouldContain($"'FulcrumFS' has the version {sharedVersion.Split('+')[0]}.");
        message.ShouldContain("All FulcrumFS packages of an application must have the same version");
    }

    // Every call about chains that is given a target looks at the package that it is in itself. That is loaded here once more with another version in it, beside the
    // shared one as it is.
    [TestMethod]
    public void CallsAboutChains_LookAtTheirOwnPackage()
    {
        var assembly = typeof(FileRepoBackup).Assembly;
        string version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
        char[] other = version.ToCharArray();
        int last = (version.IndexOf('+') is >= 0 and int plus ? plus : version.Length) - 1;
        other[last] = other[last] is '9' ? '8' : '9';

        byte[] content = File.ReadAllBytes(assembly.Location);
        int position = content.AsSpan().IndexOf(Encoding.UTF8.GetBytes(version));
        position.ShouldBeGreaterThan(0);
        Encoding.UTF8.GetBytes(other).CopyTo(content, position);

        var context = new AssemblyLoadContext("another version", isCollectible: true);

        try
        {
            var calls = context.LoadFromStream(new MemoryStream(content)).GetType(typeof(FileRepoBackup).FullName!, throwOnError: true)!
                .GetMethods(BindingFlags.Public | BindingFlags.Static).Where(m => m.GetParameters()[0].ParameterType == typeof(BackupTarget)).ToList();

            calls.Select(m => m.Name).ShouldContain(nameof(FileRepoBackup.RestoreAsync));

            foreach (var call in calls)
            {
                // An argument that is null is refused before anything else.
                object? GetArgument(ParameterInfo parameter) => parameter.ParameterType switch
                {
                    var type when type == typeof(BackupTarget) => new FakeBackupTarget(0),
                    var type when type == typeof(IAbsoluteDirectoryPath) => DirectoryPath.GetAppBase(),

                    // The time source, which can be left out.
                    { IsInterface: true } => null,
                    var type => RuntimeHelpers.GetUninitializedObject(type),
                };

                Exception? exception;

                try
                {
                    exception = (call.Invoke(null, [.. call.GetParameters().Select(GetArgument)]) as Task)?.Exception?.InnerException;
                }
                catch (TargetInvocationException ex)
                {
                    exception = ex.InnerException;
                }

                exception.ShouldBeOfType<InvalidOperationException>(call.Name).Message.ShouldContain("must have the same version", customMessage: call.Name);
            }
        }
        finally
        {
            context.Unload();
        }
    }

    // The targets of the packages, and those of this project, which is built with the version of the packages.
    [TestMethod]
    public void Constructor_LooksAtTheAssemblyOfTheTarget()
    {
        foreach (var type in (Type[])[typeof(S3BackupTarget), typeof(FileSystemBackupTarget), typeof(FakeBackupTarget)])
            Should.NotThrow(() => BackupPackageVersion.ThrowIfDifferent(type.Assembly));

        _ = new FakeBackupTarget(0);

        // One with a version of its own.
        string message = Should.Throw<InvalidOperationException>(() => BackupPackageVersion.ThrowIfDifferent(typeof(Should).Assembly)).Message;
        message.ShouldContain("'Shouldly'");
    }
}
