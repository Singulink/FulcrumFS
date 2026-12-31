using System.Reflection;

namespace FulcrumFS.Backup;

/// <summary>
/// Makes sure that another FulcrumFS package has the version of this one. The packages use internal members of each other, so those of different versions do not
/// fit together, and NuGet lets an application have them all the same if it references one of the packages with a version of its own (NU1608).
/// </summary>
/// <remarks>
/// <para>
/// It is asked for the package of each target, by the constructor of <see cref="BackupTarget"/>, and for the package that works on the targets, where that
/// begins: when it is given the backup services of a repository, or a target for a call about chains.</para>
/// <para>
/// It cannot say anything where the runtime fails first. If a version has added an abstract member to the contract, the type of a target of an older package does
/// not load, and the application gets a <see cref="TypeLoadException"/> before any constructor runs.</para>
/// </remarks>
internal static class BackupPackageVersion
{
    /// <summary>
    /// Throws if an assembly has another version than this one.
    /// </summary>
    /// <param name="assembly">The assembly of the concrete type of a target, or that of the caller.</param>
    /// <exception cref="InvalidOperationException">The versions differ.</exception>
    public static void ThrowIfDifferent(Assembly assembly)
    {
        var shared = typeof(BackupPackageVersion).Assembly;
        ThrowIfDifferent(assembly.GetName().Name, GetVersion(assembly), shared.GetName().Name, GetVersion(shared));
    }

    /// <summary>
    /// Throws if the version of an assembly is not that of the shared one.
    /// </summary>
    /// <exception cref="InvalidOperationException">The versions differ.</exception>
    public static void ThrowIfDifferent(string? name, string version, string? sharedName, string sharedVersion)
    {
        version = WithoutBuild(version);
        sharedVersion = WithoutBuild(sharedVersion);

        if (version == sharedVersion)
            return;

        throw new InvalidOperationException(
            $"The assembly '{name}' has the version {version}, and '{sharedName}' has the version {sharedVersion}. All FulcrumFS packages " +
            "of an application must have the same version: reference the same version of each of them.");
    }

    // The version of the package, with the part that names a prerelease, which the version of the assembly lacks.
    private static string GetVersion(Assembly assembly)
    {
        return assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? assembly.GetName().Version?.ToString() ?? "unknown";
    }

    // The build adds the commit after a plus sign. Two builds of the same version can come from different ones, as in a development tree where only some of the
    // projects were built again.
    private static string WithoutBuild(string version) => version.IndexOf('+') is >= 0 and int index ? version[..index] : version;
}
