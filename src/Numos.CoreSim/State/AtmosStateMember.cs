namespace Numos.CoreSim.State;

/// <summary>
///     Describes one <see cref="NumosSerializeAttribute" /> member of a type with generated state code, so a tool can
///     show and edit it without reflection.
/// </summary>
/// <remarks>
///     <para>
///         The <c>Numos.API</c> source generator builds these. For a class solver or a <c>[SimulationComponent]</c>
///         class, get them from <see cref="INumosStateDescribed" />, or through
///         <c>AtmosWorldSolverPipeline.TryGetState</c> and <c>AtmosSimulation.TryGetComponentState</c>. For a type that
///         Numos builds from data, such as a solver configuration, a gas component, or <see cref="AtmosConfig" />, get
///         them from <see cref="Advanced.INumosState{TSelf}.StateMembers" />.
///     </para>
///     <para>
///         A host changes a class solver or a simulation component in place, so its members have a
///         <see cref="SetValue" />. A type built from data is a value that the world copies, so its members have a
///         <see cref="WithValue" /> instead, which returns a changed copy. No member has both.
///     </para>
///     <para>
///         Only a number, <see langword="bool" />, <see langword="string" />, or enum member, or a nullable form of
///         one, has a <see cref="SetValue" /> or a <see cref="WithValue" />. A member marked
///         <c>[NumosSerialize(HostEditable = false)]</c> has neither, because the recording boundary does not hash it
///         and thus cannot find the edit. Change such a member through a solver command.
///     </para>
///     <para>
///         Call <see cref="SetValue" /> from host code between ticks, as for any other host edit. Numos records the
///         change at the next recording boundary.
///     </para>
/// </remarks>
public sealed class AtmosStateMember
{
    /// <summary>
    ///     Creates a descriptor. Generated code calls this.
    /// </summary>
    /// <param name="name">The member name as declared.</param>
    /// <param name="wireName">The name the member's wire id hashes.</param>
    /// <param name="valueType">The member's runtime type. A quantity alias is its storage primitive.</param>
    /// <param name="getValue">Reads the member from an instance of the declaring type.</param>
    /// <param name="unit">The quantity alias in the member's declaration, or <see langword="null" />.</param>
    /// <param name="setValue">Writes the member in place, or <see langword="null" />.</param>
    /// <param name="withValue">Returns a copy with the member changed, or <see langword="null" />.</param>
    /// <param name="description">The text of the member's <c>[Description]</c>, or <see langword="null" />.</param>
    /// <param name="minimum">The lower bound of the member's <c>[Range]</c>, or <see langword="null" />.</param>
    /// <param name="maximum">The upper bound of the member's <c>[Range]</c>, or <see langword="null" />.</param>
    /// <param name="minimumIsExclusive">
    ///     <see langword="true" /> if the value of <paramref name="minimum" /> is out of range.
    /// </param>
    /// <param name="maximumIsExclusive">
    ///     <see langword="true" /> if the value of <paramref name="maximum" /> is out of range.
    /// </param>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="name" />, <paramref name="wireName" />, <paramref name="valueType" />, or
    ///     <paramref name="getValue" /> is <see langword="null" />.
    /// </exception>
    /// <exception cref="ArgumentException">
    ///     <paramref name="setValue" /> and <paramref name="withValue" /> are not <see langword="null" />.
    /// </exception>
    public AtmosStateMember(
        string name, string wireName, Type valueType, Func<object, object?> getValue, string? unit = null,
        Action<object, object?>? setValue = null, Func<object, object?, object>? withValue = null,
        string? description = null, double? minimum = null, double? maximum = null, bool minimumIsExclusive = false,
        bool maximumIsExclusive = false)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(wireName);
        ArgumentNullException.ThrowIfNull(valueType);
        ArgumentNullException.ThrowIfNull(getValue);
        if (setValue is not null && withValue is not null)
            throw new ArgumentException("A member is either written in place or copied, not both.", nameof(withValue));

