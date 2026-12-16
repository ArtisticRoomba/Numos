using Numos.API.Generators.Common;

namespace Numos.API.Generators.State;

/// <param name="Id">The field's wire id, hashed from its wire name.</param>
/// <param name="MemberName">The escaped member name to read the value from.</param>
/// <param name="Shape">The member's type. Aliases are resolved by the time a field reaches the emitter.</param>
/// <param name="Name">The unescaped member name, which constructor parameters bind to.</param>
/// <param name="Settable">Whether an object initializer can assign the member (a mutable field, or a set/init accessor).</param>
/// <param name="InitOnly">
///     Whether the member can only be assigned in an object initializer. Other settable members are assigned after
///     construction, and only when the data contains them, so a missing one keeps whatever the constructor set.
/// </param>
/// <param name="WireName">The name <paramref name="Id" /> hashes, registered at run time so diffs can print it.</param>
/// <param name="HostEditable">
///     False for a member marked <c>[NumosSerialize(HostEditable = false)]</c> on a type restored in place, which the
///     recording boundary leaves out of its hash.
/// </param>
/// <param name="Unit">
///     The quantity alias the member is declared with, such as <c>Kelvin</c>, or null. Resolving the shape loses the
///     alias, so the declaration keeps it here for the member descriptors.
/// </param>
/// <param name="Order">The member's position in declaration order, which the member descriptors follow.</param>
/// <param name="Description">The text of the member's <c>[Description]</c>, or null.</param>
/// <param name="Range">The member's <c>[Range]</c>, or null when it has none or is not a number.</param>
internal sealed record StateFieldModel(
    int Id,
    string MemberName,
    StateShape Shape,
    string Name,
    bool Settable,
    bool InitOnly,
    string WireName,
    bool HostEditable = true,
    string? Unit = null,
    int Order = 0,
    string? Description = null,
    StateRangeModel? Range = null);

/// <summary>
///     The limits of a <c>System.ComponentModel.DataAnnotations.RangeAttribute</c>, read at build time.
/// </summary>
internal sealed record StateRangeModel(
    double Minimum,
    double Maximum,
    bool MinimumIsExclusive,
    bool MaximumIsExclusive);

/// <param name="Name">The parameter name.</param>
/// <param name="Shape">The parameter type, classified with <see cref="StateShape.FromParameter" />.</param>
/// <param name="TypeDisplay">The parameter type as written, for diagnostics.</param>
/// <param name="DefaultLiteral">
///     The parameter's default value as a C# literal (<c>default</c> for null), or null when it has none.
/// </param>
internal sealed record StateParameterModel(string Name, StateShape Shape, string TypeDisplay, string? DefaultLiteral);

/// <param name="Parameters">The constructor's parameters in order.</param>
internal sealed record StateConstructorModel(EquatableArray<StateParameterModel> Parameters);

/// <summary>
///     How the generated reader builds a value: constructor arguments, then initializer assignments, both as complete
///     expressions over the <c>field{id}</c>/<c>has{id}</c> locals.
/// </summary>
internal sealed record StateReadPlan(EquatableArray<string> Arguments, EquatableArray<StateInitializerModel> Initializers)
{
    /// <summary>
    ///     Gets the plan with no arguments and no initializers, for a type that is restored in place.
    /// </summary>
    public static StateReadPlan Empty { get; } = new(EquatableArray<string>.Empty, EquatableArray<StateInitializerModel>.Empty);
}

/// <param name="MemberName">The escaped member to assign.</param>
/// <param name="Expression">The value to assign.</param>
/// <param name="Id">The field id, whose <c>has{id}</c> local guards an assignment after construction.</param>
/// <param name="AfterConstruction">
///     Whether to assign after construction when the field was read, rather than in the object initializer.
/// </param>
internal sealed record StateInitializerModel(string MemberName, string Expression, int Id, bool AfterConstruction);

/// <summary>
///     How a solver configuration's generated <c>CreateSnapshot</c> works.
/// </summary>
internal enum SnapshotKind
{
    /// <summary>
    ///     Not generated: the type isn't a solver configuration, or it writes its own.
    /// </summary>
    None,

    /// <summary>
    ///     Every member is provably immutable, so the snapshot is the instance itself.
    /// </summary>
    Self,

    /// <summary>
    ///     A round trip through the wire format, which deep-copies and re-resolves gas references.
    /// </summary>
    Copy,
}

