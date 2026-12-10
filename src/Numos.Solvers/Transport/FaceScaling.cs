namespace Numos.Solvers.Transport;

/// <summary>
///     Selects at compile time if a transport phase scales each face by its face factor.
/// </summary>
/// <remarks>
///     A phase gets the policy as a struct type argument, so the JIT compiles one copy for each policy. In the
///     <see cref="OpenFaces" /> copy, the JIT removes each <see cref="IsRestricted" /> branch, so a chunk without
///     restricted faces runs the unscaled arithmetic and does no per-face test. In the same way, only the
///     <see cref="OccupiedFaces" /> and <see cref="OccupiedRestrictedFaces" /> copies keep the
///     <see cref="IsOccupied" /> branches.
/// </remarks>
internal interface IFaceScaling
{
    /// <summary>
    ///     Gets <see langword="true" /> if the phase reads face factors.
    /// </summary>
    static abstract bool IsRestricted { get; }

    /// <summary>
    ///     Gets <see langword="true" /> if the phase also scales each face by its open fraction and each source by
    ///     <c>V / V_i</c>.
    /// </summary>
    static abstract bool IsOccupied { get; }
}

/// <summary>
///     The policy for a chunk with all faces open.
/// </summary>
internal readonly struct OpenFaces : IFaceScaling
{
    public static bool IsRestricted => false;

    public static bool IsOccupied => false;
}

/// <summary>
///     The policy for a chunk with <see cref="Numos.API.AtmosSolverChunk.HasRestrictedFaces" />.
/// </summary>
internal readonly struct RestrictedFaces : IFaceScaling
{
    public static bool IsRestricted => true;

    public static bool IsOccupied => false;
}

/// <summary>
///     The policy for a chunk with occupied volume. The species diffusion gather and the Euler sweep take
///     <see cref="OccupiedRestrictedFaces" /> in its place when the chunk also has restricted faces.
/// </summary>
/// <remarks>
///     In the gather, the face scale is the open fraction alone. <see cref="TransportPhysics.EffectiveFaceFactor" />
///     gives exactly 1 for <c>k = 1</c>, so this gives the bits of <see cref="OccupiedRestrictedFaces" /> with each
///     face factor at 1.
/// </remarks>
internal readonly struct OccupiedFaces : IFaceScaling
{
    public static bool IsRestricted => false;

    public static bool IsOccupied => true;
}

/// <summary>
///     The policy for a chunk with occupied volume and
///     <see cref="Numos.API.AtmosSolverChunk.HasRestrictedFaces" />.
/// </summary>
internal readonly struct OccupiedRestrictedFaces : IFaceScaling
{
    public static bool IsRestricted => true;

    public static bool IsOccupied => true;
}
