namespace Numos.Solvers;

/// <summary>
///     Names the two sets of <c>Numos.Solvers</c> stages that move gas between voxels.
/// </summary>
/// <remarks>
///     <para>
///         Numos does not keep the model as a separate value. The stages in the world's solver pipeline set the
///         model, and <see cref="NumosLayouts.DetectTransportModel" /> reads it from a stage list.
///     </para>
///     <para>
///         Both models share <c>vacuum-cleanup</c>, <c>explicit-gas-transport</c>, <c>thermodynamics</c>,
///         <c>explicit-thermal-transport</c>, <c>thermal-boundary</c>, and <c>gas-reactions</c>. They differ only in
///         the stages that carry bulk flow within and between chunks.
///     </para>
///     <para>
///         Only <c>euler-flow</c> calculates momentum changes from gas flow. A vacuum commit clears the voxel's
///         momentum in both models. When the host changes the model from legacy to Euler, <c>euler-flow</c> uses the
///         remaining momentum.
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