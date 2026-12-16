using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;

namespace Numos.Solvers.Tests;

/// <summary>
///     Runs test code inside a world tick against one chunk, 16×16×16 unless the test picks a size, with every
///     built-in stage disabled.
/// </summary>
/// <remarks>
///     The internal passes of the built-in stages take solver views, which exist only inside a tick. A test therefore
///     sets the chunk up, runs a pass, and reads the result in <see cref="Run" /> callbacks.
/// </remarks>
internal sealed class SingleChunkHarness : IDisposable
{
    private Action<AtmosWorldSolverContext, AtmosSolverChunk>? _body;

    internal SingleChunkHarness(AtmosConfig config, int width = 16, int height = 16, int depth = 16)
    {
        World = new AtmosWorld(config);
        foreach (var step in World.Solvers.Steps)
            World.Solvers.SetEnabled(step.Name, false);

        Simulation = World.CreateSimulation(width, height, depth);
        Chunk = Simulation.CreateAndRegisterChunk(default);
        Simulation.SetChunkClassification(Chunk, new VoxelClassification(0));
        World.Solvers.Register(
            "tests/single-chunk-harness",
            context => _body?.Invoke(context, context.Chunks(Simulation)[0]));
    }

    internal AtmosWorld World { get; }

    internal AtmosSimulation Simulation { get; }

    internal AtmosChunkHandle Chunk { get; }

    public void Dispose()
    {
        World.Dispose();
    }

    /// <summary>
    ///     Ticks the world once and runs <paramref name="body" /> as its only stage.
    /// </summary>
    internal void Run(Action<AtmosWorldSolverContext, AtmosSolverChunk> body)
    {
        _body = body;
        try
        {
            World.Tick();
        }
        finally
        {
            _body = null;
        }
    }

    /// <summary>
    ///     Fills the chunk with gas and temperatures through supported writes.
    /// </summary>
    /// <param name="channelGasIds">
    ///     The gases, in the channel order the chunk gets.
    ///     The chunk has no channel yet.
    /// </param>
    /// <param name="moles">The moles of a voxel and a position in <paramref name="channelGasIds" />.</param>
    /// <param name="temperature">The temperature of a voxel, in kelvins.</param>
    /// <remarks>
    ///     The temperatures go in through host writes first. One writer then creates the channels in list order and
    ///     adds the gas with no energy. Thus each voxel keeps its temperature bit for bit and gets current caches.
    /// </remarks>
    internal void Seed(int[] channelGasIds, Func<int, int, float> moles, Func<int, float> temperature)
    {
        for (int voxel = 0;
             voxel <
             Simulation.ChunkDimensions.X *
             Simulation.ChunkDimensions.Y *
             Simulation.ChunkDimensions.Z;
             voxel++)
        {
            Simulation.SetVoxelTemperature(Chunk, (ushort)voxel, temperature(voxel));
        }

        Run((_, chunk) =>
        {
            var writer = chunk.BeginWrite(channelGasIds);
            ReadOnlySpan<ushort> activeAir = chunk.ActiveAirIndices;
            int columns = chunk.ColumnCount;
            float[] deltas = new float[activeAir.Length * columns];
            for (int index = 0; index < channelGasIds.Length; index++)
            {
                int column = chunk.ColumnOf(channelGasIds[index]);
                for (int position = 0; position < activeAir.Length; position++)
                    deltas[position * columns + column] = moles(activeAir[position], index);
            }

            writer.Apply(0, activeAir.Length, GasRows.Interleaved(deltas, columns, GasKey.Column), new double[activeAir.Length]);

            writer.Complete();
        });
    }

    /// <summary>
    ///     Copies the chunk's gas, temperature, and caches.
    /// </summary>
    internal ChunkState Capture()
    {
        ChunkState? state = null;
        Run((_, chunk) => state = ChunkState.Capture(chunk));
        return state!;
    }
}

/// <summary>
///     A copy of one chunk's gas channels, temperatures, and caches.
/// </summary>
internal sealed record ChunkState(
    int[] ChannelGasIds,
    float[][] Moles,
    float[] Temperature,
    float[] HeatCapacity,
    float[] Pressure,
    bool[] IsVacuum)
{
    internal int VoxelCount => Temperature.Length;

    internal static ChunkState Capture(AtmosSolverChunk chunk)
    {
        int[] gasIds = new int[chunk.ColumnCount];
        float[][] moles = new float[chunk.ColumnCount][];
        for (int channel = 0; channel < gasIds.Length; channel++)
        {
            gasIds[channel] = chunk.GetColumnGasId(channel);
            moles[channel] = chunk.ColumnMoles(channel).ToArray();
        }

        return new ChunkState(
            gasIds,
            moles,
            chunk.Temperature.ToArray(),
            chunk.HeatCapacity.ToArray(),
            chunk.Pressure.ToArray(),
            chunk.IsVacuum.ToArray());
    }
}