using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using Magnitudo;
using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.CoreSim.State;
using Numos.Maths;
using Numos.SimDrawer;
using Numos.Solvers;
using Numos.Solvers.Euler;
using Numos.Solvers.GasReactions;
using Numos.Solvers.Transport;
using LinearSpeedFactor = Numos.Solvers.GasReactions.LinearGasReaction.LinearSpeedFactor;

namespace Numos.Workbench;

/// <summary>
///     The tool behavior that is specific to the <c>Numos.Solvers</c> stages: the voxel velocity, the transport-model
///     presets, the transport warnings of the pipeline editor, the gas component defaults, ignition, and the
///     <c>euler-flow</c> diagnostics.
/// </summary>
public static class NumosToolDefaults
{
    /// <summary>
    ///     Identifies the stage that uses the queued ignition sources.
    /// </summary>
    public const string ReactionStageName = NumosStages.GasReactions;

    internal static void IgniteMixture(GasMixture mixture, float temperature, float volume)
    {
        mixture.Ignite(temperature, volume);
    }

    private static readonly GasComponentTypes ComponentTypes = new();

    /// <summary>
    ///     Calculates the velocity of each voxel of a chunk snapshot from its <see cref="EulerMomentum" />.
    /// </summary>
    /// <param name="snapshot">
    ///     A snapshot that has the <see cref="AtmosChunkSnapshotFields.Gases" /> and
    ///     <see cref="AtmosChunkSnapshotFields.SolverArrays" /> fields.
    /// </param>
    /// <param name="config">The configuration that supplies the voxel volume and the molar masses.</param>
    /// <param name="velocityX">Receives the X velocity of each voxel, in m/s.</param>
    /// <param name="velocityY">Receives the Y velocity of each voxel, in m/s.</param>
    /// <param name="velocityZ">Receives the Z velocity of each voxel, in m/s.</param>
    /// <returns>
    ///     <see langword="false" /> when the snapshot does not have the fields. The spans then stay unchanged.
    /// </returns>
    /// <remarks>
    ///     The method agrees with <see cref="ChunkVelocityReader" />, so a host can give it to
    ///     <see cref="SimulationFrameBuilder" />. See
    ///     <see cref="EulerMomentum.TryGetVelocity(in AtmosChunkSnapshot, AtmosConfig, Span{float}, Span{float}, Span{float})" />
    ///     for the voxels that read zero.
    /// </remarks>
    public static bool TryGetVelocity(
        in AtmosChunkSnapshot snapshot, AtmosConfig config,
        [ElementQuantity("velocity")] Span<float> velocityX,
        [ElementQuantity("velocity")] Span<float> velocityY,
        [ElementQuantity("velocity")] Span<float> velocityZ)
    {
        return EulerMomentum.TryGetVelocity(in snapshot, config, velocityX, velocityY, velocityZ);
    }

    /// <summary>
    ///     Calculates the velocity of each voxel of a chunk snapshot from its <see cref="EulerMomentum" />, with the
    ///     detached configuration of a simulation.
    /// </summary>
    /// <inheritdoc cref="TryGetVelocity(in AtmosChunkSnapshot, AtmosConfig, Span{float}, Span{float}, Span{float})" path="/param" />
    /// <inheritdoc cref="TryGetVelocity(in AtmosChunkSnapshot, AtmosConfig, Span{float}, Span{float}, Span{float})" path="/returns" />
    public static bool TryGetVelocity(
        in AtmosChunkSnapshot snapshot, AtmosConfigSnapshot config,
        [ElementQuantity("velocity")] Span<float> velocityX,
        [ElementQuantity("velocity")] Span<float> velocityY,
        [ElementQuantity("velocity")] Span<float> velocityZ)
    {
        return EulerMomentum.TryGetVelocity(in snapshot, config, velocityX, velocityY, velocityZ);
    }

