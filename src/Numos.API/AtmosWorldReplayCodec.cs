using System.Buffers;
using Numos.CoreSim.Replay;
using Numos.CoreSim.State.Advanced;

namespace Numos.API;

/// <summary>
///     Binary codec for world operations and world checkpoints.
/// </summary>
/// <remarks>
///     Numos.Replay.Generators emits <c>WriteOperation</c>/<c>ReadOperation</c> for every concrete
///     <see cref="AtmosWorldOperation" />, following the same rules as <see cref="AtmosReplayCodec" />: field types
///     without a built-in encoding use a <c>Write{TypeName}</c>/<c>Read{TypeName}</c> pair from this class or from
///     <see cref="AtmosReplayCodec" />, and an operation with hand-written <c>Write{OperationName}</c>/
///     <c>Read{OperationName}</c> methods here is encoded by those.
/// </remarks>
internal static partial class AtmosWorldReplayCodec
{
    /// <summary>
    ///     Writes the world checkpoint section: the format version, the archive's initial and head hashes, then the
    ///     checkpoint's generated state payload with its length.
    /// </summary>
    /// <remarks>
    ///     The version and hashes stay outside the payload. A reader has to check the version before it can trust the
    ///     payload's layout, and the hashes describe the archive rather than the checkpoint.
    /// </remarks>
    internal static void WriteCheckpoint(BinaryWriter writer, AtmosWorldReplayArchive archive)
    {
        var checkpoint = archive.InitialCheckpoint;
        writer.Write(checkpoint.FormatVersion);
        WriteHash(writer, archive.InitialStateHash);
        WriteHash(writer, archive.HeadStateHash);

        // Sized for the voxel data plus framing, so a large world is written without the buffer regrowing.
        long estimate = 4096;
        foreach (var simulation in checkpoint.Simulations)
            estimate += simulation.Checkpoint.PayloadBytes + 256L * simulation.Checkpoint.Chunks.Count;

        var sink = StateBinarySink.Rent((int)Math.Min(estimate, Array.MaxLength));
        try
        {
            NumosState.Write(ref sink, checkpoint);
            AtmosReplayCodec.WritePayload(writer, sink.WrittenSpan);
        }
        finally
        {
            sink.Return();
        }
    }

    /// <summary>
    ///     Reads a checkpoint section written by <see cref="WriteCheckpoint" />.
    /// </summary>
    internal static (AtmosWorldCheckpoint Checkpoint, AtmosWorldStateHash InitialHash, AtmosWorldStateHash HeadHash)
        ReadCheckpoint(BinaryReader reader, int maxStringBytes)
    {
        int format = reader.ReadInt32();
        if (format != AtmosWorldCheckpoint.CurrentFormatVersion)
            throw new InvalidDataException("The world checkpoint schema is unsupported.");

        var initialHash = ReadHash(reader);
        var headHash = ReadHash(reader);
        int length = AtmosReplayCodec.ReadCount(reader, int.MaxValue, "world checkpoint byte");

        // Everything decoded is copied out of the payload, so its buffer can go back to the pool.
        byte[] payload = AtmosReplayCodec.RentPayload(reader, length);
        AtmosWorldCheckpoint checkpoint;
        try
        {
            var state = new StateReader(payload.AsSpan(0, length), maxStringBytes)
            {
                SolverConfigurations = (reader as ReplayReader)?.SolverConfigurations,
            };

            checkpoint = NumosState.Read<AtmosWorldCheckpoint>(ref state);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(payload);
        }

        if (initialHash.Position != checkpoint.Position)
            throw new InvalidDataException("The world checkpoint schema or initial digest position is invalid.");

        return (checkpoint, initialHash, headHash);
    }

    private static void WriteSetGasMixtureOperation(BinaryWriter writer, SetGasMixtureOperation operation)
    {
        writer.Write(operation.Slot);
        writer.Write(operation.Generation);
        writer.Write(operation.Temperature);
        writer.Write(operation.Pressure);
        writer.Write(operation.HeatCapacity);
        writer.Write(operation.Gases.Count);
        foreach (var gas in operation.Gases)
        {
            writer.Write(gas.GasId);
            writer.Write(gas.Moles);
        }
    }