        Name = name;
        WireName = wireName;
        ValueType = valueType;
        GetValue = getValue;
        Unit = unit;
        SetValue = setValue;
        WithValue = withValue;
        Description = description;
        Minimum = minimum;
        Maximum = maximum;
        MinimumIsExclusive = minimumIsExclusive;
        MaximumIsExclusive = maximumIsExclusive;
    }

    /// <summary>
    ///     Gets the member name as declared.
    /// </summary>
    public string Name { get; }

    /// <summary>
    ///     Gets the name the member's wire id hashes: <see cref="Name" />, or the name passed to
    ///     <see cref="NumosSerializeAttribute(string)" />.
    /// </summary>
    public string WireName { get; }

    /// <summary>
    ///     Gets the member's runtime type. A quantity alias such as <c>Kelvin</c> is its storage primitive here, and
    ///     <see cref="Unit" /> keeps the alias name.
    /// </summary>
    public Type ValueType { get; }

    /// <summary>
    ///     Gets the quantity alias the member is declared with, such as <c>Kelvin</c>, or <see langword="null" /> for a
    ///     member declared with any other type.
    /// </summary>
    public string? Unit { get; }

    /// <summary>
    ///     Gets the text of the member's <see cref="System.ComponentModel.DescriptionAttribute" />, or
    ///     <see langword="null" /> when it has none.
    /// </summary>
    public string? Description { get; }

    /// <summary>
    ///     Gets the lower bound of the member's <see cref="System.ComponentModel.DataAnnotations.RangeAttribute" />, or
    ///     <see langword="null" /> when it has none.
    /// </summary>
    /// <remarks>
    ///     The bound is in the member's own unit (see <see cref="Unit" />). Numos does not apply the bound. A tool
    ///     examines it before an edit, and the world also examines the value when it gets it.
    /// </remarks>
    public double? Minimum { get; }

    /// <summary>
    ///     Gets the upper bound of the member's <see cref="System.ComponentModel.DataAnnotations.RangeAttribute" />, or
    ///     <see langword="null" /> when it has none.
    /// </summary>
    /// <remarks>
    ///     The bound is in the member's own unit (see <see cref="Unit" />).
    /// </remarks>
    public double? Maximum { get; }

    /// <summary>
    ///     Gets <see langword="true" /> if the value of <see cref="Minimum" /> is out of range.
    /// </summary>
    public bool MinimumIsExclusive { get; }

    /// <summary>
    ///     Gets <see langword="true" /> if the value of <see cref="Maximum" /> is out of range.
    /// </summary>
    public bool MaximumIsExclusive { get; }

    /// <summary>
    ///     Gets whether <see cref="SetValue" /> is present.
    /// </summary>
    public bool CanWrite => SetValue is not null;

    /// <summary>
    ///     Gets the reader. It takes an instance of the declaring type and returns the member's value, boxed.
    /// </summary>
    /// <remarks>
    ///     A collection or nested state value is the live instance the member holds. Do not change it through this
    ///     reference.
    /// </remarks>
    /// <exception cref="InvalidCastException">The argument is not an instance of the declaring type.</exception>
    public Func<object, object?> GetValue { get; }

    /// <summary>
    ///     Gets the writer, or <see langword="null" /> when <see cref="CanWrite" /> is <see langword="false" />. It takes
    ///     an instance of the declaring type and the new value.
    /// </summary>
    /// <remarks>
    ///     The value must be a boxed <see cref="ValueType" />, or <see langword="null" /> for a nullable member. The
    ///     writer does not convert, so a <see langword="double" /> for a <see langword="float" /> member throws.
    /// </remarks>
    /// <exception cref="InvalidCastException">
    ///     The first argument is not an instance of the declaring type, or the value is not a <see cref="ValueType" />.
    /// </exception>
    /// <exception cref="ArgumentNullException">The value is <see langword="null" /> and the member is not nullable.</exception>
    public Action<object, object?>? SetValue { get; }

    /// <summary>
    ///     Gets the copy function, or <see langword="null" /> when tools must not change the member. It takes an
    ///     instance of the declaring type and the new value, and returns a new instance with that member changed.
    /// </summary>
    /// <remarks>
    ///     <para>
///         The function builds the copy in the same way as a load from saved state builds the type, from all state
///         members of the instance. A member that is not state gets the value the constructor gives it. A collection,
///         nested state value, or gas reference in the copy is the same instance the original holds. The instance that
///         you give does not change.
    ///     </para>
    ///     <para>
///         The value must be a boxed <see cref="ValueType" />, or <see langword="null" /> for a nullable member. The
///         function does not convert, so a <see langword="double" /> for a <see langword="float" /> member throws.
    ///     </para>
    /// </remarks>
    /// <exception cref="InvalidCastException">
    ///     The first argument is not an instance of the declaring type, or the value is not a <see cref="ValueType" />.
    /// </exception>
    /// <exception cref="ArgumentNullException">
    ///     The value is <see langword="null" /> and the member is not nullable.
    /// </exception>
    public Func<object, object?, object>? WithValue { get; }

    /// <summary>
    ///     Returns the member name and type.
    /// </summary>
    public override string ToString() => Name + " (" + ValueType.Name + ")";
}

/// <summary>
///     Implemented by the source generator for a class solver or a <c>[SimulationComponent]</c> class with
///     <see cref="NumosSerializeAttribute" /> members.
/// </summary>
/// <remarks>
///     Do not implement it by hand. The generator keeps the list in step with the state walker.
/// </remarks>
public interface INumosStateDescribed
{
    /// <summary>
    ///     Gets one descriptor per marked member, in declaration order. The members of a base class come first.
    /// </summary>
    /// <remarks>
    ///     Every instance of a type returns the same list.
    /// </remarks>
    IReadOnlyList<AtmosStateMember> StateMembers { get; }
}
