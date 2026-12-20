using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using Numos.API;
using Numos.Collections;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Euler;

/// <summary>
///     Conserved variables of every voxel in one chunk, structure-of-arrays, with the primitive state derived
///     from them cached per cell.
/// </summary>
/// <remarks>
///     <para>
///         Species rows are indexed by gas id rather than by the chunk's channel index, so two chunks that
///         hold the same gases in different channel order describe a shared face identically. A buffer only has
///         rows for the gases its workspace lists (see <see cref="EulerChunkWorkspace.GasIds" />). A
///         <see langword="null" /> row reads as all zeros, which is exact because the chunk holds none of that
///         gas.
///     </para>
///     <para>
///         Energy and heat capacity are double. Total energy is dominated by <c>C·T</c> and the per-substep
///         flux differences are many orders of magnitude smaller, so a float accumulator would drop them.
///         <c>C</c> is double so a heat capacity near the float maximum overflows only once narrowed, which
///         <see cref="EulerMixture.ToPrimitive(Kilogram, Mole, JoulePerKelvin64,
///         KilogramMetrePerSecond, KilogramMetrePerSecond, KilogramMetrePerSecond, Joule64, CubicMetre,
///         PascalPerMoleKelvin, out EulerCellState)" /> detects.
///     </para>
/// </remarks>
internal sealed class EulerChunkState
{
    /// <summary>
    ///     Primitive state per cell, one array per field of <see cref="EulerCellState" /> except
    ///     <see cref="EulerCellState.Temperature" /> and <see cref="EulerCellState.SignalSpeed" />. Every field is
    ///     zero for a vacuum or trace cell.
    /// </summary>
    /// <remarks>
    ///     Each array is <see cref="CellPadding" /> entries longer than the voxel count. The pad stays zero, so a
    ///     vector load that starts in the last cells never runs off the end. Lanes that read the pad or a
    ///     neighbouring row are discarded by the caller.
    /// </remarks>
    public KilogramPerCubicMetre[] CellDensity = [];
    public JoulePerCubicMetre[] CellEnergyDensity = [];
    public PerKilogram[] CellInverseMass = [];
    public Pascal[] CellPressure = [];
    public MetrePerSecond[] CellSoundSpeed = [];
    public MetrePerSecond[] CellVelocityX = [];
    public MetrePerSecond[] CellVelocityY = [];
    public MetrePerSecond[] CellVelocityZ = [];

    public Joule64[] Energy = [];
    public JoulePerKelvin64[] HeatCapacity = [];
    public Kilogram[] Mass = [];

    /// <summary>
    ///     Fastest signal speed over the cells this buffer holds. Written as a max reduction, so the order cells
    ///     are visited in cannot change it.
    /// </summary>
    public MetrePerSecond MaxSignalSpeed;

    public KilogramMetrePerSecond[] MomentumX = [];
    public KilogramMetrePerSecond[] MomentumY = [];
    public KilogramMetrePerSecond[] MomentumZ = [];

    /// <summary>
    ///     Moles per voxel indexed by gas id. The entry is <see langword="null" /> for a gas the workspace has no row for.
    /// </summary>
    public Mole[]?[] Species = [];

    public Mole[] TotalMoles = [];

    /// <summary>
    ///     Entries added past the voxel count of every cell field array.
    /// </summary>
    internal static int CellPadding => Math.Max(Vector<float>.Count, HllcFluxVector.Width);

    /// <summary>
    ///     The cell velocity array of grid axis <paramref name="axis" /> (0 = X, 1 = Y, 2 = Z).
    /// </summary>
    internal MetrePerSecond[] CellVelocity(int axis)
    {
        return axis switch
        {
            0 => CellVelocityX,
            1 => CellVelocityY,
            _ => CellVelocityZ
        };
    }

    /// <summary>
    ///     Reads the primitive state of one cell out of the field arrays.
    /// </summary>
    /// <remarks>
    ///     The arrays do not hold <see cref="EulerCellState.Temperature" /> and
    ///     <see cref="EulerCellState.SignalSpeed" />. Both come back as zero.
    /// </remarks>
    internal EulerCellState GetCell(int index)
    {
        EulerCellState cell = default;
        cell.Density = CellDensity[index];
        cell.VelocityX = CellVelocityX[index];
        cell.VelocityY = CellVelocityY[index];
        cell.VelocityZ = CellVelocityZ[index];
        cell.Pressure = CellPressure[index];
        cell.EnergyDensity = CellEnergyDensity[index];
        cell.SoundSpeed = CellSoundSpeed[index];
        cell.InverseMass = CellInverseMass[index];
        return cell;
    }

    /// <summary>
    ///     Writes the primitive state of one cell into the field arrays. The temperature and signal speed of
    ///     <paramref name="cell" /> are dropped.
    /// </summary>
    internal void SetCell(int index, in EulerCellState cell)
    {
        CellDensity[index] = cell.Density;
        CellVelocityX[index] = cell.VelocityX;
        CellVelocityY[index] = cell.VelocityY;
        CellVelocityZ[index] = cell.VelocityZ;
        CellPressure[index] = cell.Pressure;
        CellEnergyDensity[index] = cell.EnergyDensity;
        CellSoundSpeed[index] = cell.SoundSpeed;
        CellInverseMass[index] = cell.InverseMass;
    }

    /// <summary>
    ///     Makes every array at least <paramref name="voxelCount" /> long and the row table at least
    ///     <paramref name="gasSlotCount" /> wide. Rows are the workspace's business.
    /// </summary>
    internal void EnsureCapacity(int voxelCount, int gasSlotCount)
    {
        if (Energy.Length < voxelCount)
        {
            int paddedCount = voxelCount + CellPadding;
            CellDensity = new KilogramPerCubicMetre[paddedCount];
            CellVelocityX = new MetrePerSecond[paddedCount];
            CellVelocityY = new MetrePerSecond[paddedCount];
            CellVelocityZ = new MetrePerSecond[paddedCount];
            CellPressure = new Pascal[paddedCount];
            CellEnergyDensity = new JoulePerCubicMetre[paddedCount];
            CellSoundSpeed = new MetrePerSecond[paddedCount];
            CellInverseMass = new PerKilogram[paddedCount];
            Energy = new Joule64[voxelCount];
            HeatCapacity = new JoulePerKelvin64[voxelCount];
            Mass = new Kilogram[voxelCount];
            MomentumX = new KilogramMetrePerSecond[voxelCount];
            MomentumY = new KilogramMetrePerSecond[voxelCount];
            MomentumZ = new KilogramMetrePerSecond[voxelCount];
            TotalMoles = new Mole[voxelCount];
        }

        if (Species.Length < gasSlotCount)
            Array.Resize(ref Species, gasSlotCount);
    }
}

/// <summary>
///     The pooled scratch data of one active chunk of the Euler stage for one tick. It holds the face masks, the
///     neighbour slots, the wake flags, the reduction slots of each pencil, and the two conserved buffers. Each sweep
///     reads one buffer and writes the other.
/// </summary>
/// <remarks>
///     <para>
///         Instances stay in a pool on <see cref="EulerFlowSolver" />. The solver builds an instance again from the
///         chunk's fields when the chunk goes into the active set of the tick. No checkpoint includes this data. All
///         chunks of a simulation have the same dimensions, so a pooled instance is correct for each of them.
///     </para>
///     <para>
///         The workspace has a list of the gases that it has rows for, in gas id order. The list starts with the
///         chunk's own channels at the bind. Before each sweep, the tick thread adds the gases of each active
///         neighbour across a face of the sweep axis (see <see cref="EulerFlowSolver" />), so a receiving chunk has
///         a row for each gas and workers do not add rows. Mixture sums use gas ID order. An extra zero row leaves
///         the sum unchanged bit for bit (<c>x + 0·M</c> is <c>x</c>).
///     </para>
///     <para>
///         The neighbour slots use the order of <see cref="FaceDirections" />. <see cref="NeighborChunks" /> does not
///         change during the tick. The tick thread refreshes <see cref="NeighborWorkspaces" /> each time a neighbour
///         gets a workspace, and workers only read it. A sweep that finds an open face into a chunk with no workspace
///         sets the <see cref="WakeRequests" /> flag of that direction. Workers can set the same flag concurrently.
///         Each writes only <see langword="true" />, so no write removes another. Separate flags prevent workers
///         from losing updates to other directions.
///     </para>
/// </remarks>
internal sealed class EulerChunkWorkspace
{
    /// <summary>
    ///     This chunk's recorded cross-chunk diffusion, filled and applied by <see cref="EulerSpeciesDiffusion" />.
    /// </summary>
    public readonly EulerBoundaryExchange Boundary = new();

    /// <summary>
    ///     The <see cref="GasCount" /> of the neighbour in each direction when <see cref="AddGasesOf" /> last
    ///     merged its list, or -1 before the first merge.
    /// </summary>
    public readonly int[] MergedNeighborGasCount = new int[FaceDirections.Count];
    private readonly EulerChunkState[] _buffers = [new EulerChunkState(), new EulerChunkState()];
    private readonly long[] _geometryNeighborVersions = new long[FaceDirections.Count];
    private readonly TransportChunk?[] _geometryNeighbors = new TransportChunk?[FaceDirections.Count];