/// <summary>
///     How one class takes part in a group of generated hooks that a derived class overrides.
/// </summary>
/// <remarks>
///     The state, <c>[SolverDependency]</c>, and <c>[SolverCommand]</c> generators share this scheme. A class
///     introduces the hook when its base classes have no hook. A derived class with its own members overrides the hook
///     and calls the base. In a sealed class, the dependency and command hooks are <c>private</c>, not
///     <c>protected virtual</c>.
/// </remarks>
internal enum StateHookKind
{
    /// <summary>
    ///     The class has no hooks of the group. Its generated interface members, if any, do the work inline.
    /// </summary>
    None,

    /// <summary>
    ///     The class declares the hooks as <c>protected virtual</c>, because no base class has them.
    /// </summary>
    Introduce,

    /// <summary>
    ///     The class overrides a base class's hooks for its own members and calls the base first.
    /// </summary>
    Override,

    /// <summary>
    ///     A base class has the hooks and this class adds nothing to them.
    /// </summary>
    Inherit,
}

/// <param name="Id">The field's wire id.</param>
/// <param name="WireName">The name the id hashes.</param>
/// <param name="Description">What the field's codec writes, from <see cref="SchemaFingerprints.Describe" />.</param>
internal sealed record SchemaEntry(int Id, string WireName, string Description);

/// <summary>
///     The state hooks of one class in a chain of classes restored in place, and what its generated interface members
///     cover.
/// </summary>
/// <param name="Kind">How the class takes part in the state hooks. Never <see cref="StateHookKind.None" />.</param>
/// <param name="ImplementsTarget">
///     Whether the class implements <c>INumosStateTarget</c>, because no base class does.
/// </param>
/// <param name="ChainHasFields">Whether the class or a base class has a state field.</param>
/// <param name="ChainHasBulk">Whether the class or a base class has a field that is not host-editable.</param>
/// <param name="EmitsSchemaFields">
///     <see langword="true" /> if the class gives its schema entries to a derived class in a different assembly. It
///     gives the entries as a <c>protected</c> constant, and the fingerprints of their nested types through a
///     <c>protected</c> fold method. Only a class restored in place that is not sealed does this.
/// </param>
/// <param name="HidesSchemaFields">
///     <see langword="true" /> if a base class has the schema entries constant and the fold method, so this class
///     declares them with <c>new</c>.
/// </param>
/// <param name="SchemaFields">The constant's text: wire name and description of every entry, each ended by a zero.</param>
internal sealed record StateHooksModel(
    StateHookKind Kind,
    bool ImplementsTarget,
    bool ChainHasFields,
    bool ChainHasBulk,
    bool EmitsSchemaFields,
    bool HidesSchemaFields,
    string SchemaFields = "");

/// <summary>
///     The schema fingerprint that a generated type gives, and how it reads the part that is known only at run time.
/// </summary>
/// <param name="Fingerprint">
///     The value of the generated constant. It is the full fingerprint when <paramref name="Expression" /> is null.
///     If the expression is not null, the constant includes only the field entries, and the expression folds the
///     nested types into it.
/// </param>
/// <param name="Expression">
///     C# that calculates the full fingerprint from the constant at run time, or null when the generator knows the
///     fingerprint.
/// </param>
/// <param name="FoldFields">
///     For a class restored in place with the fold method: each field of the chain in this compilation that contains
///     nested state types, in ascending id order. Each field has the C# of each nested fingerprint for it.
/// </param>
/// <param name="FoldBase">
///     The base class in a different assembly, or null. Its fold method includes the fields that this compilation
///     cannot read.
/// </param>
internal sealed record SchemaModel(
    ulong Fingerprint,
    string? Expression,
    EquatableArray<SchemaFoldField> FoldFields = default,
    string? FoldBase = null);

/// <param name="Id">The field's wire id.</param>
/// <param name="Terms">The C# of each nested fingerprint for the field, in order.</param>
internal sealed record SchemaFoldField(int Id, EquatableArray<string> Terms);

