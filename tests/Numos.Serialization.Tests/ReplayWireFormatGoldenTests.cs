using Numos.API;
using Numos.API.Dangerous;
using Numos.CoreSim;
using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.Replay;
using Numos.CoreSim.State;
using Numos.CoreSim.State.Advanced;
using Numos.Maths;
using Numos.Solvers.Euler;
using Numos.Solvers.GasReactions;
using Numos.Solvers.Transport;
using Numos.Solvers;

namespace Numos.Serialization.Tests;

/// <summary>
///     Pins the exact bytes of the Numos replay wire format against a fixed world scenario that exercises every
///     <see cref="AtmosWorldOperationCode" />, and every <see cref="AtmosOperationCode" /> nested inside one.
/// </summary>
/// <remarks>
///     Round-trip tests elsewhere (write, then read the same bytes back) cannot catch a codec change that reorders or
///     retypes fields consistently in its writer and reader halves. The pair stays self-consistent while every previously
///     recorded <c>.numos</c> file becomes unreadable. These tests compare against byte constants captured from the current
///     serializer. Any change to field order, field encoding, or section layout fails here even when every other replay
///     test passes.
///     <para>
///         A deliberate wire-format change (such as a new field, not a refactor) must bump
///         <c>NumosWorldReplaySerializer.ContainerVersion</c> or the relevant format or compatibility version. Then regenerate
///         the world constant below. Run <see cref="PrintGoldenBytes" /> (an explicit test, skipped by default) and paste its
///         output line in.
///     </para>
///     <para>
///         A deliberate change to the fixture scenario itself (the stage list it records, the physics a <c>Tick()</c>
///         bakes into the checkpoint) also regenerates the constant, without a version bump: the layout is unchanged,
///         only the recorded content moved.
///     </para>
///     <para>
///         Any other failure, such as one after a codec refactor, means the codec disagrees with the pinned layout.
///         That is a regression to fix, not a reason to regenerate.
///     </para>
///     <para>
///         The scenario below ticks the world so link and simulation lifecycle transitions stay valid. That pulls
///         solver-computed floats into the pinned checkpoint bytes. The floats come from scalar mixing arithmetic, not
///         vectorized reductions, so they should be bit-identical across the CI matrix (ubuntu, windows, macos). This is
///         unverified on non-Linux runners. If this test flakes on one OS leg only, suspect float nondeterminism in the
///         checkpoint section, not the codec. Consider trimming the offending <c>Tick()</c> call.
///     </para>
/// </remarks>
[TestFixture]
public sealed class ReplayWireFormatGoldenTests
{
    // A single-simulation (content kind 1) file from before world replays became the only kind. Kept to pin the
    // rejection, not the layout.
    private const string LegacySimReplayBase64 =
        "TlVNT1MNChoBAAEAAwAAAAEAAACNAAAAAAAAAA4AAABHb2xkZW4gZml4dHVyZQCAtff1f58IDAAAAG51bW9zLWdvbGRlbgwAAAAxLjAuMC1nb2xkZW4MAAAAMS4wLjAtZ29sZGVuAQ4AAABwaGFzZTAtZml4dHVyZQAAAAAAAAAAAAAAAAAAAAACAAAAAAAAAA0AAAAAAAAADQAAAAAAAAAAAAAAAAAAAAIAAQCKAQAAAAAAAAUAAAADAAAAZUU1/gKyPXwDAAAAAgAAAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAPAL1dD5e6YbAgAAAAAAAAANAAAAAAAAAFKbS5YIhny+M5OSQzOTkkMMSqZBAACAP4DmxUcK16M8zcwsQAAAAD4AAIA/BwAAAAAAYECamRk+AAAAPwrXIz4AAHBBFAAAAAIAAAABAwAAAEFpcgxKpkEAAAAAAAAAAAAAAAAACtejPAEFAAAAVG94aW4MSqZBAAAAAAAAAAAAAAAAAM3MTD0AAAAABwAAAAkAAABhZHZlY3Rpb24AAQAWAAAAZXhwbGljaXQtZ2FzLXRyYW5zcG9ydAABAA0AAABib3VuZGFyeS1mbG93AAEADgAAAHRoZXJtb2R5bmFtaWNzAAEAGgAAAGV4cGxpY2l0LXRoZXJtYWwtdHJhbnNwb3J0AAEAEAAAAHRoZXJtYWwtYm91bmRhcnkAAQANAAAAZ2FzLXJlYWN0aW9ucwABAAAAAAADAAEAnAIAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAgAAAAAAAAANAAAAAAAAAA0AAAAAAAAAAAAAAAEAAAAAAAAAAgAMAAAAAQAAAAIAAAADAAAAAAAAAAAAAAACAAAAAAAAAAQAEAAAAAEAAAACAAAAAwAAAAQAAAAAAAAAAAAAAAMAAAAAAAAABQAQAAAAAQAAAAIAAAADAAAABQAAAAAAAAAAAAAABAAAAAAAAAAGABIAAAABAAAAAgAAAAMAAAAEAAYAAAAAAAAAAAAAAAUAAAAAAAAACAAaAAAAAQAAAAIAAAADAAAABQABAAAAAAAAQACAnUMAAAAAAAAAAAYAAAAAAAAACQAMAAAAAQAAAAIAAAADAAAAAAAAAAAAAAAHAAAAAAAAAAoADAAAAAEAAAACAAAAAwAAAAAAAAAAAAAACAAAAAAAAAALAA4AAAAJAAAAYWR2ZWN0aW9uAAAAAAAAAAAACQAAAAAAAAABAIQAAAAzk5JDM5OSQwxKpkEAAIA/gObFRwrXozzNzCxAAAAAPgAAgD8IAAAAAABgQJqZGT4AAAA/CtcjPgAAcEEUAAAAAgAAAAEDAAAAQWlyDEqmQQAAAAAAAAAAAAAAAAAK16M8AQUAAABUb3hpbgxKpkEAAAAAAAAAAAAAAAAAzcxMPQAAAAAAAAAAAAAAAAoAAAAAAAAADAAuAAAAAQAAAAIAAAADAAAAAgAAAKVDXXyrRAxKJkECAAAAAQAAAAAAAAAAAAAAAAAAPwAAAAAAAAAACwAAAAAAAAACAAwAAAAEAAAABQAAAAYAAAAAAAAAAAAAAAwAAAAAAAAAAwAMAAAABAAAAAUAAAAGAAAAAQAAAAAAAAANAAAAAAAAAAcAEgAAAAEAAAACAAAAAwAAAAEAAICgQw==";

