using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Numos.API.Generators.Common;

namespace Numos.API.Generators.State;

/// <summary>
///     How the generated <c>ResetScratch</c> resets one <c>[NumosScratch]</c> member.
/// </summary>
internal enum ScratchResetKind
{
    /// <summary>
    ///     Calls the parameterless <c>Clear()</c> of the instance the member holds.
    /// </summary>
    Clear,

    /// <summary>
    ///     Assigns <c>default</c>.
    /// </summary>
    Default,
}

/// <param name="MemberName">The escaped member to reset.</param>
/// <param name="Kind">How to reset it.</param>
internal sealed record ScratchResetModel(string MemberName, ScratchResetKind Kind);

/// <summary>
///     A class solver's generated <c>INumosScratchTarget</c>, or the scratch hook of a class in a chain.
/// </summary>
/// <param name="Type">The solver to reopen.</param>
/// <param name="Resets">The resets in member declaration order.</param>
/// <param name="Hook">
///     How the class takes part in the <c>ResetNumosScratch</c> hook. With <see cref="StateHookKind.None" />, the
///     interface member resets inline.
/// </param>
/// <param name="ImplementsInterface">Whether the class implements <c>INumosScratchTarget</c>, because no base class does.</param>
internal sealed record ScratchTypeModel(
    PartialTypeModel Type,
    EquatableArray<ScratchResetModel> Resets,
    StateHookKind Hook = StateHookKind.None,
    bool ImplementsInterface = true);

/// <summary>
///     Reads <c>[NumosScratch]</c> members into resets.
/// </summary>
internal static class ScratchMember
{
    /// <summary>
    ///     Reports a <c>[NumosScratch]</c> that can't take effect: one next to another mark, or one outside a class
    ///     solver.
    /// </summary>
    /// <param name="member">The scratch member.</param>
    /// <param name="serialize">The member's <c>[NumosSerialize]</c>, or null.</param>
    /// <param name="displayName">The member qualified by its owner.</param>
    /// <param name="location">Where the diagnostic points.</param>
    /// <param name="diagnostics">Receives the diagnostic.</param>
    public static void ReportMisplaced(
        ISymbol member, AttributeData? serialize, string displayName, LocationInfo? location,
        List<DiagnosticInfo> diagnostics)
    {
        if (serialize is not null)
            diagnostics.Add(DiagnosticInfo.Create(StateDiagnostics.ScratchWithOtherMark, location, displayName, "NumosSerialize"));
        else if (StateSymbols.IsIgnored(member))
            diagnostics.Add(DiagnosticInfo.Create(StateDiagnostics.ScratchWithOtherMark, location, displayName, "NumosIgnore"));
        else
            diagnostics.Add(DiagnosticInfo.Create(StateDiagnostics.ScratchOutsideSolver, location, displayName));
    }

    /// <summary>
    ///     Picks the reset for one <c>[NumosScratch]</c> field or property, or reports why there is none.
    /// </summary>
    /// <param name="owner">The type that declares <paramref name="member" />.</param>
    /// <param name="member">
    ///     A field or property that <see cref="StateSymbols.TryGetMember" /> accepts. Indexers and backing fields are
    ///     reported by <see cref="StateSymbols.ReportUnsupportedMark" />.
    /// </param>
    /// <param name="classSolver">Whether <paramref name="owner" /> is a class solver.</param>
    /// <param name="location">Where diagnostics about the member point.</param>
    /// <param name="compilation">The compilation that declares <paramref name="owner" />.</param>
    /// <param name="diagnostics">Receives the diagnostic when there is no reset.</param>
    /// <param name="cancellationToken">The token to observe.</param>
    /// <returns>The reset, or null after a diagnostic.</returns>
    /// <remarks>
    ///     An assignable member gets <c>default</c>. An initializer on it is an error, because the reset does not run
    ///     the initializer again. The reset clears a member that it cannot assign, when the type of that member is a
    ///     class with a parameterless <c>Clear()</c>.
    /// </remarks>
    public static ScratchResetModel? TryParse(
        INamedTypeSymbol owner, ISymbol member, bool classSolver, LocationInfo? location, Compilation compilation,
        List<DiagnosticInfo> diagnostics, CancellationToken cancellationToken)
    {
        string displayName = owner.ToDisplayString() + "." + member.Name;
        AttributeData? serialize = StateSymbols.FindSerialize(member);
        if (!classSolver || member.IsStatic || member is IFieldSymbol { IsConst: true } || serialize is not null ||
            StateSymbols.IsIgnored(member))
        {
            ReportMisplaced(member, serialize, displayName, location, diagnostics);
            return null;
        }

        string memberName = CodeWriter.Escape(member.Name);
        (bool assignable, ITypeSymbol type) = member switch
        {
            IFieldSymbol field => (!field.IsReadOnly, field.Type),
            IPropertySymbol property => (property.SetMethod is { IsInitOnly: false }, property.Type),
            _ => (false, null!),
        };

        if (assignable && HasInitializer(member, cancellationToken))
        {
            diagnostics.Add(DiagnosticInfo.Create(StateDiagnostics.ScratchInitializer, location, displayName));
            return null;
        }

        if (assignable)
            return new ScratchResetModel(memberName, ScratchResetKind.Default);

        if (HasClear(type, owner, compilation))
            return new ScratchResetModel(memberName, ScratchResetKind.Clear);

        diagnostics.Add(DiagnosticInfo.Create(StateDiagnostics.ScratchNotResettable, location, displayName, type.ToDisplayString()));
        return null;
    }

    private static bool HasInitializer(ISymbol member, CancellationToken cancellationToken)
    {
        foreach (SyntaxReference reference in member.DeclaringSyntaxReferences)
        {
            if (reference.GetSyntax(cancellationToken) is VariableDeclaratorSyntax { Initializer: not null }
                or PropertyDeclarationSyntax { Initializer: not null })
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    ///     Whether <paramref name="type" /> is a reference type with an instance <c>Clear()</c> that
    ///     <paramref name="owner" /> can call.
    /// </summary>
    /// <remarks>
    ///     A struct is left out, because a readonly field or a getter hands out a copy, and clearing the copy changes
    ///     nothing.
    /// </remarks>
    private static bool HasClear(ITypeSymbol type, INamedTypeSymbol owner, Compilation compilation)
    {
        if (!type.IsReferenceType || type is ITypeParameterSymbol)
            return false;

        for (ITypeSymbol? current = type; current is not null; current = current.BaseType)
        {
            if (HasOwnClear(current, owner, compilation))
                return true;
        }

        // A class can implement an interface's Clear explicitly, as an array does IList.Clear, and then the call
        // doesn't compile. Only an interface-typed member reaches Clear through its interfaces.
        if (type.TypeKind != TypeKind.Interface)
            return false;

        foreach (INamedTypeSymbol candidate in type.AllInterfaces)
        {
            if (HasOwnClear(candidate, owner, compilation))
                return true;
        }

        return false;
    }

    private static bool HasOwnClear(ITypeSymbol type, INamedTypeSymbol owner, Compilation compilation)
    {
        foreach (ISymbol candidate in type.GetMembers("Clear"))
        {
            if (candidate is IMethodSymbol
                {
                    IsStatic: false,
                    MethodKind: MethodKind.Ordinary,
                    Parameters.Length: 0,
                    TypeParameters.Length: 0,
                } method &&
                compilation.IsSymbolAccessibleWithin(method, owner))
            {
                return true;
            }
        }

        return false;
    }
}
