using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Datatypes.Snapshots;
using Numos.CoreSim.Solvers.Pipeline;
using Numos.CoreSim.State;
using Numos.CoreSim.State.Advanced;
using Numos.Maths;

namespace Numos.CoreSim.Replay;

/// <summary>
///     Binary codec for simulation operations and the configurations they carry, plus the little-endian primitives
///     every replay payload is built from. Checkpoints are written by their generated state walkers instead.
/// </summary>
/// <remarks>
///     <para>
///         Numos.Replay.Generators emits <c>WriteOperation</c>/<c>ReadOperation</c> for every concrete
///         <see cref="AtmosOperation" />. A record's fields are written in primary-constructor order. A field type
///         that is not a primitive or quantity alias needs a <c>Write{TypeName}</c>/<c>Read{TypeName}</c>
///         pair declared here (or on <c>AtmosWorldReplayCodec</c> for world operations). An operation that needs
///         its own layout gets hand-written <c>Write{OperationName}</c>/<c>Read{OperationName}</c> methods here.
///         The generator calls those methods instead of generating a body.
///     </para>
///     <para>
///         The bytes are pinned by <c>tests/Numos.Serialization.Tests/ReplayWireFormatGoldenTests.cs</c>.
///     </para>
/// </remarks>
internal static partial class AtmosReplayCodec
{
    internal static readonly Encoding Utf8 = new UTF8Encoding(false, true);

    /// <summary>
    ///     Writes a configuration: its schema fields (scalars and the gas registry), then its solver configurations.
    /// </summary>
    /// <remarks>
    ///     The bytes are one <see cref="StateBinarySink" /> walk of <see cref="AtmosConfigSnapshotCodec" />. The outer
    ///     object has no length of its own, so the schema fields and each solver configuration are length-prefixed
    ///     payloads inside it. Solver configurations follow the fields as a count and, for each one in the snapshot's
    ///     ordinal key order, its key and payload. A state hash walks the same sequence without the lengths.
    /// </remarks>
    /// <exception cref="NotSupportedException">A solver configuration has no <see cref="NumosSerializeAttribute" /> members.</exception>
    internal static void WriteAtmosConfigSnapshot(BinaryWriter writer, AtmosConfigSnapshot config)
    {
        var sink = new StateBinarySink();
        sink.BeginObject();
        AtmosConfigSnapshotCodec.Write(ref sink, config);
        sink.EndObject();
        writer.Write(sink.WrittenSpan);
    }

    /// <summary>
    ///     Reads a configuration written by <see cref="WriteAtmosConfigSnapshot" />.
    /// </summary>
    /// <remarks>
    ///     This method finds solver configuration keys in <see cref="ReplayReader.SolverConfigurations" /> and gas
    ///     component keys in <see cref="ReplayReader.GasComponents" /> when <paramref name="reader" /> has them. If it
    ///     does not, the method uses the registrations of the generated module initializers.
    /// </remarks>
    /// <exception cref="InvalidDataException">The data is malformed.</exception>
    /// <exception cref="InvalidOperationException">
    ///     Two types claim a solver configuration or gas component key, and no registry selects one.
    /// </exception>
    /// <exception cref="NotSupportedException">
    ///     A solver configuration or gas component key has no registered type.
    /// </exception>
    internal static AtmosConfigSnapshot ReadAtmosConfigSnapshot(BinaryReader reader, int maxStringBytes)
    {
        // Read into a mutable AtmosConfig so the snapshot constructor normalizes it, exactly as for a live config.
        byte[] fieldBytes = ReadPayload(reader, ReadCount(reader, int.MaxValue, "configuration byte"));
        var fields = new StateReader(fieldBytes, maxStringBytes)
        {
            GasComponents = (reader as ReplayReader)?.GasComponents,
        };

        var config = NumosState.Read<AtmosConfig>(ref fields);

        var types = (reader as ReplayReader)?.SolverConfigurations ?? SolverConfigurationTypes.NoHostRegistrations;
        int configurationCount = ReadCount(reader, 1_000_000, "solver configuration");
        string? previousKey = null;
        for (int index = 0; index < configurationCount; index++)
        {
            string key = ReadString(reader, maxStringBytes);
            RequireAscendingKey(previousKey, key, "Solver configurations");
            previousKey = key;
            byte[] payload = ReadPayload(reader, ReadCount(reader, int.MaxValue, "solver configuration byte"));
            var state = new StateReader(payload, maxStringBytes);
            var configuration = types.Read(key, ref state, config.GasRegistry);
            if (!state.IsAtEnd)
                throw new InvalidDataException($"Solver configuration '{key}' has trailing data.");

            config.SolverConfigurations.Add(configuration);
        }

        return config.CreateSnapshot();
    }

