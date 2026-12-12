// C# union types (LangVersion preview) need these two types, which the BCL has from .NET 11 on.

#if !NETSTANDARD2_1 && !NET11_0_OR_GREATER
// ReSharper disable once CheckNamespace
namespace System.Runtime.CompilerServices;

/// <summary>Marks a type as a union (compiler support for the targets before .NET 11).</summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false)]
internal sealed class UnionAttribute : Attribute;

/// <summary>The value of a union (compiler support for the targets before .NET 11).</summary>
internal interface IUnion
{
    /// <summary>The case the union holds, or null.</summary>
    object? Value { get; }
}
#endif