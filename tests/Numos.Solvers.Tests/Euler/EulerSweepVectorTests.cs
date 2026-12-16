using System.Numerics;
using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.Maths;
using Numos.Solvers.Euler;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Tests.Euler;

[NonParallelizable]
public class EulerSweepVectorTests
{
    private const float AirMolarHeatCapacity = AtmosPhysicalConstants.IdealDiatomicMolarHeatCapacityAtConstantVolume;
    private const float MolarMass = 0.02897f;

    private static readonly float[] Oddities =
    [
        0f, -0f, 1f, -1f, 1e-30f, 1e30f, float.MaxValue, float.MinValue, float.Epsilon, float.PositiveInfinity,
        float.NegativeInfinity, float.NaN
    ];

    private static AtmosConfig CreateConfig(int gasCount = 2)
    {
        var registry = new List<GasProperties>
        {
            new()
            {
                Name = "Air", MolarMass = MolarMass, MolarHeatCapacityAtConstantVolume = AirMolarHeatCapacity
            },
            new()
            {
                Name = "Heavy", MolarMass = 0.044f, MolarHeatCapacityAtConstantVolume = AirMolarHeatCapacity
            }
        };

        for (int gas = 2; gas < gasCount; gas++)
        {
            registry.Add(
                new GasProperties
                {
                    Name = $"Extra{gas}", MolarMass = 0.01f * gas, MolarHeatCapacityAtConstantVolume = AirMolarHeatCapacity
                });
        }

        return new AtmosConfig { VoxelVolume = 1f, GasRegistry = [.. registry] };
    }

    /// <summary>
    ///     Binds a workspace to the chunk at <paramref name="position" />, builds its masks, and gathers it. Call it
    ///     inside <see cref="EulerTestWorld.Run" />.
    /// </summary>
    private static EulerChunkWorkspace CreateWorkspace(EulerStageContext context, Int3 position)
    {
        TransportChunk chunk = EulerTestWorld.Chunk(context, position);
        var workspace = new EulerChunkWorkspace();
        workspace.Bind(chunk, context.TickConfig);
        EulerFaceTopology.Build(chunk, workspace.NeighborChunks, workspace.OpenMask, workspace.VoidMask);
        EulerFaceTopology.BuildAirMap(chunk, workspace.AirMap, workspace.AirRunLength);
        workspace.Gather(context.TickConfig);
        return workspace;
    }

    /// <summary>
    ///     Whether the chunk of a grid slot holds an extra gas (id 2 and up). Neighbours disagree, so a gas is
    ///     listed by a chunk whose neighbour has no row for it.
    /// </summary>
    private static bool HoldsExtraGas(int slotSeed, int gas)
    {
        return (slotSeed / 7 + gas) % 2 == 0;
    }

    /// <summary>
    ///     Fills the chunk at <paramref name="position" /> with random air, solid, and void voxels, gas, and momentum.
    /// </summary>
    private static AtmosChunkHandle CreateChunk(
        EulerTestWorld world, Int3 position, int seed, int solidPercent, float speed, int gasCount = 2,
        Layout? layout = null)
    {
        var random = new Random(seed);
        AtmosChunkHandle handle = world.AddChunk(position);
        HostChunk chunk = world.Host(handle);
        Span<int> rooms = chunk.VoxelRoomMap;
        for (ushort voxel = 0; voxel < chunk.VoxelCount; voxel++)
        {
            if (random.Next(100) < solidPercent)
                rooms[voxel] = VoxelClassification.RoomSolid;
            else if (random.Next(100) < solidPercent / 4)
                rooms[voxel] = VoxelClassification.RoomVoid;
        }

        layout?.Invoke(rooms, chunk.Dimensions);
        chunk.RebuildActiveAirIndices();
        Span<float> momentumX = world.HostField(handle, EulerMomentum.Fields.X).AsSpan();
        Span<float> momentumY = world.HostField(handle, EulerMomentum.Fields.Y).AsSpan();
        Span<float> momentumZ = world.HostField(handle, EulerMomentum.Fields.Z).AsSpan();
        float standardMoles = AtmosPhysicalConstants.StandardAtmosphericPressure /
                              (AtmosPhysicalConstants.MolarGasConstant * 293f);

        ReadOnlySpan<ushort> activeAir = chunk.ActiveAirIndices;
        for (int active = 0; active < activeAir.Length; active++)
        {
            ushort voxel = activeAir[active];
            float temperature = 150f + 300f * (float)random.NextDouble();
            float moles = standardMoles * (0.2f + 1.8f * (float)random.NextDouble());
            int oddity = random.Next(100);
            if (oddity < 4)
                moles = 5e-5f;
            else if (oddity < 6)
                temperature = 3e35f;

            chunk.InjectGas(voxel, 0, moles, temperature);
            if (random.Next(3) == 0)
                chunk.InjectGas(voxel, 1, moles * 0.3f, temperature);

            for (int gas = 2; gas < gasCount; gas++)
            {
                if (HoldsExtraGas(seed, gas) && random.Next(4) != 0)
                    chunk.InjectGas(voxel, gas, moles * 0.2f, temperature);
            }

            float mass = moles * (MolarMass + 0.01f);
            momentumX[voxel] = mass * speed * (2f * (float)random.NextDouble() - 1f);
            momentumY[voxel] = mass * speed * (2f * (float)random.NextDouble() - 1f);
            momentumZ[voxel] = mass * speed * (2f * (float)random.NextDouble() - 1f);
        }

        return handle;
    }