/// <param name="Type">The type to reopen.</param>
/// <param name="TypeName">The fully qualified type, used as the interface's type argument.</param>
/// <param name="IsReferenceType">Whether generated equality and ordering need null checks.</param>
/// <param name="IsSolverConfiguration">Whether to implement <c>IAtmosSolverConfiguration</c>'s equality and hash.</param>
/// <param name="IsWorldSolver">
///     Whether the type is a class solver, which gets <c>INumosStateTarget</c> rather than <c>INumosState&lt;T&gt;</c>.
/// </param>
/// <param name="StateKey">The constant the type's <c>Key</c> property returns, or null.</param>
/// <param name="Snapshot">Whether and how to generate <c>CreateSnapshot</c>.</param>
/// <param name="Fields">The state fields in ascending id order.</param>
/// <param name="Read">How the reader constructs the value.</param>
/// <param name="ComponentKey">
///     The <c>[SimulationComponent]</c> key, or null when the type is not a simulation component. A component is
///     restored in place like a class solver, and also gets <c>ISimulationComponentDefinition&lt;T&gt;</c>.
/// </param>
/// <param name="Hooks">
///     The state hooks, or null when the type has none and its interface members do the work inline: a sealed type
///     whose base classes hold no state.
/// </param>
/// <param name="Schema">
///     The schema fingerprint, or null for a base class that only gets hooks. The generator sets it when it resolves
///     the declaration.
/// </param>
/// <param name="IsGasComponent">
///     <see langword="true" /> if the type is a <c>[GasComponent]</c> struct, which also gets
///     <c>IGasComponent&lt;T&gt;</c>. Its <paramref name="StateKey" /> is the attribute's key.
/// </param>
internal sealed record StateTypeModel(
    PartialTypeModel Type,
    string TypeName,
    bool IsReferenceType,
    bool IsSolverConfiguration,
    bool IsWorldSolver,
    string? StateKey,
    SnapshotKind Snapshot,
    EquatableArray<StateFieldModel> Fields,
    StateReadPlan Read,
    string? ComponentKey = null,
    StateHooksModel? Hooks = null,
    SchemaModel? Schema = null,
    bool IsGasComponent = false)
{
    /// <summary>
    ///     Gets whether Numos reads state back into an existing instance, so the type gets
    ///     <c>INumosStateTarget</c> rather than <c>INumosState&lt;T&gt;</c>.
    /// </summary>
    public bool RestoresInPlace => IsWorldSolver || ComponentKey is not null;
}

/// <summary>
///     A state field before alias resolution, with the location its type diagnostic points at.
/// </summary>
internal sealed record StateFieldDeclaration(StateFieldModel Field, string DisplayName, LocationInfo? Location)
{
    /// <summary>
    ///     Resolves quantity aliases in the field's shape and reports a type the generator cannot handle.
    /// </summary>
    /// <param name="aliases">The units catalog.</param>
    /// <param name="diagnostics">Receives the unsupported-type diagnostic.</param>
    /// <param name="describeDeclared">
    ///     Whether the diagnostic names the type as declared. Otherwise it names only the unsupported part.
    /// </param>
    /// <returns>The field with its shape resolved, or null when part of the shape is unsupported.</returns>
    public StateFieldModel? Resolve(
        EquatableArray<QuantityAlias> aliases, List<DiagnosticInfo> diagnostics, bool describeDeclared)
    {
        StateShape shape = Field.Shape.Resolve(aliases);
        if (shape.FindUnsupported() is not { } unsupported)
            return Field with { Shape = shape };

        diagnostics.Add(
            DiagnosticInfo.Create(
                StateDiagnostics.UnsupportedType,
                Location,
                DisplayName,
                describeDeclared && shape.Kind != StateShapeKind.Unsupported ? shape.DescribeDeclared() : unsupported,
                unsupported));

        return null;
    }
}

/// <summary>
///     What the transform knows about one type with <c>[NumosSerialize]</c> or <c>[NumosScratch]</c> members.
///     <see cref="Fields" /> is empty when a diagnostic already ruled out generating anything.
/// </summary>
/// <param name="Prototype">
///     The model without its fields and read plan. Resolving the declaration fills those in.
/// </param>
/// <param name="DisplayName">The type for diagnostics.</param>
/// <param name="Location">Where type-level diagnostics point.</param>
/// <param name="Registration">The solver configuration to register for loading, or null.</param>
/// <param name="CanGenerate">False once a diagnostic has ruled out generating anything.</param>
/// <param name="HasState">
///     Whether the type marks a <c>[NumosSerialize]</c> member. A class solver with only <c>[NumosScratch]</c> members
///     gets <see cref="Scratch" /> and no state interface.
/// </param>
/// <param name="Fields">The state fields in ascending id order, before alias resolution.</param>
/// <param name="Constructors">
///     Each constructor that the generated reader can call. The list is empty for a type restored in place, which
///     has no reader.
/// </param>
/// <param name="Scratch">The class solver's scratch resets, or null when it has no <c>[NumosScratch]</c> member.</param>
/// <param name="Diagnostics">Diagnostics found so far.</param>
/// <param name="Chain">What the type's base classes add, or null when it derives from object.</param>
/// <param name="Nested">
///     The nested state types in this compilation that the fields of the type and of its base classes contain, for
///     the fingerprint.
/// </param>
/// <param name="GasComponentKey">The gas component's key and location, for the duplicate key check, or null.</param>
internal sealed record StateTypeDeclaration(
    StateTypeModel Prototype,
    string DisplayName,
    LocationInfo? Location,
    SolverConfigurationRegistration? Registration,
    bool CanGenerate,
    bool HasState,
    EquatableArray<StateFieldDeclaration> Fields,
    EquatableArray<StateConstructorModel> Constructors,
    ScratchTypeModel? Scratch,
    EquatableArray<DiagnosticInfo> Diagnostics,
    StateChainDeclaration? Chain = null,
    EquatableArray<NestedSchema> Nested = default,
    GasComponentKeyDeclaration? GasComponentKey = null);