    private static SetGasMixtureOperation ReadSetGasMixtureOperation(BinaryReader reader)
    {
        int slot = reader.ReadInt32();
        uint generation = reader.ReadUInt32();
        float temperature = reader.ReadSingle();
        float pressure = reader.ReadSingle();
        float capacity = reader.ReadSingle();
        int count = AtmosReplayCodec.ReadCount(reader, 1_000_000, "mixture gas");
        var gases = new AtmosGasAmount[count];
        for (int index = 0; index < count; index++)
        {
            int gasId = reader.ReadInt32();
            float moles = reader.ReadSingle();
            gases[index] = new AtmosGasAmount(gasId, moles);
        }

        return new SetGasMixtureOperation(slot, generation, temperature, pressure, capacity, gases);
    }

    private static void WriteSetAtmosWorldSolverStateOperation(BinaryWriter writer, SetAtmosWorldSolverStateOperation operation)
    {
        AtmosReplayCodec.WriteString(writer, operation.Name);
        AtmosReplayCodec.WritePayload(writer, operation.State.Span);
    }

    private static SetAtmosWorldSolverStateOperation ReadSetAtmosWorldSolverStateOperation(BinaryReader reader, int maxStringBytes)
    {
        string name = AtmosReplayCodec.ReadString(reader, maxStringBytes);
        if (string.IsNullOrWhiteSpace(name))
            throw new InvalidDataException("A solver state operation names a blank solver.");

        byte[] payload = AtmosReplayCodec.ReadPayload(reader, AtmosReplayCodec.ReadCount(reader, int.MaxValue, "solver state byte"));
        return new SetAtmosWorldSolverStateOperation(name, payload);
    }

    private static void WriteSetAtmosSimulationComponentStateOperation(
        BinaryWriter writer,
        SetAtmosSimulationComponentStateOperation operation)
    {
        WriteAtmosSimulationId(writer, operation.Simulation);
        AtmosReplayCodec.WriteString(writer, operation.Key);
        AtmosReplayCodec.WritePayload(writer, operation.State.Span);
    }

    private static SetAtmosSimulationComponentStateOperation ReadSetAtmosSimulationComponentStateOperation(
        BinaryReader reader,
        int maxStringBytes)
    {
        var simulation = ReadAtmosSimulationId(reader);
        string key = ReadComponentKey(reader, maxStringBytes);
        byte[] payload = AtmosReplayCodec.ReadPayload(
            reader,
            AtmosReplayCodec.ReadCount(reader, int.MaxValue, "simulation component state byte"));

        return new SetAtmosSimulationComponentStateOperation(simulation, key, payload);
    }

    private static void WriteRemoveAtmosSimulationComponentOperation(
        BinaryWriter writer,
        RemoveAtmosSimulationComponentOperation operation)
    {
        WriteAtmosSimulationId(writer, operation.Simulation);
        AtmosReplayCodec.WriteString(writer, operation.Key);
    }

    private static RemoveAtmosSimulationComponentOperation ReadRemoveAtmosSimulationComponentOperation(
        BinaryReader reader,
        int maxStringBytes)
    {
        var simulation = ReadAtmosSimulationId(reader);
        return new RemoveAtmosSimulationComponentOperation(simulation, ReadComponentKey(reader, maxStringBytes));
    }

    // Loading needs the class behind every key, so an unknown one fails here instead of partway through a replay.
    private static string ReadComponentKey(BinaryReader reader, int maxStringBytes)
    {
        string key = AtmosReplayCodec.ReadString(reader, maxStringBytes);
        if (string.IsNullOrWhiteSpace(key))
            throw new InvalidDataException("A simulation component operation names a blank key.");

        if (!SimulationComponentCatalog.Contains(key))
            throw new InvalidDataException(SimulationComponentCatalog.DescribeUnknown(key));

        return key;
    }

    private static void WriteInvokeAtmosSolverCommandOperation(BinaryWriter writer, InvokeAtmosSolverCommandOperation operation)
    {
        WriteSolverCommand(writer, operation.Solver, operation.Command, operation.Payload.Span);
    }