    /// <summary>
    ///     Replaces a few percent of the fields of the read buffer with zeros, infinities, NaNs, and extremes.
    /// </summary>
    private static void Corrupt(EulerChunkWorkspace workspace, int seed)
    {
        var random = new Random(seed * 7919);
        EulerChunkState read = workspace.Read;
        float Pick() => Oddities[random.Next(Oddities.Length)];
        for (int voxel = 0; voxel < workspace.Chunk.VoxelCount; voxel++)
        {
            if (!workspace.AirMap[voxel] || random.Next(100) >= 8)
                continue;

            switch (random.Next(8))
            {
                case 0:
                    read.Species[0]![voxel] = Pick();
                    break;
                case 1:
                    read.MomentumX[voxel] = Pick();
                    break;
                case 2:
                    read.MomentumY[voxel] = Pick();
                    read.MomentumZ[voxel] = Pick();
                    break;
                case 3:
                    read.Energy[voxel] = Pick();
                    break;
                case 4:
                    read.HeatCapacity[voxel] = Pick();
                    break;
                case 5:
                    read.CellPressure[voxel] = Pick();
                    read.CellSoundSpeed[voxel] = Pick();
                    break;
                case 6:
                    read.CellVelocityX[voxel] = Pick();
                    read.CellDensity[voxel] = Pick();
                    break;
                default:
                    read.CellEnergyDensity[voxel] = Pick();
                    read.CellInverseMass[voxel] = Pick();
                    break;
            }
        }
    }

    private static (int Clamped, int NonFinite, int Negative, int Signal) Sweep(
        EulerChunkWorkspace workspace, TransportConfig tickConfig, bool vectorFaces, bool vectorCells)
    {
        int clamped = 0;
        int nonFinite = 0;
        int negative = 0;
        int signal = 0;
        bool savedFaces = HllcFluxVector.Enabled;
        bool savedCells = EulerCellKernel.Enabled;
        HllcFluxVector.Enabled = vectorFaces;
        EulerCellKernel.Enabled = vectorCells;
        try
        {
            for (int round = 0; round < 2; round++)
            {
                for (int axis = 0; axis < 3; axis++)
                {
                    EulerSweep.RunPencils(workspace, axis, 0, EulerSweep.PencilCount(workspace.Chunk, axis), 2e-5f, 1f, tickConfig);
                    for (int pencil = 0; pencil < EulerSweep.PencilCount(workspace.Chunk, axis); pencil++)
                    {
                        clamped += workspace.PencilCounters[pencil].ClampedVelocity;
                        nonFinite += workspace.PencilCounters[pencil].NonFiniteCells;
                        negative += workspace.PencilCounters[pencil].NegativeMoles;
                        signal = signal * 31 + Bits(workspace.PencilSignalSpeed[pencil]);
                    }

                    workspace.Swap();
                }
            }

            return (clamped, nonFinite, negative, signal);
        }
        finally
        {
            HllcFluxVector.Enabled = savedFaces;
            EulerCellKernel.Enabled = savedCells;
        }
    }

    /// <summary>
    ///     Bitwise equality, except that any two NaNs match, because the payload an operation on a NaN returns depends
    ///     on the operand order the compiler picks.
    /// </summary>
    private static bool Same(float expected, float actual)
    {
        return float.IsNaN(expected) ? float.IsNaN(actual) : Bits(expected) == Bits(actual);
    }

    private static bool SameDouble(double expected, double actual)
    {
        return double.IsNaN(expected)
            ? double.IsNaN(actual)
            : BitConverter.DoubleToInt64Bits(expected) == BitConverter.DoubleToInt64Bits(actual);
    }

    private static int Bits(float value)
    {
        return BitConverter.SingleToInt32Bits(value);
    }

    [TestCase(8, 0, 30f, 1)]
    [TestCase(8, 0, 400f, 2)]
    [TestCase(8, 10, 150f, 3)]
    [TestCase(8, 35, 400f, 4)]
    [TestCase(5, 0, 200f, 5)]
    [TestCase(5, 20, 600f, 6)]
    [TestCase(11, 15, 300f, 7)]
    [TestCase(3, 0, 300f, 8)]
    [TestCase(16, 0, 900f, 9)]
    [TestCase(8, 0, 3000f, 10)]
    public void VectorSweep_GivesTheSameBitsAsTheScalarSweep(int dimension, int solidPercent, float speed, int seed)
    {
        foreach ((bool faces, bool cells) in new[] { (true, false), (false, true), (true, true) })
            AssertSweepsMatch(dimension, solidPercent, speed, seed, faces, cells);
    }

    [TestCase(8, 0, 200f, 21)]
    [TestCase(8, 10, 600f, 22)]
    [TestCase(6, 0, 100f, 23)]
    [TestCase(16, 5, 400f, 24)]
    public void VectorSweep_GivesTheSameBitsOnCorruptedState(int dimension, int solidPercent, float speed, int seed)
    {
        foreach ((bool faces, bool cells) in new[] { (true, false), (false, true), (true, true) })
            AssertSweepsMatch(dimension, solidPercent, speed, seed, faces, cells, corrupt: true);
    }

    /// <summary>
    ///     Rows broken by a wall: a solid column through every row at <paramref name="wallX" /> and a few scattered
    ///     solid and void voxels. The air spans on both sides of the wall are wider than one vector.
    /// </summary>
    [TestCase(20, 9, 200f, 41, false)]
    [TestCase(20, 9, 600f, 42, true)]
    [TestCase(36, 17, 400f, 43, false)]
    [TestCase(36, 17, 3000f, 44, true)]
    public void VectorSweep_GivesTheSameBitsOnRowsWithWalls(int dimension, int wallX, float speed, int seed, bool corrupt)
    {
        void Layout(Span<int> rooms, Int3 dimensions)
        {
            var random = new Random(seed * 13);
            for (int row = 0; row < dimensions.Y * dimensions.Z; row++)
            {
                int first = row * dimensions.X;
                rooms[first + wallX] = VoxelClassification.RoomSolid;
                int scattered = first + random.Next(dimensions.X);
                if (random.Next(4) == 0)
                    rooms[scattered] = VoxelClassification.RoomSolid;
                else if (random.Next(8) == 0)
                    rooms[scattered] = VoxelClassification.RoomVoid;
            }
        }

        foreach ((bool faces, bool cells) in new[] { (true, false), (false, true), (true, true) })
            AssertSweepsMatch(dimension, 0, speed, seed, faces, cells, corrupt, Layout);
    }