    /// <summary>
    ///     Throws unless <paramref name="key" /> sorts after <paramref name="previousKey" /> in ordinal order.
    /// </summary>
    /// <param name="previousKey">The key before this one, or <see langword="null" /> for the first.</param>
    /// <param name="key">The key just read.</param>
    /// <param name="collection">The plural name of the keyed section, for the message.</param>
    /// <exception cref="InvalidDataException">The keys are not strictly ascending.</exception>
    internal static void RequireAscendingKey(string? previousKey, string key, string collection)
    {
        if (previousKey != null && string.CompareOrdinal(previousKey, key) >= 0)
            throw new InvalidDataException($"{collection} are not in ascending ordinal key order.");
    }

    /// <summary>
    ///     Writes <paramref name="payload" /> behind its <c>int32</c> byte length. <see cref="ReadPayload" /> reads it
    ///     back after <see cref="ReadCount" />.
    /// </summary>
    internal static void WritePayload(BinaryWriter writer, ReadOnlySpan<byte> payload)
    {
        writer.Write(payload.Length);
        writer.Write(payload);
    }

    /// <summary>
    ///     Reads <paramref name="length" /> bytes into an array rented from <see cref="ArrayPool{T}.Shared" />, growing
    ///     as data arrives like <see cref="ReadPayload" />.
    /// </summary>
    /// <returns>A rented array whose first <paramref name="length" /> bytes hold the payload. Return it when done.</returns>
    internal static byte[] RentPayload(BinaryReader reader, int length) => ReadGrowing(reader, length, true);

    /// <summary>
    ///     Reads <paramref name="length" /> bytes, growing the buffer as data arrives so a corrupt length can't make
    ///     the reader allocate more than the stream holds.
    /// </summary>
    /// <returns>A new array of exactly <paramref name="length" /> bytes.</returns>
    internal static byte[] ReadPayload(BinaryReader reader, int length) => ReadGrowing(reader, length, false);

    // A pooled buffer can be larger than asked for, so callers of RentPayload must use only the first length bytes.
    private static byte[] ReadGrowing(BinaryReader reader, int length, bool pooled)
    {
        const int chunk = 64 * 1024;
        byte[] buffer = Allocate(Math.Min(length, chunk), pooled);
        try
        {
            int filled = 0;
            while (filled < length)
            {
                if (filled == buffer.Length)
                {
                    byte[] grown = Allocate((int)Math.Min(length, (long)buffer.Length * 2), pooled);
                    buffer.AsSpan(0, filled).CopyTo(grown);
                    if (pooled) ArrayPool<byte>.Shared.Return(buffer);

                    buffer = grown;
                }

                int read = reader.Read(buffer, filled, Math.Min(buffer.Length, length) - filled);
                if (read == 0) throw new EndOfStreamException();

                filled += read;
            }

            return buffer;
        }
        catch
        {
            if (pooled) ArrayPool<byte>.Shared.Return(buffer);

            throw;
        }
    }

    private static byte[] Allocate(int size, bool pooled) => pooled ? ArrayPool<byte>.Shared.Rent(size) : new byte[size];

    private static void WriteSetVoxelMixtureOperation(BinaryWriter writer, SetVoxelMixtureOperation operation)
    {
        WriteInt3(writer, operation.Position);
        writer.Write(operation.LocalVoxelIndex);
        WriteMixtureContent(writer, operation.Temperature, operation.Pressure, operation.HeatCapacity, operation.Gases);
    }

    private static SetVoxelMixtureOperation ReadSetVoxelMixtureOperation(BinaryReader reader)
    {
        var position = ReadInt3(reader);
        ushort voxel = reader.ReadUInt16();
        var content = ReadMixtureContent(reader);
        return new SetVoxelMixtureOperation(
            position, voxel, content.Temperature, content.Pressure, content.HeatCapacity, content.Gases);
    }

    internal static void WriteMixtureContent(
        BinaryWriter writer, Kelvin temperature, Pascal pressure, JoulePerKelvin capacity, IReadOnlyList<AtmosGasAmount> gases)
    {
        writer.Write(temperature);
        writer.Write(pressure);
        writer.Write(capacity);
        WriteGasAmounts(writer, gases);
    }