    private static InvokeAtmosSolverCommandOperation ReadInvokeAtmosSolverCommandOperation(BinaryReader reader, int maxStringBytes)
    {
        var (solver, command, payload) = ReadSolverCommand(reader, maxStringBytes);
        return new InvokeAtmosSolverCommandOperation(solver, command, payload);
    }

    private static void WriteInvokeAtmosSolverCommandThrownOperation(
        BinaryWriter writer,
        InvokeAtmosSolverCommandThrownOperation operation)
    {
        WriteSolverCommand(writer, operation.Solver, operation.Command, operation.Payload.Span);
        AtmosReplayCodec.WriteString(writer, operation.ExceptionType);
        writer.Write(operation.StateDigest.HasValue);
        if (operation.StateDigest is { } digest)
            writer.Write(digest);
    }

    private static InvokeAtmosSolverCommandThrownOperation ReadInvokeAtmosSolverCommandThrownOperation(
        BinaryReader reader,
        int maxStringBytes)
    {
        var (solver, command, payload) = ReadSolverCommand(reader, maxStringBytes);
        string exceptionType = AtmosReplayCodec.ReadString(reader, maxStringBytes);
        if (string.IsNullOrWhiteSpace(exceptionType))
            throw new InvalidDataException("A thrown solver command operation names a blank exception type.");

        ulong? digest = reader.ReadBoolean() ? reader.ReadUInt64() : null;
        return new InvokeAtmosSolverCommandThrownOperation(solver, command, payload, exceptionType, digest);
    }

    private static void WriteSolverCommand(BinaryWriter writer, string solver, int command, ReadOnlySpan<byte> payload)
    {
        AtmosReplayCodec.WriteString(writer, solver);
        writer.Write(command);
        AtmosReplayCodec.WritePayload(writer, payload);
    }

    private static (string Solver, int Command, byte[] Payload) ReadSolverCommand(BinaryReader reader, int maxStringBytes)
    {
        string solver = AtmosReplayCodec.ReadString(reader, maxStringBytes);
        if (string.IsNullOrWhiteSpace(solver))
            throw new InvalidDataException("A solver command operation names a blank solver.");

        int command = reader.ReadInt32();
        byte[] payload = AtmosReplayCodec.ReadPayload(reader, AtmosReplayCodec.ReadCount(reader, int.MaxValue, "solver command byte"));
        return (solver, command, payload);
    }

    private static void WriteSetAtmosWorldConfigOperation(BinaryWriter writer, SetAtmosWorldConfigOperation operation)
    {
        AtmosReplayCodec.WriteConfig(writer, operation.Config);
    }

    private static SetAtmosWorldConfigOperation ReadSetAtmosWorldConfigOperation(BinaryReader reader, int maxStringBytes)
    {
        return new SetAtmosWorldConfigOperation(AtmosReplayCodec.ReadConfig(reader, maxStringBytes));
    }

    private static void WriteCreateAtmosLinkSetOperation(BinaryWriter writer, CreateAtmosLinkSetOperation operation)
    {
        WriteExplicitLinkSetHandle(writer, operation.Handle);
        writer.Write((byte)operation.Kind);
        writer.Write(operation.Links.Count);
        foreach (var link in operation.Links)
            WriteLink(writer, link);
    }

    private static CreateAtmosLinkSetOperation ReadCreateAtmosLinkSetOperation(BinaryReader reader)
    {
        var handle = ReadExplicitLinkSetHandle(reader);
        var kind = (ExplicitLinkSetKind)reader.ReadByte();
        int count = AtmosReplayCodec.ReadCount(reader, 10_000_000, "explicit link");
        var links = new ExplicitLinkDefinition[count];
        for (int index = 0; index < count; index++)
            links[index] = ReadLink(reader);

        return new CreateAtmosLinkSetOperation(handle, kind, links);
    }

    private static void WriteSetAtmosWorldSolverLayoutOperation(
        BinaryWriter writer,
        SetAtmosWorldSolverLayoutOperation operation)
    {
        writer.Write(operation.Stages.Count);
        foreach (var stage in operation.Stages)
        {
            if (stage.Interval < 1)
                throw new InvalidDataException($"The recorded layout entry '{stage.Name}' has no resolved interval.");

            AtmosReplayCodec.WriteString(writer, stage.Name);
            writer.Write(stage.Enabled);
            writer.Write(stage.Interval);
        }
    }