    /// <summary>
    ///     A wall column at x = <c>span</c> leaves an air span of <c>span</c> cells before it, for every span from one
    ///     vector plus one cell to two vectors minus one. The cell kernel ends each of these spans with a vector
    ///     that overlaps the one before it.
    /// </summary>
    [TestCase(300f, 71, false)]
    [TestCase(3000f, 72, false)]
    [TestCase(600f, 73, true)]
    public void VectorSweep_GivesTheSameBitsOnSpansBetweenOneAndTwoVectors(float speed, int seed, bool corrupt)
    {
        int width = Vector<float>.Count;
        int dimension = 2 * width + 1;
        for (int span = width + 1; span < 2 * width; span++)
        {
            int wallX = span;

            void Layout(Span<int> rooms, Int3 dimensions)
            {
                for (int row = 0; row < dimensions.Y * dimensions.Z; row++)
                    rooms[row * dimensions.X + wallX] = VoxelClassification.RoomSolid;
            }

            foreach ((bool faces, bool cells) in new[] { (false, true), (true, true) })
                AssertSweepsMatch(dimension, 0, speed, seed + span, faces, cells, corrupt, Layout);
        }
    }

    private static void AssertSweepsMatch(
        int dimension, int solidPercent, float speed, int seed, bool vectorFaces, bool vectorCells,
        bool corrupt = false, Layout? layout = null)
    {
        Assume.That(Vector.IsHardwareAccelerated, "No vector hardware: the sweep keeps the scalar solver.");
        using var world = new EulerTestWorld(CreateConfig(), new Int3(dimension, dimension, dimension));
        // Two chunks with a gap between them, so neither has a neighbour.
        var scalarPosition = new Int3(0, 0, 0);
        var vectorPosition = new Int3(2, 0, 0);
        CreateChunk(world, scalarPosition, seed, solidPercent, speed, layout: layout);
        CreateChunk(world, vectorPosition, seed, solidPercent, speed, layout: layout);
        world.Run(context => AssertSweepsMatch(context, scalarPosition, vectorPosition, seed, vectorFaces, vectorCells, corrupt));
    }

    private static void AssertSweepsMatch(
        EulerStageContext context, Int3 scalarPosition, Int3 vectorPosition, int seed, bool vectorFaces,
        bool vectorCells, bool corrupt)
    {
        TransportConfig tickConfig = context.TickConfig;
        EulerChunkWorkspace scalar = CreateWorkspace(context, scalarPosition);
        EulerChunkWorkspace vector = CreateWorkspace(context, vectorPosition);

        if (corrupt)
        {
            Corrupt(scalar, seed);
            Corrupt(vector, seed);
        }

        var expectedCounts = Sweep(scalar, tickConfig, vectorFaces: false, vectorCells: false);
        var actualCounts = Sweep(vector, tickConfig, vectorFaces, vectorCells);
        TestContext.Out.WriteLine($"counters {expectedCounts}");
        Assert.That(actualCounts, Is.EqualTo(expectedCounts));

        EulerChunkState expected = scalar.Read;
        EulerChunkState actual = vector.Read;
        int differences = 0;
        for (int voxel = 0; voxel < scalar.Chunk.VoxelCount; voxel++)
        {
            if (!scalar.AirMap[voxel])
                continue;

            EulerCellState e = expected.GetCell(voxel);
            EulerCellState a = actual.GetCell(voxel);
            bool same = SameDouble(expected.Energy[voxel], actual.Energy[voxel]) &&
                        SameDouble(expected.HeatCapacity[voxel], actual.HeatCapacity[voxel]) &&
                        Same(expected.MomentumX[voxel], actual.MomentumX[voxel]) &&
                        Same(expected.MomentumY[voxel], actual.MomentumY[voxel]) &&
                        Same(expected.MomentumZ[voxel], actual.MomentumZ[voxel]) &&
                        Same(expected.Mass[voxel], actual.Mass[voxel]) &&
                        Same(expected.TotalMoles[voxel], actual.TotalMoles[voxel]) &&
                        Same(e.Density, a.Density) &&
                        Same(e.VelocityX, a.VelocityX) &&
                        Same(e.VelocityY, a.VelocityY) &&
                        Same(e.VelocityZ, a.VelocityZ) &&
                        Same(e.Pressure, a.Pressure) &&
                        Same(e.EnergyDensity, a.EnergyDensity) &&
                        Same(e.SoundSpeed, a.SoundSpeed) &&
                        Same(e.InverseMass, a.InverseMass);

            for (int gas = 0; gas < 2 && same; gas++)
            {
                if (expected.Species[gas] != null)
                    same = Same(expected.Species[gas]![voxel], actual.Species[gas]![voxel]);
            }

            if (!same)
                differences++;
        }

        Assert.That(
            differences,
            Is.Zero,
            $"{differences} cells differ between the scalar and vector sweep (faces {vectorFaces}, cells {vectorCells})");
    }

    /// <summary>
    ///     Fills a grid of chunks whose lowest chunk sits at <paramref name="origin" />, and picks which of them get a
    ///     workspace. An inactive chunk is a wall with a wake test.
    /// </summary>
    private static bool[] CreateGridChunks(
        EulerTestWorld world, Int3 origin, Int3 size, int seed, int solidPercent, float speed, int inactivePercent,
        int gasCount)
    {
        var random = new Random(seed * 31 + 5);
        var active = new bool[size.X * size.Y * size.Z];
        for (int z = 0; z < size.Z; z++)
        for (int y = 0; y < size.Y; y++)
        for (int x = 0; x < size.X; x++)
        {
            int slot = x + size.X * (y + size.Y * z);
            // The middle chunk stays active, so it has a neighbour on both sides of every axis.
            bool middle = x == size.X / 2 && y == size.Y / 2 && z == size.Z / 2;
            active[slot] = random.Next(100) >= inactivePercent || middle;
            CreateChunk(world, origin + new Int3(x, y, z), seed * 1000 + slot, solidPercent, speed, gasCount);
        }

        return active;
    }