    /// <summary>
    ///     Rows of gases earlier bindings carried, kept for reuse so a chunk whose gas set keeps changing does not
    ///     allocate a row every tick.
    /// </summary>
    private readonly Stack<Mole[]> _rowPool = new();

    /// <summary>
    ///     Whether the chunk's active-air list was strictly ascending when the solver last checked it. The solver
    ///     sets it before it splits a gather or write-back into slab tiles, and reads it only right after.
    /// </summary>
    public bool ActiveAirAscending;

    /// <summary>
    ///     Whether each voxel takes part in the sweeps. Filled by <see cref="EulerFaceTopology.BuildAirMap" />.
    /// </summary>
    public bool[] AirMap = [];

    /// <summary>
    ///     Per voxel, the number of consecutive air voxels from it to the end of its air span in the x-row, or 0
    ///     for a voxel that is not air. Filled with <see cref="AirMap" />.
    /// </summary>
    public int[] AirRunLength = [];

    // X and Y sweeps index XY planes by z. Z sweeps index XZ planes by y. Vacuum air can receive gas.
    public bool[] XYPlaneHasAir = [];
    public bool[] XZPlaneHasAir = [];

    /// <summary>
    ///     The largest velocity component of a gas cell the last <see cref="EulerAcousticScaling.Measure" /> found,
    ///     in metres per second. NaN when a velocity was not finite.
    /// </summary>
    public MetrePerSecond CellSpeed;

    public TransportChunk Chunk = null!;

    /// <summary>
    ///     The legacy diffusion kernel's scratch, prepared by <see cref="EulerSpeciesDiffusion" /> after the
    ///     write-back. It keeps its buffers across ticks, so the pass does not allocate in steady state.
    /// </summary>
    public DiffusionWorkspace Diffusion;

    /// <summary>
    ///     The face factor <c>k</c> of slot <c>d</c> of voxel <c>v</c>, at index <c>v * FaceDirections.Count + d</c>.
    ///     <see cref="EulerFaceTopology.BuildFaceFactors" /> fills it only when <see cref="RestrictedFaces" /> is
    ///     true.
    /// </summary>
    /// <remarks>
    ///     A face that has a bit in <see cref="OpenMask" /> or <see cref="VoidMask" /> holds a factor in (0, 1]. All
    ///     other entries of the chunk's voxels hold 0. The array keeps the length of the largest restricted chunk that
    ///     used it, so it can be longer than necessary for the chunk.
    /// </remarks>
    public Scalar[] FaceFactors = [];

    /// <summary>
    ///     Number of gases this workspace carries rows for.
    /// </summary>
    public int GasCount;

    /// <summary>
    ///     Gas ids this workspace carries rows for, ascending.
    /// </summary>
    public int[] GasIds = [];

    /// <summary>
    ///     The open fraction <c>s_i = min(1, V_i / V)</c> of each voxel, filled by <see cref="Prepare" /> from
    ///     <see cref="GasVolumes" />. It is <see langword="null" /> unless some voxel has <c>s_i &lt; 1</c>.
    /// </summary>
    /// <remarks>
    ///     The sweep scales the faces of a voxel by it, and the sweep of a neighbour reads it for the shared faces. A
    ///     solid or void voxel holds <c>V</c> and has 1. The array has <see cref="EulerChunkState.CellPadding" />
    ///     entries past the voxels, because the vector face kernel loads lanes past the end of a run.
    /// </remarks>
    public Scalar[]? GasVolumeScales;

    /// <summary>
    ///     The gas volume of each voxel of the chunk, in m³, copied from <see cref="AtmosSolverChunk.GasVolume" /> by
    ///     <see cref="Prepare" />. It is <see langword="null" /> when the chunk has no
    ///     <see cref="AtmosSolverChunk.HasOccupiedVolume" />, and every voxel then has the configured voxel volume.
    /// </summary>
    /// <remarks>
    ///     The primitive state reads it, so a halo cell that a neighbour reads from this workspace's buffers carries
    ///     its own gas volume. The face area stays the configured one. <see cref="GasVolumeScales" /> gives the part
    ///     of each face that gas can cross.
    /// </remarks>
    public CubicMetre[]? GasVolumes;

    /// <summary>
    ///     The flow group the workspace belongs to during a call, 0 when the call runs without groups. Set by
    ///     <see cref="EulerFlowGroups" /> and by the solver's activation.
    /// </summary>
    public int Group;

    /// <summary>
    ///     Whether any air voxel carried momentum when the chunk was last scored for sleep.
    /// </summary>
    public bool HasMotion;

    /// <summary>
    ///     <c>Cv</c> of each listed gas, parallel to <see cref="GasIds" />.
    /// </summary>
    public JoulePerMoleKelvin[] HeatCapacity = [];

    /// <summary>
    ///     The largest speed of a voxel the last momentum settling left moving, or 0 when it stopped every voxel.
    ///     NaN when some voxel's speed is not finite.
    /// </summary>
    public MetrePerSecond MaxSpeed;

    /// <summary>
    ///     Molar mass of each listed gas, parallel to <see cref="GasIds" />.
    /// </summary>
    public KilogramPerMole[] MolarMass = [];

    /// <summary>
    ///     The number of voxels that the last write-back wrote at the fallback temperature because their internal
    ///     energy was negative. The tick thread stores the count of the chunk's writer in it and then adds the counters
    ///     of the chunks.
    /// </summary>
    public int NegativeInternalEnergyWritten;

    /// <summary>
    ///     The registered chunk across each face of this chunk, or <see langword="null" />.
    /// </summary>
    public TransportChunk?[] NeighborChunks = new TransportChunk?[FaceDirections.Count];

    /// <summary>
    ///     The active workspace of each neighbour, or <see langword="null" /> while that chunk is not active.
    /// </summary>
    public EulerChunkWorkspace?[] NeighborWorkspaces =
        new EulerChunkWorkspace?[FaceDirections.Count];

    /// <summary>
    ///     Cells the last <see cref="Gather" /> found non-finite and gathered as vacuum. Reset by <see cref="Bind" />.
    /// </summary>
    public int NonFiniteCellsGathered;

    /// <summary>
    ///     Air voxels with a pressure that is not finite, counted by the tick's sleep scoring.
    /// </summary>
    public int NonFinitePressures;

    /// <summary>
    ///     The open-face bits of every voxel, filled by <see cref="EulerFaceTopology.Build" />. Like
    ///     <see cref="VoidMask" />, <see cref="AirMap" />, and <see cref="AirRunLength" />, it survives a return to
    ///     the pool and is reused while <see cref="HasGeometryForBinding" /> holds.
    /// </summary>
    public byte[] OpenMask = [];

    /// <summary>
    ///     The repair counts of each pencil of the last sweep. They go into <see cref="SweepCounters" /> after the
    ///     sweep.
    /// </summary>
    public EulerSweepCounters[] PencilCounters = [];

    /// <summary>
    ///     Fastest signal speed each pencil of the most recent sweep wrote, reduced by the tick thread into
    ///     <see cref="EulerChunkState.MaxSignalSpeed" /> of the write buffer. One slot per pencil keeps workers from
    ///     racing on a shared maximum. The reduction itself is order free.
    /// </summary>
    public MetrePerSecond[] PencilSignalSpeed = [];

    /// <summary>
    ///     This workspace's index in the solver's pool, or -1 while it is out of the pool.
    /// </summary>
    public int PoolSlot = -1;

    /// <summary>
    ///     The largest pressure difference across an open face the last <see cref="EulerAcousticScaling.Measure" />
    ///     found, in pascals. NaN when a pressure was not finite.
    /// </summary>
    public Pascal PressureJump;

    /// <summary>
    ///     <c>R / V_i</c> of each voxel, copied from <see cref="AtmosSolverChunk.PressurePerMoleKelvin" />. It is
    ///     <see langword="null" /> exactly when <see cref="GasVolumes" /> is.
    /// </summary>
    public PascalPerMoleKelvin[]? PressurePerMoleKelvin;

    /// <summary>
    ///     <see langword="true" /> if the chunk or a registered neighbour has
    ///     <see cref="AtmosSolverChunk.HasRestrictedFaces" />. Then a face of the chunk can have a factor less than 1.
    ///     <see cref="BuildGeometry" /> sets it together with <see cref="OpenMask" />.
    /// </summary>
    /// <remarks>
    ///     When it is <see langword="false" />, each face that has a bit in <see cref="OpenMask" /> or
    ///     <see cref="VoidMask" /> has the factor 1, and <see cref="FaceFactors" /> holds nothing for the chunk.
    /// </remarks>
    public bool RestrictedFaces;

    /// <summary>
    ///     The kinetic energy of each voxel that momentum settling changes into heat. All entries are zero between
    ///     settle passes, so the heat commit ignores each voxel that did not stop.
    /// </summary>
    public Joule64[] SettleHeat = [];

    /// <summary>
    ///     Channel index in the chunk of each listed gas, or -1 for a listed gas the chunk has no channel for,
    ///     parallel to <see cref="GasIds" />. Filled by <see cref="ResolveSettleChannels" />.
    /// </summary>
    public int[] SettleListedChannels = [];

    /// <summary>
    ///     Channels of the chunk whose gas the workspace does not list, in channel order.
    /// </summary>
    public int[] SettleUnlistedChannels = [];