    // Captured with PrintGoldenBytes for world checkpoint format 20 over grid format 13 / compatibility 7. The fixture
    // runs the Euler default and covers every world and simulation opcode. Fixture edits change these bytes, so
    // regenerate the constant after one. Do not hand-edit.
    private const string GoldenWorldReplayBase64 =
        "TlVNT1MNChoBAAIAAwAAAAEAAACbAAAAAAAAABQAAABHb2xkZW4gd29ybGQgZml4dHVyZQCAtff1f58IDAAAAG51bW9zLWdvbGRlbgwAAAAxLjAuMC1nb2xkZW4MAAAAMS4wLjAtZ29sZGVuAQ4AAABwaGFzZTAtZml4dHVyZQAAAAAAAAAAAAAAAAAAAAACAAAAAAAAADEAAAAAAAAAMQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAgABAAQIAAAAAAAAFAAAAAAAAAAAAAAAAAAAAAAAAAAFFcdth4HVLAIAAAAAAAAAMQAAAAAAAACh7BD53gFB+8wHAAAYxdIQBAAAAAAAAACRRfcSBAAAAAAAAAC3rJYoNAAAADAAAADSz6hABAAAAAAAAAAsMDJjBAAAAAAAAABUHGp6BAAAAAAAAAB/q+x9BAAAAAAAAACf05Y5BAAAAAAAAAA4HFxCCAAAAAAAAAAAAAAAWuXjSAQAAAAAAAAALx1LUYwEAAAHAAAAjAAAAAZz4A8OAAAACgAAAGV1bGVyLWZsb3c+5IYcAQAAAAFGIAI7AQAAAABjDPU/AQAAAACzLEZQCAAAAAAAAAAAAAAAlvDyUycAAAABIgAAAE51bW9zLlNvbHZlcnMuRXVsZXIuRXVsZXJGbG93U3RhZ2WXBYxaCAAAAAEAAAAAAAAAmDmhWwQAAAABAAAAjwAAAAZz4A8SAAAADgAAAHZhY3V1bS1jbGVhbnVwPuSGHAEAAAABRiACOwEAAAAAYwz1PwEAAAAAsyxGUAgAAAAAAAAAAAAAAJbw8lMmAAAAASEAAABOdW1vcy5Tb2x2ZXJzLlZhY3V1bUNsZWFudXBTb2x2ZXKXBYxaCAAAAAEAAAAAAAAAmDmhWwQAAAABAAAAxgAAAAZz4A8aAAAAFgAAAGV4cGxpY2l0LWdhcy10cmFuc3BvcnQ+5IYcAQAAAAFGIAI7KQAAAAEkAAAAZXhwbGljaXQtZ2FzLXRyYW5zcG9ydCNleHBsaWNpdGxpbmtzYwz1PwEAAAAAsyxGUAgAAAAAAAAAAAAAAJbw8lMtAAAAASgAAABOdW1vcy5Tb2x2ZXJzLkV4cGxpY2l0R2FzVHJhbnNwb3J0U29sdmVylwWMWggAAAABAAAAAAAAAJg5oVsEAAAAAQAAAJAAAAAGc+APEgAAAA4AAAB0aGVybW9keW5hbWljcz7khhwBAAAAAUYgAjsBAAAAAGMM9T8BAAAAALMsRlAIAAAAAAAAAAAAAACW8PJTJwAAAAEiAAAATnVtb3MuU29sdmVycy5UaGVybW9keW5hbWljc1NvbHZlcpcFjFoIAAAAAgAAAAAAAACYOaFbBAAAAAIAAADSAAAABnPgDx4AAAAaAAAAZXhwbGljaXQtdGhlcm1hbC10cmFuc3BvcnQ+5IYcAQAAAAFGIAI7LQAAAAEoAAAAZXhwbGljaXQtdGhlcm1hbC10cmFuc3BvcnQjZXhwbGljaXRsaW5rc2MM9T8BAAAAALMsRlAIAAAAAAAAAAAAAACW8PJTMQAAAAEsAAAATnVtb3MuU29sdmVycy5FeHBsaWNpdFRoZXJtYWxUcmFuc3BvcnRTb2x2ZXKXBYxaCAAAAAIAAAAAAAAAmDmhWwQAAAACAAAAkwAAAAZz4A8UAAAAEAAAAHRoZXJtYWwtYm91bmRhcnk+5IYcAQAAAAFGIAI7AQAAAABjDPU/AQAAAACzLEZQCAAAAAAAAAAAAAAAlvDyUygAAAABIwAAAE51bW9zLlNvbHZlcnMuVGhlcm1hbEJvdW5kYXJ5U29sdmVylwWMWggAAAACAAAAAAAAAJg5oVsEAAAAAgAAAJYAAAAGc+APEQAAAA0AAABnYXMtcmVhY3Rpb25zPuSGHAEAAAABRiACOwEAAAAAYwz1PwEAAAAAsyxGUAgAAAAAAAAAAAAAAJbw8lMuAAAAASkAAABOdW1vcy5Tb2x2ZXJzLkdhc1JlYWN0aW9ucy5SZWFjdGlvblNvbHZlcpcFjFoIAAAAAQAAAAAAAACYOaFbBAAAAAEAAAAqNH9iJAAAACAAAACHl+8lCAAAAAAAAAAAAAAAxOX8XQgAAAAAAAAAAAAAAOfgEmp8AgAAYAEAAOEQVQsEAAAAflLtPDkIbhQEAAAAgObFRyG78BoEAAAAAACAP9jauTAEAAAAzczMPRLxhTgEAAAAM5OSQ1D0hjoEAAAADEqmQaPGMj8IAAAAAAAAAAAAAAAEselTBAAAADOTkkM5Njh89AAAAAIAAAA0AAAABnPgDwgAAAABAwAAAEFpcmU1XjoEAAAADEqmQRx7ulkEAAAAflLtPOhLEHwEAAAAAAAAADYAAAAGc+APCgAAAAEFAAAAVG94aW5lNV46BAAAAAxKpkEce7pZBAAAAAAAAADoSxB8BAAAAAAAAAABAAAAEwAAAG51bW9zL2dhcy90cmFuc3BvcnQJJc0cdDvDqhgAAADVxdUFBAAAAArXozyJgb5MBAAAAAAAAAABAAAAEwAAAG51bW9zL2dhcy90cmFuc3BvcnQJJc0cdDvDqhgAAADVxdUFBAAAAM3MTD2Jgb5MBAAAAAAAAAACAAAAEAAAAG51bW9zL2V1bGVyLWZsb3eZAAAAJGZ/AQQAAAAAAIA/GBSjAwQAAAAAAEA/IxxIEgQAAADNzEw+XBXZEgQAAAAAACBAu1CGJgQAAADNzEw9DzMoNQQAAAAJAAAArvkcQgQAAAAAgLtEy6YYTgQAAAAAAAA+wC7pVAQAAAAAAPpDXHnFXAQAAAAK1yM8rU9ZXwQAAAAAAAAA0NWkdgQAAAAAAABAifD/ewEAAAABEwAAAG51bW9zL2dhcy10cmFuc3BvcnRIAAAAfeVwJwQAAAAAAIA/fXFrLAQAAAAAAAA/4pKHOwQAAAAAAGBAR5GjOwQAAAAAAKBA+vtRTwQAAAAAAAA+/sSlfwQAAAAK16M8VgLEfQQAAAAUAAAAAwABAEYOAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAIAAAAAAAAAMQAAAAAAAAAxAAAAAAAAAAAAAAABAAAAAAAAAAMAFAAAAAAAAAABAAAAAgAAAAMAAAABAAAAAAAAAAAAAAACAAAAAAAAAAEAFgAAAAAAAAABAAAAAgABAAAAAgAAAAAAAAAAAAAAAAAAAAMAAAAAAAAAAQAbAAAAAAAAAAEAAAAEAAEAAAACAAAAAAAAAAEAAAAAAAAAAAAAAAAEAAAAAAAAAAMAFAAAAAEAAAABAAAAAQAAAAMAAAACAAAAAAAAAAAAAAAFAAAAAAAAAAEAFgAAAAEAAAABAAAAAgAAAAAAAwAAAAQAAAAAAAAAAAAAAAYAAAAAAAAAAQAbAAAAAQAAAAEAAAAEAAAAAAADAAAABAAAAAEAAAAAAAAAAAAAAAAHAAAAAAAAAAEAJAAAAAAAAAABAAAACAABAAAAAgAAAAAAAAADAAEAAAAAAABAAICYQwAAAAAAAAAACAAAAAAAAAAFAD4AAAAAAAAAAQAAAAEBAAAAAAAAAAEAAAABAAAAAgAAAAAAAAAEAAEAAAABAAAAAAAAAAMAAAAEAAAABQADAACAPgAAAAAAAAAACQAAAAAAAAAHAA8AAAAKAAAAZXVsZXItZmxvdwAAAAAAAAAAAAoAAAAAAAAACACxAAAABwAAAAkAAABhZHZlY3Rpb24BAQAAAAoAAABldWxlci1mbG93AAEAAAANAAAAZ2FzLXJlYWN0aW9ucwEBAAAAFgAAAGV4cGxpY2l0LWdhcy10cmFuc3BvcnQBAQAAAA4AAAB0aGVybW9keW5hbWljcwECAAAAGgAAAGV4cGxpY2l0LXRoZXJtYWwtdHJhbnNwb3J0AQIAAAAQAAAAdGhlcm1hbC1ib3VuZGFyeQACAAAAAAAAAAAAAAALAAAAAAAAAAIAfAIAAGABAADhEFULBAAAAH5S7Tw5CG4UBAAAAIDmxUchu/AaBAAAAAAAgD/Y2rkwBAAAAM3MzD0S8YU4BAAAADOTkkNQ9IY6BAAAAAxKpkGjxjI/CAAAAAAAAAAAAAAABLHpUwQAAAAzk5JDOTY4fPQAAAACAAAANAAAAAZz4A8IAAAAAQMAAABBaXJlNV46BAAAAAxKpkEce7pZBAAAAH5S7TzoSxB8BAAAAAAAAAA2AAAABnPgDwoAAAABBQAAAFRveGluZTVeOgQAAAAMSqZBHHu6WQQAAAAAAAAA6EsQfAQAAAAAAAAAAQAAABMAAABudW1vcy9nYXMvdHJhbnNwb3J0CSXNHHQ7w6oYAAAA1cXVBQQAAAAK16M8iYG+TAQAAAAAAAAAAQAAABMAAABudW1vcy9nYXMvdHJhbnNwb3J0CSXNHHQ7w6oYAAAA1cXVBQQAAADNzEw9iYG+TAQAAAAAAAAAAgAAABAAAABudW1vcy9ldWxlci1mbG93mQAAACRmfwEEAAAAAACAPxgUowMEAAAAAABAPyMcSBIEAAAAzcxMPlwV2RIEAAAAAAAgQLtQhiYEAAAAzcxMPQ8zKDUEAAAACQAAAK75HEIEAAAAAIC7RMumGE4EAAAAAAAAPsAu6VQEAAAAAAD6Q1x5xVwEAAAACtcjPK1PWV8EAAAAAAAAANDVpHYEAAAAAAAAQInw/3sBAAAAARMAAABudW1vcy9nYXMtdHJhbnNwb3J0SAAAAH3lcCcEAAAAAACAP31xaywEAAAAAAAAP+KShzsEAAAAAABgQEeRozsEAAAAZmbmPvr7UU8EAAAAAAAAPv7EpX8EAAAACtejPAEAAAAAAAAADAAAAAAAAAAGAAgAAAAAAAAAAQAAAAIAAAAAAAAADQAAAAAAAAABABsAAAAAAAAAAQAAAAUAAQAAAAIAAAAAAAAABQAAAAACAAAAAAAAAA4AAAAAAAAAAQAdAAAAAAAAAAEAAAAGAAEAAAACAAAAAAAAAAIABgAAAAACAAAAAAAAAA8AAAAAAAAAAQAcAAAAAAAAAAEAAAAHAAEAAAACAAAAAAAAAAEAAICgQwIAAAAAAAAAEAAAAAAAAAABAEUAAAAAAAAAAQAAABEAAQAAAAIAAAAAAAAAGwAAAG51bW9zL2V1bGVyLWZsb3cvbW9tZW50dW0vWAQAAAADAAAABAAAAAAA8EACAAAAAAAAABEAAAAAAAAAAQBFAAAAAAAAAAEAAAARAAEAAAACAAAAAAAAABsAAABudW1vcy9ldWxlci1mbG93L21vbWVudHVtL1kEAAAAAwAAAAQAAAAAAAhBAgAAAAAAAAASAAAAAAAAAAEARQAAAAAAAAABAAAAEQABAAAAAgAAAAAAAAAbAAAAbnVtb3MvZXVsZXItZmxvdy9tb21lbnR1bS9aBAAAAAMAAAAEAAAAAAAYQQIAAAAAAAAAEwAAAAAAAAABABYAAAAAAAAAAQAAAAkAAQAAAAIAAAAAAAAAAgAAAAAAAAAUAAAAAAAAAAEAWAAAAAAAAAABAAAAEQABAAAAAgAAAAAAAAAuAAAAbnVtb3MvZ2FzLXJlYWN0aW9ucy9pZ25pdGlvbi9Tb3VyY2VUZW1wZXJhdHVyZQQAAAADAAAABAAAAAAAYUQCAAAAAAAAABUAAAAAAAAAAQBTAAAAAAAAAAEAAAARAAEAAAACAAAAAAAAACkAAABudW1vcy9nYXMtcmVhY3Rpb25zL2lnbml0aW9uL1NvdXJjZVZvbHVtZQQAAAADAAAABAAAAArXIzwCAAAAAAAAABYAAAAAAAAAAQAkAAAAAAAAAAEAAAAQAAEAAAACAAAAAAAAAAMAAQAAAAAAgD8AAJtDAgAAAAAAAAAXAAAAAAAAAAEASQAAAAAAAAABAAAADgABAAAAAAAAAAAAAAACAAAAAQAAAAAAAAAHBwAAAAAAAAAAAACAlkMAgJtDAgAAAAEAAAAAAAA/AAAAAAAAgD4CAAAAAAAAABgAAAAAAAAAAQAWAAAAAAAAAAEAAAAJAAEAAAACAAAAAAAAAAIAAAAAAAAAGQAAAAAAAAABABYAAAAAAAAAAQAAAAoAAQAAAAIAAAAAAAAAAgAAAAAAAAAaAAAAAAAAAAoAEAAAAAAAAAABAAAAAACAPwAApUMCAAAAAAAAABsAAAAAAAAADQAgAAAAAAAAAAEAAAAAAKVDXXwrRQxKpkEBAAAAAAAAAAAAgD8CAAAAAAAAABwAAAAAAAAADAAMAAAAAAAAAAEAAAAAAABAAgAAAAAAAAAdAAAAAAAAAAoAEAAAAAEAAAABAAAAAAAAPwAAjEMCAAAAAAAAAB4AAAAAAAAADQAoAAAAAQAAAAEAAAAAAJZDbOWbRAxKpkACAAAAAAAAAAAAAAABAAAAAACAPgIAAAAAAAAAHwAAAAAAAAANACgAAAAAAAAAAQAAAAAApUNdfCtEDEomQQIAAAAAAAAAAAAAPwEAAAAAAAAAAgAAAAAAAAAgAAAAAAAAAAEAOAAAAAAAAAABAAAADAABAAAAAgAAAAAAAAAFAPemn0M+/xBFGlCRQQIAAAABAAAAFmq/PgAAAAAAAAA/AgAAAAAAAAAhAAAAAAAAAAsACAAAAAEAAAABAAAAAgAAAAAAAAAiAAAAAAAAAAEAFgAAAAAAAAABAAAAAgAEAAAABQAAAAYAAAACAAAAAAAAACMAAAAAAAAAAQAWAAAAAAAAAAEAAAADAAQAAAAFAAAABgAAAAIAAAAAAAAAJAAAAAAAAAAEAAgAAAABAAAAAQAAAAIAAAAAAAAAJQAAAAAAAAABAEcAAAAAAAAAAQAAABEAAQAAAAIAAAAAAAAAGQAAAGdvbGRlbi9jaHVuay1maWVsZC9jb3VudHMEAAAAAQAAAAgAAAAFAAAA+v///wIAAAAAAAAAJgAAAAAAAAABAEkAAAAAAAAAAQAAABIAAwAAAAcAAAAAAAAABQAAAAkAAAAAAAAAFwAAAGdvbGRlbi9jaHVuay1maWVsZC9oZWF0BAAAAAQAAAAAAIhAAgAAAAAAAAAnAAAAAAAAAAEAGQAAAAAAAAABAAAAEwABAAAAAgAAAAAAAAAEACQCAAAAAAAAACgAAAAAAAAAAQA4AAAAAAAAAAEAAAAOAAIAAAAGAAAAAAAAAAIAAAAIAAAAAAAAABAAAAAAEgAAAAAAAAAAAAAAAAAAAAACAAAAAAAAACkAAAAAAAAAAQAcAAAAAAAAAAEAAAAUAAEAAAACAAAAAAAAAAQAAACAPgIAAAAAAAAAKgAAAAAAAAABADgAAAAAAAAAAQAAAA4AAgAAAAYAAAAAAAAAAgAAAAgAAAAAAAAAMAAAAAABAAAAPwAAAAAAAAAAAAAAAAIAAAAAAAAAKwAAAAAAAAABAB0AAAAAAAAAAQAAAAYAAQAAAAIAAAAAAAAAAwD+////AQIAAAAAAAAALAAAAAAAAAABABsAAAAAAAAAAQAAAAUAAQAAAAIAAAAAAAAA/v///wECAAAAAAAAAC0AAAAAAAAAAQAbAAAAAAAAAAEAAAAEAAEAAAACAAAAAAAAAP7///8BAgAAAAAAAAAuAAAAAAAAAAEAOQAAAAAAAAABAAAADgAAAAAAAAAAAAAAAAABAAAAAQAAAAAAAAAB/v///wEAAAAAAAAAAAAAAAAAAAAAAAIAAAAAAAAALwAAAAAAAAABACcAAAAAAAAAAQAAABUACAAAAAEBAAAAAQAAAAIAAAAAAAAAAgAAAAEABQACAAAAAAAAADAAAAAAAAAAAQAdAAAAAAAAAAEAAAAWAAEAAAACAAAAAAAAAAUAzczMPQECAAAAAAAAADEAAAAAAAAAAQAqAAAAAAAAAAEAAAAXAAEAAAACAAAAAAAAAAUAAQAAAAIAAAAAAAAAAQDNzEw9";