/// <param name="Key">The key the <c>[GasComponent]</c> attribute passes.</param>
/// <param name="DisplayName">The struct, for diagnostics.</param>
/// <param name="Location">Where the duplicate key diagnostic points.</param>
internal sealed record GasComponentKeyDeclaration(string Key, string DisplayName, LocationInfo? Location);

/// <summary>
///     A base class that is neither a class solver nor a simulation component, analyzed by the class restored in place
///     that derives from it. That class emits the base's hooks.
/// </summary>
/// <param name="Prototype">The base's model without its fields. <see cref="StateTypeModel.Hooks" /> is set.</param>
/// <param name="Fields">The base's own state fields in ascending id order, before alias resolution.</param>
/// <param name="Scratch">The base's scratch hook, or null when it has no <c>[NumosScratch]</c> member.</param>
/// <param name="CanGenerate">False once a diagnostic has ruled out generating the base's hooks.</param>
/// <remarks>
///     The diagnostics about the base live in <see cref="StateChainDeclaration.LevelDiagnostics" />.
/// </remarks>
internal sealed record StateLevelDeclaration(
    StateTypeModel Prototype,
    EquatableArray<StateFieldDeclaration> Fields,
    ScratchTypeModel? Scratch,
    bool CanGenerate);

/// <summary>
///     What the base classes of a class restored in place contribute, as the derived class's transform found it.
/// </summary>
/// <param name="Levels">
///     The base classes the derived class emits, outermost first: the ones between it and the nearest base class
///     restored in place that hold state or scratch members.
/// </param>
/// <param name="LevelDiagnostics">
///     The diagnostics about those base classes and their members. Two derived classes find the same ones, so they are
///     reported once.
/// </param>
/// <param name="PlainBaseNames">
///     Every base class the derived class analyzes as a level, by fully qualified name. Their own state output is
///     dropped, since a level is restored in place rather than built from data.
/// </param>
/// <param name="ChainFields">
///     Every state field of every base class in this compilation, before alias resolution, for the fingerprint.
/// </param>
/// <param name="MetadataSchema">The schema entries a base class in another assembly published.</param>
/// <param name="FoldBase">
///     The fully qualified base class in a different assembly, or null when there is no such base class. Its fold
///     method folds the nested types of the fields in its schema entries into the fingerprint.
/// </param>
internal sealed record StateChainDeclaration(
    EquatableArray<StateLevelDeclaration> Levels,
    EquatableArray<DiagnosticInfo> LevelDiagnostics,
    EquatableArray<string> PlainBaseNames,
    EquatableArray<StateFieldDeclaration> ChainFields,
    EquatableArray<SchemaEntry> MetadataSchema,
    string? FoldBase = null);

/// <param name="Model">The base's hooks to emit, or null when the base has errors or no state fields of its own.</param>
/// <param name="Scratch">The base's scratch hook to emit, or null.</param>
internal sealed record StateLevelOutput(StateTypeModel? Model, ScratchTypeModel? Scratch);

/// <summary>
///     A resolved declaration: the diagnostics to report and, when there were no errors, the models to emit. The
///     pipeline reads the component registrations from <see cref="Model" />. <see cref="LevelDiagnostics" /> are about
///     the base classes in <see cref="Levels" />, which more than one derived class can share, so the pipeline reports
///     them only one time.
/// </summary>
internal sealed record StateTypeResult(
    StateTypeModel? Model,
    ScratchTypeModel? Scratch,
    SolverConfigurationRegistration? Registration,
    EquatableArray<DiagnosticInfo> Diagnostics,
    EquatableArray<StateLevelOutput> Levels = default,
    EquatableArray<DiagnosticInfo> LevelDiagnostics = default);

/// <summary>
///     A solver configuration the module initializer registers.
/// </summary>
/// <param name="Type">The fully qualified type.</param>
/// <param name="Creatable">
///     <see langword="true" /> if the initializer gives a factory that calls the parameterless constructor of the
///     type.
/// </param>
internal readonly record struct SolverConfigurationRegistration(string Type, bool Creatable);