using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.State;
using Numos.Solvers;

namespace FireMod;

/// <summary>
///     Burns voxels that stay hot for long enough.
/// </summary>
/// <remarks>
///     <para>
///         If a voxel's temperature is higher than <see cref="IgnitionTemperature" /> and its pressure is positive, its
///         exposure increases by one second each second. The stage resets exposure if the temperature is less than or
///         equal
///         to the threshold or the pressure is zero or less.
///         If exposure is at least <see cref="ExposureToBurn" /> seconds and the registry has an oxidizer, the stage tries
///         to
///         burn the voxel.
///     </para>
///     <para>
///         The oxidizer is the gas with the lowest ID that has an <see cref="Oxidizer" /> component.
///         A burn removes a maximum of <see cref="OxidizerPerBurn" /> moles of the oxidizer. It releases
///         <see cref="HeatOfCombustion" /> times <see cref="Oxidizer.Strength" /> joules per mole into the remaining gas.
///         A burn sets the exposure to zero. A voxel without oxidizer does not burn.
///     </para>
///     <para>
///         A burn never heats the gas past <see cref="FlameTemperature" />. Near that limit it consumes less oxidizer, and
///         a
///         voxel at or above it does not burn.
///     </para>
///     <para>
///         A burn attempts to spread with probability <see cref="SpreadChance" />. For each attempt, the stage selects one
///         random face direction.
///         The stage queues the neighbor if it is an air voxel in the same chunk. <see cref="Ignite" /> also queues a
///         voxel.
///         The stage tries to burn queued voxels at its next run without the ignition temperature and exposure checks.
///         A burn requires oxidizer and a temperature below <see cref="FlameTemperature" />.
///     </para>
/// </remarks>
[AtmosSolver("fire-mod/fire", After = NumosStages.Thermodynamics, RunsPerSecond = 20)]
public sealed partial class FireSolver : IAtmosWorldSolver
{
    /// <summary>
    ///     Stores the voxels that <see cref="Ignite" /> or a spread attempt queues for a burn attempt on the next run.
    /// </summary>
    [NumosSerialize]
    private readonly List<AtmosCellRef> _pendingIgnitions = [];

    /// <summary>
    ///     Spread targets of the current run. They move to <see cref="_pendingIgnitions" /> when the run ends, so a burn
    ///     never spreads twice in one run.
    /// </summary>
    [NumosScratch]
    private readonly List<AtmosCellRef> _spreads = [];

    /// <summary>
    ///     Seconds above <see cref="IgnitionTemperature" /> before a voxel burns.
    /// </summary>
    [NumosSerialize]
    public float ExposureToBurn = 0.5f;

    /// <summary>
    ///     The temperature that a burn cannot heat gas past, in kelvins.
    /// </summary>
    /// <remarks>
    ///     The default is close to methane burning in air, which reaches about 2200 K.
    /// </remarks>
    [NumosSerialize]
    public float FlameTemperature = 2200f;

    /// <summary>
    ///     The heat that a burn releases per mole of oxidizer consumed, in joules per mole, before
    ///     <see cref="Oxidizer.Strength" /> scales it.
    /// </summary>
    /// <remarks>
    ///     The default is close to methane in air, which releases about 445 kJ per mole of oxygen.
    /// </remarks>
    [NumosSerialize]
    public float HeatOfCombustion = 445_000f;
    /// <summary>
    ///     The temperature above which a voxel gains exposure, in kelvins.
    /// </summary>
    [NumosSerialize]
    public float IgnitionTemperature = 600f;

    /// <summary>
    ///     Sets the maximum number of moles of oxidizer that one burn can consume. The available oxidizer and the
    ///     temperature limit can decrease this quantity.
    /// </summary>
    [NumosSerialize]
    public float OxidizerPerBurn = 0.05f;

    /// <summary>
    ///     Sets the probability, from 0 to 1, that a burn attempts to spread in one random face direction.
    /// </summary>
    [NumosSerialize]
    public float SpreadChance = 0.3f;