    // A world whose checkpoint and recorded config change both carry a GasReactionConfig. Captured with
    // PrintGoldenBytes. Do not hand-edit.
    private const string GoldenReactionReplayBase64 =
        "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";

    // A chunk carrying a per-voxel float rollback field and a fixed-length int one. Captured with PrintGoldenBytes.
    // Do not hand-edit. The two constants above have no chunk fields, and pin their empty solver-array sections.
    private const string GoldenChunkFieldReplayBase64 =
        "TlVNT1MNChoBAAIAAwAAAAEAAAChAAAAAAAAABoAAABHb2xkZW4gY2h1bmsgZmllbGQgZml4dHVyZQCAtff1f58IDAAAAG51bW9zLWdvbGRlbgwAAAAxLjAuMC1nb2xkZW4MAAAAMS4wLjAtZ29sZGVuAQ4AAABwaGFzZTMtZml4dHVyZQAAAAAAAAAAAAAAAAAAAAABAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAABAAAAAAAAAAAAAAAAAAAAAgABAOUIAAAAAAAAFAAAAAAAAAAAAAAAAAAAAAAAAABNgtfbBy02sAEAAAAAAAAAAAAAAAAAAACj3iPyPQsJTq0IAAAYxdIQBAAAAAAAAACRRfcSCAAAAAEAAAABAAAAt6yWKDQAAAAwAAAA0s+oQAQAAAAAAAAALDAyYwQAAAAAAAAAVBxqegQAAAAAAAAAf6vsfQQAAAAAAAAAn9OWOW4CAAABAAAAZgIAADZdbE4cAAAAGAAAAEuuxy4EAAAAAAAAANfa/loEAAAAAQAAAJ8LYmI6AgAANgIAAMPi1Ar2AQAAAQAAAO4BAADULYAAiQAAAAIAAAAZAAAAZ29sZGVuL2NodW5rLWZpZWxkL2NvdW50cwwAAABTeXN0ZW0uSW50MzIEAAAAAwAAAAEAAAD+////////fxcAAABnb2xkZW4vY2h1bmstZmllbGQvaGVhdA0AAABTeXN0ZW0uU2luZ2xlBAAAAAQAAAAAAAA/AACAvwAAEEAAAJZDVn62BxQAAAAEAAAAAQAAAAEAAAABAAAAAQAAAABUswwUAAAABAAAAAAAgD8AAIA/AACAPwAAgD9bZzYTFAAAAAQAAAAAAAAAAAAAAAAAAAAAAAAAo7rYFRQAAAAEAAAAAAAAACLY6UUAAAAAAAAAAFJR6TMUAAAABAAAAAAAAAAAAJZDAAAAAAAAAAD7Os06CAAAAAQAAAAAAAAAWTl3RRQAAAAEAAAAAAAAAAAAAAAAAAAAAAAAAK/sFUYEAAAAAAAAACzEH0oBAAAAAdDNl1sMAAAAAgAAAAIAAAABAAAAKjR/YgwAAAAAAAAAAAAAAAAAAABiQHNqMAAAAAEAAAAoAAAAK4y6XBQAAAAEAAAAAAAAAAAAQEAAAAAAAAAAAC8tLnUEAAAAAAAAAF93oW8UAAAABAAAAAAAAAASb3lCAAAAAAAAAABu2910DAAAAAQAAAAAAAEAAgADAAKNNzIEAAAAAAAAAGUVZkoEAAAABwAAANDNl1sMAAAAAgAAAAIAAAABAAAAHld7fQQAAAANAAAAOBxcQggAAAAAAAAAAAAAAFrl40gEAAAAAAAAAC8dS1GMBAAABwAAAIwAAAAGc+APDgAAAAoAAABldWxlci1mbG93PuSGHAEAAAABRiACOwEAAAAAYwz1PwEAAAAAsyxGUAgAAAAAAAAAAAAAAJbw8lMnAAAAASIAAABOdW1vcy5Tb2x2ZXJzLkV1bGVyLkV1bGVyRmxvd1N0YWdllwWMWggAAAABAAAAAAAAAJg5oVsEAAAAAQAAAI8AAAAGc+APEgAAAA4AAAB2YWN1dW0tY2xlYW51cD7khhwBAAAAAUYgAjsBAAAAAGMM9T8BAAAAALMsRlAIAAAAAAAAAAAAAACW8PJTJgAAAAEhAAAATnVtb3MuU29sdmVycy5WYWN1dW1DbGVhbnVwU29sdmVylwWMWggAAAABAAAAAAAAAJg5oVsEAAAAAQAAAMYAAAAGc+APGgAAABYAAABleHBsaWNpdC1nYXMtdHJhbnNwb3J0PuSGHAEAAAABRiACOykAAAABJAAAAGV4cGxpY2l0LWdhcy10cmFuc3BvcnQjZXhwbGljaXRsaW5rc2MM9T8BAAAAALMsRlAIAAAAAAAAAAAAAACW8PJTLQAAAAEoAAAATnVtb3MuU29sdmVycy5FeHBsaWNpdEdhc1RyYW5zcG9ydFNvbHZlcpcFjFoIAAAAAQAAAAAAAACYOaFbBAAAAAEAAACQAAAABnPgDxIAAAAOAAAAdGhlcm1vZHluYW1pY3M+5IYcAQAAAAFGIAI7AQAAAABjDPU/AQAAAACzLEZQCAAAAAAAAAAAAAAAlvDyUycAAAABIgAAAE51bW9zLlNvbHZlcnMuVGhlcm1vZHluYW1pY3NTb2x2ZXKXBYxaCAAAAAIAAAAAAAAAmDmhWwQAAAACAAAA0gAAAAZz4A8eAAAAGgAAAGV4cGxpY2l0LXRoZXJtYWwtdHJhbnNwb3J0PuSGHAEAAAABRiACOy0AAAABKAAAAGV4cGxpY2l0LXRoZXJtYWwtdHJhbnNwb3J0I2V4cGxpY2l0bGlua3NjDPU/AQAAAACzLEZQCAAAAAAAAAAAAAAAlvDyUzEAAAABLAAAAE51bW9zLlNvbHZlcnMuRXhwbGljaXRUaGVybWFsVHJhbnNwb3J0U29sdmVylwWMWggAAAACAAAAAAAAAJg5oVsEAAAAAgAAAJMAAAAGc+APFAAAABAAAAB0aGVybWFsLWJvdW5kYXJ5PuSGHAEAAAABRiACOwEAAAAAYwz1PwEAAAAAsyxGUAgAAAAAAAAAAAAAAJbw8lMoAAAAASMAAABOdW1vcy5Tb2x2ZXJzLlRoZXJtYWxCb3VuZGFyeVNvbHZlcpcFjFoIAAAAAgAAAAAAAACYOaFbBAAAAAIAAACWAAAABnPgDxEAAAANAAAAZ2FzLXJlYWN0aW9ucz7khhwBAAAAAUYgAjsBAAAAAGMM9T8BAAAAALMsRlAIAAAAAAAAAAAAAACW8PJTLgAAAAEpAAAATnVtb3MuU29sdmVycy5HYXNSZWFjdGlvbnMuUmVhY3Rpb25Tb2x2ZXKXBYxaCAAAAAEAAAAAAAAAmDmhWwQAAAABAAAAKjR/YiQAAAAgAAAAh5fvJQgAAAAAAAAAAAAAAMTl/F0IAAAAAAAAAAAAAADn4BJq7wAAAOcAAADhEFULBAAAAH5S7Tw5CG4UBAAAAIDmxUchu/AaBAAAAAAAgD/Y2rkwBAAAAM3MzD0S8YU4BAAAADOTkkNQ9IY6BAAAAAxKpkGjxjI/CAAAAAAAAAAAAAAABLHpUwQAAAAzk5JDOTY4fHsAAAABAAAANAAAAAZz4A8IAAAAAQMAAABBaXJlNV46BAAAAAxKpkEce7pZBAAAAAAAAADoSxB8BAAAAAAAAAABAAAAEwAAAG51bW9zL2dhcy90cmFuc3BvcnQJJc0cdDvDqhgAAADVxdUFBAAAAArXozyJgb5MBAAAAAAAAAAAAAAAVgLEfQQAAAAUAAAAAwABACQAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAEAAAAAAAAAAAAAAAAAAAAAAAAA";

