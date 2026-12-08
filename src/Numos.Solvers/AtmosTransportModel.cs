namespace Numos.Solvers;

/// <summary>
///     Names the two sets of <c>Numos.Solvers</c> stages that move gas between voxels.
/// </summary>
/// <remarks>
///     <para>
///         Numos does not keep the model as a separate value. The stages in the world's solver pipeline set the
///         model. The world records that stage list, and a checkpoint restore uses it again, so a restored world runs
///         the model of its checkpoint. <see cref="NumosLayouts.DetectTransportModel" /> reads the model from a stage
///         list.
///     </para>
///     <para>
///         Both models share <c>vacuum-cleanup</c>, <c>explicit-gas-transport</c>, <c>thermodynamics</c>,
///         <c>explicit-thermal-transport</c>, <c>thermal-boundary</c>, and <c>gas-reactions</c>. They differ only in
///         the stages that carry bulk flow within and between chunks.
///     </para>
///     <para>
///         Only <c>euler-flow</c> reads and writes momentum, which it keeps in its own chunk fields. The legacy stages
///         do not change those fields and do not move momentum with the gas. After a change to legacy, the stored
///         momentum stays in its voxels, and after a change to Euler, <c>euler-flow</c> continues from it.
///     </para>
/// </remarks>
public enum AtmosTransportModel
{
    /// <summary>
    ///     Pressure-relaxation transport: <c>advection</c> inside each chunk and <c>boundary-flow</c> across chunk
    ///     faces, with species diffusion folded into <c>advection</c>. A new world runs it only when the host gives it
    ///     this layout. <see cref="NumosLayouts.Legacy" /> holds its stages.
    /// </summary>
    Legacy = 0,

    /// <summary>
    ///     Compressible Euler transport, the default: one <c>euler-flow</c> stage solves the gas dynamics (density,
    ///     momentum, and energy) for every awake chunk with CFL substeps.
    ///     <see cref="Numos.Solvers.Euler.EulerFlowConfig" /> holds its settings.
    ///     <see cref="NumosLayouts.Euler" /> holds its stages.
    /// </summary>
    Euler = 1
}
