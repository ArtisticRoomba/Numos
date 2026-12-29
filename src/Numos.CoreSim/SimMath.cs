using CoreMathSharp;
using Magnitudo;

namespace Numos.CoreSim;

/// <summary>
///     Deterministic general math functions.
/// </summary>
/// <remarks>
///     These methods return results from CoreMathSharp wrapped in Magnitudo annotations.
/// </remarks>
public static class SimMath
{
    /// <summary>
    ///     Calculates a double-precision natural logarithm.
    /// </summary>
    /// <param name="value">The dimensionless input.</param>
    /// <returns>The dimensionless logarithm.</returns>
    /// <remarks>
    ///     Zero gives negative infinity and a negative input gives NaN.
    /// </remarks>
    [return: Quantity("dimensionless64")]
    public static Scalar64 Log([Quantity("dimensionless64")] Scalar64 value) => StrictMath.Log(value);

    /// <summary>
    ///     Raises e to the power of <paramref name="value" /> in double precision.
    /// </summary>
    /// <param name="value">The dimensionless exponent.</param>
    /// <returns>The dimensionless result.</returns>
    /// <remarks>
    ///     Overflow gives positive infinity.
    /// </remarks>
    [return: Quantity("dimensionless64")]
    public static Scalar64 Exp([Quantity("dimensionless64")] Scalar64 value) => StrictMath.Exp(value);

    /// <summary>
    ///     Raises e to the power of <paramref name="value" /> in single precision.
    /// </summary>
    /// <param name="value">The dimensionless exponent.</param>
    /// <returns>The dimensionless result.</returns>
    /// <remarks>
    ///     Overflow gives positive infinity.
    /// </remarks>
    [return: Quantity("dimensionless")]
    public static Scalar Exp([Quantity("dimensionless")] Scalar value) => StrictMathF.Exp(value);

    /// <summary>
    ///     Raises <paramref name="value" /> to the power of <paramref name="exponent" /> in double precision.
    /// </summary>
    /// <param name="value">The dimensionless base.</param>
    /// <param name="exponent">The dimensionless exponent.</param>
    /// <returns>The dimensionless result.</returns>
    /// <remarks>
    ///     A finite negative base and a finite non-integer exponent give NaN.
    ///     Overflow can give infinity.
    /// </remarks>
    [return: Quantity("dimensionless64")]
    public static Scalar64 Pow(
        [Quantity("dimensionless64")] Scalar64 value,
        [Quantity("dimensionless64")] Scalar64 exponent)
        => StrictMath.Pow(value, exponent);

    /// <summary>
    ///     Raises <paramref name="value" /> to the power of <paramref name="exponent" /> in single precision.
    /// </summary>
    /// <param name="value">The dimensionless base.</param>
    /// <param name="exponent">The dimensionless exponent.</param>
    /// <returns>The dimensionless result.</returns>
    /// <remarks>
    ///     A finite negative base and a finite non-integer exponent give NaN.
    ///     Overflow can give infinity.
    /// </remarks>
    [return: Quantity("dimensionless")]
    public static Scalar Pow(
        [Quantity("dimensionless")] Scalar value,
        [Quantity("dimensionless")] Scalar exponent)
        => StrictMathF.Pow(value, exponent);

    /// <summary>
    ///     Calculates a single-precision signed cube root.
    /// </summary>
    /// <param name="value">The dimensionless input.</param>
    /// <returns>The dimensionless cube root.</returns>
    /// <remarks>
    ///     The result preserves the sign of zero.
    ///     This method returns a negative result for a finite negative input.
    ///     <see cref="Pow(float, float)" /> with the exponent <c>1f / 3f</c> gives NaN for that input.
    ///     That exponent approximates one third, so the two operations can round differently for positive inputs.
    /// </remarks>
    [return: Quantity("dimensionless")]
    public static Scalar Cbrt([Quantity("dimensionless")] Scalar value) => StrictMathF.Cbrt(value);

    /// <summary>
    ///     Calculates the edge length of a cubic voxel from its volume.
    /// </summary>
    /// <param name="volume">The voxel volume in cubic metres.</param>
    /// <returns>The cube root in metres.</returns>
    /// <remarks>
    ///     The result keeps the sign of <paramref name="volume" />, including negative zero.
    /// </remarks>
    [return: Quantity("length")]
    public static Metre CubeEdge([Quantity("volume")] CubicMetre volume) => StrictMathF.Cbrt(volume);
}
