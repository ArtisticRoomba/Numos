using JetBrains.Annotations;

namespace Numos.CoreSim.Datatypes.Primitives;

/// <summary>
///     Validates the relative permeability <c>φ</c> that an air voxel stores, and combines two of them into the factor
///     of the face between the voxels.
/// </summary>
/// <remarks>
///     <para>
///         A voxel's permeability scales how easily gas crosses it, relative to open air. <c>1</c> is open air and the
///         default of every voxel. Rough starting points are <c>0.02</c> for a cracked window, <c>0.1</c> for a plastic
///         flap curtain and about <c>0.7</c> for a grille.
///     </para>
///     <para>
///         A permeability is never zero. To seal a voxel, block its faces with <see cref="VoxelFaces.All" />.
///     </para>
/// </remarks>
[PublicAPI]
public static class VoxelPermeability
{
    /// <summary>
    ///     The permeability of open air, and the default of every voxel.
    /// </summary>
    public const float Open = 1f;

    /// <summary>
    ///     Returns whether a value can be stored as a permeability.
    /// </summary>
    /// <param name="value">The value to test.</param>
    /// <returns>
    ///     <see langword="true" /> for a normal float greater than 0 and at most 1. Zero, subnormals, NaN, infinities
    ///     and values above 1 return <see langword="false" />.
    /// </returns>
    /// <remarks>
    ///     Subnormals are rejected so that <see cref="FaceFactor" /> never divides by infinity and never returns 0.
    /// </remarks>
    public static bool IsValid(float value)
    {
        return float.IsNormal(value) && value > 0f && value <= Open;
    }

    /// <summary>
    ///     Returns the permeability factor of the face between two voxels.
    /// </summary>
    /// <param name="a">One voxel's permeability. It must pass <see cref="IsValid" />.</param>
    /// <param name="b">The other voxel's permeability. It must pass <see cref="IsValid" />.</param>
    /// <returns>
    ///     Exactly 1 when both sides are open, and otherwise the harmonic mean <c>2ab / (a + b)</c>, in (0, 1].
    /// </returns>
    /// <remarks>
    ///     <para>
    ///         Gas that crosses a face passes through half of each voxel, so the two halves act as resistances in series:
    ///         <c>1/k = (1/a + 1/b) / 2</c>. The result lies between the smaller input and the arithmetic mean, so a
    ///         tight barrier on one side dominates the face.
    ///     </para>
    ///     <para>
    ///         The result is the same float for <c>FaceFactor(a, b)</c> and <c>FaceFactor(b, a)</c>, so the two sides of
    ///         a face can evaluate it in either order. The method does not check its inputs. An invalid input gives an
    ///         undefined result.
    ///     </para>
    /// </remarks>
    /// <example>
    ///     <code>
    ///     // An open voxel next to a 0.1 flap curtain: about 0.18.
    ///     float face = VoxelPermeability.FaceFactor(1f, 0.1f);
    ///     </code>
    /// </example>
    public static float FaceFactor(float a, float b)
    {
        if (a == Open && b == Open)
            return Open;

        // The reciprocal form cannot underflow, where a * b can for two small normal inputs. Addition commutes in
        // IEEE arithmetic, so both argument orders round the same. Each reciprocal is at least 1, so the result is
        // at most 1.
        return 2f / (1f / a + 1f / b);
    }

    internal static void ThrowIfInvalid(float value, string parameterName)
    {
        if (!IsValid(value))
        {
            throw new ArgumentOutOfRangeException(
                parameterName, value, "A permeability must be a normal float greater than 0 and at most 1.");
        }
    }
}