    /// <summary>
    ///     Number of entries in <see cref="SettleUnlistedChannels" />.
    /// </summary>
    public int SettleUnlistedCount;

    /// <summary>
    ///     Molar mass of each gas in <see cref="SettleUnlistedChannels" />.
    /// </summary>
    public KilogramPerMole[] SettleUnlistedMolarMass = [];

    /// <summary>
    ///     The chunk's sleep metric from the last scoring, in percent.
    /// </summary>
    public Scalar SleepScore;

    /// <summary>
    ///     Repair counts of every sweep this tick, folded from <see cref="PencilCounters" /> after each sweep and
    ///     read by the tick thread at tick end.
    /// </summary>
    public EulerSweepCounters SweepCounters;

    /// <summary>
    ///     The void-face bits of every voxel, filled with <see cref="OpenMask" />.
    /// </summary>
    public byte[] VoidMask = [];

    /// <summary>
    ///     One flag for each direction. A sweep sets the flag when the neighbour in that direction must become active.
    /// </summary>
    public bool[] WakeRequests = new bool[FaceDirections.Count];

    /// <summary>
    ///     The chunk's writer from <see cref="BeginWriteBack" /> until the solver completes it after the last tile.
    /// </summary>
    public AtmosChunkWriter Writer;

    /// <summary>
    ///     Receives the momentum of an axis that has no storage and only zeros, so the write-back makes no storage for
    ///     it. No code reads it.
    /// </summary>
    private KilogramMetrePerSecond[] _discardMomentum = [];
    private Scalar[] _gasVolumeScales = [];

    // The copies behind GasVolumes, PressurePerMoleKelvin, and GasVolumeScales. A pooled workspace keeps them for the
    // next occupied chunk.
    private CubicMetre[] _gasVolumes = [];

    /// <summary>
    ///     Species rows of the listed gases, parallel to <see cref="GasIds" />, for the gather's mixture sums.
    /// </summary>
    private Mole[][] _gatherRows = [];

    // The geometry key: the chunk, generation, and room-map versions the face masks and air map were built from.
    // A null chunk means the masks describe nothing.
    private TransportChunk? _geometryChunk;
    private long _geometryGeneration;
    private long _geometryVersion;

    /// <summary>
    ///     <c>U = E − K</c> of each voxel, which the write-back gives to the writer.
    /// </summary>
    private Joule64[] _internalEnergy = [];

    /// <summary>
    ///     The gases that get a new channel from the writer in <see cref="BeginWriteBack" />.
    /// </summary>
    private int[] _newChannelGases = [];
    private PascalPerMoleKelvin[] _pressurePerMoleKelvin = [];

    private int _readIndex;

    /// <summary>
    ///     Zero momentum for each voxel, which the gather reads along an axis that has no storage. No code writes to
    ///     it.
    /// </summary>
    private KilogramMetrePerSecond[] _zeroMomentum = [];

    /// <summary>
    ///     Entries added past the voxel count of every species row.
    /// </summary>
    /// <remarks>
    ///     A species flux run shorter than a vector still loads a whole vector from its last row of cells
    ///     (<see cref="EulerSpeciesKernel.FaceFluxRun" />). The pad stays zero and keeps that load inside the row.
    /// </remarks>
    internal static int RowPadding => Vector<float>.Count;

    /// <summary>
    ///     The buffer the current sweep reads. Immutable until <see cref="Swap" />.
    /// </summary>
    public EulerChunkState Read => _buffers[_readIndex];

    /// <summary>
    ///     The buffer the current sweep writes every active cell of.
    /// </summary>
    public EulerChunkState Write => _buffers[_readIndex ^ 1];

    /// <summary>
    ///     Makes the buffer the last sweep wrote the one the next sweep reads.
    /// </summary>
    public void Swap()
    {
        _readIndex ^= 1;
    }

    /// <summary>
    ///     Binds the workspace to a chunk for this tick, sizes the storage, and lists the chunk's own gases with a
    ///     cleared row for each in both buffers.
    /// </summary>
    /// <param name="chunk">The awake chunk to solve.</param>
    /// <param name="config">The tick's configuration snapshot.</param>
    /// <remarks>
    ///     This is <see cref="Attach" /> followed by <see cref="Prepare" />.
    /// </remarks>
    internal void Bind(TransportChunk chunk, TransportConfig config)
    {
        Attach(chunk);
        Prepare(config);
    }

    /// <summary>
    ///     Points the workspace at a chunk and clears its neighbour slots and wake requests. Cheap, so the solver
    ///     calls it on the tick thread before it links neighbours.
    /// </summary>
    /// <param name="chunk">The awake chunk to solve.</param>
    internal void Attach(TransportChunk chunk)
    {
        Chunk = chunk;
        Array.Clear(NeighborChunks);
        Array.Clear(NeighborWorkspaces);
        Array.Clear(WakeRequests);
    }

    /// <summary>
    ///     Sizes the storage for the attached chunk and lists the chunk's own gases with a cleared row for each in
    ///     both buffers. Touches only this workspace and reads only the chunk's gas list, so workspaces can prepare
    ///     in parallel.
    /// </summary>
    /// <param name="config">The tick's configuration snapshot.</param>
    internal void Prepare(TransportConfig config)
    {
        TransportChunk chunk = Chunk;
        foreach (EulerChunkState buffer in _buffers)
        {
            for (int present = 0; present < GasCount; present++)
            {
                _rowPool.Push(buffer.Species[GasIds[present]]!);
                buffer.Species[GasIds[present]] = null;
            }
        }

        GasCount = 0;
        Array.Fill(MergedNeighborGasCount, -1);
        NonFiniteCellsGathered = 0;
        SweepCounters = default;
        _readIndex = 0;
        int voxelCount = chunk.VoxelCount;
        if (OpenMask.Length < voxelCount)
        {
            InvalidateGeometry();
            OpenMask = new byte[voxelCount];
            VoidMask = new byte[voxelCount];
            AirMap = new bool[voxelCount];
            AirRunLength = new int[voxelCount];
            _zeroMomentum = new KilogramMetrePerSecond[voxelCount];
            _discardMomentum = new KilogramMetrePerSecond[voxelCount];
            _internalEnergy = new Joule64[voxelCount];
        }

        int pencilCount = Math.Max(chunk.Height, chunk.Depth);
        if (PencilSignalSpeed.Length < pencilCount)
        {
            InvalidateGeometry();
            XYPlaneHasAir = new bool[pencilCount];
            XZPlaneHasAir = new bool[pencilCount];
            PencilSignalSpeed = new MetrePerSecond[pencilCount];
            PencilCounters = new EulerSweepCounters[pencilCount];
        }

        AtmosSolverChunk view = chunk.Solver;
        int columnCount = view.ColumnCount;
        EnsureGasListCapacity(columnCount);
        CopySortedGasIds(in view, GasIds.AsSpan(0, columnCount));

        // A restored chunk can have channels whose ids are outside the registry.
        int gasSlotCount = config.GasPropertyCount;
        if (columnCount != 0)
            gasSlotCount = Math.Max(gasSlotCount, GasIds[columnCount - 1] + 1);

        foreach (EulerChunkState buffer in _buffers)
        {
            buffer.EnsureCapacity(voxelCount, gasSlotCount);
            buffer.MaxSignalSpeed = 0f;
        }

        PrepareGasVolumes(in view, config);
        int rowLength = voxelCount + RowPadding;
        for (int position = 0; position < columnCount; position++)
            CreateGasRows(GasIds[position], position, rowLength, config);

        GasCount = columnCount;
    }

    // Two copies of 4 bytes per voxel for each call on an occupied chunk. A sweep reads the arrays many times, and a
    // span from the view cannot live in the workspace.
    private void PrepareGasVolumes(scoped in AtmosSolverChunk view, TransportConfig config)
    {
        if (!view.HasOccupiedVolume)
        {
            GasVolumes = null;
            PressurePerMoleKelvin = null;
            GasVolumeScales = null;
            return;
        }

        int voxelCount = Chunk.VoxelCount;
        if (_gasVolumes.Length < voxelCount)
        {
            _gasVolumes = new CubicMetre[voxelCount];
            _pressurePerMoleKelvin = new PascalPerMoleKelvin[voxelCount];
            _gasVolumeScales = new Scalar[voxelCount + EulerChunkState.CellPadding];
        }

        ReadOnlySpan<CubicMetre> gasVolumes = view.GasVolume[..voxelCount];
        gasVolumes.CopyTo(_gasVolumes);
        view.PressurePerMoleKelvin[..voxelCount].CopyTo(_pressurePerMoleKelvin);
        GasVolumes = _gasVolumes;
        PressurePerMoleKelvin = _pressurePerMoleKelvin;

        // A chunk whose occupied volume is only negative has every s_i at 1, so its faces keep the vector path.
        bool partial = false;
        for (int voxel = 0; voxel < voxelCount; voxel++)
        {
            Scalar scale = MathF.Min(1f, gasVolumes[voxel] / config.VoxelVolume);
            _gasVolumeScales[voxel] = scale;
            partial |= scale < 1f;
        }

        GasVolumeScales = partial ? _gasVolumeScales : null;
    }

