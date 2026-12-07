using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Numos.API.Generators.Common;

/// <summary>
///     Symbol and syntax helpers shared by the generators that implement partial properties.
/// </summary>
internal static class PartialSyntax
{
    public static readonly SymbolDisplayFormat FullyQualifiedWithNullability =
        SymbolDisplayFormat.FullyQualifiedFormat.AddMiscellaneousOptions(
            SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    /// <summary>
    ///     Gets <paramref name="type" /> and every type enclosing it, outermost first, with whether each declaration
    ///     around <paramref name="node" /> is marked partial.
    /// </summary>
    /// <param name="type">The type that <paramref name="node" /> declares or sits in.</param>
    /// <param name="node">The declaration of <paramref name="type" />, or of a method or property in it.</param>
    /// <remarks>
    ///     Only the declarations around <paramref name="node" /> are read. Mixing partial and non-partial
    ///     declarations of one type is already CS0260, so the type's other declarations can't disagree.
    /// </remarks>
    public static List<(INamedTypeSymbol Type, bool IsPartial)> GetContainingChain(
        INamedTypeSymbol type,
        SyntaxNode node)
    {
        var chain = new List<(INamedTypeSymbol Type, bool IsPartial)>();
        SyntaxNode? current = node;
        for (INamedTypeSymbol? containing = type; containing is not null; containing = containing.ContainingType)
        {
            while (current is not null and not TypeDeclarationSyntax)
                current = current.Parent;

            chain.Add(
                (containing, current is TypeDeclarationSyntax declaration &&
                             declaration.Modifiers.Any(SyntaxKind.PartialKeyword)));

            current = current?.Parent;
        }

        chain.Reverse();
        return chain;
    }

    /// <summary>
    ///     Whether code in another file of the same assembly can name something declared with
    ///     <paramref name="accessibility" />, as generated code outside the type does.
    /// </summary>
    /// <remarks>
    ///     This reads one declaration. A nested type is only nameable when every type around it is too.
    /// </remarks>
    public static bool IsAccessibleFromNamespace(Accessibility accessibility)
    {
        return accessibility is Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal;
    }

    /// <summary>
    ///     Gets the modifiers of a partial member declaration without its <c>partial</c> keyword.
    /// </summary>
    public static string ModifiersWithoutPartial(SyntaxTokenList modifiers)
    {
        return string.Join(
            " ",
            modifiers
                .Where(static modifier => !modifier.IsKind(SyntaxKind.PartialKeyword))
                .Select(static modifier => modifier.Text));
    }

    /// <summary>
    ///     Orders models by where they were declared, so output doesn't depend on the order the driver produced them.
    /// </summary>
    public static IOrderedEnumerable<T> OrderBySource<T>(this IEnumerable<T> items, Func<T, LocationInfo?> location)
    {
        return items
            .OrderBy(item => location(item)?.FilePath ?? "", StringComparer.Ordinal)
            .ThenBy(item => location(item)?.TextSpan.Start ?? 0);
    }
}