using System.Text.Json.Serialization;
using Numos.Maths;

namespace Numos.Headless.Protocol;

/// <summary>
///     A JSON-friendly three-dimensional integer coordinate.
/// </summary>
public readonly record struct Coordinate
{
    /// <summary>
    ///     Creates a coordinate from its three components.
    /// </summary>
    /// <param name="x">The X component.</param>
    /// <param name="y">The Y component.</param>
    /// <param name="z">The Z component.</param>
    public Coordinate(int x, int y, int z)
    {
        X = x;
        Y = y;
        Z = z;
    }

    /// <summary>
    ///     The X component. The field that holds the coordinate gives its meaning.
    /// </summary>
    [JsonRequired]
    public int X { get; init; }

    /// <summary>
    ///     The Y component. The field that holds the coordinate gives its meaning.
    /// </summary>
    [JsonRequired]
    public int Y { get; init; }

    /// <summary>
    ///     The Z component. The field that holds the coordinate gives its meaning.
    /// </summary>
    [JsonRequired]
    public int Z { get; init; }

    internal readonly Int3 ToInt3()
    {
        return new Int3(X, Y, Z);
    }

    internal static Coordinate From(Int3 value)
    {
        return new Coordinate(value.X, value.Y, value.Z);
    }
}