    /// <summary>
    ///     Builds the face masks and air map, and calculates factors for restricted geometry. Records the geometry key.
    ///     Call it after <see cref="Prepare" /> and after the solver links the neighbour slots.
    /// </summary>
    internal void BuildGeometry()
    {
        TransportChunk chunk = Chunk;
        RestrictedFaces = EulerFaceTopology.Build(chunk, NeighborChunks, OpenMask, VoidMask);
        EulerFaceTopology.BuildAirMap(this);
        if (RestrictedFaces)
        {
            int length = chunk.VoxelCount * FaceDirections.Count;
            if (FaceFactors.Length < length)
                FaceFactors = new Scalar[length];

            EulerFaceTopology.BuildFaceFactors(chunk, NeighborChunks, OpenMask, VoidMask, FaceFactors);
        }

        RecordGeometry();
    }

    /// <summary>
    ///     <see langword="true" /> if <see cref="BuildGeometry" /> built the geometry for the attached chunk and
    ///     neighbours as they are at this time.
    /// </summary>
    /// <remarks>
    ///     The geometry comes from four fields of the chunk and of each neighbour: the room map, the active-air list,
    ///     the blocked faces, and the permeabilities. It also comes from the set of registered neighbours. The key
    ///     holds the reference, the generation, and <see cref="TransportChunk.AirTopologyVersion" /> of the chunk, and
    ///     the reference and <see cref="TransportChunk.AirTopologyVersion" /> of each neighbour. Call it after
    ///     <see cref="Prepare" />, which discards the key when it replaces the arrays.
    /// </remarks>
    internal bool HasGeometryForBinding()
    {
        if (!ReferenceEquals(_geometryChunk, Chunk) ||
            _geometryGeneration != Chunk.Generation ||
            _geometryVersion != Chunk.AirTopologyVersion)
            return false;

        for (int direction = 0; direction < NeighborChunks.Length; direction++)
        {
            TransportChunk? neighbor = NeighborChunks[direction];
            if (!ReferenceEquals(_geometryNeighbors[direction], neighbor))
                return false;

            if (neighbor != null && _geometryNeighborVersions[direction] != neighbor.AirTopologyVersion)
                return false;
        }

        return true;
    }

    /// <summary>
    ///     Records that the masks now describe the attached chunk and neighbours. Call it right after building them.
    /// </summary>
    internal void RecordGeometry()
    {
        _geometryChunk = Chunk;
        _geometryGeneration = Chunk.Generation;
        _geometryVersion = Chunk.AirTopologyVersion;
        for (int direction = 0; direction < NeighborChunks.Length; direction++)
        {
            TransportChunk? neighbor = NeighborChunks[direction];
            _geometryNeighbors[direction] = neighbor;
            _geometryNeighborVersions[direction] = neighbor?.AirTopologyVersion ?? 0;
        }
    }

    /// <summary>
    ///     Forgets the geometry key, so the next binding rebuilds the masks.
    /// </summary>
    internal void InvalidateGeometry()
    {
        _geometryChunk = null;
        Array.Clear(_geometryNeighbors);
    }

    /// <summary>
    ///     Merges strictly increasing gas IDs and gives each new gas a zero row in both buffers.
    ///     Only the tick thread can merge lists, between sweeps.
    /// </summary>
    internal void MergeSortedGasIds(ReadOnlySpan<int> gasIds, TransportConfig config)
    {
        Mole[]?[] species = Read.Species;
        int missing = 0;
        foreach (int gasId in gasIds)
        {
            if (gasId >= species.Length || species[gasId] == null)
                missing++;
        }

        if (missing == 0)
            return;

        int newCount = GasCount + missing;
        EnsureGasListCapacity(newCount);
        int voxelCount = Chunk.VoxelCount;
        foreach (EulerChunkState buffer in _buffers)
            buffer.EnsureCapacity(voxelCount, gasIds[^1] + 1);

        species = Read.Species;
        int rowLength = voxelCount + RowPadding;
        // Fill from the end so a new ID never overwrites a lower ID that still has to move.
        int existing = GasCount - 1;
        int destination = newCount - 1;
        for (int incoming = gasIds.Length - 1; incoming >= 0; incoming--)
        {
            int gasId = gasIds[incoming];
            if (species[gasId] != null)
                continue;

            while (existing >= 0 && GasIds[existing] > gasId)
            {
                GasIds[destination] = GasIds[existing];
                MolarMass[destination] = MolarMass[existing];
                HeatCapacity[destination] = HeatCapacity[existing];
                existing--;
                destination--;
            }

            CreateGasRows(gasId, destination--, rowLength, config);
        }

        GasCount = newCount;
    }

    private void EnsureGasListCapacity(int count)
    {
        if (count <= GasIds.Length)
            return;

        int capacity = Math.Max(count, Math.Max(4, GasIds.Length * 2));
        Array.Resize(ref GasIds, capacity);
        Array.Resize(ref MolarMass, capacity);
        Array.Resize(ref HeatCapacity, capacity);
    }

    private void CreateGasRows(int gasId, int position, int rowLength, TransportConfig config)
    {
        GasIds[position] = gasId;
        MolarMass[position] = config.GetMolarMass(gasId);
        HeatCapacity[position] = config.GetMolarHeatCapacityAtConstantVolume(gasId);

        foreach (EulerChunkState buffer in _buffers)
        {
            Mole[] row;
            if (_rowPool.TryPop(out Mole[]? pooled) && pooled.Length >= rowLength)
            {
                row = pooled;
                Array.Clear(row, 0, rowLength);
            }
            else
            {
                row = new Mole[rowLength];
            }

            buffer.Species[gasId] = row;
        }
    }

    /// <summary>
    ///     Looks up the chunk's channel for every listed gas once, and collects the channels that have no list row,
    ///     so the per-voxel momentum settle does not search the channel list.
    /// </summary>
    /// <remarks>
    ///     Reads the chunk's channels as they stand now, so call it after the write-back and diffusion have
    ///     created every channel they will create.
    /// </remarks>
    internal void ResolveSettleChannels(TransportConfig config)
    {
        AtmosSolverChunk chunk = Chunk.Solver;
        if (SettleListedChannels.Length < GasCount)
            SettleListedChannels = new int[GasIds.Length];

        for (int present = 0; present < GasCount; present++)
            SettleListedChannels[present] = chunk.ColumnOf(GasIds[present]);

        int columnCount = chunk.ColumnCount;
        if (SettleUnlistedChannels.Length < columnCount)
        {
            SettleUnlistedChannels = new int[columnCount];
            SettleUnlistedMolarMass = new KilogramPerMole[columnCount];
        }

        SettleUnlistedCount = 0;
        for (int gas = 0; gas < columnCount; gas++)
        {
            int gasId = chunk.GetColumnGasId(gas);
            if (Read.Species[gasId] != null)
                continue;

            SettleUnlistedChannels[SettleUnlistedCount] = gas;
            SettleUnlistedMolarMass[SettleUnlistedCount] = config.GetMolarMass(gasId);
            SettleUnlistedCount++;
        }
    }

    /// <summary>
    ///     Adds the neighbour's gas IDs to this workspace. Tick thread only.
    /// </summary>
    /// <param name="neighbor">The active workspace across <paramref name="direction" />.</param>
    /// <param name="direction">The direction slot of <paramref name="neighbor" />.</param>
    /// <param name="config">The tick's configuration snapshot.</param>
    /// <remarks>
    ///     Lists only grow within a tick, so an unchanged neighbour <see cref="GasCount" /> needs no merge.
    /// </remarks>
    internal void AddGasesOf(EulerChunkWorkspace neighbor, int direction, TransportConfig config)
    {
        if (MergedNeighborGasCount[direction] == neighbor.GasCount)
            return;

        MergedNeighborGasCount[direction] = neighbor.GasCount;
        MergeSortedGasIds(neighbor.GasIds.AsSpan(0, neighbor.GasCount), config);
    }

    /// <summary>
    ///     Copies the chunk's channels, momentum, and temperature into the read buffer and calculates the primitive
    ///     state of each cell.
    /// </summary>
    /// <param name="config">The tick's configuration snapshot.</param>
    /// <remarks>
    ///     A voxel with no mass or less than <see cref="TransportSchedule.MinimumTrackedMoles" /> moles is a trace
    ///     cell. Its momentum becomes zero, its energy is <c>C·T</c>, and its primitive state is the vacuum. Thus, the
    ///     faces next to it use it as an empty cell, and gas only goes into it. It keeps the moles it has. If the
    ///     primitive state of a voxel is out of the float range (<see cref="EulerCellKind.NonFinite" />), the gather
    ///     does the same and counts it in <see cref="NonFiniteCellsGathered" />. This method calls
    ///     <see cref="BeginGather" />, then <see cref="GatherRange" /> on all of the active-air list.
    /// </remarks>
    internal void Gather(TransportConfig config)
    {
        BeginGather();
        int nonFiniteCells = 0;
        Read.MaxSignalSpeed = GatherRange(config, 0, Chunk.ActiveAirCount, ref nonFiniteCells);
        NonFiniteCellsGathered += nonFiniteCells;
    }

    /// <summary>
    ///     Looks up the species rows <see cref="GatherRange" /> sums. Call it once per binding, after
    ///     <see cref="Prepare" /> and before any range.
    /// </summary>
    internal void BeginGather()
    {
        if (_gatherRows.Length < GasCount)
            _gatherRows = new Mole[Math.Max(4, GasCount)][];

        EulerChunkState buffer = Read;
        for (int present = 0; present < GasCount; present++)
            _gatherRows[present] = buffer.Species[GasIds[present]]!;
    }

