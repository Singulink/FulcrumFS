using Microsoft.Extensions.Options;

namespace FulcrumFS;

// SEAM (the version 3 FileRepo class): the summary names the repository's constructor and the registration with a service container that registers this
// validator by cref once they exist.

/// <summary>
/// Validates <see cref="FileRepoOptions"/> for the options system with the same rules as <see cref="FileRepoOptions.Validate"/> and the repository's
/// constructor, reporting every problem. It checks options of every name.
/// </summary>
internal sealed class FileRepoOptionsValidator : IValidateOptions<FileRepoOptions>
{
    /// <inheritdoc/>
    public ValidateOptionsResult Validate(string? name, FileRepoOptions options)
    {
        var problems = options.GetProblems();
        return problems.Count is 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);
    }
}
