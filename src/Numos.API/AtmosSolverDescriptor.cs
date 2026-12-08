using System.Collections.ObjectModel;
using JetBrains.Annotations;

namespace Numos.API;

/// <summary>
///     Describes a class solver's stage name, placement, rate, and neighborhood, and creates its instances.
/// </summary>
/// <remarks>
///     <para>
///         The <c>Numos.API</c> source generator builds one descriptor for each class marked
///         <see cref="AtmosSolverAttribute" /> and exposes it as <see cref="IAtmosSolverDefinition{TSelf}.Descriptor" />.
///         A descriptor is immutable.
///     </para>
///     <para>
///         <see cref="RunsPerSecond" /> and <see cref="Interval" /> are both zero when the declaration sets no rate.
///         The stage then runs every tick.
///     </para>
/// </remarks>
[PublicAPI]
public sealed class AtmosSolverDescriptor
{
    /// <summary>
    ///     Makes a descriptor.
    /// </summary>
    /// <param name="name">The stage name.</param>
    /// <param name="solverType">
    ///     The solver class. It must implement <see cref="IAtmosWorldSolver" /> and must not be generic. A checkpoint
    ///     stores its <see cref="Type.FullName" />, so after you rename or move the class, Numos cannot restore
    ///     archives that you saved before.
    /// </param>
    /// <param name="create">Creates a new instance of <paramref name="solverType" /> on each call.</param>
    /// <param name="after">The stage this one runs directly after, or <see langword="null" />.</param>
    /// <param name="before">The stage this one runs directly before, or <see langword="null" />.</param>
    /// <param name="runsPerSecond">Runs per second, or zero when unset.</param>
    /// <param name="interval">The interval in ticks, or zero when unset.</param>
    /// <param name="neighbors">The neighborhood to compile, or <see langword="null" /> for an empty view.</param>
    /// <param name="description">
    ///     A one-line description for tools, or <see langword="null" />. It must not be blank.
    /// </param>
    /// <param name="sharesIntervalWith">
    ///     The stage that gives data to this one in the same tick, or <see langword="null" />. It must not be blank or
    ///     <paramref name="name" />.
    /// </param>
    /// <param name="configurations">
    ///     The keys of the solver configurations the stage reads, or <see langword="null" /> for none. A key must not
    ///     be null or blank, and the list must not contain a key two times.
    /// </param>
    /// <exception cref="ArgumentException">
    ///     <paramref name="name" /> is null, empty, or whitespace. Or <paramref name="solverType" /> does not implement
    ///     <see cref="IAtmosWorldSolver" />, or is generic. Or <paramref name="after" /> and <paramref name="before" />
    ///     are not <see langword="null" />. Or <paramref name="runsPerSecond" /> and <paramref name="interval" /> are
    ///     more than zero. Or <paramref name="description" /> or <paramref name="sharesIntervalWith" /> is empty or
    ///     whitespace. Or <paramref name="sharesIntervalWith" /> is the same as <paramref name="name" />. Or
    ///     <paramref name="configurations" /> has a null, empty, whitespace, or repeated key.
    /// </exception>
    /// <exception cref="ArgumentNullException">
    ///     <paramref name="solverType" /> or <paramref name="create" /> is <see langword="null" />.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="runsPerSecond" /> or <paramref name="interval" /> is negative.
    /// </exception>
    public AtmosSolverDescriptor(
        string name, Type solverType, Func<IAtmosWorldSolver> create,
        string? after = null, string? before = null, int runsPerSecond = 0, int interval = 0,
        AtmosNeighborSelection? neighbors = null, string? description = null, string? sharesIntervalWith = null,
        IEnumerable<string>? configurations = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(solverType);
        ArgumentNullException.ThrowIfNull(create);
        ArgumentOutOfRangeException.ThrowIfNegative(runsPerSecond);
        ArgumentOutOfRangeException.ThrowIfNegative(interval);

        if (!typeof(IAtmosWorldSolver).IsAssignableFrom(solverType))
        {
            throw new ArgumentException(
                $"Solver type {solverType.FullName} does not implement {nameof(IAtmosWorldSolver)}.",
                nameof(solverType));
        }

        // The FullName of a generic type contains the assembly-qualified names of its type arguments, with their
        // versions. Thus, a checkpoint that stores this name does not agree with the type when the version of a
        // dependency changes.
        if (solverType.IsGenericType)
        {
            throw new ArgumentException(
                $"Solver type {solverType} is generic. A checkpoint stores the solver's full type name, so use a " +
                "non-generic class.",
                nameof(solverType));
        }

        if (after is not null && before is not null)
            throw new ArgumentException($"Solver '{name}' sets both after and before.", nameof(before));

        if (description is not null && string.IsNullOrWhiteSpace(description))
        {
            throw new ArgumentException(
                $"Solver '{name}' has a blank description. Pass null instead.",
                nameof(description));
        }

        if (sharesIntervalWith is not null && string.IsNullOrWhiteSpace(sharesIntervalWith))
        {
            throw new ArgumentException(
                $"Solver '{name}' names a blank stage in sharesIntervalWith. Pass null instead.",
                nameof(sharesIntervalWith));
        }

        if (string.Equals(sharesIntervalWith, name, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"Solver '{name}' names itself in sharesIntervalWith. Name the stage that hands data to it.",
                nameof(sharesIntervalWith));
        }

        string[] configurationKeys = configurations?.ToArray() ?? [];
        for (int i = 0; i < configurationKeys.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(configurationKeys[i]))
            {
                throw new ArgumentException(
                    $"Solver '{name}' lists a blank configuration key. Remove it.",
                    nameof(configurations));
            }

            if (Array.IndexOf(configurationKeys, configurationKeys[i], 0, i) >= 0)
            {
                throw new ArgumentException(
                    $"Solver '{name}' lists the configuration key '{configurationKeys[i]}' more than once.",
                    nameof(configurations));
            }
        }