    /// <summary>
    ///     Collects the air voxels at positions <c>[firstActive, endActive)</c> of
    ///     <see cref="AtmosSolverChunk.ActiveAirIndices" /> into the read buffer.
    /// </summary>
    /// <param name="config">The tick's configuration snapshot.</param>
    /// <param name="firstActive">The first position in the active-air list.</param>
    /// <param name="endActive">The position after the last position.</param>
    /// <param name="nonFiniteCells">
    ///     Increases by one for each cell that the gather writes as vacuum because the cell is not finite.
    /// </param>
    /// <returns>The highest signal speed of a gas cell in the range, or zero.</returns>
    /// <remarks>
    ///     A range writes only its own voxels and reads only their channel entries. Thus, ranges of one chunk that have
    ///     no voxels in common can run in parallel. The division of the list into ranges cannot change a bit, because
    ///     the vector and scalar paths agree bit for bit. The caller uses the maximum of the returned speeds and the
    ///     sum of the counts. On an all-air chunk, the channel copy uses the positions as voxel indices. This is
    ///     correct for all of the list in each order, but for a sub-range only when the list is in increasing order.
    /// </remarks>
    internal MetrePerSecond GatherRange(
        TransportConfig config, int firstActive, int endActive, ref int nonFiniteCells)
    {
        AtmosSolverChunk chunk = Chunk.Solver;
        ReadOnlySpan<ushort> activeAir = chunk.ActiveAirIndices;
        EulerChunkState buffer = Read;
        bool full = activeAir.Length == Chunk.VoxelCount;

        for (int present = 0; present < GasCount; present++)
        {
            int gasId = GasIds[present];
            int channel = chunk.ColumnOf(gasId);
            if (channel < 0)
                continue;

            ReadOnlySpan<Mole> source = chunk.ColumnMoles(channel);
            Mole[] row = buffer.Species[gasId]!;
            if (full)
            {
                int length = endActive - firstActive;
                ClampPositive(source.Slice(firstActive, length), row.AsSpan(firstActive, length));
                continue;
            }

            for (int activeIndex = firstActive; activeIndex < endActive; activeIndex++)
            {
                ushort voxelIndex = activeAir[activeIndex];
                // A negative or NaN channel entry counts as empty, as in the heat-capacity refresh.
                Mole moles = source[voxelIndex];
                row[voxelIndex] = moles > 0f ? moles : 0f;
            }
        }

        // An axis without storage holds zero momentum.
        Chunk.TryGetMomentum(
            out FlatArray<KilogramMetrePerSecond> storedX,
            out FlatArray<KilogramMetrePerSecond> storedY,
            out FlatArray<KilogramMetrePerSecond> storedZ);

        var stored = new GatherSources(
            chunk.Temperature,
            storedX.Length != 0 ? storedX.AsSpan() : _zeroMomentum,
            storedY.Length != 0 ? storedY.AsSpan() : _zeroMomentum,
            storedZ.Length != 0 ? storedZ.AsSpan() : _zeroMomentum);

        Mole[][] rows = _gatherRows;
        MetrePerSecond maxSignalSpeed = 0f;
        Vector<MetrePerSecond> maxSignalLanes = Vector<float>.Zero;
        for (int activeIndex = firstActive; activeIndex < endActive;)
        {
            int firstVoxel = activeAir[activeIndex];
            int length = ContiguousRunLength(activeAir, activeIndex, endActive);
            int done = EulerCellKernel.Enabled && length >= Vector<float>.Count
                ? GatherRun(config, buffer, rows, in stored, firstVoxel, length, ref maxSignalLanes, ref nonFiniteCells)
                : 0;

            for (int cell = done; cell < length; cell++)
            {
                GatherVoxel(config, buffer, rows, in stored, firstVoxel + cell, ref maxSignalSpeed, ref nonFiniteCells);
            }

            activeIndex += length;
        }

        // Every lane is a gas cell's signal speed or zero, never NaN, so the fold order does not matter.
        for (int lane = 0; lane < Vector<float>.Count; lane++)
            maxSignalSpeed = MathF.Max(maxSignalSpeed, maxSignalLanes[lane]);

        return maxSignalSpeed;
    }

    /// <summary>
    ///     The scalar gather of one air voxel, for the voxels <see cref="GatherRun" /> leaves.
    /// </summary>
    private void GatherVoxel(
        TransportConfig config, EulerChunkState buffer, Mole[][] rows, scoped in GatherSources stored, int voxelIndex,
        ref MetrePerSecond maxSignalSpeed, ref int nonFiniteCells)
    {
        SumMixtureRows(
            rows,
            voxelIndex,
            out Kilogram mass,
            out Mole totalMoles,
            out JoulePerKelvin64 heatCapacity);

        Kelvin temperature = config.GetValidatedTemp(stored.Temperature[voxelIndex]);
        KilogramMetrePerSecond momentumX = stored.MomentumX[voxelIndex];
        KilogramMetrePerSecond momentumY = stored.MomentumY[voxelIndex];
        KilogramMetrePerSecond momentumZ = stored.MomentumZ[voxelIndex];

        // A host write can store all values. If a component of the momentum is not finite, the gather uses zero
        // momentum.
        if (!float.IsFinite(momentumX) || !float.IsFinite(momentumY) || !float.IsFinite(momentumZ))
        {
            momentumX = 0f;
            momentumY = 0f;
            momentumZ = 0f;
        }

        if (IsTrace(mass, totalMoles))
        {
            momentumX = 0f;
            momentumY = 0f;
            momentumZ = 0f;
            buffer.Energy[voxelIndex] = heatCapacity * temperature;
            buffer.SetCell(voxelIndex, default);
        }
        else
        {
            Joule64 energy = EulerMixture.TotalEnergy(
                heatCapacity,
                temperature,
                mass,
                momentumX,
                momentumY,
                momentumZ);

            buffer.Energy[voxelIndex] = energy;
            CubicMetre volume = config.VoxelVolume;
            PascalPerMoleKelvin pressurePerMoleKelvin = config.PressurePerMoleKelvin;
            if (GasVolumes != null)
            {
                volume = GasVolumes[voxelIndex];
                pressurePerMoleKelvin = PressurePerMoleKelvin![voxelIndex];
            }

            EulerCellKind kind = EulerMixture.ToPrimitive(
                mass,
                totalMoles,
                heatCapacity,
                momentumX,
                momentumY,
                momentumZ,
                energy,
                volume,
                pressurePerMoleKelvin,
                out EulerCellState primitive);

            buffer.SetCell(voxelIndex, in primitive);
            if (kind == EulerCellKind.Gas)
            {
                maxSignalSpeed = MathF.Max(maxSignalSpeed, primitive.SignalSpeed);
            }
            else
            {
                if (kind == EulerCellKind.NonFinite)
                    nonFiniteCells++;

                momentumX = 0f;
                momentumY = 0f;
                momentumZ = 0f;
            }
        }

        buffer.MomentumX[voxelIndex] = momentumX;
        buffer.MomentumY[voxelIndex] = momentumY;
        buffer.MomentumZ[voxelIndex] = momentumZ;
        buffer.Mass[voxelIndex] = mass;
        buffer.TotalMoles[voxelIndex] = totalMoles;
        buffer.HeatCapacity[voxelIndex] = heatCapacity;
    }

