namespace Numos.Solvers.Transport;

/// <summary>
///     Selects at compile time if a transport phase scales each face by its face factor.
/// </summary>
/// <remarks>
///     A phase gets the policy as a struct type argument, so the JIT compiles one copy for each policy. In the
///     <see cref="OpenFaces" /> copy, the JIT removes each <see cref="IsRestricted" /> branch, so a chunk without
///     restricted faces runs the unscaled arithmetic and does no per-face test.
/// </remarks>
internal interface IFaceScaling
{
    /// <summary>
    ///     Gets <see langword="true" /> if the phase reads face factors.
    /// </summary>
    static abstract bool IsRestricted { get; }
}

/// <summary>
///     The policy for a chunk with all faces open.
/// </summary>
internal readonly struct OpenFaces : IFaceScaling
{
    public static bool IsRestricted => false;
}

/// <summary>
///     The policy for a chunk with <see cref="Numos.API.AtmosSolverChunk.HasRestrictedFaces" />.
/// </summary>
internal readonly struct RestrictedFaces : IFaceScaling
{
    public static bool IsRestricted => true;
}