    internal static GasMixtureCellContent ReadMixtureContent(BinaryReader reader)
    {
        Kelvin temperature = reader.ReadSingle();
        Pascal pressure = reader.ReadSingle();
        JoulePerKelvin capacity = reader.ReadSingle();
        return new GasMixtureCellContent(temperature, pressure, capacity, ReadGasAmounts(reader, "mixture gas"));
    }

    private static void WriteEditVoxelBoxOperation(BinaryWriter writer, EditVoxelBoxOperation operation)
    {
        if (operation.Displacement != GasDisplacement.Delete && !operation.Parts.HasFlag(AtmosVoxelBoxParts.Classification))
        {
            throw new ArgumentException(
                "A voxel box operation with a gas displacement needs the classification part, or the displacement is lost.",
                nameof(operation));
        }

        WriteInt3(writer, operation.Min);
        WriteInt3(writer, operation.Max);
        writer.Write((byte)operation.Parts);
        WriteVoxelClassification(writer, operation.Classification);
        if (operation.Parts.HasFlag(AtmosVoxelBoxParts.Classification))
            WriteGasDisplacement(writer, operation.Displacement);

        WriteVoxelFaces(writer, operation.BlockedFaces);
        writer.Write(operation.Permeability);
        writer.Write(operation.VoxelTemperature);
        writer.Write(operation.GasTemperature);
        WriteGasAmounts(writer, operation.Gases);
    }

    private static EditVoxelBoxOperation ReadEditVoxelBoxOperation(BinaryReader reader)
    {
        var min = ReadInt3(reader);
        var max = ReadInt3(reader);
        var parts = (AtmosVoxelBoxParts)reader.ReadByte();
        if ((parts & ~EditVoxelBoxOperation.KnownParts) != 0)
            throw new InvalidDataException("The voxel box operation selects an unknown part.");

        var classification = ReadVoxelClassification(reader);
        var displacement = parts.HasFlag(AtmosVoxelBoxParts.Classification)
            ? ReadGasDisplacement(reader)
            : GasDisplacement.Delete;

        var blockedFaces = ReadVoxelFaces(reader);
        float permeability = reader.ReadSingle();
        if (parts.HasFlag(AtmosVoxelBoxParts.Permeability) && !VoxelPermeability.IsValid(permeability))
            throw new InvalidDataException("The voxel box permeability is outside (0, 1] or is not a normal float.");

        Kelvin voxelTemperature = reader.ReadSingle();
        Kelvin gasTemperature = reader.ReadSingle();
        var gases = ReadGasAmounts(reader, "voxel box gas");

        return new EditVoxelBoxOperation(
            min,
            max,
            parts,
            classification,
            blockedFaces,
            permeability,
            voxelTemperature,
            gasTemperature,
            gases,
            displacement);
    }

    // The voxels go to the wire in groups by chunk: the chunk count, then for each chunk its position, its voxel count
    // and its voxel indices. One ushort for each voxel keeps a large selection small. The groups need the canonical
    // order, so the writer examines it and the reader rejects a different order.
    private static void WriteSetVoxelSetClassificationOperation(
        BinaryWriter writer, SetVoxelSetClassificationOperation operation)
    {
        IReadOnlyList<AtmosVoxelAddress> voxels = operation.Voxels;
        for (int index = 1; index < voxels.Count; index++)
        {
            if (voxels[index - 1].CompareTo(voxels[index]) >= 0)
            {
                throw new ArgumentException(
                    "The voxels of a voxel set classification are not in ascending order or repeat a voxel.",
                    nameof(operation));
            }
        }

        int chunkCount = SetVoxelSetClassificationOperation.CountChunks(voxels);
        if (chunkCount > SetVoxelSetClassificationOperation.MaxChunkCount)
        {
            throw new ArgumentException(
                $"A voxel set classification spans more than {SetVoxelSetClassificationOperation.MaxChunkCount} chunks.",
                nameof(operation));
        }

        WriteVoxelClassification(writer, operation.Classification);
        WriteGasDisplacement(writer, operation.Displacement);
        writer.Write(chunkCount);
        int first = 0;
        while (first < voxels.Count)
        {
            Int3 chunk = voxels[first].Chunk;
            int end = first + 1;
            while (end < voxels.Count && voxels[end].Chunk == chunk)
                end++;

            WriteInt3(writer, chunk);
            writer.Write(end - first);
            for (int index = first; index < end; index++)
                writer.Write(voxels[index].LocalVoxelIndex);

            first = end;
        }
    }