    /// <inheritdoc />
    public void Solve(AtmosWorldSolverContext context)
    {
        OxidizerGas? oxidizer = FindOxidizer(context.Config);
        if (oxidizer is { } gas)
        {
            foreach (var cell in _pendingIgnitions)
            {
                if (context.TryGetChunk(cell, out var chunk))
                    Burn(context, chunk, chunk.GetFire(), cell.LocalVoxelIndex, gas);
            }
        }

        _pendingIgnitions.Clear();

        foreach (var simulation in context.Simulations)
        {
            foreach (var chunk in context.Chunks(simulation))
                UpdateExposure(context, chunk, oxidizer);
        }

        _pendingIgnitions.AddRange(_spreads);
        _spreads.Clear();
    }

    /// <summary>
    ///     Queues a burn attempt for the next run of the stage without the ignition temperature and exposure checks.
    /// </summary>
    /// <param name="cell">A grid voxel. A cell whose chunk does not exist when the stage runs is ignored.</param>
    /// <exception cref="ArgumentException">
    ///     <paramref name="cell" /> names a standalone gas mixture, or a simulation that the world does not have.
    /// </exception>
    [SolverCommand]
    public partial void Ignite(AtmosCellRef cell);

    // The generator passes the world that holds this instance. A restore can replace the instance with one that the
    // catalog creates, so the solver keeps no reference of its own.
    private void ApplyIgnite(AtmosWorld world, AtmosCellRef cell)
    {
        if (cell.IsGasMixture)
            throw new ArgumentException("A fire needs a grid voxel, not a gas mixture.", nameof(cell));

        if (!world.TryGetSimulation(cell.Simulation, out _))
            throw new ArgumentException("The cell's simulation is not in this world.", nameof(cell));

        _pendingIgnitions.Add(cell);
    }

    private OxidizerGas? FindOxidizer(AtmosConfigSnapshot config)
    {
        GasComponentColumn<Oxidizer> oxidizers = config.GetGasComponents<Oxidizer>();
        for (int gasId = 0; gasId < config.GasPropertyCount; gasId++)
        {
            if (oxidizers.TryGet(gasId, out var component))
                return new OxidizerGas(gasId, HeatOfCombustion * component.Strength);
        }

        return null;
    }

    private void UpdateExposure(AtmosWorldSolverContext context, AtmosSolverChunk chunk, OxidizerGas? oxidizer)
    {
        ReadOnlySpan<float> temperature = chunk.Temperature;
        ReadOnlySpan<float> pressure = chunk.Pressure;

        // This pass only allocates fire storage if a voxel has positive pressure and its temperature is higher than
        // the ignition threshold.
        // A queued ignition can also allocate fire storage in a cold chunk.
        if (!chunk.TryGetFire(out var fire))
        {
            if (!AnyAboveIgnition(temperature, pressure))
                return;

            fire = chunk.GetFire();
        }

        bool changed = false;
        for (int voxel = 0; voxel < fire.Exposure.Length; voxel++)
        {
            // A vacuum voxel keeps its last temperature, so the pressure check comes first.
            if (pressure[voxel] <= 0f || temperature[voxel] <= IgnitionTemperature)
            {
                changed |= fire.Exposure[voxel] != 0f;
                fire.Exposure[voxel] = 0f;
                continue;
            }

            fire.Exposure[voxel] += context.DeltaTime;
            changed = true;
            if (oxidizer is { } gas && fire.Exposure[voxel] >= ExposureToBurn)
                Burn(context, chunk, fire, (ushort)voxel, gas);
        }

        // An in-place write leaves the chunk's revision as it is, so a renderer would keep its old copy of the field.
        if (changed)
            chunk.MarkChanged();
    }

    private bool AnyAboveIgnition(ReadOnlySpan<float> temperature, ReadOnlySpan<float> pressure)
    {
        for (int voxel = 0; voxel < temperature.Length; voxel++)
        {
            if (pressure[voxel] > 0f && temperature[voxel] > IgnitionTemperature)
                return true;
        }

        return false;
    }

