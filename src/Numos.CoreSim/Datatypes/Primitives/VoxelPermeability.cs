using JetBrains.Annotations;

namespace Numos.CoreSim.Datatypes.Primitives;

/// <summary>
///     Validates the relative permeability <c>φ</c> that an air voxel stores, and calculates the factor of the face
///     between two voxels from their two permeabilities.
/// </summary>
/// <remarks>
///     <para>
///         A voxel's permeability scales how easily gas goes through it, relative to open air. <c>1</c> is open air and
///         the default of each voxel. Rough starting points are <c>0.02</c> for a cracked window, <c>0.1</c> for a
///         plastic flap curtain and approximately <c>0.7</c> for a grille.
///     </para>
///     <para>
///         Permeability is greater than zero. The mask <see cref="VoxelFaces.All" /> prevents gas flow
///         across the six Cartesian faces.
///     </para>
/// </remarks>
[PublicAPI]
public static class VoxelPermeability
{
    /// <summary>
    ///     The permeability of open air, and the default of each voxel.
    /// </summary>
    public const float Open = 1f;

    /// <summary>
    ///     Returns <see langword="true" /> if Numos can store a value as a permeability.
    /// </summary>
    /// <param name="value">The value to test.</param>
    /// <returns>
    ///     <see langword="true" /> for a normal float that is more than 0 and not more than 1. Zero, subnormals, NaN,
    ///     infinities and values of more than 1 return <see langword="false" />.
    /// </returns>
    /// <remarks>
    ///     <see cref="IsValid" /> rejects subnormals, so <see cref="FaceFactor" /> does not divide by infinity and
    ///     does not return 0.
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
    ///     1 if the two sides are open. If not, the harmonic mean <c>2ab / (a + b)</c>, in (0, 1].
    /// </returns>
    /// <remarks>
    ///     <para>
    ///         Gas that goes across a face goes through half of each voxel, so the two halves are resistances in
    ///         series: <c>1/k = (1/a + 1/b) / 2</c>. The result is between the smaller input and the arithmetic mean,
    ///         so a tight barrier on one side controls the face.
    ///     </para>
    ///     <para>
    ///         The result is the same float for <c>FaceFactor(a, b)</c> and <c>FaceFactor(b, a)</c>, so the two sides
    ///         of a face can calculate it in the two orders. The method does not examine its inputs. An invalid input
    ///         gives an undefined result.
    ///     </para>
    /// </remarks>
    /// <example>
    ///     <code>
    ///     // An open voxel adjacent to a 0.1 flap curtain: approximately 0.18.
    ///     float face = VoxelPermeability.FaceFactor(1f, 0.1f);
    ///     </code>
    /// </example>
    public static float FaceFactor(float a, float b)
    {
        if (a == Open && b == Open)
            return Open;

        // The reciprocal form cannot underflow, but a * b can underflow for two small normal inputs. Addition commutes
        // in IEEE arithmetic, so the two argument orders round the same. Each reciprocal is at least 1, so the
        // result is at most 1.
        return 2f / (1f / a + 1f / b);
    }

    internal static void ThrowIfInvalid(float value, string parameterName)
    {
        if (!IsValid(value))
        {
            throw new ArgumentOutOfRangeException(
                parameterName,
                value,
                "A permeability must be a normal float greater than 0 and at most 1.");
        }
    }
}