    // This constant has a stateful class solver: its checkpoint entry, a recorded SetSolverState operation, and a
    // recorded solver command after it. Then it has a simulation component: its checkpoint entry, a recorded edit, and
    // its removal. Last, it has a solver command that Numos recorded as thrown. The other constants have no stateful
    // class solver and no component, so they are the golden bytes for the empty solver-state and component sections.
    // PrintGoldenBytes made these bytes. Do not edit them by hand.
    private const string GoldenSolverStateReplayBase64 =
        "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";

    // Process-wide registrations. The keys are part of the pinned bytes.
    private static readonly ChunkField<float> GoldenHeat = ChunkField<float>.Register("golden/chunk-field/heat", rollback: true);
    private static readonly ChunkField<int> GoldenCounts = ChunkField<int>.Register("golden/chunk-field/counts", rollback: true, length: 3);
    [Test]
    public void LegacySimReplay_IsRejectedAsUnsupportedContent()
    {
        var bytes = Convert.FromBase64String(LegacySimReplayBase64);

        Assert.That(
            () => NumosWorldReplaySerializer.Deserialize(new MemoryStream(bytes)),
            Throws.InstanceOf<InvalidDataException>().With.Message.Contains("no longer supported"));
    }

    [Test]
    public void WorldReplay_MatchesGoldenBytes()
    {
        using var stream = new MemoryStream();
        NumosWorldReplaySerializer.Serialize(stream, BuildGoldenWorldReplayDocument());

        Assert.That(stream.ToArray(), Is.EqualTo(Convert.FromBase64String(GoldenWorldReplayBase64)));
    }