    /// <summary>
    ///     Binds a workspace to every active chunk of a grid, links the neighbours inside the grid, and gathers them.
    ///     Call it inside <see cref="EulerTestWorld.Run" />.
    /// </summary>
    private static EulerChunkWorkspace[] BindGrid(
        EulerStageContext context, Int3 origin, Int3 size, bool[] active, int seed, bool corrupt, int gasCount)
    {
        TransportConfig tickConfig = context.TickConfig;
        var chunks = new TransportChunk[active.Length];
        var workspaces = new EulerChunkWorkspace?[active.Length];
        int Slot(Int3 position) => position.X + size.X * (position.Y + size.Y * position.Z);
        for (int z = 0; z < size.Z; z++)
        for (int y = 0; y < size.Y; y++)
        for (int x = 0; x < size.X; x++)
        {
            int slot = Slot(new Int3(x, y, z));
            chunks[slot] = EulerTestWorld.Chunk(context, origin + new Int3(x, y, z));
            if (!active[slot])
                continue;

            workspaces[slot] = new EulerChunkWorkspace();
            workspaces[slot]!.Bind(chunks[slot], tickConfig);
        }

        for (int slot = 0; slot < chunks.Length; slot++)
        {
            if (workspaces[slot] is not { } own)
                continue;

            Int3 local = chunks[slot].GridPosition - origin;
            for (int direction = 0; direction < FaceDirections.Count; direction++)
            {
                Int3 target = local + FaceDirections.Offsets[direction];
                if (target.X < 0 ||
                    target.Y < 0 ||
                    target.Z < 0 ||
                    target.X >= size.X ||
                    target.Y >= size.Y ||
                    target.Z >= size.Z)
                    continue;

                own.NeighborChunks[direction] = chunks[Slot(target)];
                own.NeighborWorkspaces[direction] = workspaces[Slot(target)];
            }
        }

        var result = new List<EulerChunkWorkspace>();
        for (int slot = 0; slot < workspaces.Length; slot++)
        {
            if (workspaces[slot] is not { } workspace)
                continue;

            EulerFaceTopology.Build(workspace.Chunk, workspace.NeighborChunks, workspace.OpenMask, workspace.VoidMask);
            EulerFaceTopology.BuildAirMap(workspace.Chunk, workspace.AirMap, workspace.AirRunLength);
            workspace.AddGas(0, tickConfig);
            workspace.AddGas(1, tickConfig);
            for (int gas = 2; gas < gasCount; gas++)
            {
                if (HoldsExtraGas(seed * 1000 + slot, gas))
                    workspace.AddGas(gas, tickConfig);
            }

            workspace.Gather(tickConfig);
            if (corrupt)
                Corrupt(workspace, seed + result.Count);

            result.Add(workspace);
        }

        return result.ToArray();
    }

    private static (int Clamped, int NonFinite, int Negative, int Signal) SweepGrid(
        EulerChunkWorkspace[] workspaces, TransportConfig tickConfig, bool vectorFaces, bool vectorCells,
        bool edgeRows = true)
    {
        int clamped = 0;
        int nonFinite = 0;
        int negative = 0;
        int signal = 0;
        bool savedFaces = HllcFluxVector.Enabled;
        bool savedCells = EulerCellKernel.Enabled;
        bool savedEdges = EulerSpeciesKernel.EdgeRowsEnabled;
        HllcFluxVector.Enabled = vectorFaces;
        EulerCellKernel.Enabled = vectorCells;
        EulerSpeciesKernel.EdgeRowsEnabled = edgeRows;
        try
        {
            for (int round = 0; round < 2; round++)
            {
                for (int axis = 0; axis < 3; axis++)
                {
                    // Every chunk sweeps before any swaps, because a face reads the neighbour's read buffer.
                    foreach (EulerChunkWorkspace workspace in workspaces)
                    {
                        int pencils = EulerSweep.PencilCount(workspace.Chunk, axis);
                        EulerSweep.RunPencils(workspace, axis, 0, pencils, 2e-5f, 1f, tickConfig);
                        for (int pencil = 0; pencil < pencils; pencil++)
                        {
                            clamped += workspace.PencilCounters[pencil].ClampedVelocity;
                            nonFinite += workspace.PencilCounters[pencil].NonFiniteCells;
                            negative += workspace.PencilCounters[pencil].NegativeMoles;
                            signal = signal * 31 + Bits(workspace.PencilSignalSpeed[pencil]);
                        }
                    }

                    foreach (EulerChunkWorkspace workspace in workspaces)
                        workspace.Swap();
                }
            }

            return (clamped, nonFinite, negative, signal);
        }
        finally
        {
            HllcFluxVector.Enabled = savedFaces;
            EulerCellKernel.Enabled = savedCells;
            EulerSpeciesKernel.EdgeRowsEnabled = savedEdges;
        }
    }

    [TestCase(6, 0, 0, 200f, 1)]
    [TestCase(6, 0, 30, 400f, 2)]
    [TestCase(6, 10, 0, 150f, 3)]
    [TestCase(8, 5, 25, 600f, 4)]
    [TestCase(5, 0, 0, 3000f, 5)]
    [TestCase(4, 20, 40, 300f, 6)]
    [TestCase(8, 0, 0, 30f, 7)]
    public void VectorEdgeFaces_GiveTheSameBitsAsTheScalarSweepAcrossChunks(
        int dimension, int solidPercent, int inactivePercent, float speed, int seed)
    {
        foreach (bool corrupt in new[] { false, true })
            AssertGridSweepsMatch(new Int3(2, 3, 3), dimension, solidPercent, inactivePercent, speed, seed, corrupt);
    }