    /// <summary>
    ///     Collects the air voxels <c>[firstVoxel, firstVoxel + count)</c> one full vector at a time, with the same
    ///     bits as <see cref="GatherVoxel" />.
    /// </summary>
    /// <param name="config">The tick's configuration snapshot.</param>
    /// <param name="buffer">The read buffer.</param>
    /// <param name="rows">The species rows of the gases in the list, parallel to <see cref="GasIds" />.</param>
    /// <param name="firstVoxel">
    ///     The first voxel. The voxels are adjacent in voxel memory, and all of them are active air.
    /// </param>
    /// <param name="count">The number of voxels.</param>
    /// <param name="stored">The chunk's stored temperature and momentum.</param>
    /// <param name="maxSignalSpeed">
    ///     For each lane, the largest signal speed of a gas cell that the method writes.
    /// </param>
    /// <param name="nonFiniteCells">
    ///     Increases by one for each cell that the gather writes as vacuum because the cell is not finite.
    /// </param>
    /// <returns>
    ///     The number of voxels that the method completed, a multiple of the vector width that is not more than
    ///     <paramref name="count" />.
    /// </returns>
    /// <remarks>
    ///     The mixture sums run gas by gas in list order, as in <see cref="SumMixtureRows" />. The energy of a trace
    ///     cell is <c>C·T</c>, which is also the first term of <see cref="EulerMixture.TotalEnergy" />, so one vector
    ///     selection is correct for the two branches.
    /// </remarks>
    private int GatherRun(
        TransportConfig config, EulerChunkState buffer, Mole[][] rows, scoped in GatherSources stored, int firstVoxel,
        int count, ref Vector<MetrePerSecond> maxSignalSpeed, ref int nonFiniteCells)
    {
        int width = Vector<float>.Count;
        int halfWidth = Vector<double>.Count;
        ReadOnlySpan<Kelvin> storedTemperature = stored.Temperature;
        ReadOnlySpan<KilogramMetrePerSecond> storedMomentumX = stored.MomentumX;
        ReadOnlySpan<KilogramMetrePerSecond> storedMomentumY = stored.MomentumY;
        ReadOnlySpan<KilogramMetrePerSecond> storedMomentumZ = stored.MomentumZ;
        Vector<float> zero = Vector<float>.Zero;
        Vector<float> infinity = new Vector<float>(float.PositiveInfinity);
        Vector<Kelvin> fallbackTemperature = new Vector<float>(config.DefaultTemperatureFallback);
        Vector<Mole> minimumMoles = new Vector<float>(TransportSchedule.MinimumTrackedMoles);
        int done = 0;
        for (; done + width <= count; done += width)
        {
            int voxel = firstVoxel + done;
            Vector<Kilogram> mass = zero;
            Vector<Mole> totalMoles = zero;
            Vector<JoulePerKelvin64> heatLow = Vector<double>.Zero;
            Vector<JoulePerKelvin64> heatHigh = Vector<double>.Zero;
            for (int present = 0; present < GasCount; present++)
            {
                Vector<Mole> moles = new Vector<float>(rows[present], voxel);
                mass += moles * new Vector<float>(MolarMass[present]);
                totalMoles += moles;
                Vector.Widen(moles, out Vector<Mole64> molesLow, out Vector<Mole64> molesHigh);
                Vector<JoulePerMoleKelvin64> molarHeatCapacity = new Vector<double>((double)HeatCapacity[present]);
                heatLow += molesLow * molarHeatCapacity;
                heatHigh += molesHigh * molarHeatCapacity;
            }

            // GetValidatedTemp: a temperature that is not finite and positive becomes the fallback.
            Vector<Kelvin> temperature = new Vector<float>(storedTemperature.Slice(voxel));
            Vector<int> validTemperature = Vector.GreaterThan(temperature, zero) &
                                           Vector.LessThan(temperature, new Vector<float>(float.PositiveInfinity));

            temperature = Vector.ConditionalSelect(validTemperature, temperature, fallbackTemperature);

            Vector<KilogramMetrePerSecond> momentumX = new Vector<float>(storedMomentumX.Slice(voxel));
            Vector<KilogramMetrePerSecond> momentumY = new Vector<float>(storedMomentumY.Slice(voxel));
            Vector<KilogramMetrePerSecond> momentumZ = new Vector<float>(storedMomentumZ.Slice(voxel));

            // If a component of the momentum is not finite, the momentum is zero, as in GatherVoxel.
            Vector<int> finiteMomentum = Vector.LessThan(Vector.Abs(momentumX), infinity) &
                                         Vector.LessThan(Vector.Abs(momentumY), infinity) &
                                         Vector.LessThan(Vector.Abs(momentumZ), infinity);

            Vector<float> finiteBits = Vector.AsVectorSingle(finiteMomentum);
            momentumX = Vector.BitwiseAnd(momentumX, finiteBits);
            momentumY = Vector.BitwiseAnd(momentumY, finiteBits);
            momentumZ = Vector.BitwiseAnd(momentumZ, finiteBits);
            Vector<int> trace = Vector.LessThanOrEqual(mass, zero) | Vector.LessThan(totalMoles, minimumMoles);
            Vector.Widen(trace, out Vector<long> traceLow, out Vector<long> traceHigh);

            Vector.Widen(temperature, out Vector<Kelvin64> temperatureLow, out Vector<Kelvin64> temperatureHigh);
            Vector<PerKilogram> inverseMass = Vector<float>.One / mass;
            KineticEnergy(
                momentumX,
                momentumY,
                momentumZ,
                inverseMass,
                out Vector<Joule64> kineticLow,
                out Vector<Joule64> kineticHigh);

            Vector<Joule64> internalLow = heatLow * temperatureLow;
            Vector<Joule64> internalHigh = heatHigh * temperatureHigh;
            Vector<Joule64> energyLow = Vector.ConditionalSelect(traceLow, internalLow, internalLow + kineticLow);
            Vector<Joule64> energyHigh = Vector.ConditionalSelect(traceHigh, internalHigh, internalHigh + kineticHigh);

            EulerPrimitiveLanes primitive;
            if (GasVolumes == null)
            {
                EulerCellKernel.ToPrimitive(
                    mass,
                    inverseMass,
                    totalMoles,
                    heatLow,
                    heatHigh,
                    momentumX,
                    momentumY,
                    momentumZ,
                    energyLow,
                    energyHigh,
                    config.VoxelVolume,
                    config.PressurePerMoleKelvin,
                    out primitive);
            }
            else
            {
                EulerCellKernel.ToPrimitive(
                    mass,
                    inverseMass,
                    totalMoles,
                    heatLow,
                    heatHigh,
                    momentumX,
                    momentumY,
                    momentumZ,
                    energyLow,
                    energyHigh,
                    new Vector<float>(GasVolumes, voxel),
                    new Vector<float>(PressurePerMoleKelvin!, voxel),
                    out primitive);
            }

            Vector<int> gas = Vector.AndNot(primitive.Gas, trace);
            Vector<int> nonFinite = Vector.AndNot(primitive.NonFinite, trace);
            Vector<float> gasBits = Vector.AsVectorSingle(gas);
            primitive.Store(buffer, voxel, gasBits);
            maxSignalSpeed = Vector.Max(maxSignalSpeed, Vector.BitwiseAnd(primitive.SignalSpeed, gasBits));
            // A mask lane is -1, so the negated sum counts the lanes.
            nonFiniteCells -= Vector.Sum(nonFinite);

            energyLow.CopyTo(buffer.Energy, voxel);
            energyHigh.CopyTo(buffer.Energy, voxel + halfWidth);
            Vector.BitwiseAnd(momentumX, gasBits).CopyTo(buffer.MomentumX, voxel);
            Vector.BitwiseAnd(momentumY, gasBits).CopyTo(buffer.MomentumY, voxel);
            Vector.BitwiseAnd(momentumZ, gasBits).CopyTo(buffer.MomentumZ, voxel);
            mass.CopyTo(buffer.Mass, voxel);
            totalMoles.CopyTo(buffer.TotalMoles, voxel);
            heatLow.CopyTo(buffer.HeatCapacity, voxel);
            heatHigh.CopyTo(buffer.HeatCapacity, voxel + halfWidth);
        }

        return done;
    }

    /// <summary>
    ///     The vector form of <see cref="EulerMixture.KineticEnergy(Kilogram, KilogramMetrePerSecond,
    ///     KilogramMetrePerSecond, KilogramMetrePerSecond)" />, split into the lower and upper half of the lanes.
    /// </summary>
    private static void KineticEnergy(
        Vector<KilogramMetrePerSecond> momentumX, Vector<KilogramMetrePerSecond> momentumY,
        Vector<KilogramMetrePerSecond> momentumZ, Vector<PerKilogram> inverseMass,
        out Vector<Joule64> kineticLow, out Vector<Joule64> kineticHigh)
    {
        Vector.Widen(momentumX, out Vector<KilogramMetrePerSecond64> pxLow, out Vector<KilogramMetrePerSecond64> pxHigh);
        Vector.Widen(momentumY, out Vector<KilogramMetrePerSecond64> pyLow, out Vector<KilogramMetrePerSecond64> pyHigh);
        Vector.Widen(momentumZ, out Vector<KilogramMetrePerSecond64> pzLow, out Vector<KilogramMetrePerSecond64> pzHigh);
        Vector.Widen(momentumX * inverseMass, out Vector<MetrePerSecond64> vxLow, out Vector<MetrePerSecond64> vxHigh);
        Vector.Widen(momentumY * inverseMass, out Vector<MetrePerSecond64> vyLow, out Vector<MetrePerSecond64> vyHigh);
        Vector.Widen(momentumZ * inverseMass, out Vector<MetrePerSecond64> vzLow, out Vector<MetrePerSecond64> vzHigh);
        Vector<Scalar64> half = new Vector<double>(0.5d);
        kineticLow = half * (pxLow * vxLow + pyLow * vyLow + pzLow * vzLow);
        kineticHigh = half * (pxHigh * vxHigh + pyHigh * vyHigh + pzHigh * vzHigh);
    }

    /// <summary>
    ///     The length of the run of voxel indices in <see cref="AtmosSolverChunk.ActiveAirIndices" /> that increase one
    ///     at a time. The run starts at <paramref name="activeIndex" /> and stops before position
    ///     <paramref name="endActive" />. The voxels of a run are adjacent in voxel memory, so a vector can load them.
    /// </summary>
    private static int ContiguousRunLength(ReadOnlySpan<ushort> indices, int activeIndex, int endActive)
    {
        int first = indices[activeIndex];
        int length = 1;
        while (activeIndex + length < endActive && indices[activeIndex + length] == first + length)
            length++;

        return length;
    }