    private static SetVoxelSetClassificationOperation ReadSetVoxelSetClassificationOperation(BinaryReader reader)
    {
        var classification = ReadVoxelClassification(reader);
        var displacement = ReadGasDisplacement(reader);
        int chunkCount = ReadCount(reader, SetVoxelSetClassificationOperation.MaxChunkCount, "voxel set chunk");
        var voxels = new List<AtmosVoxelAddress>();
        for (int chunkIndex = 0; chunkIndex < chunkCount; chunkIndex++)
        {
            var chunk = ReadInt3(reader);
            if (chunkIndex > 0 && Int3.CompareXYZ(voxels[^1].Chunk, chunk) >= 0)
                throw new InvalidDataException("The chunks of a voxel set classification are not in ascending order.");

            int voxelCount = ReadCount(reader, ushort.MaxValue + 1, "voxel set voxel");
            if (voxelCount == 0)
                throw new InvalidDataException("A chunk of a voxel set classification holds no voxel.");

            int previous = -1;
            for (int index = 0; index < voxelCount; index++)
            {
                ushort voxel = reader.ReadUInt16();
                if (voxel <= previous)
                    throw new InvalidDataException("The voxels of a voxel set classification are not in ascending order.");

                previous = voxel;
                voxels.Add(new AtmosVoxelAddress(chunk, voxel));
            }
        }

        return new SetVoxelSetClassificationOperation(Array.AsReadOnly(voxels.ToArray()), classification, displacement);
    }

    // The element bytes are already little-endian, so they go to the wire as one length-prefixed run.
    private static void WriteWriteChunkFieldOperation(BinaryWriter writer, WriteChunkFieldOperation operation)
    {
        RequirePortableChunkField(operation.Key);
        WriteInt3(writer, operation.Position);
        WriteString(writer, operation.Key);
        writer.Write(operation.ElementSize);
        writer.Write(operation.Start);
        WritePayload(writer, operation.Values.Span);
    }

    private static WriteChunkFieldOperation ReadWriteChunkFieldOperation(BinaryReader reader, int maxStringBytes)
    {
        var position = ReadInt3(reader);
        string key = ReadString(reader, maxStringBytes);
        int elementSize = ReadElementSize(reader, key);
        int start = reader.ReadInt32();
        if (start < 0)
            throw new InvalidDataException($"The write to chunk field '{key}' starts at a negative index.");

        byte[] values = ReadPayload(reader, ReadCount(reader, int.MaxValue, "chunk field byte"));
        if (values.Length % elementSize != 0)
            throw new InvalidDataException($"The write to chunk field '{key}' holds a partial element.");

        return new WriteChunkFieldOperation(position, key, elementSize, start, values);
    }

    private static void WriteFillChunkFieldBoxOperation(BinaryWriter writer, FillChunkFieldBoxOperation operation)
    {
        RequirePortableChunkField(operation.Key);
        WriteInt3(writer, operation.Min);
        WriteInt3(writer, operation.Max);
        WriteString(writer, operation.Key);
        writer.Write(operation.ElementSize);
        WritePayload(writer, operation.Value.Span);
    }

    private static FillChunkFieldBoxOperation ReadFillChunkFieldBoxOperation(BinaryReader reader, int maxStringBytes)
    {
        var min = ReadInt3(reader);
        var max = ReadInt3(reader);
        string key = ReadString(reader, maxStringBytes);
        int elementSize = ReadElementSize(reader, key);
        byte[] value = ReadPayload(reader, ReadCount(reader, int.MaxValue, "chunk field byte"));
        if (value.Length != elementSize)
            throw new InvalidDataException($"The fill of chunk field '{key}' does not hold exactly one element.");

        return new FillChunkFieldBoxOperation(min, max, key, elementSize, value);
    }

    private static int ReadElementSize(BinaryReader reader, string key)
    {
        int size = reader.ReadInt32();
        if (size <= 0)
            throw new InvalidDataException($"The recorded write to chunk field '{key}' has an invalid element size.");

        return size;
    }