    [TestCase(8, 0, 0, 200f, 31, 2)]
    [TestCase(8, 0, 30, 400f, 32, 3)]
    [TestCase(8, 10, 0, 150f, 33, 5)]
    [TestCase(9, 5, 25, 600f, 34, 4)]
    [TestCase(8, 0, 0, 3000f, 35, 6)]
    [TestCase(16, 0, 20, 300f, 36, 3)]
    [TestCase(4, 0, 0, 300f, 37, 4)]
    public void VectorEdgeSpeciesRows_GiveTheSameBitsAsTheScalarFixup(
        int dimension, int solidPercent, int inactivePercent, float speed, int seed, int gasCount)
    {
        foreach (bool corrupt in new[] { false, true })
        {
            AssertGridSweepsMatch(
                new Int3(2, 3, 3),
                dimension,
                solidPercent,
                inactivePercent,
                speed,
                seed,
                corrupt,
                gasCount,
                scalarEdges: true);
        }
    }

    private static void AssertGridSweepsMatch(
        Int3 size, int dimension, int solidPercent, int inactivePercent, float speed, int seed, bool corrupt,
        int gasCount = 2, bool scalarEdges = false)
    {
        Assume.That(Vector.IsHardwareAccelerated, "No vector hardware: the sweep keeps the scalar solver.");
        using var world = new EulerTestWorld(CreateConfig(gasCount), new Int3(dimension, dimension, dimension));
        // The vector grid sits one chunk past the scalar grid, so the two never touch.
        var vectorOrigin = new Int3(size.X + 1, 0, 0);
        bool[] scalarActive = CreateGridChunks(world, default, size, seed, solidPercent, speed, inactivePercent, gasCount);
        bool[] vectorActive =
            CreateGridChunks(world, vectorOrigin, size, seed, solidPercent, speed, inactivePercent, gasCount);

        world.Run(context =>
        {
            EulerChunkWorkspace[] scalar = BindGrid(context, default, size, scalarActive, seed, corrupt, gasCount);
            EulerChunkWorkspace[] vector = BindGrid(context, vectorOrigin, size, vectorActive, seed, corrupt, gasCount);
            AssertGridSweepsMatch(context.TickConfig, scalar, vector, gasCount, scalarEdges);
        });
    }

    private static void AssertGridSweepsMatch(
        TransportConfig tickConfig, EulerChunkWorkspace[] scalar, EulerChunkWorkspace[] vector, int gasCount,
        bool scalarEdges)
    {
        // The edge test keeps every other vector kernel on, so only the species fix-up differs.
        var expectedCounts = scalarEdges
            ? SweepGrid(scalar, tickConfig, vectorFaces: true, vectorCells: true, edgeRows: false)
            : SweepGrid(scalar, tickConfig, vectorFaces: false, vectorCells: false);

        var actualCounts = SweepGrid(vector, tickConfig, vectorFaces: true, vectorCells: true);
        Assert.That(actualCounts, Is.EqualTo(expectedCounts));

        int differences = 0;
        for (int index = 0; index < scalar.Length; index++)
        {
            EulerChunkWorkspace expectedWorkspace = scalar[index];
            EulerChunkWorkspace actualWorkspace = vector[index];
            Assert.That(actualWorkspace.WakeRequests, Is.EqualTo(expectedWorkspace.WakeRequests));
            EulerChunkState expected = expectedWorkspace.Read;
            EulerChunkState actual = actualWorkspace.Read;
            for (int voxel = 0; voxel < expectedWorkspace.Chunk.VoxelCount; voxel++)
            {
                if (!expectedWorkspace.AirMap[voxel])
                    continue;

                EulerCellState e = expected.GetCell(voxel);
                EulerCellState a = actual.GetCell(voxel);
                bool same = SameDouble(expected.Energy[voxel], actual.Energy[voxel]) &&
                            SameDouble(expected.HeatCapacity[voxel], actual.HeatCapacity[voxel]) &&
                            Same(expected.MomentumX[voxel], actual.MomentumX[voxel]) &&
                            Same(expected.MomentumY[voxel], actual.MomentumY[voxel]) &&
                            Same(expected.MomentumZ[voxel], actual.MomentumZ[voxel]) &&
                            Same(expected.Mass[voxel], actual.Mass[voxel]) &&
                            Same(expected.TotalMoles[voxel], actual.TotalMoles[voxel]) &&
                            Same(e.Density, a.Density) &&
                            Same(e.Pressure, a.Pressure) &&
                            Same(e.VelocityX, a.VelocityX) &&
                            Same(e.VelocityY, a.VelocityY) &&
                            Same(e.VelocityZ, a.VelocityZ) &&
                            Same(e.EnergyDensity, a.EnergyDensity);

                for (int gas = 0; gas < gasCount && same; gas++)
                {
                    if (expected.Species[gas] != null)
                        same = Same(expected.Species[gas]![voxel], actual.Species[gas]![voxel]);
                }

                if (!same)
                    differences++;
            }
        }

        Assert.That(differences, Is.Zero, $"{differences} cells differ between the scalar and vector sweep");
    }

    /// <summary>
    ///     A chunk for the gather and write-back tests: a solid column at <paramref name="wallX" /> in every row and a
    ///     few scattered void voxels. It also gets odd voxels on top of the trace and overheated ones that
    ///     <see cref="CreateChunk" /> makes. Some voxels get momentum of <c>-0</c> here, and
    ///     <see cref="StoreOddValues" /> gives others no gas, a negative amount, or a NaN or negative temperature.
    /// </summary>
    private static void CreateOddChunk(EulerTestWorld world, Int3 position, int seed, int wallX)
    {
        void Layout(Span<int> rooms, Int3 dimensions)
        {
            var random = new Random(seed * 13);
            for (int row = 0; row < dimensions.Y * dimensions.Z; row++)
            {
                int first = row * dimensions.X;
                rooms[first + wallX] = VoxelClassification.RoomSolid;
                if (random.Next(3) == 0)
                    rooms[first + random.Next(dimensions.X)] = VoxelClassification.RoomVoid;
            }
        }

        AtmosChunkHandle handle = CreateChunk(world, position, seed, 0, 300f, layout: Layout);
        HostChunk chunk = world.Host(handle);
        Span<float> momentumX = world.HostField(handle, EulerMomentum.Fields.X).AsSpan();
        Span<float> momentumY = world.HostField(handle, EulerMomentum.Fields.Y).AsSpan();
        var random = new Random(seed * 17 + 3);
        foreach (ushort voxel in chunk.ActiveAirIndices)
        {
            if (random.Next(40) != 4)
                continue;

            momentumX[voxel] = -0f;
            momentumY[voxel] = -0f;
        }
    }