    /// <summary>
    ///     Calculates the mixture totals of one cell for the gases in the list, in gas id order. The caller found the
    ///     species rows one time.
    /// </summary>
    /// <param name="rows">The species rows of the gases in the list, parallel to <see cref="GasIds" />.</param>
    /// <param name="voxelIndex">The cell to sum.</param>
    /// <param name="mass">The mixture mass.</param>
    /// <param name="totalMoles">The total moles.</param>
    /// <param name="heatCapacity">The heat capacity at constant volume.</param>
    private void SumMixtureRows(
        Mole[][] rows, int voxelIndex,
        out Kilogram mass, out Mole totalMoles, out JoulePerKelvin64 heatCapacity)
    {
        mass = 0f;
        totalMoles = 0f;
        heatCapacity = 0d;
        for (int present = 0; present < GasCount; present++)
        {
            Mole moles = rows[present][voxelIndex];
            mass += moles * MolarMass[present];
            totalMoles += moles;
            heatCapacity += (Mole64)moles * HeatCapacity[present];
        }
    }

    /// <summary>
    ///     Copies <paramref name="source" /> into <paramref name="destination" />, mapping every entry that is not
    ///     above zero (negative, <c>-0</c>, NaN) to <c>+0</c>.
    /// </summary>
    private static void ClampPositive(ReadOnlySpan<Mole> source, Span<Mole> destination)
    {
        int index = 0;
        if (Vector.IsHardwareAccelerated)
        {
            Vector<float> zero = Vector<float>.Zero;
            for (; index <= source.Length - Vector<float>.Count; index += Vector<float>.Count)
            {
                var value = new Vector<float>(MemoryMarshal.Cast<Mole, float>(source.Slice(index)));
                Vector.ConditionalSelect(Vector.GreaterThan(value, zero), value, zero)
                    .CopyTo(MemoryMarshal.Cast<Mole, float>(destination.Slice(index)));
            }
        }

        for (; index < source.Length; index++)
        {
            Mole moles = source[index];
            destination[index] = moles > 0f ? moles : 0f;
        }
    }

    /// <summary>
    ///     Whether a cell holds too little gas to carry momentum or a primitive state of its own.
    /// </summary>
    internal static bool IsTrace(Kilogram mass, Mole totalMoles)
    {
        return mass <= 0f || totalMoles < TransportSchedule.MinimumTrackedMoles;
    }

    /// <summary>
    ///     Writes the channels of <paramref name="chunk" /> into <paramref name="order" /> in gas id order, the order
    ///     in which <see cref="TryGetRestSignalSpeed" /> sums them.
    /// </summary>
    /// <param name="chunk">The chunk whose channels to sort.</param>
    /// <param name="order">One entry for each channel of <paramref name="chunk" />.</param>
    internal static void GetGasOrder(scoped in AtmosSolverChunk chunk, Span<int> order)
    {
        CopySortedGasIds(in chunk, order);
        for (int position = 0; position < order.Length; position++)
            order[position] = chunk.ColumnOf(order[position]);
    }

    private static void CopySortedGasIds(scoped in AtmosSolverChunk chunk, Span<int> gasIds)
    {
        for (int column = 0; column < gasIds.Length; column++)
            gasIds[column] = chunk.GetColumnGasId(column);

        gasIds.Sort();
    }

    /// <summary>
    ///     Calculates the signal speed that <see cref="Gather" /> gives a voxel with no momentum, without a workspace.
    /// </summary>
    /// <param name="chunk">The chunk that holds the voxel.</param>
    /// <param name="voxelIndex">An air voxel with zero momentum.</param>
    /// <param name="config">The tick's configuration snapshot.</param>
    /// <param name="order">The channels of <paramref name="chunk" /> from <see cref="GetGasOrder" />.</param>
    /// <param name="signalSpeed">The speed, or zero when the voxel is not a finite gas cell.</param>
    /// <returns><see langword="false" /> when the gather makes the voxel a trace or non-finite cell.</returns>
    /// <remarks>
    ///     The sums go in gas id order and use zero for a negative entry, as <see cref="SumMixtureRows" /> does. A
    ///     gather has more zero rows for the gases of neighbours. A zero row adds nothing to a sum, so the result has
    ///     the same bits.
    /// </remarks>
    internal static bool TryGetRestSignalSpeed(
        scoped in AtmosSolverChunk chunk, ushort voxelIndex, TransportConfig config, ReadOnlySpan<int> order,
        out MetrePerSecond signalSpeed)
    {
        signalSpeed = 0f;
        int count = order.Length;
        Kilogram mass = 0f;
        Mole totalMoles = 0f;
        JoulePerKelvin64 heatCapacity = 0d;
        for (int index = 0; index < count; index++)
        {
            int column = order[index];
            int gasId = chunk.GetColumnGasId(column);
            Mole moles = chunk.ColumnMoles(column)[voxelIndex];
            moles = moles > 0f ? moles : 0f;
            mass += moles * config.GetMolarMass(gasId);
            totalMoles += moles;
            heatCapacity += (Mole64)moles * config.GetMolarHeatCapacityAtConstantVolume(gasId);
        }

        if (IsTrace(mass, totalMoles))
            return false;

        Kelvin temperature = config.GetValidatedTemp(chunk.Temperature[voxelIndex]);
        Joule64 energy = EulerMixture.TotalEnergy(heatCapacity, temperature, mass, 0f, 0f, 0f);
        CubicMetre volume = config.VoxelVolume;
        PascalPerMoleKelvin pressurePerMoleKelvin = config.PressurePerMoleKelvin;
        if (chunk.HasOccupiedVolume)
        {
            volume = chunk.GasVolume[voxelIndex];
            pressurePerMoleKelvin = chunk.PressurePerMoleKelvin[voxelIndex];
        }

        EulerCellKind kind = EulerMixture.ToPrimitive(
            mass,
            totalMoles,
            heatCapacity,
            0f,
            0f,
            0f,
            energy,
            volume,
            pressurePerMoleKelvin,
            out EulerCellState cell);

        if (kind != EulerCellKind.Gas)
            return false;

        signalSpeed = cell.SignalSpeed;
        return true;
    }

    /// <summary>
    ///     Writes the read buffer to the chunk: channels, momentum, temperature, heat capacity, pressure, and the
    ///     vacuum flag. Tests call it. The stage uses <see cref="BeginWriteBack" />, <see cref="WriteBackRange" /> for
    ///     each tile, and <see cref="AtmosChunkWriter.Complete" /> in its place.
    /// </summary>
    /// <returns>
    ///     The writer's totals. <see cref="AtmosCommitRepairs.EnergyClamped" /> counts the voxels written at the
    ///     fallback temperature because <c>E &lt; K</c>.
    /// </returns>
    internal AtmosCommitDiagnostics WriteBack()
    {
        BeginWriteBack();
        WriteBackRange(0, Chunk.ActiveAirCount);
        return Writer.Complete();
    }

    /// <summary>
    ///     Opens <see cref="Writer" /> on the chunk, with a channel for each gas in the list that has gas in its row.
    ///     Call it one time for each write-back, before the first <see cref="WriteBackRange" />.
    /// </summary>
    /// <remarks>
    ///     This method makes a channel for a gas in the list when its row has a positive quantity in a voxel of the
    ///     chunk. Thus, this step reads all of the chunk, and it must complete before a range writes a voxel. The
    ///     quantity can be much less than <see cref="TransportSchedule.MinimumTrackedMoles" />. The threshold controls
    ///     which cells are trace cells for transport, not for conservation. The sweep removed the contents of the row
    ///     from an upwind cell, possibly in a different chunk. No step can move them to that cell again.
    /// </remarks>
    internal void BeginWriteBack()
    {
        AtmosSolverChunk chunk = Chunk.Solver;
        ReadOnlySpan<ushort> activeAir = chunk.ActiveAirIndices;
        EulerChunkState buffer = Read;
        if (_newChannelGases.Length < GasCount)
            _newChannelGases = new int[GasIds.Length];

        int count = 0;
        for (int present = 0; present < GasCount; present++)
        {
            int gasId = GasIds[present];
            // The loop reads the list in gas id order, so the writer makes the channels in the same order.
            if (chunk.ColumnOf(gasId) < 0 && HoldsAny(activeAir, buffer.Species[gasId]!))
                _newChannelGases[count++] = gasId;
        }

        Writer = Chunk.Solver.BeginWrite(_newChannelGases.AsSpan(0, count));
    }

    /// <summary>
    ///     Writes the air voxels at positions <c>[firstActive, endActive)</c> of
    ///     <see cref="AtmosSolverChunk.ActiveAirIndices" /> to the chunk through <see cref="Writer" />.
    /// </summary>
    /// <param name="firstActive">The first position in the active-air list.</param>
    /// <param name="endActive">The position after the last position.</param>
    /// <remarks>
    ///     <para>
    ///         The momentum goes to the chunk first. Then the writer gets the species rows and <c>U = E − K</c>.
    ///         <c>K</c> comes from the momentum in the buffer at that time. Thus, each change that the caller made to
    ///         the momentum before this step (velocity floor, damping) becomes heat. If the writer changes a voxel to
    ///         vacuum, the momentum that this method wrote for it becomes zero, because the vacuum clear resets
    ///         <see cref="EulerMomentum" />.
    ///     </para>
    ///     <para>
    ///         The sweeps calculated the mixture sums in gas id order. The writer adds the heat capacity and total
    ///         moles in the channel order of the chunk, which all other stages use. Thus, the cached values agree bit
    ///         for bit with a later refresh.
    ///     </para>
    ///     <para>
    ///         A range writes only its own voxels, so ranges of one chunk that have no voxels in common can run in
    ///         parallel after <see cref="BeginWriteBack" /> returns.
    ///     </para>
    /// </remarks>
    internal void WriteBackRange(int firstActive, int endActive)
    {
        ReadOnlySpan<ushort> activeAir = Chunk.Solver.ActiveAirIndices;
        EulerChunkState buffer = Read;
        StoreMomentumAndInternalEnergy(
            activeAir,
            firstActive,
            endActive,
            MomentumTarget(EulerMomentum.Fields.X, buffer.MomentumX, activeAir, firstActive, endActive),
            MomentumTarget(EulerMomentum.Fields.Y, buffer.MomentumY, activeAir, firstActive, endActive),
            MomentumTarget(EulerMomentum.Fields.Z, buffer.MomentumZ, activeAir, firstActive, endActive));

        Writer.SetState(firstActive, endActive, GasRows.Columns(buffer.Species, GasKey.GasId), _internalEnergy);
    }