    // AtmosWorldReplayArchive.EnsureSerializable reports these first. This stops a direct codec call writing native
    // struct bytes that no reader could interpret.
    private static void RequirePortableChunkField(string key)
    {
        if (ChunkFieldRegistry.TryGet(key, out var field) && !field.IsPortable)
        {
            throw new NotSupportedException(
                $"A recorded write to chunk field '{key}' holds {field.ElementType.FullName}, which can't be saved. " +
                "Only primitives and enums over them can.");
        }
    }

    private static void WriteVoxelClassification(BinaryWriter writer, VoxelClassification value)
    {
        writer.Write(value.RoomId);
    }

    private static VoxelClassification ReadVoxelClassification(BinaryReader reader)
    {
        return new VoxelClassification(reader.ReadInt32());
    }

    private static void WriteGasDisplacement(BinaryWriter writer, GasDisplacement value)
    {
        writer.Write((byte)value);
    }

    private static GasDisplacement ReadGasDisplacement(BinaryReader reader)
    {
        var displacement = (GasDisplacement)reader.ReadByte();
        if (displacement is not (GasDisplacement.Delete or GasDisplacement.Displace))
            throw new InvalidDataException($"A classification operation has unknown gas displacement {(byte)displacement}.");

        return displacement;
    }

    private static void WriteGasVolumeMode(BinaryWriter writer, GasVolumeMode value)
    {
        writer.Write((byte)value);
    }

    private static GasVolumeMode ReadGasVolumeMode(BinaryReader reader)
    {
        var mode = (GasVolumeMode)reader.ReadByte();
        if (mode is not (GasVolumeMode.Compress or GasVolumeMode.Displace or GasVolumeMode.Delete))
            throw new InvalidDataException($"A gas volume operation has unknown mode {(byte)mode}.");

        return mode;
    }

    private static void WriteVoxelFaces(BinaryWriter writer, VoxelFaces value)
    {
        writer.Write((byte)value);
    }

    private static VoxelFaces ReadVoxelFaces(BinaryReader reader)
    {
        var faces = (VoxelFaces)reader.ReadByte();
        if (!VoxelFaceDirections.IsValid(faces))
            throw new InvalidDataException("A blocked-face mask sets a reserved bit.");

        return faces;
    }

    internal static void WritePosition(BinaryWriter writer, AtmosTimelinePosition position)
    {
        writer.Write(position.Tick);
        writer.Write(position.OperationSequence);
    }

    internal static AtmosTimelinePosition ReadPosition(BinaryReader reader)
    {
        return new AtmosTimelinePosition(reader.ReadUInt64(), reader.ReadUInt64());
    }

    internal static void WriteInt3(BinaryWriter writer, Int3 value)
    {
        writer.Write(value.X);
        writer.Write(value.Y);
        writer.Write(value.Z);
    }

    internal static Int3 ReadInt3(BinaryReader reader)
    {
        return new Int3(reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
    }

    private static void WriteGasAmounts(BinaryWriter writer, IReadOnlyList<AtmosGasAmount> gases)
    {
        writer.Write(gases.Count);
        foreach (var gas in gases)
        {
            writer.Write(gas.GasId);
            writer.Write(gas.Moles);
        }
    }

    private static AtmosGasAmount[] ReadGasAmounts(BinaryReader reader, string name)
    {
        int count = ReadCount(reader, 1_000_000, name);
        var gases = new AtmosGasAmount[count];
        for (int index = 0; index < count; index++)
        {
            int gasId = reader.ReadInt32();
            Mole moles = reader.ReadSingle();
            gases[index] = new AtmosGasAmount(gasId, moles);
        }

        return gases;
    }

    internal static void WriteString(BinaryWriter writer, string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        byte[] bytes = Utf8.GetBytes(value);
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    internal static string ReadString(BinaryReader reader, int maxStringBytes)
    {
        int length = ReadCount(reader, maxStringBytes, "string byte");
        byte[] bytes = reader.ReadBytes(length);
        if (bytes.Length != length) throw new EndOfStreamException();

        return Utf8.GetString(bytes);
    }

    internal static void WriteNullableString(BinaryWriter writer, string? value)
    {
        writer.Write(value != null);
        if (value != null) WriteString(writer, value);
    }

    internal static string? ReadNullableString(BinaryReader reader, int maxStringBytes)
    {
        return reader.ReadBoolean() ? ReadString(reader, maxStringBytes) : null;
    }

    internal static int ReadCount(BinaryReader reader, int maximum, string name)
    {
        int count = reader.ReadInt32();
        if (count < 0 || count > maximum) throw new InvalidDataException($"The {name} count is invalid.");

        return count;
    }
}