    private void Burn(AtmosWorldSolverContext context, AtmosSolverChunk chunk, Fire.View fire, ushort voxel, OxidizerGas oxidizer)
    {
        int oxidizerId = oxidizer.GasId;
        float heatPerMole = oxidizer.HeatPerMole;
        ReadOnlySpan<float> available = chunk.Moles(oxidizerId);
        if (available.IsEmpty || available[voxel] <= 0f)
            return;

        // Removing n moles of oxidizer takes n * cv of the heat capacity C with it. The released heat goes into the gas
        // that remains, so T' = T + n * H / (C - n * cv). With dT the headroom below the flame temperature, T' reaches
        // that temperature at n = dT * C / (H + dT * cv). There C - n * cv = C * H / (H + dT * cv), so it stays
        // positive. The headroom check comes first, because a dT below -H / cv makes the limit positive again.
        float headroom = FlameTemperature - chunk.Temperature[voxel];
        if (headroom <= 0f)
            return;

        float molarHeatCapacity = context.Config.GasRegistry[oxidizerId].MolarHeatCapacityAtConstantVolume;
        float heatCapacity = chunk.HeatCapacity[voxel];
        float limit = headroom * heatCapacity / (heatPerMole + headroom * molarHeatCapacity);
        float consumed = MathF.Min(MathF.Min(OxidizerPerBurn, available[voxel]), limit);
        if (consumed <= 0f)
            return;

        // The oxidizer leaves at the voxel's temperature and the heat of combustion stays, so the commit computes the
        // new heat capacity and temperature. The commit also keeps the pressure current.
        var writer = chunk.BeginWrite([]);
        writer.ApplyVoxel(voxel, oxidizerId, -consumed, consumed * (double)heatPerMole);
        writer.Complete();

        fire.Exposure[voxel] = 0f;
        fire.BurnCount[0]++;

        var cell = chunk.GetCellRef(voxel);
        context.Get<FireLog>(chunk.Simulation).BurntCells.Add(cell);

        bool spread = TrySpread(context, chunk, cell);
        context.Emit(new FireBurned(cell, chunk.Temperature[voxel], spread));
    }

    private bool TrySpread(AtmosWorldSolverContext context, AtmosSolverChunk chunk, AtmosCellRef cell)
    {
        var random = context.Random(SpreadStream(cell));
        if (random.NextSingle() >= SpreadChance)
            return false;

        var position = chunk.GetVoxelPosition(cell.LocalVoxelIndex);
        switch (random.NextInt32(6))
        {
            case 0: position.X--; break;
            case 1: position.X++; break;
            case 2: position.Y--; break;
            case 3: position.Y++; break;
            case 4: position.Z--; break;
            default: position.Z++; break;
        }

        if (!position.IsWithin(chunk.Dimensions))
            return false;

        ushort neighbor = (ushort)chunk.GetVoxelIndex(position);
        int room = chunk.Classification[neighbor];
        if (room == VoxelClassification.RoomSolid || room == VoxelClassification.RoomVoid)
            return false;

        _spreads.Add(chunk.GetCellRef(neighbor));
        return true;
    }

    /// <summary>
    ///     Uses the low 16 bits of each chunk coordinate and the local voxel index for the random stream.
    ///     Cells with the same local index use the same stream if their chunk coordinates agree modulo 65536. This also
    ///     applies across simulations.
    /// </summary>
    private static ulong SpreadStream(AtmosCellRef cell)
    {
        var chunk = cell.Chunk.Position;
        return (ulong)(ushort)chunk.X << 48 |
               (ulong)(ushort)chunk.Y << 32 |
               (ulong)(ushort)chunk.Z << 16 |
               cell.LocalVoxelIndex;
    }

    // The gas the solver burns, with the heat one mole of it releases in J/mol.
    private readonly record struct OxidizerGas(int GasId, float HeatPerMole);
}