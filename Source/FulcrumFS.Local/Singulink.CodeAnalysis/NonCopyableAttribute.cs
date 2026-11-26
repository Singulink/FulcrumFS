namespace Singulink.CodeAnalysis;

/// <summary>
/// Marks a struct that must not be copied, such as one that holds a lock: the analyzer, which looks for this attribute by its full name, reports every copy
/// of an instance. On a type parameter it says that the generic makes no copy of a value of that type, which the analyzer then checks in its body.
/// </summary>
[AttributeUsage(AttributeTargets.Struct | AttributeTargets.GenericParameter)]
internal sealed class NonCopyableAttribute : Attribute;