    /// <summary>
    ///     Stores the odd values of <see cref="CreateOddChunk" /> that no commit stores, so the gather and the
    ///     write-back meet them as stored state. It draws the same sequence as the momentum loop there, so a voxel gets
    ///     at most one odd value.
    /// </summary>
    private static void StoreOddValues(EulerStageContext context, Int3 position, int seed)
    {
        AtmosSolverChunk chunk = EulerTestWorld.Chunk(context, position).Solver;
        Span<float> temperature = RawStorage.Writable(chunk.Temperature);
        var random = new Random(seed * 17 + 3);
        foreach (ushort voxel in chunk.ActiveAirIndices)
        {
            switch (random.Next(40))
            {
                case 0:
                    for (int column = 0; column < chunk.ColumnCount; column++)
                        RawStorage.Writable(chunk.ColumnMoles(column))[voxel] = 0f;

                    break;
                case 1:
                    RawStorage.Writable(chunk.ColumnMoles(0))[voxel] = -1f;
                    break;
                case 2:
                    temperature[voxel] = float.NaN;
                    break;
                case 3:
                    temperature[voxel] = -5f;
                    break;
            }
        }
    }

    private static EulerChunkWorkspace GatherOddChunk(EulerStageContext context, Int3 position, bool vector)
    {
        TransportConfig tickConfig = context.TickConfig;
        TransportChunk chunk = EulerTestWorld.Chunk(context, position);
        var workspace = new EulerChunkWorkspace();
        workspace.Bind(chunk, tickConfig);
        EulerFaceTopology.Build(chunk, workspace.NeighborChunks, workspace.OpenMask, workspace.VoidMask);
        EulerFaceTopology.BuildAirMap(chunk, workspace.AirMap, workspace.AirRunLength);
        // A listed gas the chunk has no channel for, so the write-back creates a channel.
        workspace.AddGas(2, tickConfig);
        bool saved = EulerCellKernel.Enabled;
        EulerCellKernel.Enabled = vector;
        try
        {
            workspace.Gather(tickConfig);
        }
        finally
        {
            EulerCellKernel.Enabled = saved;
        }

        return workspace;
    }

    /// <summary>
    ///     Builds two copies of the odd chunk, one for each path, and runs <paramref name="body" /> inside a tick.
    ///     With <paramref name="checkedCommits" /> off, a write-back repairs the values a test feeds it on purpose
    ///     instead of throwing.
    /// </summary>
    private static void RunOddPair(
        int dimension, int wallX, int seed, Action<EulerStageContext, Int3, Int3> body, bool checkedCommits = true)
    {
        using var world = new EulerTestWorld(CreateConfig(gasCount: 3), new Int3(dimension, dimension, dimension));
        world.World.Solvers.CheckedCommits = checkedCommits;
        var scalarPosition = new Int3(0, 0, 0);
        var vectorPosition = new Int3(2, 0, 0);
        CreateOddChunk(world, scalarPosition, seed, wallX);
        CreateOddChunk(world, vectorPosition, seed, wallX);
        world.Run(context =>
        {
            StoreOddValues(context, scalarPosition, seed);
            StoreOddValues(context, vectorPosition, seed);
            body(context, scalarPosition, vectorPosition);
        });
    }

    [TestCase(20, 9, 51)]
    [TestCase(17, 4, 52)]
    [TestCase(36, 17, 53)]
    public void VectorGather_GivesTheSameBitsAsTheScalarGather(int dimension, int wallX, int seed)
    {
        Assume.That(EulerCellKernel.Enabled, "No vector hardware: the gather keeps the scalar loop.");
        RunOddPair(
            dimension,
            wallX,
            seed,
            (context, scalarPosition, vectorPosition) =>
                AssertGathersMatch(
                    GatherOddChunk(context, scalarPosition, vector: false),
                    GatherOddChunk(context, vectorPosition, vector: true)));
    }

    private static void AssertGathersMatch(EulerChunkWorkspace scalar, EulerChunkWorkspace vector)
    {
        Assert.That(vector.NonFiniteCellsGathered, Is.EqualTo(scalar.NonFiniteCellsGathered));
        Assert.That(Bits(vector.Read.MaxSignalSpeed), Is.EqualTo(Bits(scalar.Read.MaxSignalSpeed)));
        EulerChunkState expected = scalar.Read;
        EulerChunkState actual = vector.Read;
        int differences = 0;
        for (int voxel = 0; voxel < scalar.Chunk.VoxelCount; voxel++)
        {
            EulerCellState e = expected.GetCell(voxel);
            EulerCellState a = actual.GetCell(voxel);
            bool same = SameDouble(expected.Energy[voxel], actual.Energy[voxel]) &&
                        SameDouble(expected.HeatCapacity[voxel], actual.HeatCapacity[voxel]) &&
                        Same(expected.MomentumX[voxel], actual.MomentumX[voxel]) &&
                        Same(expected.MomentumY[voxel], actual.MomentumY[voxel]) &&
                        Same(expected.MomentumZ[voxel], actual.MomentumZ[voxel]) &&
                        Same(expected.Mass[voxel], actual.Mass[voxel]) &&
                        Same(expected.TotalMoles[voxel], actual.TotalMoles[voxel]) &&
                        Same(e.Density, a.Density) &&
                        Same(e.VelocityX, a.VelocityX) &&
                        Same(e.VelocityY, a.VelocityY) &&
                        Same(e.VelocityZ, a.VelocityZ) &&
                        Same(e.Pressure, a.Pressure) &&
                        Same(e.EnergyDensity, a.EnergyDensity) &&
                        Same(e.SoundSpeed, a.SoundSpeed) &&
                        Same(e.InverseMass, a.InverseMass);

            for (int gas = 0; gas < 3 && same; gas++)
                same = Same(expected.Species[gas]![voxel], actual.Species[gas]![voxel]);

            if (!same)
                differences++;
        }

        Assert.That(differences, Is.Zero, $"{differences} voxels differ between the scalar and vector gather");
    }

