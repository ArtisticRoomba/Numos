namespace Numos.Solvers.Transport;

/// <summary>
///     Selects at compile time whether a transport phase scales each face by its face factor.
/// </summary>
/// <remarks>
///     A phase takes the policy as a struct type argument, so the JIT compiles one copy per policy. In the
///     <see cref="OpenFaces" /> copy every <see cref="IsRestricted" /> branch folds away, so a chunk without restricted
///     faces runs the unscaled arithmetic and pays no per-face test.
/// </remarks>
internal interface IFaceScaling
{
    /// <summary>
    ///     Gets whether the phase reads face factors.
    /// </summary>
    static abstract bool IsRestricted { get; }
}

/// <summary>
///     The policy for a chunk whose every face is open.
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
