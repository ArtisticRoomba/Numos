using Numos.CoreSim.State;
using Numos.CoreSim.State.Advanced;

namespace Numos.CoreSim.Replay;

/// <summary>
///     The <see cref="NumosSerializeAttribute.Codec" /> for the <see cref="AtmosConfigSnapshot" /> of a world. It writes
///     the schema fields (scalars and the gas registry). It then writes a count of solver configurations. The key and
///     payload of each configuration follow, in the ordinal key order of the snapshot.
/// </summary>
/// <remarks>
///     <para>
///         The solver configurations are a keyed section and not a typed field, because their types are known only
///         at runtime. Reading looks each key up in <see cref="StateReader.SolverConfigurations" />, or in the built-in
///         registry when the reader has none.
///     </para>
///     <para>
///         A hand-written configuration (one without <see cref="NumosSerializeAttribute" /> members) has no wire format,
///         so writing one to anything but a <see cref="StateHashSink" /> throws. The hash takes its own
///         <see cref="IAtmosSolverConfiguration.ComputeStateHash" /> instead. A world with such a configuration stays
///         hashable. A <see cref="StateTraceSink" /> gets the same hash, so a state diff sees what the hash sees.
///     </para>
/// </remarks>
internal readonly struct AtmosConfigSnapshotCodec : IStateCodec<AtmosConfigSnapshot>
{
    /// <exception cref="NotSupportedException">A solver configuration has no wire format and the sink isn't a hash.</exception>
    public static void Write<TSink>(ref TSink sink, AtmosConfigSnapshot value) where TSink : struct, IStateSink
    {
        NumosState.Write(ref sink, value.Fields);
        sink.WriteCount(value.SolverConfigurations.Count);
        foreach (var configuration in value.SolverConfigurations)
        {
            sink.WriteString(configuration.Key);
            if (configuration is INumosState state)
            {
                state.WriteState(ref sink);
            }
            else if (typeof(TSink) == typeof(StateHashSink) || typeof(TSink) == typeof(StateTraceSink))
            {
                sink.WriteUInt64(configuration.ComputeStateHash());
            }
            else
            {
                throw new NotSupportedException(
                    $"Solver configuration '{configuration.Key}' ({configuration.GetType()}) has no [NumosSerialize] members, so it can't be saved.");
            }
        }
    }

    public static bool StateEquals(AtmosConfigSnapshot left, AtmosConfigSnapshot right) =>
        ReferenceEquals(left, right) || left.SemanticallyEquals(right);

    /// <remarks>
    ///     Orders by state hash. That is canonical only while hashes do not collide. Nothing sorts configurations, so
    ///     this method only completes the codec.
    /// </remarks>
    public static int Compare(AtmosConfigSnapshot left, AtmosConfigSnapshot right)
    {
        if (StateEquals(left, right))
            return 0;

        var first = new StateHashSink();
        Write(ref first, left);
        var second = new StateHashSink();
        Write(ref second, right);
        int result = first.Value.CompareTo(second.Value);
        return result != 0 ? result : 1;
    }

    /// <exception cref="InvalidDataException">The data is malformed.</exception>
    /// <exception cref="NotSupportedException">A solver configuration key has no registered type.</exception>
    public static AtmosConfigSnapshot Read(ref StateReader reader, IGasRegistry? gases)
    {
        // Read into a mutable AtmosConfig so the snapshot constructor normalizes it, exactly as for a live config.
        var config = NumosState.Read<AtmosConfig>(ref reader);
        var types = reader.SolverConfigurations ?? SolverConfigurationTypes.NoHostRegistrations;
        int count = reader.ReadCount();
        string? previousKey = null;
        for (int index = 0; index < count; index++)
        {
            string key = reader.ReadString();
            AtmosReplayCodec.RequireAscendingKey(previousKey, key, "Solver configurations");
            previousKey = key;
            config.SolverConfigurations.Add(types.Read(key, ref reader, config.GasRegistry));
        }

        return config.CreateSnapshot();
    }

    public static AtmosConfigSnapshot Default => new AtmosConfig().CreateSnapshot();
}