        if (runsPerSecond > 0 && interval > 0)
            throw new ArgumentException($"Solver '{name}' sets both runsPerSecond and interval.", nameof(interval));

        Name = name;
        SolverType = solverType;
        Create = create;
        After = after;
        Before = before;
        RunsPerSecond = runsPerSecond;
        Interval = interval;
        Neighbors = neighbors;
        Description = description;
        SharesIntervalWith = sharesIntervalWith;
        Configurations = configurationKeys.Length == 0
            ? ReadOnlyCollection<string>.Empty
            : Array.AsReadOnly(configurationKeys);
    }

    /// <summary>
    ///     Gets the stage name.
    /// </summary>
    public string Name { get; }

    /// <summary>
    ///     Gets the solver class.
    /// </summary>
    public Type SolverType { get; }

    /// <summary>
    ///     Gets the stage this one runs directly after, or <see langword="null" />.
    /// </summary>
    public string? After { get; }

    /// <summary>
    ///     Gets the stage this one runs directly before, or <see langword="null" />.
    /// </summary>
    public string? Before { get; }

    /// <summary>
    ///     Gets how many times a second the stage runs, or zero when the rate is unset.
    /// </summary>
    public int RunsPerSecond { get; }

    /// <summary>
    ///     Gets the stage's interval in ticks, or zero when the interval is unset.
    /// </summary>
    public int Interval { get; }

    /// <summary>
    ///     Gets the neighborhood Numos compiles for the stage, or <see langword="null" /> for an empty view.
    /// </summary>
    public AtmosNeighborSelection? Neighbors { get; }

    /// <summary>
    ///     Gets a one-line description of what the stage does, or <see langword="null" />. Tools show it with the
    ///     stage name.
    /// </summary>
    public string? Description { get; }

    /// <summary>
    ///     Gets the stage that gives data to this one in a tick, or <see langword="null" />.
    /// </summary>
    /// <remarks>
    ///     The named stage makes data that this stage reads on the same tick, so the two stages must run at the same
    ///     interval. Numos does not make sure of this. If a layout gives the two stages different intervals, this
    ///     stage does not get the data on the ticks where only one of them runs. Tools such as the workbench show a
    ///     warning.
    /// </remarks>
    public string? SharesIntervalWith { get; }

    /// <summary>
    ///     Gets the keys of the solver configurations the stage reads, in the order the solver lists them. The list is
    ///     empty when the stage reads none.
    /// </summary>
    /// <remarks>
    ///     Tools such as the workbench use it to show, with the stage, the configurations that
    ///     <c>AtmosConfig.SolverConfigurations</c> holds for these keys. Several stages can use one key.
    ///     Numos does not make sure that a type is registered for a key, and the keys are not part of a checkpoint.
    /// </remarks>
    public IReadOnlyList<string> Configurations { get; }

    /// <summary>
    ///     Gets the factory that creates a new solver instance on each call.
    /// </summary>
    public Func<IAtmosWorldSolver> Create { get; }

    /// <summary>
    ///     Returns the stage name and solver class.
    /// </summary>
    public override string ToString()
    {
        return $"{Name}: {SolverType.FullName}";
    }
}

/// <summary>
///     A solver class that carries its own <see cref="AtmosSolverDescriptor" />.
/// </summary>
/// <typeparam name="TSelf">The solver class itself.</typeparam>
/// <remarks>
///     The <c>Numos.API</c> source generator implements this interface on every class marked
///     <see cref="AtmosSolverAttribute" />. Do not implement it by hand on such a class. That is a build error
///     (<c>NUMOSSOLVER020</c>).
/// </remarks>
[PublicAPI]
public interface IAtmosSolverDefinition<TSelf>
    where TSelf : class, IAtmosWorldSolver, IAtmosSolverDefinition<TSelf>
{
    /// <summary>
    ///     Gets the descriptor of <typeparamref name="TSelf" />.
    /// </summary>
    static abstract AtmosSolverDescriptor Descriptor { get; }
}
