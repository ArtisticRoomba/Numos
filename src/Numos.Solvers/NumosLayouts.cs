using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Numos.API;

namespace Numos.Solvers;

/// <summary>
///     Gets the two <c>Numos.Solvers</c> layouts, and converts a stage list between their transport models.
/// </summary>
/// <remarks>
///     The <c>Numos.Solvers</c> module initializer registers the two layouts in
///     <see cref="AtmosSolverLayoutCatalog" />. It makes <see cref="Euler" /> the default when the catalog has no
///     default. You must call <c>NumosModule.EnsureRegistered()</c> before you make a world, to make sure that the
///     initializer ran.
/// </remarks>
/// <example>
///     <code>
///     using var world = new AtmosWorld(config, NumosLayouts.Legacy);
///     var current = world.Solvers.Steps
///         .Select(static step => new AtmosWorldSolverLayoutEntry(step.Name, step.IsEnabled, step.Interval))
///         .ToArray();
///     world.Solvers.SetLayout(NumosLayouts.ConvertTransportModel(current, AtmosTransportModel.Euler));
///     </code>
/// </example>
public static class NumosLayouts
{
    /// <summary>
    ///     Gets the <see cref="AtmosTransportModel.Euler" /> layout, with the name <c>euler</c>. New worlds start with
    ///     this layout if the host does not set a different default.
    /// </summary>
    /// <remarks>
    ///     The stages are <c>euler-flow</c>, <c>vacuum-cleanup</c>, <c>explicit-gas-transport</c>,
    ///     <c>thermodynamics</c>, <c>explicit-thermal-transport</c>, <c>thermal-boundary</c>, and
    ///     <c>gas-reactions</c>, in that order.
    /// </remarks>
    public static AtmosSolverLayout Euler { get; } = new(
        "euler",
        [
            NumosStages.EulerFlow,
            NumosStages.VacuumCleanup,
            NumosStages.ExplicitGasTransport,
            NumosStages.Thermodynamics,
            NumosStages.ExplicitThermalTransport,
            NumosStages.ThermalBoundary,
            NumosStages.GasReactions
        ]);

    /// <summary>
    ///     Gets the <see cref="AtmosTransportModel.Legacy" /> layout, with the name <c>legacy</c>.
    /// </summary>
    /// <remarks>
    ///     The stages are those of <see cref="Euler" />, with <c>advection</c> at the position of <c>euler-flow</c> and
    ///     <c>boundary-flow</c> after <c>explicit-gas-transport</c>.
    /// </remarks>
    public static AtmosSolverLayout Legacy { get; } = new(
        "legacy",
        [
            NumosStages.Advection,
            NumosStages.VacuumCleanup,
            NumosStages.ExplicitGasTransport,
            NumosStages.BoundaryFlow,
            NumosStages.Thermodynamics,
            NumosStages.ExplicitThermalTransport,
            NumosStages.ThermalBoundary,
            NumosStages.GasReactions
        ]);

    /// <summary>
    ///     Gets the layout of a transport model.
    /// </summary>
    /// <param name="model">The transport model.</param>
    /// <returns><see cref="Euler" /> or <see cref="Legacy" />.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="model" /> is not a value of <see cref="AtmosTransportModel" />.
    /// </exception>
    public static AtmosSolverLayout Get(AtmosTransportModel model)
    {
        return model switch
        {
            AtmosTransportModel.Euler => Euler,
            AtmosTransportModel.Legacy => Legacy,
            _ => throw new ArgumentOutOfRangeException(nameof(model), model, "Unknown transport model.")
        };
    }

