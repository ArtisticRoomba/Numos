using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace Numos.API.Generators.Common;

/// <summary>
///     Symbol and operation lookups shared by the generators and analyzers.
/// </summary>
internal static class SymbolExtensions
{
    /// <summary>
    ///     Gets the first attribute on <paramref name="symbol" /> that has the class <paramref name="attributeType" />,
    ///     or null. When <paramref name="attributeType" /> is null, the result is null.
    /// </summary>
    public static AttributeData? FindAttribute(this ISymbol symbol, INamedTypeSymbol? attributeType)
    {
        if (attributeType is null)
            return null;

        foreach (AttributeData attribute in symbol.GetAttributes())
        {
            if (SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, attributeType))
                return attribute;
        }

        return null;
    }

    /// <summary>
    ///     Gets the first attribute on <paramref name="symbol" /> with a class that has the metadata name
    ///     <paramref name="metadataName" />, or null.
    /// </summary>
    public static AttributeData? FindAttribute(this ISymbol symbol, string metadataName)
    {
        foreach (AttributeData attribute in symbol.GetAttributes())
        {
            if (attribute.AttributeClass is { } attributeClass &&
                PartialTypeModel.GetMetadataName(attributeClass) == metadataName)
                return attribute;
        }

        return null;
    }

    public static bool HasAttribute(this ISymbol symbol, INamedTypeSymbol? attributeType) =>
        symbol.FindAttribute(attributeType) is not null;

    public static bool HasAttribute(this ISymbol symbol, string metadataName) =>
        symbol.FindAttribute(metadataName) is not null;

    /// <summary>
    ///     Gets the named argument <paramref name="name" /> when the attribute sets it.
    /// </summary>
    public static bool TryGetNamed(this AttributeData attribute, string name, out TypedConstant value)
    {
        foreach (KeyValuePair<string, TypedConstant> argument in attribute.NamedArguments)
        {
            if (argument.Key == name)
            {
                value = argument.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    /// <summary>
    ///     Returns <see langword="true" /> if <paramref name="type" /> is <paramref name="expected" /> or a
    ///     construction of it.
    /// </summary>
    public static bool Is(this ITypeSymbol type, INamedTypeSymbol? expected)
    {
        return expected is not null && SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, expected);
    }

    /// <summary>
    ///     Gets the short name a diagnostic message shows for <paramref name="type" />.
    /// </summary>
    public static string Display(this ITypeSymbol type)
    {
        return type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
    }

    public static bool Implements(this INamedTypeSymbol type, string interfaceMetadataName)
    {
        foreach (INamedTypeSymbol candidate in type.AllInterfaces)
        {
            if (PartialTypeModel.GetMetadataName(candidate) == interfaceMetadataName)
                return true;
        }

        return false;
    }

    /// <summary>
    ///     Gets the compiler-generated backing field of <paramref name="property" /> in <paramref name="type" />,
    ///     or null.
    /// </summary>
    /// <remarks>
    ///     Auto-properties, positional record properties, and <c>field</c>-keyword properties have one. The field
    ///     is in the type that declares the property, so an inherited property has none in a derived type.
    /// </remarks>
    public static IFieldSymbol? FindBackingField(this INamedTypeSymbol type, IPropertySymbol property)
    {
        foreach (ISymbol candidate in type.GetMembers())
        {
            if (candidate is IFieldSymbol backing && SymbolEqualityComparer.Default.Equals(backing.AssociatedSymbol, property))
                return backing;
        }

        return null;
    }

    public static bool HasBackingField(this INamedTypeSymbol type, IPropertySymbol property) =>
        type.FindBackingField(property) is not null;

    /// <summary>
    ///     Returns <see langword="true" /> if generated code that is not in <paramref name="type" /> can call a
    ///     parameterless constructor of it.
    /// </summary>
    public static bool HasAccessibleParameterlessConstructor(this INamedTypeSymbol type)
    {
        foreach (IMethodSymbol constructor in type.InstanceConstructors)
        {
            if (constructor.Parameters.Length == 0 &&
                PartialSyntax.IsAccessibleFromNamespace(constructor.DeclaredAccessibility))
                return true;
        }

        return false;
    }

    /// <summary>
    ///     Returns <see langword="true" /> if code in <paramref name="derived" /> can get access to
    ///     <paramref name="member" />, which a base class of <paramref name="derived" /> declares.
    /// </summary>
    public static bool IsVisibleFromDerived(this ISymbol member, INamedTypeSymbol derived)
    {
        bool sameAssembly = SymbolEqualityComparer.Default.Equals(member.ContainingAssembly, derived.ContainingAssembly);
        return member.DeclaredAccessibility switch
        {
            Accessibility.Public or Accessibility.Protected or Accessibility.ProtectedOrInternal => true,
            Accessibility.Internal or Accessibility.ProtectedAndInternal => sameAssembly,
            _ => false,
        };
    }

    public static bool IsOverridableHook(this IMethodSymbol method) =>
        method.MethodKind == MethodKind.Ordinary && !method.IsStatic && !method.IsGenericMethod &&
        !method.IsSealed && method.RefKind == RefKind.None &&
        (method.IsVirtual || method.IsOverride || method.IsAbstract);

    public static bool HasSameParameters(this IMethodSymbol method, IMethodSymbol other)
    {
        if (method.Arity != other.Arity || method.Parameters.Length != other.Parameters.Length)
            return false;

        for (int i = 0; i < method.Parameters.Length; i++)
        {
            var left = method.Parameters[i];
            var right = other.Parameters[i];
            if (left.RefKind != right.RefKind || !SymbolEqualityComparer.Default.Equals(left.Type, right.Type))
                return false;
        }

        return true;
    }

    /// <summary>
    ///     Gets the accessibility keywords for an override of <paramref name="method" /> declared in
    ///     <paramref name="derived" />.
    /// </summary>
    public static string OverrideAccessibility(this IMethodSymbol method, INamedTypeSymbol derived)
    {
        bool sameAssembly = SymbolEqualityComparer.Default.Equals(method.ContainingAssembly, derived.ContainingAssembly);
        return method.DeclaredAccessibility switch
        {
            Accessibility.Public => "public",
            Accessibility.Internal => "internal",
            Accessibility.ProtectedAndInternal => "private protected",
            // An override of a protected internal member in a different assembly must not have the internal part.
            Accessibility.ProtectedOrInternal => sameAssembly ? "protected internal" : "protected",
            _ => "protected",
        };
    }

    /// <summary>
    ///     Gets the operand in all the conversions around <paramref name="operation" />.
    /// </summary>
    public static IOperation SkipConversions(this IOperation operation)
    {
        while (operation is IConversionOperation conversion)
            operation = conversion.Operand;

        return operation;
    }

    /// <summary>
    ///     Gets the outermost conversion around <paramref name="operation" />, or <paramref name="operation" /> when
    ///     no conversion is around it.
    /// </summary>
    public static IOperation WithParentConversions(this IOperation operation)
    {
        while (operation.Parent is IConversionOperation conversion)
            operation = conversion;

        return operation;
    }
}
