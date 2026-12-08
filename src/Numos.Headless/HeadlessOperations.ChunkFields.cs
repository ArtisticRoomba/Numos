using System.Text.Json;
using Numos.API;
using Numos.Headless.Protocol;
using Numos.Maths;
using Numos.Workbench;

namespace Numos.Headless;

internal sealed partial class HeadlessOperations
{
    /// <summary>
    ///     Writes one element, or a run of elements, of a registered rollback chunk field through
    ///     <see cref="WorkbenchSession.SetChunkField{T}" />.
    /// </summary>
    /// <remarks>
    ///     The command finds the field by its key. Its element type must be a primitive number type or
    ///     <see cref="bool" />. `voxel` gives the first element as local voxel coordinates, and `index` gives it as a
    ///     flat element index. `value` is one JSON value or an array of them.
    /// </remarks>
    private CommandExecution SetChunkField(HeadlessRequest request)
    {
        Int3 chunk = Require(request.Position, "position").ToInt3();
        if (string.IsNullOrWhiteSpace(request.Key))
            throw Missing("key");

        string key = request.Key;
        var simulation = ResolveSimulation(request.Simulation);
        int start = request.Voxel is { } voxel
            ? _session.GetCell(chunk, voxel.X, voxel.Y, voxel.Z, simulation).LocalIndex
            : Require(request.Index, "index");

        JsonElement value = request.Value;
        if (value.ValueKind == JsonValueKind.Undefined)
            throw Missing("value");

        bool written = Write<float>(key, chunk, start, value, simulation, static element => element.GetSingle()) ||
                       Write<double>(key, chunk, start, value, simulation, static element => element.GetDouble()) ||
                       Write<int>(key, chunk, start, value, simulation, static element => element.GetInt32()) ||
                       Write<uint>(key, chunk, start, value, simulation, static element => element.GetUInt32()) ||
                       Write<long>(key, chunk, start, value, simulation, static element => element.GetInt64()) ||
                       Write<ulong>(key, chunk, start, value, simulation, static element => element.GetUInt64()) ||
                       Write<short>(key, chunk, start, value, simulation, static element => element.GetInt16()) ||
                       Write<ushort>(key, chunk, start, value, simulation, static element => element.GetUInt16()) ||
                       Write<byte>(key, chunk, start, value, simulation, static element => element.GetByte()) ||
                       Write<sbyte>(key, chunk, start, value, simulation, static element => element.GetSByte()) ||
                       Write<bool>(key, chunk, start, value, simulation, static element => element.GetBoolean());

        if (!written)
        {
            throw new HeadlessRequestException(
                "fieldNotFound",
                $"No chunk field with a primitive element type is registered under '{key}'.");
        }

        return new CommandExecution();
    }

    private bool Write<T>(
        string key, Int3 chunk, int start, JsonElement value, AtmosSimulationId? simulation,
        Func<JsonElement, T> read)
    {
        if (!ChunkField<T>.TryGet(key, out ChunkField<T>? field))
            return false;

        T[] values;
        try
        {
            values = value.ValueKind == JsonValueKind.Array
                ? value.EnumerateArray().Select(read).ToArray()
                : [read(value)];
        }
        catch (Exception exception) when (exception is FormatException or InvalidOperationException)
        {
            throw new HeadlessRequestException(
                "invalidValue",
                $"Chunk field '{key}' holds {typeof(T).Name} values, and 'value' does not fit: {exception.Message}");
        }

        _session.SetChunkField(chunk, field, values, start, simulation);
        return true;
    }
}