    [Test]
    public void WorldReplay_GoldenBytesDeserializeToTheFullOpcodeSet()
    {
        // The recorded chunk-field writes need their fields registered to replay. Reading the statics runs that.
        Assert.That(new[] { GoldenHeat.Rollback, GoldenCounts.Rollback }, Is.All.True);
        var bytes = Convert.FromBase64String(GoldenWorldReplayBase64);
        var restored = NumosWorldReplaySerializer.Deserialize(new MemoryStream(bytes));
        var solverState = NumosWorldReplaySerializer.Deserialize(new MemoryStream(Convert.FromBase64String(GoldenSolverStateReplayBase64)));

        // Solver state needs a custom solver, which would keep the main fixture from importing, so it has its own.
        Assert.That(
            restored.Replay.Recording.Operations
                .Concat(solverState.Replay.Recording.Operations)
                .Select(static op => op.Code)
                .Distinct(),
            Is.EquivalentTo(Enum.GetValues<AtmosWorldOperationCode>()));

        Assert.That(
            restored.Replay.Recording.Operations
                .Select(static op => op.Operation)
                .OfType<AtmosWorldSimulationOperation>()
                .Select(static op => op.Operation.Code)
                .Distinct(),
            Is.EquivalentTo(Enum.GetValues<AtmosOperationCode>()));

        var config = new AtmosConfig(restored.Replay.InitialCheckpoint.Config);
        using var replayWorld = new AtmosWorld(config);
        var imported = AtmosWorldReplayTimeline.Import(replayWorld, restored.Replay, 0.05);
        imported.ReturnToHead();
        Assert.That(replayWorld.ComputeStateHash(), Is.EqualTo(restored.Replay.HeadStateHash));
    }