    /// <summary>
    ///     Gets the names of the layouts that <see cref="TryApplyTransportPreset" /> accepts, in
    ///     <see cref="AtmosTransportModel" /> order.
    /// </summary>
    public static IReadOnlyList<string> TransportPresetLayouts { get; } =
        Enum.GetValues<AtmosTransportModel>().Select(static model => NumosLayouts.Get(model).Name).ToArray();

    /// <summary>
    ///     Changes the transport stages of the pipeline of the session to the model of a <see cref="NumosLayouts" />
    ///     layout, and keeps all other stages as they are.
    /// </summary>
    /// <param name="session">The session with an open project.</param>
    /// <param name="layout">A name from <see cref="TransportPresetLayouts" />, compared ordinally.</param>
    /// <param name="result">
    ///     Receives the logged message, or <see langword="default" /> when the method returns <see langword="false" />.
    ///     <see cref="SolverEditResult.Applied" /> is <see langword="false" /> when the pipeline was in that layout
    ///     before the call.
    /// </param>
    /// <returns>
    ///     <see langword="false" /> when <paramref name="layout" /> is not the name of a transport preset.
    /// </returns>
    /// <remarks>
    ///     See <see cref="NumosLayouts.ConvertTransportModel" /> for how the stages move. The session records the new
    ///     layout through <see cref="WorkbenchSession.SetSolverLayout" />.
    /// </remarks>
    /// <exception cref="ArgumentException">The world rejected the resulting layout.</exception>
    /// <exception cref="InvalidOperationException">No project is open, or the timeline inspects history.</exception>
    public static bool TryApplyTransportPreset(this WorkbenchSession session, string layout, out SolverEditResult result)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(layout);
        foreach (var model in Enum.GetValues<AtmosTransportModel>())
        {
            if (NumosLayouts.Get(model).Name != layout)
                continue;

            var current = SolverPipelineEditor.ToLayout(session.GetSolverSteps());
            result = session.SetSolverLayout(NumosLayouts.ConvertTransportModel(current, model));
            return true;
        }