    private static SetAtmosWorldSolverLayoutOperation ReadSetAtmosWorldSolverLayoutOperation(
        BinaryReader reader,
        int maxStringBytes)
    {
        int count = AtmosReplayCodec.ReadCount(reader, 1024, "world solver");
        var stages = new AtmosWorldSolverLayoutEntry[count];
        for (int index = 0; index < count; index++)
        {
            string name = AtmosReplayCodec.ReadString(reader, maxStringBytes);
            if (string.IsNullOrWhiteSpace(name))
                throw new InvalidDataException("The world solver layout contains a blank stage name.");

            bool enabled = reader.ReadBoolean();
            int interval = reader.ReadInt32();
            if (interval < 1)
                throw new InvalidDataException($"The world solver layout gives stage '{name}' an interval below one.");

            stages[index] = new AtmosWorldSolverLayoutEntry(name, enabled, interval);
        }

        return new SetAtmosWorldSolverLayoutOperation(stages);
    }

    /// <summary>
    ///     Writes a nested simulation operation as its opcode followed by its payload.
    /// </summary>
    private static void WriteAtmosOperation(BinaryWriter writer, AtmosOperation operation)
    {
        writer.Write((ushort)operation.Code);
        AtmosReplayCodec.WriteOperation(writer, operation);
    }

    private static AtmosOperation ReadAtmosOperation(BinaryReader reader, int maxStringBytes)
    {
        ushort code = reader.ReadUInt16();
        return AtmosReplayCodec.ReadOperation(reader, code, maxStringBytes);
    }

    private static void WriteAtmosSimulationId(BinaryWriter writer, AtmosSimulationId id)
    {
        writer.Write(id.Index);
        writer.Write(id.Generation);
    }

    private static AtmosSimulationId ReadAtmosSimulationId(BinaryReader reader)
    {
        return new AtmosSimulationId(reader.ReadInt32(), reader.ReadUInt32());
    }

    private static void WriteExplicitLinkSetHandle(BinaryWriter writer, ExplicitLinkSetHandle handle)
    {
        writer.Write(handle.Index);
        writer.Write(handle.Generation);
    }

    private static ExplicitLinkSetHandle ReadExplicitLinkSetHandle(BinaryReader reader)
    {
        return new ExplicitLinkSetHandle(reader.ReadInt32(), reader.ReadUInt32());
    }

    // An unset area fraction is written as NaN. Registration never accepts NaN as a value, so the two cannot collide.
    private static void WriteLink(BinaryWriter writer, ExplicitLinkDefinition link)
    {
        WriteCell(writer, link.First);
        WriteCell(writer, link.Second);
        writer.Write((byte)link.Flags);
        writer.Write(link.AreaFraction ?? float.NaN);
    }

    private static ExplicitLinkDefinition ReadLink(BinaryReader reader)
    {
        var first = ReadCell(reader);
        var second = ReadCell(reader);
        var flags = (ExplicitLinkFlags)reader.ReadByte();
        float areaFraction = reader.ReadSingle();
        return new ExplicitLinkDefinition(first, second, flags, float.IsNaN(areaFraction) ? null : areaFraction);
    }

    private static void WriteCell(BinaryWriter writer, AtmosCellRef cell)
    {
        WriteAtmosSimulationId(writer, cell.Simulation);
        AtmosReplayCodec.WriteInt3(writer, cell.Chunk.Position);
        writer.Write(cell.LocalVoxelIndex);
    }

    private static AtmosCellRef ReadCell(BinaryReader reader)
    {
        return new AtmosCellRef(
            ReadAtmosSimulationId(reader),
            new AtmosChunkHandle(AtmosReplayCodec.ReadInt3(reader)),
            reader.ReadUInt16());
    }

    private static void WriteHash(BinaryWriter writer, AtmosWorldStateHash hash)
    {
        AtmosReplayCodec.WritePosition(writer, hash.Position);
        writer.Write(hash.Digest);
    }

    private static AtmosWorldStateHash ReadHash(BinaryReader reader)
    {
        return new AtmosWorldStateHash(AtmosReplayCodec.ReadPosition(reader), reader.ReadUInt64());
    }
}