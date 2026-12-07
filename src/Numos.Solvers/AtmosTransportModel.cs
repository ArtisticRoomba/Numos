namespace Numos.Solvers;

/// <summary>
///     Names the two sets of <c>Numos.Solvers</c> stages that move gas between voxels.
/// </summary>
/// <remarks>
///     <para>
///         The model is not stored anywhere on its own. It is implied by which stages the world's solver pipeline
///         holds. The world records that stage list and a checkpoint restore adopts it, so a restored world runs the
///         model it was captured with. <see cref="NumosLayouts.DetectTransportModel" /> reads it back from a stage
///         list.
///     </para>
///     <para>
///         Both models share <c>vacuum-cleanup</c>, <c>explicit-gas-transport</c>, <c>thermodynamics</c>,
///         <c>explicit-thermal-transport</c>, <c>thermal-boundary</c>, and <c>gas-reactions</c>. They differ only in
///         the stages that carry bulk flow within and between chunks.
///     </para>
///     <para>
///         Only <c>euler-flow</c> reads and writes momentum, which it keeps in its own chunk fields. The legacy stages
///         leave those fields untouched and do not move momentum with the gas. After a switch to legacy, the stored
///         momentum stays in its voxels, and a switch back to Euler resumes from it.
///     </para>
/// </remarks>
public enum AtmosTransportModel
{
    /// <summary>
    ///     Pressure-relaxation transport: <c>advection</c> inside each chunk and <c>boundary-flow</c> across chunk
    ///     faces, with species diffusion folded into <c>advection</c>. Kept as a selectable alternative. A new world
    ///     does not run it. <see cref="NumosLayouts.Legacy" /> holds its stages.
    /// </summary>
    Legacy = 0,

    /// <summary>
    ///     Compressible Euler transport, the default: one <c>euler-flow</c> stage solves the gas dynamics (density,
    ///     momentum, and energy) for every awake chunk with CFL substeps. Configured through
    ///     <see cref="Numos.Solvers.Euler.EulerFlowConfig" />. <see cref="NumosLayouts.Euler" /> holds its stages.
    /// </summary>
    Euler = 1
}
