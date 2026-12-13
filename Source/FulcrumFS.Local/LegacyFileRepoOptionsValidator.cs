using Microsoft.Extensions.Options;

namespace FulcrumFS;

/// <summary>
/// Validates <see cref="LegacyFileRepoOptions"/> for the options system with the same rules as <see cref="LegacyFileRepoOptions.Validate"/> and the
/// <see cref="LegacyFileRepo"/> constructor, reporting every problem. It checks options of every name.
/// <see cref="LegacyFileRepoServiceCollectionExtensions.AddLegacyFileRepo"/> registers it.
/// </summary>
internal sealed class LegacyFileRepoOptionsValidator : IValidateOptions<LegacyFileRepoOptions>
{
    /// <inheritdoc/>
    public ValidateOptionsResult Validate(string? name, LegacyFileRepoOptions options)
    {
        var problems = options.GetProblems();
        return problems.Count is 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);
    }
}