    [Test]
    public void WorldReplay_GoldenBytesDecodeTheChunkFieldWrites()
    {
        var restored = NumosWorldReplaySerializer.Deserialize(new MemoryStream(Convert.FromBase64String(GoldenWorldReplayBase64)));
        var operations = restored.Replay.Recording.Operations
            .Select(static op => op.Operation)
            .OfType<AtmosWorldSimulationOperation>()
            .Select(static op => op.Operation)
            .ToArray();

        var write = operations.OfType<WriteChunkFieldOperation>().Single(op => op.Key == GoldenCounts.Key);
        var fill = operations.OfType<FillChunkFieldBoxOperation>().Single();

        // IgniteVoxel records its source as two chunk field writes, and the momentum write is one per axis.
        string[] componentKeys = operations.OfType<WriteChunkFieldOperation>()
            .Select(static op => op.Key)
            .Where(static key => key != GoldenCounts.Key)
            .ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(
                componentKeys,
                Is.EqualTo(new[]
                {
                    EulerMomentum.Fields.X.Key, EulerMomentum.Fields.Y.Key, EulerMomentum.Fields.Z.Key,
                    ReactionIgnition.Fields.SourceTemperature.Key, ReactionIgnition.Fields.SourceVolume.Key
                }));
            Assert.That(write.Position, Is.EqualTo(new Int3(1, 2, 0)));
            Assert.That(write.Key, Is.EqualTo(GoldenCounts.Key));
            Assert.That(write.ElementSize, Is.EqualTo(sizeof(int)));
            Assert.That(write.Start, Is.EqualTo(1));
            Assert.That(write.Values.ToArray(), Is.EqualTo(new byte[] { 5, 0, 0, 0, 0xFA, 0xFF, 0xFF, 0xFF }));
            Assert.That(fill.Min, Is.EqualTo(new Int3(3, 7, 0)));
            Assert.That(fill.Max, Is.EqualTo(new Int3(5, 9, 0)));
            Assert.That(fill.Key, Is.EqualTo(GoldenHeat.Key));
            Assert.That(fill.ElementSize, Is.EqualTo(sizeof(float)));
            Assert.That(fill.Value.ToArray(), Is.EqualTo(new byte[] { 0, 0, 0x88, 0x40 }));
        });
    }

    // Seekable destinations backpatch section lengths in place; anything else stages each section in memory. Both
    // must produce the pinned bytes, including when the seekable stream doesn't start at offset zero.
    [Test]
    public void WorldReplay_MatchesGoldenBytesThroughEveryDestinationKind()
    {
        byte[] golden = Convert.FromBase64String(GoldenWorldReplayBase64);
        var document = BuildGoldenWorldReplayDocument();
        Assert.Multiple(() =>
        {
            Assert.That(SerializeNonSeekable(stream => NumosWorldReplaySerializer.Serialize(stream, document)), Is.EqualTo(golden));
            Assert.That(SerializeAtOffset(stream => NumosWorldReplaySerializer.Serialize(stream, document)), Is.EqualTo(golden));
        });
    }

    [Test]
    public void ReactionReplay_MatchesGoldenBytes()
    {
        using var stream = new MemoryStream();
        NumosWorldReplaySerializer.Serialize(stream, BuildGoldenReactionReplayDocument());

        Assert.That(stream.ToArray(), Is.EqualTo(Convert.FromBase64String(GoldenReactionReplayBase64)));
    }

    [Test]
    public void ReactionReplay_GoldenBytesDecodeBothConfigurations()
    {
        var restored = NumosWorldReplaySerializer.Deserialize(new MemoryStream(Convert.FromBase64String(GoldenReactionReplayBase64)));
        var expected = BuildGoldenReactionReplayDocument().Replay;

        var initial = restored.Replay.InitialCheckpoint.Config.SolverConfigurations.Single();
        var recorded = restored.Replay.Recording.Operations
            .Select(static op => op.Operation)
            .OfType<SetAtmosWorldConfigOperation>()
            .Single()
            .Config.SolverConfigurations.Single();

        Assert.Multiple(() =>
        {
            Assert.That(initial.Key, Is.EqualTo(GasReactionConfig.ConfigurationKey));
            Assert.That(initial.SemanticallyEquals(expected.InitialCheckpoint.Config.SolverConfigurations.Single()), Is.True);
            Assert.That(recorded.SemanticallyEquals(initial), Is.False);
            Assert.That(restored.Replay.HeadStateHash, Is.EqualTo(expected.HeadStateHash));
        });

        using var replayWorld = new AtmosWorld(new AtmosConfig(restored.Replay.InitialCheckpoint.Config));
        var imported = AtmosWorldReplayTimeline.Import(replayWorld, restored.Replay, 0.05);
        imported.ReturnToHead();
        Assert.That(replayWorld.ComputeStateHash(), Is.EqualTo(restored.Replay.HeadStateHash));
    }

    [Test]
    public void ChunkFieldReplay_MatchesGoldenBytes()
    {
        using var stream = new MemoryStream();
        NumosWorldReplaySerializer.Serialize(stream, BuildGoldenChunkFieldReplayDocument());

        Assert.That(stream.ToArray(), Is.EqualTo(Convert.FromBase64String(GoldenChunkFieldReplayBase64)));
    }

    [Test]
    public void ChunkFieldReplay_GoldenBytesDecodeBothFields()
    {
        // Loading needs the fields registered first. Reading the statics runs their registration.
        Assert.That(new[] { GoldenHeat.Rollback, GoldenCounts.Rollback }, Is.All.True);
        var restored = NumosWorldReplaySerializer.Deserialize(new MemoryStream(Convert.FromBase64String(GoldenChunkFieldReplayBase64)));
        var arrays = restored.Replay.InitialCheckpoint.Simulations.Single().Checkpoint.Chunks.Single().SolverArrays;

        Assert.Multiple(() =>
        {
            Assert.That(arrays.Select(static array => array.Key), Is.EqualTo(new[] { GoldenCounts.Key, GoldenHeat.Key }));
            Assert.That(arrays[0].CopyValues<int>(), Is.EqualTo(new[] { 1, -2, int.MaxValue }));
            Assert.That(arrays[1].CopyValues<float>(), Is.EqualTo(new[] { 0.5f, -1f, 2.25f, 300f }));
        });

        using var replayWorld = new AtmosWorld(new AtmosConfig(restored.Replay.InitialCheckpoint.Config));
        var imported = AtmosWorldReplayTimeline.Import(replayWorld, restored.Replay, 0.05);
        imported.ReturnToHead();
        Assert.That(replayWorld.ComputeStateHash(), Is.EqualTo(restored.Replay.HeadStateHash));
    }

    [Test]
    public void SolverStateReplay_MatchesGoldenBytes()
    {
        using var stream = new MemoryStream();
        NumosWorldReplaySerializer.Serialize(stream, BuildGoldenSolverStateReplayDocument());

        Assert.That(stream.ToArray(), Is.EqualTo(Convert.FromBase64String(GoldenSolverStateReplayBase64)));
    }

    [Test]
    public void SolverStateReplay_GoldenBytesRestoreTheSolver()
    {
        var restored = NumosWorldReplaySerializer.Deserialize(new MemoryStream(Convert.FromBase64String(GoldenSolverStateReplayBase64)));
        var state = restored.Replay.Recording.Operations
            .Select(static op => op.Operation)
            .OfType<SetAtmosWorldSolverStateOperation>()
            .Single();

        Assert.Multiple(() =>
        {
            Assert.That(restored.Replay.InitialCheckpoint.SolverStates.Select(static entry => entry.Name), Has.Member(GoldenSolver.Name));
            Assert.That(state.Name, Is.EqualTo(GoldenSolver.Name));
            Assert.That(
                restored.Replay.InitialCheckpoint.SolverStates.Single(static entry => entry.Name == GoldenSolver.Name).SchemaFingerprint,
                Is.EqualTo(((INumosStateSchema)new GoldenSolver()).SchemaFingerprint));
            Assert.That(
                restored.Replay.InitialCheckpoint.SimulationComponents.Single().SchemaFingerprint,
                Is.EqualTo(((INumosStateSchema)new GoldenComponent()).SchemaFingerprint));
        });

        using var replayWorld = new AtmosWorld(new AtmosConfig(restored.Replay.InitialCheckpoint.Config));
        var solver = new GoldenSolver();
        replayWorld.Solvers.Register(GoldenSolver.Name, solver);
        var timeline = AtmosWorldReplayTimeline.Restore(replayWorld, restored.Replay, 0.05);
        timeline.ReturnToHead();

        Assert.Multiple(() =>
        {
            Assert.That(replayWorld.ComputeStateHash(), Is.EqualTo(restored.Replay.HeadStateHash));
            Assert.That(solver.Threshold, Is.EqualTo(3.75f));
            Assert.That(solver.Mode, Is.EqualTo("commanded"));
            Assert.That(solver.Ticks, Is.EqualTo(2));
            Assert.That(
                restored.Replay.InitialCheckpoint.SimulationComponents.Select(static entry => entry.Key),
                Is.EqualTo(new[] { GoldenComponent.Key }));
            Assert.That(replayWorld.Simulations.Single().TryGetComponent<GoldenComponent>(out _), Is.False);
        });

        timeline.SeekTick(2);
        Assert.That(replayWorld.Simulations.Single().GetComponent<GoldenComponent>().Count, Is.EqualTo(3));
    }

    [Test]
    public void SolverStateReplay_GoldenBytesDecodeTheCommand()
    {
        var restored = NumosWorldReplaySerializer.Deserialize(new MemoryStream(Convert.FromBase64String(GoldenSolverStateReplayBase64)));
        var operations = restored.Replay.Recording.Operations;
        var invokeOperation = operations.Single(static op => op.Operation is InvokeAtmosSolverCommandOperation);
        var invoke = (InvokeAtmosSolverCommandOperation)invokeOperation.Operation;
        var reader = new StateReader(invoke.Payload.Span);
        float threshold = 0f;
        string mode = "";
        reader.BeginObject();
        while (reader.TryReadField(out int id))
        {
            if (id == NumosState.FieldId("threshold"))
                threshold = reader.ReadSingle();
            else if (id == NumosState.FieldId("mode"))
                mode = reader.ReadString();
            else
                Assert.Fail($"Unexpected field {id}.");

            reader.EndField();
        }

        reader.EndObject();
        Assert.Multiple(() =>
        {
            Assert.That(operations.Select(static op => op.Code), Is.EqualTo(new[]
            {
                AtmosWorldOperationCode.SetSolverState,
                AtmosWorldOperationCode.InvokeSolverCommand,
                AtmosWorldOperationCode.SetSimulationComponentState,
                AtmosWorldOperationCode.RemoveSimulationComponent,
                AtmosWorldOperationCode.InvokeSolverCommandThrown
            }));
            Assert.That(invokeOperation.AfterTick, Is.EqualTo(2UL));
            Assert.That(((SetAtmosSimulationComponentStateOperation)operations[2].Operation).Key, Is.EqualTo(GoldenComponent.Key));
            Assert.That(((RemoveAtmosSimulationComponentOperation)operations[3].Operation).Key, Is.EqualTo(GoldenComponent.Key));
            Assert.That(((InvokeAtmosSolverCommandThrownOperation)operations[4].Operation).Solver, Is.EqualTo(GoldenSolver.Name));
            Assert.That(
                ((InvokeAtmosSolverCommandThrownOperation)operations[4].Operation).Command,
                Is.EqualTo(NumosState.FieldId(nameof(GoldenSolver.Reject))));
            Assert.That(
                ((InvokeAtmosSolverCommandThrownOperation)operations[4].Operation).ExceptionType,
                Is.EqualTo(typeof(ArgumentOutOfRangeException).FullName));
            Assert.That(invoke.Solver, Is.EqualTo(GoldenSolver.Name));
            Assert.That(invoke.Command, Is.EqualTo(NumosState.FieldId(nameof(GoldenSolver.Retune))));
            Assert.That(threshold, Is.EqualTo(3.75f));
            Assert.That(mode, Is.EqualTo("commanded"));
        });
    }

    [Test]
    [Explicit("Prints the current wire bytes as base64 so the golden constants above can be regenerated deliberately.")]
    public void PrintGoldenBytes()
    {
        using var worldStream = new MemoryStream();
        NumosWorldReplaySerializer.Serialize(worldStream, BuildGoldenWorldReplayDocument());
        TestContext.WriteLine("WORLD:" + Convert.ToBase64String(worldStream.ToArray()));

        using var reactionStream = new MemoryStream();
        NumosWorldReplaySerializer.Serialize(reactionStream, BuildGoldenReactionReplayDocument());
        TestContext.WriteLine("REACTIONS:" + Convert.ToBase64String(reactionStream.ToArray()));

        using var chunkFieldStream = new MemoryStream();
        NumosWorldReplaySerializer.Serialize(chunkFieldStream, BuildGoldenChunkFieldReplayDocument());
        TestContext.WriteLine("CHUNK FIELDS:" + Convert.ToBase64String(chunkFieldStream.ToArray()));

        using var solverStateStream = new MemoryStream();
        NumosWorldReplaySerializer.Serialize(solverStateStream, BuildGoldenSolverStateReplayDocument());
        TestContext.WriteLine("SOLVER STATE:" + Convert.ToBase64String(solverStateStream.ToArray()));
    }

    private static NumosWorldReplayDocument BuildGoldenSolverStateReplayDocument()
    {
        var config = new AtmosConfig { GasRegistry = [new GasProperties { Name = "Air" }] }.WithTransport(0, 0.02f);
        using var world = new AtmosWorld(config, NumosLayouts.Euler, 20);
        var simulation = world.CreateSimulation(1, 1, 1);
        var solver = new GoldenSolver();
        world.Solvers.Register(GoldenSolver.Name, solver);
        simulation.GetComponent<GoldenComponent>().Count = 3;

        var timeline = new AtmosWorldReplayTimeline(world, 0.05);
        world.Tick();
        solver.Threshold = 2.5f;
        solver.Mode = "edited";
        world.Tick();
        // Added after the state edit, so that operation keeps its sequence number and bytes.
        solver.Retune(3.75f, "commanded");

        // Added after the command. The capture is a boundary, so it records the edit before the removal.
        var component = simulation.GetComponent<GoldenComponent>();
        component.Count = 4;
        component.Label = "edited";
        _ = world.CaptureCheckpoint();
        simulation.RemoveComponent<GoldenComponent>();

        // This call runs after the removal, so the operations before it keep their sequence numbers and bytes.
        Assert.That(() => solver.Reject(9.5f), Throws.TypeOf<ArgumentOutOfRangeException>());

        var metadata = new NumosReplayMetadata(
            "Golden solver state fixture",
            DateTimeOffset.UnixEpoch,
            "numos-golden",
            "1.0.0-golden",
            "1.0.0-golden",
            "phase6b-fixture");

        return new NumosWorldReplayDocument(metadata, timeline.CaptureReplay());
    }

    private static NumosWorldReplayDocument BuildGoldenChunkFieldReplayDocument()
    {
        var config = new AtmosConfig { GasRegistry = [new GasProperties { Name = "Air" }] }.WithTransport(0, 0.02f);
        using var world = new AtmosWorld(config, NumosLayouts.Euler, 20);
        var simulation = world.CreateSimulation(2, 2, 1);
        var chunk = SimSetup.CreateOpenChunk(simulation, new Int3(0, 0, 0));
        simulation.AddGasToVoxel(chunk, 1, 0, 3f, 300f);
        float[] heat = [0.5f, -1f, 2.25f, 300f];
        heat.CopyTo(simulation.Dangerous().GetChunkField(chunk, GoldenHeat).AsSpan());
        int[] counts = [1, -2, int.MaxValue];
        counts.CopyTo(simulation.Dangerous().GetChunkField(chunk, GoldenCounts).AsSpan());

        var timeline = new AtmosWorldReplayTimeline(world, 0.05);
        world.Tick();

        var metadata = new NumosReplayMetadata(
            "Golden chunk field fixture",
            DateTimeOffset.UnixEpoch,
            "numos-golden",
            "1.0.0-golden",
            "1.0.0-golden",
            "phase3-fixture");

        return new NumosWorldReplayDocument(metadata, timeline.CaptureReplay());
    }

    private static NumosWorldReplayDocument BuildGoldenReactionReplayDocument()
    {
        var air = new GasProperties { Name = "Air" };
        var fuel = new GasProperties { Name = "Fuel" };
        var config = new AtmosConfig { GasRegistry = [air, fuel] }.WithTransport(0, 0.02f).WithTransport(1, 0.05f);
        config.SolverConfigurations.Add(Reactions(air, fuel, 1f));

        using var world = new AtmosWorld(config, NumosLayouts.Euler, 20);
        var simulation = world.CreateSimulation(1, 1, 1);
        var timeline = new AtmosWorldReplayTimeline(world, 0.05);
        SimSetup.CreateOpenChunk(simulation, new Int3(0, 0, 0));
        world.Tick();

        var changed = new AtmosConfig(world.Config);
        changed.SolverConfigurations.Clear();
        changed.SolverConfigurations.Add(Reactions(air, fuel, 2f));
        world.SetAtmosConfig(changed);
        world.Tick();

        var metadata = new NumosReplayMetadata(
            "Golden reaction fixture",
            DateTimeOffset.UnixEpoch,
            "numos-golden",
            "1.0.0-golden",
            "1.0.0-golden",
            "phase2b-fixture");

        return new NumosWorldReplayDocument(metadata, timeline.CaptureReplay());
    }

    // One reaction of each kind, with every field set to something distinct. A speed factor puts the nested set and
    // positional record on the wire too. The reactions need temperatures no voxel reaches, so ticking leaves the
    // fixture's gas untouched.
    private static GasReactionConfig Reactions(GasProperties air, GasProperties fuel, float scale)
    {
        var factor = new LinearGasReaction.LinearSpeedFactor(fuel, 0.1f, 2f, 0.5f, 1.5f, false, true);
        var linear = new LinearGasReaction(
            new Dictionary<GasProperties, float> { [fuel] = 1f, [air] = 2f },
            new Dictionary<GasProperties, float> { [air] = 3f * scale },
            100f,
            5000f,
            6000f,
            0.3f,
            0.9f,
            true,
            false,
            new HashSet<LinearGasReaction.LinearSpeedFactor> { factor });

        var standard = new StandardGasReaction(
            new Dictionary<GasProperties, float> { [fuel] = 2f },
            new Dictionary<GasProperties, float> { [air] = 1f },
            -50f,
            1.3f * scale,
            1e9f,
            new Dictionary<GasProperties, float> { [fuel] = 0.5f });

        return new GasReactionConfig([linear], [standard]);
    }

    private static NumosWorldReplayDocument BuildGoldenWorldReplayDocument()
    {
        // Chunk dimensions, chunk-grid positions, voxel indices, gas IDs, and classification IDs are nonzero and
        // mutually distinct within each operation's field list. A codec that swaps two same-width fields (e.g.
        // LocalVoxelIndex and GasId) then changes the bytes instead of hiding behind a coincidental zero.
        var config = new AtmosConfig
        {
            GasRegistry =
            [
                new GasProperties { Name = "Air", MolarMass = 0.02897f },
                new GasProperties { Name = "Toxin" }
            ],
            // Every field off its default, so a reordered Euler payload changes the bytes.
            SolverConfigurations =
            [
                new EulerFlowConfig
                {
                    CourantNumber = 0.75f,
                    MaxSubstepsPerSecond = 9,
                    VelocityFloor = 0.01f,
                    SleepSpeed = 0.2f,
                    MaxVelocity = 1500f,
                    WakePressureDelta = 2.5f,
                    AllMachCorrection = true,
                    MomentumDamping = 0.125f
                },
                new GasTransportConfig { DefaultLinkAreaFraction = 0.5f }
            ]
        }.WithTransport(0, 0.02f).WithTransport(1, 0.05f);

        using var world = new AtmosWorld(config, NumosLayouts.Euler, 20);
        var timeline = new AtmosWorldReplayTimeline(world, 0.05);
        var first = world.CreateSimulation(2, 3, 1);
        var firstChunk = SimSetup.CreateOpenChunk(first, new Int3(1, 2, 0));
        var second = world.CreateSimulation(1, 3, 2);
        var secondChunk = SimSetup.CreateOpenChunk(second, new Int3(0, 3, 4));
        first.AddGasToVoxel(firstChunk, 3, 1, 2f, 305f);
        // Sized explicitly so the link's area fraction is pinned as a value rather than the NaN "unset" marker.
        var portal = world.CreatePortal(
            first.GetCellRef(firstChunk, 4),
            second.GetCellRef(secondChunk, 5),
            ExplicitLinkFlags.All,
            0.25f);

        world.Solvers.SetEnabled(NumosStages.EulerFlow, false);
        // Moves a stage, drops one, and adds legacy ones, so the codec sees an order change, a flag, and new names.
        world.Solvers.SetLayout(
        [
            new AtmosWorldSolverLayoutEntry(NumosStages.Advection, true),
            new AtmosWorldSolverLayoutEntry(NumosStages.EulerFlow, false),
            new AtmosWorldSolverLayoutEntry(NumosStages.GasReactions, true),
            new AtmosWorldSolverLayoutEntry(NumosStages.ExplicitGasTransport, true),
            new AtmosWorldSolverLayoutEntry(NumosStages.Thermodynamics, true),
            new AtmosWorldSolverLayoutEntry(NumosStages.ExplicitThermalTransport, true),
            new AtmosWorldSolverLayoutEntry(NumosStages.ThermalBoundary, false)
        ]);
        world.SetAtmosConfig(new AtmosConfig(world.Config).WithGasTransport(t => new(t) { SleepDelay = 0.45f }));
        world.Tick();
        world.DestroyPortal(portal);
        world.Tick();
        first.SetChunkBoundaryClassification(firstChunk, new VoxelClassification(5));
        first.SetVoxelClassification(firstChunk, 2, new VoxelClassification(6));
        first.SetVoxelTemperature(firstChunk, 1, 321f);
        EulerSetup.SetMomentum(first, firstChunk, 3, 7.5f, 8.5f, 9.5f);
        first.IgniteVoxel(firstChunk, 3, 900f, 0.01f);
        first.VentGasToVoxel(firstChunk, 3, 1, 1f, 310f);
       first.EditVoxelBox(
            new Int3(1, 0, 0),
            new Int3(2, 1, 0),
            new AtmosVoxelBoxEdit
            {
                Classification = new VoxelClassification(7),
                ClearGas = true,
                TemperatureK = 301f,
                Gases = [new AtmosGasAmount(1, 0.5f), new AtmosGasAmount(0, 0.25f)],
                GasTemperatureK = 311f
            });

        first.WakeChunk(firstChunk);
        first.SleepChunk(firstChunk);
        // Covers create, content, volume, and release. The canister stays live, so the checkpoint holds a pool page.
        using var canister = world.CreateGasMixture(1f, 330f);
        canister.SetMoles(0, 1f);
        canister.Volume = 2f;
        var spare = world.CreateGasMixture(0.5f, 280f);
        spare.AddGas(1, 0.25f, 300f);
        canister.TransferTo(first.GetVoxelGasMixture(firstChunk, 5), 0.5f);
        spare.Dispose();
        var removed = first.CreateAndRegisterChunk(new Int3(4, 5, 6));
        first.UnregisterChunk(removed);
        world.DestroySimulation(second);
        // Added after every older operation, so those keep their sequence numbers and bytes. The fill box covers part
        // of the first chunk and runs into chunks that do not exist.
        first.WriteChunkData(firstChunk, GoldenCounts, [5, -6], 1);
        first.FillChunkData(new Int3(3, 7, 0), new Int3(5, 9, 0), GoldenHeat, 4.25f);
        // The face edits come after the fill for the same reason. The box covers the first chunk's voxels at x = 2
        // and so pins the box codec's mask byte as well as opcode 19.
        first.SetVoxelBlockedFaces(firstChunk, 4, VoxelFaces.NegY | VoxelFaces.PosZ);
        first.EditVoxelBox(
            new Int3(2, 6, 0),
            new Int3(2, 8, 0),
            new AtmosVoxelBoxEdit { BlockedFaces = VoxelFaces.PosX | VoxelFaces.NegZ });
        // Opcode 20 and the box's permeability part come after the face edits, so the earlier operations keep their
        // bytes.
        first.SetVoxelPermeability(firstChunk, 4, 0.25f);
        first.EditVoxelBox(
            new Int3(2, 6, 0),
            new Int3(2, 8, 0),
            new AtmosVoxelBoxEdit { BlockedFaces = VoxelFaces.NegX, Permeability = 0.5f });
        // Each displacing classification edit pins its displacement byte at Displace.
        first.SetVoxelClassification(firstChunk, 3, VoxelClassification.RoomSolid, GasDisplacement.Displace);
        first.SetChunkBoundaryClassification(firstChunk, VoxelClassification.RoomSolid, GasDisplacement.Displace);
        first.SetChunkClassification(firstChunk, VoxelClassification.RoomSolid, GasDisplacement.Displace);
        // The box's displacement byte follows its classification, so this edit pins it at Displace.
        first.EditVoxelBox(
            new Int3(0, 0, 0),
            new Int3(1, 1, 0),
            new AtmosVoxelBoxEdit
            {
                Classification = VoxelClassification.RoomSolid,
                Displacement = GasDisplacement.Displace
            });
        // Opcode 21. The voxels are listed out of order, so the bytes pin the canonical order on the wire.
        first.SetVoxelClassification(
            [first.GetCellRef(firstChunk, 5), first.GetCellRef(firstChunk, 1)],
            new VoxelClassification(8),
            GasDisplacement.Displace);
        // Opcode 22 comes last, so the earlier operations keep their bytes. Displace pins a mode byte that is not 0.
        first.ChangeVoxelGasVolume(firstChunk, 5, -0.1f, GasVolumeMode.Displace);
        // Opcode 23 comes after opcode 22, which gives voxel 5 the host occupied volume that the move needs.
        first.MoveVoxelOccupiedVolume(firstChunk, 5, firstChunk, 1, 0.05f);

        var archive = timeline.CaptureReplay();

        var metadata = new NumosReplayMetadata(
            "Golden world fixture",
            DateTimeOffset.UnixEpoch,
            "numos-golden",
            "1.0.0-golden",
            "1.0.0-golden",
            "phase0-fixture");

        return new NumosWorldReplayDocument(metadata, archive);
    }

    private static byte[] SerializeNonSeekable(Action<Stream> serialize)
    {
        using var inner = new MemoryStream();
        serialize(new NonSeekableStream(inner));
        return inner.ToArray();
    }

    private static byte[] SerializeAtOffset(Action<Stream> serialize)
    {
        using var stream = new MemoryStream();
        stream.Write([0xAA, 0xBB, 0xCC]);
        serialize(stream);
        return stream.ToArray()[3..];
    }

    private sealed class NonSeekableStream(Stream inner) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => inner.Flush();
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}