    /// <summary>
    ///     Leaves the read buffer of a gathered workspace in states a sweep can produce: emptied voxels, negative
    ///     amounts, kinetic energy above the total, energy that is not finite, massless voxels with momentum, and
    ///     gas in the row the chunk has no channel for. Every value the write-back asserts on stays finite.
    /// </summary>
    private static void Disturb(EulerChunkWorkspace workspace, int seed)
    {
        var random = new Random(seed * 7907);
        EulerChunkState read = workspace.Read;
        foreach (ushort voxel in workspace.Chunk.Solver.ActiveAirIndices)
        {
            if (random.Next(5) == 0)
                read.Species[2]![voxel] = 0.01f;

            switch (random.Next(30))
            {
                case 0:
                    for (int gas = 0; gas < 3; gas++)
                        read.Species[gas]![voxel] = 0f;

                    break;
                case 1:
                    read.Species[1]![voxel] = -0.5f;
                    break;
                case 2:
                    read.MomentumX[voxel] = 50f;
                    read.Energy[voxel] = 0d;
                    break;
                case 3:
                    read.Energy[voxel] = double.NaN;
                    break;
                case 4:
                    read.Energy[voxel] = double.PositiveInfinity;
                    break;
                case 5:
                    read.Mass[voxel] = 0f;
                    read.MomentumY[voxel] = 3f;
                    break;
                case 6:
                    read.MomentumZ[voxel] = -0f;
                    break;
            }
        }
    }

    // Both paths commit through the same writer, so this compares only the kernel's momentum and energy stores.
    // ChunkCommitSetStateVectorTests in Numos.CoreSim.IntegrationTests compares the writer's two loops.
    private static AtmosCommitDiagnostics WriteBack(EulerChunkWorkspace workspace, bool vector)
    {
        bool saved = EulerCellKernel.Enabled;
        EulerCellKernel.Enabled = vector;
        try
        {
            return workspace.WriteBack();
        }
        finally
        {
            EulerCellKernel.Enabled = saved;
        }
    }

    [TestCase(20, 9, 61)]
    [TestCase(17, 4, 62)]
    [TestCase(36, 17, 63)]
    public void VectorWriteBack_GivesTheSameBitsAsTheScalarWriteBack(int dimension, int wallX, int seed)
    {
        Assume.That(EulerCellKernel.Enabled, "No vector hardware: the write-back keeps the scalar loop.");
        RunOddPair(
            dimension,
            wallX,
            seed,
            (context, scalarPosition, vectorPosition) =>
                AssertWriteBacksMatch(
                    GatherOddChunk(context, scalarPosition, vector: false),
                    GatherOddChunk(context, vectorPosition, vector: false),
                    seed),
            checkedCommits: false);
    }

    private static void AssertWriteBacksMatch(EulerChunkWorkspace scalar, EulerChunkWorkspace vector, int seed)
    {
        Disturb(scalar, seed);
        Disturb(vector, seed);

        AtmosCommitDiagnostics expectedTotals = WriteBack(scalar, vector: false);
        AtmosCommitDiagnostics actualTotals = WriteBack(vector, vector: true);
        AtmosCommitRepairs repairs = expectedTotals.Repairs;
        Assert.That(repairs.EnergyClamped, Is.Positive, "The disturbance must reach the negative-energy path.");
        Assert.That(repairs.NonFiniteEnergy, Is.Positive, "The disturbance must reach the non-finite energy path.");
        Assert.That(repairs.NegativeMoles, Is.Positive, "The disturbance must reach the negative-moles repair.");
        Assert.That(actualTotals, Is.EqualTo(expectedTotals));

        ChunkReadback expected = ChunkReadback.Capture(scalar.Chunk.Solver);
        ChunkReadback actual = ChunkReadback.Capture(vector.Chunk.Solver);
        scalar.Chunk.GetMomentum(out var expectedX, out var expectedY, out var expectedZ);
        vector.Chunk.GetMomentum(out var actualX, out var actualY, out var actualZ);
        Assert.That(actual.ActiveGasCount, Is.EqualTo(expected.ActiveGasCount));
        int vacuumVoxels = 0;
        int differences = 0;
        for (int voxel = 0; voxel < expected.VoxelCount; voxel++)
        {
            bool same = Same(expected.Temperature[voxel], actual.Temperature[voxel]) &&
                        Same(expected.TotalHeatCapacity[voxel], actual.TotalHeatCapacity[voxel]) &&
                        Same(expected.TotalPressure[voxel], actual.TotalPressure[voxel]) &&
                        expected.IsVacuum[voxel] == actual.IsVacuum[voxel] &&
                        Same(expectedX[voxel], actualX[voxel]) &&
                        Same(expectedY[voxel], actualY[voxel]) &&
                        Same(expectedZ[voxel], actualZ[voxel]);

            for (int channel = 0; channel < expected.ActiveGasCount && same; channel++)
            {
                same = expected.GetGasChannel(channel).GasId == actual.GetGasChannel(channel).GasId &&
                       Same(expected.GetGasChannel(channel).Moles[voxel], actual.GetGasChannel(channel).Moles[voxel]);
            }

            if (expected.IsVacuum[voxel] && scalar.AirMap[voxel])
                vacuumVoxels++;

            if (!same)
                differences++;
        }

        Assert.That(vacuumVoxels, Is.Positive, "The disturbance must reach the vacuum path.");
        Assert.That(differences, Is.Zero, $"{differences} voxels differ between the scalar and vector write-back");
    }