    /// <summary>
    ///     Returns a layout that runs the given transport model. Each other stage stays at its position.
    /// </summary>
    /// <param name="layout">
    ///     The layout to convert, usually from <see cref="AtmosWorldSolverPipeline.Steps" />.
    /// </param>
    /// <param name="model">The transport model the result runs.</param>
    /// <returns>A new layout. Stages that are not in the transport set keep their order and enabled flags.</returns>
    /// <remarks>
    ///     <para>
    ///         A conversion to <see cref="AtmosTransportModel.Legacy" /> replaces <c>euler-flow</c> with
    ///         <c>advection</c> at the same position. It adds <c>boundary-flow</c> after
    ///         <c>explicit-gas-transport</c>. When the layout has no <c>explicit-gas-transport</c>,
    ///         <c>boundary-flow</c> goes after the later of <c>advection</c> and <c>vacuum-cleanup</c>. The new stages
    ///         get the enabled flag of the stage that they replace.
    ///     </para>
    ///     <para>
    ///         A conversion to <see cref="AtmosTransportModel.Euler" /> replaces <c>advection</c> and
    ///         <c>boundary-flow</c> with one <c>euler-flow</c> at the position of the first of them. A transport stage
    ///         that the target model has stays as it is. If a layout has no transport stage, the conversion adds the
    ///         stages of the target model at the start.
    ///     </para>
    ///     <para>
    ///         The two models run <c>vacuum-cleanup</c>, so a conversion keeps it at its position and does not add it.
    ///     </para>
    ///     <para>
    ///         This method only builds a list. To apply it, give the result to
    ///         <see cref="AtmosWorldSolverPipeline.SetLayout" />.
    ///     </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="layout" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    ///     <paramref name="model" /> is not a value of <see cref="AtmosTransportModel" />.
    /// </exception>
    public static IReadOnlyList<AtmosWorldSolverLayoutEntry> ConvertTransportModel(
        IReadOnlyList<AtmosWorldSolverLayoutEntry> layout,
        AtmosTransportModel model)
    {
        ArgumentNullException.ThrowIfNull(layout);
        if (!Enum.IsDefined(model))
            throw new ArgumentOutOfRangeException(nameof(model), model, "Unknown transport model.");

        var result = new List<AtmosWorldSolverLayoutEntry>(layout.Count + 2);
        bool hasEuler = layout.Any(static e => e.Name == NumosStages.EulerFlow);
        bool hasAdvection = layout.Any(static e => e.Name == NumosStages.Advection);
        bool hasBoundary = layout.Any(static e => e.Name == NumosStages.BoundaryFlow);
        bool anchorEnabled = true;
        if (model == AtmosTransportModel.Legacy)
        {
            bool placed = hasAdvection;
            foreach (var entry in layout)
            {
                if (entry.Name != NumosStages.EulerFlow)
                {
                    result.Add(entry);
                    continue;
                }

                anchorEnabled = entry.Enabled;
                if (!placed)
                {
                    result.Add(new AtmosWorldSolverLayoutEntry(NumosStages.Advection, entry.Enabled));
                    placed = true;
                }
            }

            if (!placed)
                result.Insert(0, new AtmosWorldSolverLayoutEntry(NumosStages.Advection, true));

            if (!hasBoundary)
            {
                int after = result.FindIndex(static e => e.Name == NumosStages.ExplicitGasTransport);
                if (after < 0)
                {
                    after = Math.Max(
                        result.FindIndex(static e => e.Name == NumosStages.Advection),
                        result.FindIndex(static e => e.Name == NumosStages.VacuumCleanup));
                }

                result.Insert(after + 1, new AtmosWorldSolverLayoutEntry(NumosStages.BoundaryFlow, anchorEnabled));
            }

            return result;
        }

        bool emitted = hasEuler;
        foreach (var entry in layout)
        {
            if (entry.Name is not (NumosStages.Advection or NumosStages.BoundaryFlow))
            {
                result.Add(entry);
                continue;
            }

            if (!emitted)
            {
                result.Add(new AtmosWorldSolverLayoutEntry(NumosStages.EulerFlow, entry.Enabled));
                emitted = true;
            }
        }

        if (!emitted)
            result.Insert(0, new AtmosWorldSolverLayoutEntry(NumosStages.EulerFlow, true));

        return result;
    }

    /// <summary>
    ///     Reads the transport model from the stages that move gas between voxels.
    /// </summary>
    /// <param name="steps">The stages to examine, usually from <see cref="AtmosWorldSolverPipeline.Steps" />.</param>
    /// <returns>
    ///     <see cref="AtmosTransportModel.Euler" /> if the stages include <c>euler-flow</c> and not <c>advection</c>,
    ///     <see cref="AtmosTransportModel.Legacy" /> if they include <c>advection</c> and not <c>euler-flow</c>, and
    ///     <see langword="null" /> if they include the two stages or none of them.
    /// </returns>
    /// <remarks>
    ///     The enabled flag has no effect on the result, because <see cref="ConvertTransportModel" /> keeps it. A
    ///     caller that must have a default writes <c>DetectTransportModel(steps) ?? AtmosTransportModel.Euler</c>.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="steps" /> is <see langword="null" />.</exception>
    public static AtmosTransportModel? DetectTransportModel(IReadOnlyList<AtmosWorldSolverStep> steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        bool hasEuler = steps.Any(static step => step.Name == NumosStages.EulerFlow);
        bool hasAdvection = steps.Any(static step => step.Name == NumosStages.Advection);
        if (hasEuler == hasAdvection)
            return null;

        return hasEuler ? AtmosTransportModel.Euler : AtmosTransportModel.Legacy;
    }

    /// <summary>
    ///     Registers <see cref="Euler" /> and <see cref="Legacy" />, and makes <see cref="Euler" /> the default if the
    ///     catalog has no default.
    /// </summary>
    /// <remarks>
    ///     If a module initializer throws, the program cannot use the assembly, so this method reads
    ///     <see cref="AtmosSolverLayoutCatalog.Default" /> before it registers <see cref="Euler" />. It makes
    ///     <see cref="Euler" /> the default if that read finds no default, so a default that a different caller
    ///     registered before the read stays the default. The read does not hold the catalog lock. If a different thread
    ///     sets a different default between the read and the registration, the registration throws.
    /// </remarks>
    [ModuleInitializer]
    [SuppressMessage(
        "Usage",
        "CA2255",
        Justification = "A host that calls NumosModule.EnsureRegistered() needs the default layout before it creates a world.")]
    internal static void RegisterLayouts()
    {
        AtmosSolverLayoutCatalog.Register(Euler, isDefault: AtmosSolverLayoutCatalog.Default is null);
        AtmosSolverLayoutCatalog.Register(Legacy);
    }
}