        result = default;
        return false;
    }

    /// <summary>
    ///     Lists what <c>euler-flow</c> reported about its most recent run on a simulation, from
    ///     <see cref="EulerFlowDiagnosticsExtensions.GetLastFlowDiagnostics" />.
    /// </summary>
    /// <param name="simulation">The simulation to read.</param>
    /// <returns>
    ///     The same keys on each call. Each value is zero before the first run, after a restore, and with the legacy
    ///     model. A count above zero, an engaged substep cap, and a Courant number above 1 are warnings.
    /// </returns>
    public static IReadOnlyList<WorkbenchStageDiagnostic> GetStageDiagnostics(AtmosSimulation simulation)
    {
        ArgumentNullException.ThrowIfNull(simulation);
        AtmosFlowDiagnostics flow = simulation.GetLastFlowDiagnostics();
        return
        [
            Flow("substepsLastTick", "Substeps", flow.Substeps, null, false),
            Flow("simulatedSeconds", "Simulated time", (double)flow.SimulatedSeconds, "Second", false),
            Flow("substepCapEngaged", "Substep cap engaged", flow.SubstepCapEngaged, null, flow.SubstepCapEngaged),
            Flow("maxCourantNumber", "Max Courant number", (float)flow.MaxCourantNumber, null, flow.MaxCourantNumber > 1f),
            Flow("maxSignalSpeedMps", "Max signal speed", (float)flow.MaxSignalSpeed, "MetrePerSecond", false),
            Count("clampedVelocityCount", "Clamped velocities", flow.ClampedVelocityCount),
            Count("negativeInternalEnergyCount", "Negative energies", flow.NegativeInternalEnergyCount),
            Count("negativeMolesCount", "Negative moles", flow.NegativeMolesCount),
            Count("nonFiniteCellCount", "Non-finite cells", flow.NonFiniteCellCount),
            Flow("soundSpeedReduction", "Sound speed reduction", (float)flow.SoundSpeedReduction, null, false),
            Flow("flowGroups", "Flow groups", flow.FlowGroups, null, false),
            Flow("slowedChunks", "Slowed chunks", flow.SlowedChunks, null, false)
        ];

        static WorkbenchStageDiagnostic Flow(string key, string label, object value, string? unit, bool isWarning)
        {
            return new WorkbenchStageDiagnostic(NumosStages.EulerFlow, key, label, value, unit, isWarning);
        }

        static WorkbenchStageDiagnostic Count(string key, string label, int value)
        {
            return Flow(key, label, value, null, value > 0);
        }
    }

    /// <summary>
    ///     Registers the <c>Numos.Solvers</c> stages, layouts and types. A second call does nothing.
    /// </summary>
    /// <remarks>
    ///     The <see cref="WorkbenchSession" /> constructor calls this method. A host calls it first when it reads the
    ///     catalogs before it makes a session.
    /// </remarks>
    public static void EnsureRegistered()
    {
        NumosModule.EnsureRegistered();
    }

    /// <summary>
    ///     Makes the components of a new gas that a tool adds: the <see cref="TryCreateGasComponent">tool default</see>
    ///     of <see cref="GasTransportProperties" />.
    /// </summary>
    public static IReadOnlyList<GasComponentEntry> CreateNewGasComponents()
    {
        return [CreateTransportProperties()];
    }

    /// <summary>
    ///     Makes the value that a tool gives a gas component when the tool attaches the component to a gas.
    /// </summary>
    /// <param name="key">The gas component key.</param>
    /// <param name="entry">The component, or <see langword="null" /> when no type is registered under the key.</param>
    /// <returns><see langword="true" /> if a type is registered with <paramref name="key" />.</returns>
    /// <remarks>
    ///     A <see cref="GasTransportProperties" /> gets the
    ///     <see cref="GasTransportConfig.DefaultDiffusionCoefficient" /> of <see cref="GasTransportConfig.Default" />.
    ///     All other keys get their registered default.
    /// </remarks>
    public static bool TryCreateGasComponent(string key, [NotNullWhen(true)] out GasComponentEntry? entry)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key == GasTransportProperties.ComponentKey)
        {
            entry = CreateTransportProperties();
            return true;
        }

        return ComponentTypes.TryCreateDefault(key, out entry);
    }

    private static GasComponentEntry CreateTransportProperties()
    {
        return GasComponentEntry.Create(
            new GasTransportProperties { DiffusionCoefficient = GasTransportConfig.Default.DefaultDiffusionCoefficient });
    }

    /// <summary>
    ///     Gets the <see cref="NumosLayouts" /> layout of the transport model that a stage list runs, or
    ///     <see langword="null" /> when it runs no model or the two models.
    /// </summary>
    /// <param name="steps">The stages in execution order. Disabled stages count.</param>
    public static AtmosSolverLayout? DetectLayout(IReadOnlyList<AtmosWorldSolverStep> steps)
    {
        return NumosLayouts.DetectTransportModel(steps) is { } model ? NumosLayouts.Get(model) : null;
    }

    /// <summary>
    ///     Adds the warnings about the Numos transport stages. A list without <c>euler-flow</c> or <c>advection</c>,
    ///     enabled or not, gets none, because it can move gas with a stage that this method does not know.
    /// </summary>
    internal static void AddTransportWarnings(IReadOnlyList<AtmosWorldSolverStep> steps, List<string> warnings)
    {
        if (!steps.Any(static step => step.Name is NumosStages.EulerFlow or NumosStages.Advection))
            return;

        bool euler = IsRunning(steps, NumosStages.EulerFlow);
        bool advection = IsRunning(steps, NumosStages.Advection);
        bool boundary = IsRunning(steps, NumosStages.BoundaryFlow);
        if (!euler && !advection)
            warnings.Add("No enabled stage moves gas between voxels. Enable euler-flow or advection.");

        if (euler && advection)
            warnings.Add("Both euler-flow and advection are enabled. Gas moves twice per tick.");

        if (boundary && !advection)
            warnings.Add("boundary-flow is enabled without advection. Euler-flow already crosses chunk faces.");
    }

    private static bool IsRunning(IReadOnlyList<AtmosWorldSolverStep> steps, string name)
    {
        return steps.Any(step => step.Name == name && step.IsEnabled);
    }

    /// <summary>
    ///     Adds an ignition source to one voxel through
    ///     <see cref="ReactionIgnitionExtensions.IgniteVoxel(AtmosSimulation, AtmosChunkHandle, ushort, float, float)" />.
    /// </summary>
    internal static void IgniteVoxel(
        AtmosSimulation simulation, AtmosChunkHandle handle, ushort localIndex, float temperature, float volume)
    {
        simulation.IgniteVoxel(handle, localIndex, temperature, volume);
    }

    /// <summary>
    ///     Stores <see cref="EulerMomentum" /> equal to the gas mass times <paramref name="velocity" /> in each
    ///     gas-bearing air voxel of the box, and returns how many voxels got it.
    /// </summary>
    /// <remarks>
    ///     The method ignores a solid or void voxel, and a voxel with a pressure or a gas mass that is not positive. It
    ///     also ignores a voxel when a momentum component is not finite. The mass is the density
    ///     <c>sum(n_k M_k) / V</c> of the finite positive quantities, times <c>V</c>, so it rounds like
    ///     <see cref="FlowFieldMath.GetDensity(GasSnapshot[], int, AtmosConfig)" />.
    /// </remarks>
    internal static long ApplyVelocity(AtmosSimulation target, VoxelBox box, Vector3 velocity)
    {
        const AtmosChunkSnapshotFields fields = AtmosChunkSnapshotFields.Gases |
                                                AtmosChunkSnapshotFields.Pressure |
                                                AtmosChunkSnapshotFields.VoxelClassification;

        AtmosConfigSnapshot config = target.Config;
        float volume = config.VoxelVolume;
        Int3 dimensions = target.ChunkDimensions;
        long voxels = 0;
        foreach (AtmosChunkHandle handle in target.GetChunkHandles())
        {
            var origin = new Int3(handle.Position.X * dimensions.X, handle.Position.Y * dimensions.Y, handle.Position.Z * dimensions.Z);
            var low = new Int3(Math.Max(box.Min.X - origin.X, 0), Math.Max(box.Min.Y - origin.Y, 0), Math.Max(box.Min.Z - origin.Z, 0));
            var high = new Int3(
                Math.Min(box.Max.X - origin.X, dimensions.X - 1),
                Math.Min(box.Max.Y - origin.Y, dimensions.Y - 1),
                Math.Min(box.Max.Z - origin.Z, dimensions.Z - 1));

            if (low.X > high.X || low.Y > high.Y || low.Z > high.Z)
                continue;

            if (!target.TryGetChunkSnapshot(handle, default, fields, out AtmosChunkSnapshot snapshot))
                continue;

            int first = low.X + dimensions.X * (low.Y + dimensions.Y * low.Z);
            int last = high.X + dimensions.X * (high.Y + dimensions.Y * high.Z);
            var momentumX = ReadMomentum(target, handle, EulerMomentum.Fields.X, first, last);
            var momentumY = ReadMomentum(target, handle, EulerMomentum.Fields.Y, first, last);
            var momentumZ = ReadMomentum(target, handle, EulerMomentum.Fields.Z, first, last);
            long chunkVoxels = 0;
            for (int z = low.Z; z <= high.Z; z++)
            for (int y = low.Y; y <= high.Y; y++)
            for (int x = low.X; x <= high.X; x++)
            {
                int index = x + dimensions.X * (y + dimensions.Y * z);
                int room = snapshot.VoxelRoomMap[index];
                if (room == VoxelClassification.RoomSolid ||
                    room == VoxelClassification.RoomVoid ||
                    snapshot.TotalPressure[index] <= 0f)
                    continue;

                float gasMass = 0f;
                foreach (GasSnapshot gas in snapshot.Gases)
                {
                    float moles = gas.Moles[index];
                    if (float.IsFinite(moles) && moles > 0f)
                        gasMass += moles * config.GetMolarMass(gas.GasId);
                }

                float density = gasMass / volume;
                float mass = density * volume;
                if (!(mass > 0f))
                    continue;

                float x0 = mass * velocity.X;
                float y0 = mass * velocity.Y;
                float z0 = mass * velocity.Z;
                if (!float.IsFinite(x0) || !float.IsFinite(y0) || !float.IsFinite(z0))
                    continue;

                momentumX[index - first] = x0;
                momentumY[index - first] = y0;
                momentumZ[index - first] = z0;
                chunkVoxels++;
            }

            if (chunkVoxels == 0)
                continue;

            // The region can include sleeping chunks, and a chunk-field write does not wake one.
            target.WakeChunk(handle);
            target.WriteChunkData(handle, EulerMomentum.Fields.X, momentumX, first);
            target.WriteChunkData(handle, EulerMomentum.Fields.Y, momentumY, first);
            target.WriteChunkData(handle, EulerMomentum.Fields.Z, momentumZ, first);
            voxels += chunkVoxels;
        }

        return voxels;
    }

    private static float[] ReadMomentum(
        AtmosSimulation target, AtmosChunkHandle handle, ChunkField<float> field, int first, int last)
    {
        var values = new float[last - first + 1];
        if (target.TryGetChunkField(handle, field, out var stored))
            stored.AsSpan().Slice(first, values.Length).CopyTo(values);

        return values;
    }

    internal const string ReactionConfigurationKey = GasReactionConfig.ConfigurationKey;

    internal static IReadOnlyList<ReactionDefinition> ReadReactions(AtmosConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var reactions = config.SolverConfigurations.OfType<GasReactionConfig>().SingleOrDefault();
        if (reactions == null || reactions.Count == 0)
            return [];

        var registry = config.GasRegistry;
        var result = new ReactionDefinition[reactions.Count];
        int index = 0;
        foreach (var reaction in reactions.LinearReactions)
        {
            result[index++] = new ReactionDefinition
            {
                Kind = ReactionKind.Linear,
                Inputs = ToAmounts(reaction.Input, registry),
                Outputs = ToAmounts(reaction.Output, registry),
                EnergyBalance = reaction.EnergyBalance,
                RequiresIgnition = reaction.RequiresIgnition,
                LowTemperature = reaction.LowTemperatureBound,
                HighTemperature = reaction.HighTemperatureBound,
                LowSpeed = reaction.LowTempSpeed,
                HighSpeed = reaction.HighTempSpeed,
                LowStrict = reaction.LowStrict,
                HighStrict = reaction.HighStrict,
                SpeedFactors = reaction.SpeedFactors
                    .Select(factor => new ReactionSpeedFactor(
                        registry.GasIdToIndex(factor.Gas.Name),
                        factor.LowMolarityBound,
                        factor.HighMolarityBound,
                        factor.LowMolaritySpeed,
                        factor.HighMolaritySpeed,
                        factor.LowStrict,
                        factor.HighStrict))
                    .OrderBy(static factor => factor.GasId)
                    .ThenBy(static factor => factor.LowBound)
                    .ThenBy(static factor => factor.HighBound)
                    .ThenBy(static factor => factor.LowFactor)
                    .ThenBy(static factor => factor.HighFactor)
                    .ThenBy(static factor => factor.LowStrict)
                    .ThenBy(static factor => factor.HighStrict)
                    .ToList().AsReadOnly()
            };
        }

        foreach (var reaction in reactions.StandardReactions)
        {
            result[index++] = new ReactionDefinition
            {
                Kind = ReactionKind.Standard,
                Inputs = ToAmounts(reaction.Input.Select(static entry => KeyValuePair.Create(entry.Key, (float)entry.Value)), registry),
                Outputs = ToAmounts(reaction.Output.Select(static entry => KeyValuePair.Create(entry.Key, (float)entry.Value)), registry),
                EnergyBalance = reaction.EnergyBalance,
                RequiresIgnition = reaction.RequiresIgnition,
                ArrheniusFactor = reaction.ArrheniusFactor,
                ActivationEnergy = reaction.ActivationEnergy,
                Exponents = ToAmounts(reaction.SpeedFactors, registry)
            };
        }

        return Array.AsReadOnly(result);
    }

    internal static void SetReactions(IReadOnlyList<ReactionDefinition> definitions, AtmosConfig config)
    {
        ArgumentNullException.ThrowIfNull(definitions);
        ArgumentNullException.ThrowIfNull(config);
        var registry = config.GasRegistry;
        var linear = new List<LinearGasReaction>();
        var standard = new List<StandardGasReaction>();
        for (int i = 0; i < definitions.Count; i++)
        {
            var definition = definitions[i];
            if (ReactionDefinitions.Validate(definition, registry.Count) is { } error)
                throw new ArgumentException($"Reaction {i} is invalid: {error}", nameof(definitions));

            var input = ToDictionary(definition.Inputs, registry);
            var output = ToDictionary(definition.Outputs, registry);
            if (definition.Kind == ReactionKind.Linear)
            {
                linear.Add(new LinearGasReaction(
                    input,
                    output,
                    definition.EnergyBalance,
                    definition.LowTemperature,
                    definition.HighTemperature,
                    definition.LowSpeed,
                    definition.HighSpeed,
                    definition.LowStrict,
                    definition.HighStrict,
                    definition.SpeedFactors
                        .Select(factor => new LinearSpeedFactor(
                            registry[factor.GasId],
                            factor.LowBound,
                            factor.HighBound,
                            factor.LowFactor,
                            factor.HighFactor,
                            factor.LowStrict,
                            factor.HighStrict))
                        .ToHashSet(),
                    definition.RequiresIgnition));
            }
            else
            {
                standard.Add(new StandardGasReaction(
                    input,
                    output,
                    definition.EnergyBalance,
                    definition.ArrheniusFactor,
                    definition.ActivationEnergy,
                    ToDictionary(definition.Exponents, registry),
                    definition.RequiresIgnition));
            }
        }

        var current = config.SolverConfigurations.OfType<GasReactionConfig>().SingleOrDefault() ?? GasReactionConfig.Default;
        var replacement = new GasReactionConfig(linear, standard)
        {
            FlameSpeedScale = current.FlameSpeedScale,
            MinimumFlameSpeed = current.MinimumFlameSpeed,
            IgnitionTransferEnabled = current.IgnitionTransferEnabled,
            TransferSeedFraction = current.TransferSeedFraction,
            DefaultThermalConductivity = current.DefaultThermalConductivity
        };
        // The order of the solver configurations contributes to the state hash.
        int index = config.SolverConfigurations.IndexOf(current);
        if (index < 0)
            config.SolverConfigurations.Add(replacement);
        else
            config.SolverConfigurations[index] = replacement;
    }

    private static IReadOnlyList<ReactionGasAmount> ToAmounts(IEnumerable<KeyValuePair<GasProperties, float>> entries, GasRegistry registry)
    {
        return entries
            .Select(entry => new ReactionGasAmount(registry.GasIdToIndex(entry.Key.Name), entry.Value))
            .OrderBy(static amount => amount.GasId)
            .ToList().AsReadOnly();
    }

    private static Dictionary<GasProperties, float> ToDictionary(IReadOnlyList<ReactionGasAmount> amounts, GasRegistry registry)
    {
        var result = new Dictionary<GasProperties, float>(amounts.Count);
        foreach (var amount in amounts)
            result.Add(registry[amount.GasId], amount.Value);

        return result;
    }
}