    /// <summary>
    ///     The two vector pressure forms give the bits of
    ///     <see cref="AtmosConfigSnapshot.CalculatePressure(float, float)" />, so a change to the gas law that misses
    ///     one of them fails here. The primitive conversion does not validate the temperature, so it gets only
    ///     temperatures that the snapshot keeps. The write-back validates first, so its voxels also get every
    ///     temperature that the snapshot replaces with the fallback.
    /// </summary>
    [Test]
    public void VectorPressure_MatchesCalculatePressure()
    {
        Assume.That(EulerCellKernel.Enabled, "No vector hardware: neither vector form runs.");
        using var world = new EulerTestWorld(CreateConfig(gasCount: 3), new Int3(20, 20, 20));
        world.World.Solvers.CheckedCommits = false;
        var position = new Int3(0, 0, 0);
        CreateOddChunk(world, position, 71, 9);
        world.Run(context =>
        {
            AtmosConfigSnapshot snapshot = context.TickConfig.Source;
            StoreOddValues(context, position, 71);
            AssertPrimitivePressures(snapshot);
            AssertWriteBackPressures(context, position, snapshot);
        });
    }

    private static void AssertPrimitivePressures(AtmosConfigSnapshot snapshot)
    {
        float[] temperatures = [293.15f, 1e-30f, float.Epsilon, 3e35f, float.MaxValue, 77f, 4000f];
        float[] amounts = [41.6f, 1e-6f, 1e30f, 0.5f, 3f];
        int width = Vector<float>.Count;
        int sampleCount = temperatures.Length * amounts.Length;
        var moles = new float[sampleCount + width];
        var energy = new double[sampleCount + width];
        for (int sample = 0; sample < sampleCount + width; sample++)
        {
            moles[sample] = amounts[sample % amounts.Length];
            // With no momentum and a heat capacity of 1 J/K, the internal energy narrows back to this temperature.
            energy[sample] = temperatures[sample / amounts.Length % temperatures.Length];
        }

        Vector<float> one = Vector<float>.One;
        Vector<double> heat = Vector<double>.One;
        int differences = 0;
        for (int first = 0; first < sampleCount; first += width)
        {
            var lanesMoles = new Vector<float>(moles, first);
            var energyLow = new Vector<double>(energy, first);
            var energyHigh = new Vector<double>(energy, first + width / 2);
            EulerCellKernel.ToPrimitive(
                one,
                one,
                lanesMoles,
                heat,
                heat,
                Vector<float>.Zero,
                Vector<float>.Zero,
                Vector<float>.Zero,
                energyLow,
                energyHigh,
                snapshot.VoxelVolume,
                snapshot.PressurePerMoleKelvin,
                out EulerPrimitiveLanes lanes);

            for (int lane = 0; lane < width; lane++)
            {
                float expected = snapshot.CalculatePressure(moles[first + lane], (float)energy[first + lane]);
                if (Bits(lanes.Pressure[lane]) != Bits(expected))
                    differences++;
            }
        }

        Assert.That(differences, Is.Zero, $"{differences} primitive lanes differ from CalculatePressure");
    }

    private static void AssertWriteBackPressures(EulerStageContext context, Int3 position, AtmosConfigSnapshot snapshot)
    {
        float[] edges =
        [
            0f, -0f, -5f, float.NaN, float.PositiveInfinity, float.NegativeInfinity, float.Epsilon, float.MaxValue,
            293.15f
        ];

        EulerChunkWorkspace workspace = GatherOddChunk(context, position, vector: false);
        AtmosSolverChunk chunk = workspace.Chunk.Solver;
        Span<float> storedTemperature = RawStorage.Writable(chunk.Temperature);
        var edgeOf = new Dictionary<ushort, int>();
        ReadOnlySpan<ushort> activeAir = chunk.ActiveAirIndices;
        for (int active = 0; active < activeAir.Length; active += 5)
        {
            // A NaN energy makes the write-back keep the stored temperature, so the edge value reaches validation.
            ushort voxel = activeAir[active];
            int edge = edgeOf.Count % edges.Length;
            storedTemperature[voxel] = edges[edge];
            workspace.Read.Energy[voxel] = double.NaN;
            edgeOf[voxel] = edge;
        }

        AtmosCommitDiagnostics totals = WriteBack(workspace, vector: true);
        ReadOnlySpan<bool> isVacuum = chunk.IsVacuum;
        int nanEnergyGasVoxels = 0;
        foreach (ushort voxel in edgeOf.Keys)
        {
            if (!isVacuum[voxel])
                nanEnergyGasVoxels++;
        }

        Assert.That(totals.Repairs.NonFiniteEnergy, Is.EqualTo(nanEnergyGasVoxels), "Each NaN energy in gas counts once.");

        var reached = new HashSet<int>();
        int differences = 0;
        foreach (ushort voxel in chunk.ActiveAirIndices)
        {
            if (isVacuum[voxel])
                continue;

            float totalMoles = 0f;
            for (int column = 0; column < chunk.ColumnCount; column++)
            {
                float moles = chunk.ColumnMoles(column)[voxel];
                if (!(moles <= 0f))
                    totalMoles += moles;
            }

            float temperature = chunk.Temperature[voxel];
            if (edgeOf.TryGetValue(voxel, out int edge))
            {
                temperature = edges[edge];
                reached.Add(edge);
            }

            if (Bits(chunk.Pressure[voxel]) != Bits(snapshot.CalculatePressure(totalMoles, temperature)))
                differences++;
        }

        Assert.That(reached, Has.Count.EqualTo(edges.Length), "Every edge temperature must reach a gas voxel.");
        Assert.That(differences, Is.Zero, $"{differences} written pressures differ from CalculatePressure");
    }

    /// <summary>
    ///     Changes the room map of a new chunk before its active-air list is built.
    /// </summary>
    private delegate void Layout(Span<int> rooms, Int3 dimensions);
}