    /// <summary>
    ///     Gets the storage to which the write-back writes one axis of the buffer's momentum, for the list positions
    ///     <c>[firstActive, endActive)</c>.
    /// </summary>
    /// <returns>
    ///     The chunk's storage for the axis. If the chunk has no storage for the axis, this method makes it when a
    ///     voxel of the range has a momentum bit set (<c>-0</c> also). If all bits are zero, the write goes to a
    ///     scratch array and the axis stays without storage, which gives the same zeros.
    /// </returns>
    /// <remarks>
    ///     Ranges of one chunk that have no voxels in common can run in parallel. If some workers use the storage for
    ///     the first time at the same time, they make one shared array that starts at zero. Thus, a range that does not
    ///     write gives the same zeros as a write.
    /// </remarks>
    private Span<KilogramMetrePerSecond> MomentumTarget(
        ChunkField<KilogramMetrePerSecond> field, KilogramMetrePerSecond[] momentum, ReadOnlySpan<ushort> activeAir,
        int firstActive, int endActive)
    {
        AtmosSolverChunk solver = Chunk.Solver;
        if (solver.TryGet(field, out FlatArray<KilogramMetrePerSecond> stored))
            return stored.AsSpan();

        return HoldsMomentum(momentum, activeAir, firstActive, endActive, activeAir.Length == Chunk.VoxelCount)
            ? solver.Get(field).AsSpan()
            : _discardMomentum;
    }

    private static bool HoldsMomentum(
        KilogramMetrePerSecond[] momentum, ReadOnlySpan<ushort> activeAir, int firstActive, int endActive, bool full)
    {
        if (full)
        {
            ReadOnlySpan<int> bits = MemoryMarshal.Cast<KilogramMetrePerSecond, int>(
                momentum.AsSpan(firstActive, endActive - firstActive));

            return bits.IndexOfAnyExcept(0) >= 0;
        }

        for (int activeIndex = firstActive; activeIndex < endActive; activeIndex++)
        {
            if (BitConverter.SingleToInt32Bits(momentum[activeAir[activeIndex]]) != 0)
                return true;
        }

        return false;
    }

    /// <summary>
    ///     Copies the buffer's momentum to the chunk and stores each voxel's <c>U = E − K</c> in
    ///     <see cref="_internalEnergy" />, for the list positions <c>[firstActive, endActive)</c>.
    /// </summary>
    /// <remarks>
    ///     This method subtracts <c>K</c> only where the mass is positive. The vector path gives the bits of the scalar
    ///     path, one vector of adjacent voxels at a time.
    /// </remarks>
    private void StoreMomentumAndInternalEnergy(
        ReadOnlySpan<ushort> activeAir, int firstActive, int endActive, Span<KilogramMetrePerSecond> targetX,
        Span<KilogramMetrePerSecond> targetY, Span<KilogramMetrePerSecond> targetZ)
    {
        EulerChunkState buffer = Read;
        Joule64[] internalEnergy = _internalEnergy;
        // The active-air list is in increasing order, so in a chunk without solid or void voxels, the positions are
        // voxel indices.
        bool full = activeAir.Length == Chunk.VoxelCount;
        bool vector = EulerCellKernel.Enabled;
        for (int activeIndex = firstActive; activeIndex < endActive;)
        {
            int firstVoxel = activeAir[activeIndex];
            int length = full ? endActive - activeIndex : ContiguousRunLength(activeAir, activeIndex, endActive);
            int done = vector && length >= Vector<float>.Count
                ? StoreMomentumAndInternalEnergyRun(buffer, internalEnergy, targetX, targetY, targetZ, firstVoxel, length)
                : 0;

            for (int voxel = firstVoxel + done; voxel < firstVoxel + length; voxel++)
            {
                KilogramMetrePerSecond momentumX = buffer.MomentumX[voxel];
                KilogramMetrePerSecond momentumY = buffer.MomentumY[voxel];
                KilogramMetrePerSecond momentumZ = buffer.MomentumZ[voxel];
                Kilogram mass = buffer.Mass[voxel];
                Joule64 energy = buffer.Energy[voxel];
                if (mass > 0f)
                    energy -= EulerMixture.KineticEnergy(mass, momentumX, momentumY, momentumZ);

                Debug.Assert(
                    float.IsFinite(momentumX) && float.IsFinite(momentumY) && float.IsFinite(momentumZ),
                    "The Euler stage must never write non-finite momentum.");

                internalEnergy[voxel] = energy;
                targetX[voxel] = momentumX;
                targetY[voxel] = momentumY;
                targetZ[voxel] = momentumZ;
            }

            activeIndex += length;
        }
    }

    /// <summary>
    ///     The vector path of <see cref="StoreMomentumAndInternalEnergy" /> for the adjacent voxels
    ///     <c>[firstVoxel, firstVoxel + count)</c>.
    /// </summary>
    /// <returns>
    ///     The number of voxels that the method completed, a multiple of the vector width that is not more than
    ///     <paramref name="count" />.
    /// </returns>
    private static int StoreMomentumAndInternalEnergyRun(
        EulerChunkState buffer, Joule64[] internalEnergy, Span<KilogramMetrePerSecond> targetX,
        Span<KilogramMetrePerSecond> targetY, Span<KilogramMetrePerSecond> targetZ, int firstVoxel, int count)
    {
        int width = Vector<float>.Count;
        int halfWidth = Vector<double>.Count;
        Vector<float> zero = Vector<float>.Zero;
        int done = 0;
        for (; done + width <= count; done += width)
        {
            int voxel = firstVoxel + done;
            Vector<KilogramMetrePerSecond> momentumX = new Vector<float>(buffer.MomentumX, voxel);
            Vector<KilogramMetrePerSecond> momentumY = new Vector<float>(buffer.MomentumY, voxel);
            Vector<KilogramMetrePerSecond> momentumZ = new Vector<float>(buffer.MomentumZ, voxel);
            Vector<Kilogram> mass = new Vector<float>(buffer.Mass, voxel);
            Vector.Widen(Vector.GreaterThan(mass, zero), out Vector<long> movingLow, out Vector<long> movingHigh);
            KineticEnergy(
                momentumX,
                momentumY,
                momentumZ,
                Vector<float>.One / mass,
                out Vector<Joule64> kineticLow,
                out Vector<Joule64> kineticHigh);

            Vector<Joule64> energyLow = new Vector<double>(buffer.Energy, voxel);
            Vector<Joule64> energyHigh = new Vector<double>(buffer.Energy, voxel + halfWidth);
            energyLow = Vector.ConditionalSelect(movingLow, energyLow - kineticLow, energyLow);
            energyHigh = Vector.ConditionalSelect(movingHigh, energyHigh - kineticHigh, energyHigh);

            // The analyzer sees a span store as unannotated float. Each span is the chunk field of the same unit.
#pragma warning disable QNT002
            energyLow.CopyTo(internalEnergy, voxel);
            energyHigh.CopyTo(internalEnergy, voxel + halfWidth);
            momentumX.CopyTo(targetX.Slice(voxel));
            momentumY.CopyTo(targetY.Slice(voxel));
            momentumZ.CopyTo(targetZ.Slice(voxel));
#pragma warning restore QNT002
        }

        return done;
    }

    private static bool HoldsAny(ReadOnlySpan<ushort> activeAir, Mole[] row)
    {
        for (int activeIndex = 0; activeIndex < activeAir.Length; activeIndex++)
        {
            if (row[activeAir[activeIndex]] > 0f)
                return true;
        }

        return false;
    }
}

/// <summary>
///     The chunk storage that one gather tile reads: the stored temperature and momentum of each voxel. For an axis
///     without storage, the tile reads an array of zeros.
/// </summary>
internal readonly ref struct GatherSources(
    ReadOnlySpan<Kelvin> temperature,
    ReadOnlySpan<KilogramMetrePerSecond> momentumX,
    ReadOnlySpan<KilogramMetrePerSecond> momentumY,
    ReadOnlySpan<KilogramMetrePerSecond> momentumZ)
{
    public ReadOnlySpan<Kelvin> Temperature { get; } = temperature;

    public ReadOnlySpan<KilogramMetrePerSecond> MomentumX { get; } = momentumX;

    public ReadOnlySpan<KilogramMetrePerSecond> MomentumY { get; } = momentumY;

    public ReadOnlySpan<KilogramMetrePerSecond> MomentumZ { get; } = momentumZ;
}