/// <summary>
///     A simulation component whose key and marked members are part of the solver-state golden bytes. Renaming any of
///     them changes the bytes.
/// </summary>
[SimulationComponent(Key)]
public sealed partial class GoldenComponent
{
    public const string Key = "golden/component";

    [NumosSerialize] public int Count;
    [NumosSerialize] public string Label = "initial";
}

/// <summary>
///     A class solver whose marked members, command, and command parameters are part of the solver-state golden bytes.
///     Renaming any of them changes the bytes.
/// </summary>
public sealed partial class GoldenSolver : IAtmosWorldSolver
{
    public const string Name = "golden/solver";

    [NumosSerialize] public float Threshold = 1f;
    [NumosSerialize] public string Mode = "initial";
    [NumosSerialize] public int Ticks;

    [SolverCommand]
    public partial void Retune(float threshold, string mode);

    [SolverCommand]
    public partial void Reject(float threshold);

    public void Solve(AtmosWorldSolverContext context) => Ticks++;

    private void ApplyRetune(float threshold, string mode)
    {
        Threshold = threshold;
        Mode = mode;
    }

    // This method always throws, so the fixture records a command as thrown.
    private void ApplyReject(float threshold)
    {
        throw new ArgumentOutOfRangeException(nameof(threshold), threshold, "The golden solver rejects every threshold.");
    }
}
