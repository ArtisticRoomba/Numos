using Numos.CoreSim;

namespace Numos.Workbench;

/// <summary>
///     One named edit to an <see cref="AtmosConfig" />, for <see cref="AtmosConfigEditor.Apply" /> and
///     <see cref="WorkbenchSession.ApplyConfigEdits" />.
/// </summary>
/// <remarks>
///     A factory checks only that its names are not blank. The key, the member, and the value are checked when the
///     edit runs, with the rules of the <see cref="AtmosConfigEditor" /> method of the same name.
/// </remarks>
public sealed class WorkbenchConfigEdit
{
    private readonly Action<AtmosConfig> _apply;

    private WorkbenchConfigEdit(string description, Action<AtmosConfig> apply)
    {
        Description = description;
        _apply = apply;
    }

    /// <summary>
    ///     Gets what the edit does, such as <c>set VoxelVolume</c>, for logs and error messages.
    /// </summary>
    public string Description { get; }

    /// <summary>
    ///     Creates an edit that runs <see cref="AtmosConfigEditor.SetAtmosConfigMember" />.
    /// </summary>
    /// <param name="member">The <see cref="AtmosConfig" /> member name as declared.</param>
    /// <param name="value">The value as invariant text.</param>
    public static WorkbenchConfigEdit SetAtmosConfigMember(string member, string? value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(member);
        return new WorkbenchConfigEdit(
            $"set {member}",
            config => AtmosConfigEditor.SetAtmosConfigMember(config, member, value));
    }

    /// <summary>
    ///     Creates an edit that runs <see cref="AtmosConfigEditor.SetSolverConfigurationMember" />.
    /// </summary>
    /// <param name="key">The solver configuration key.</param>
    /// <param name="member">The member name as declared.</param>
    /// <param name="value">The value as invariant text.</param>
    public static WorkbenchConfigEdit SetSolverConfigurationMember(string key, string member, string? value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(member);
        return new WorkbenchConfigEdit(
            $"set {member} of {key}",
            config => AtmosConfigEditor.SetSolverConfigurationMember(config, key, member, value));
    }

    /// <summary>
    ///     Creates an edit that runs <see cref="AtmosConfigEditor.AddGasComponent" />.
    /// </summary>
    /// <param name="gasId">The registered gas id.</param>
    /// <param name="key">The gas component key.</param>
    public static WorkbenchConfigEdit AddGasComponent(int gasId, string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return new WorkbenchConfigEdit(
            $"add {key} to gas {gasId}",
            config => AtmosConfigEditor.AddGasComponent(config, gasId, key));
    }

    /// <summary>
    ///     Creates an edit that runs <see cref="AtmosConfigEditor.SetGasComponentMember" />.
    /// </summary>
    /// <param name="gasId">The registered gas id.</param>
    /// <param name="key">The gas component key.</param>
    /// <param name="member">The member name as declared.</param>
    /// <param name="value">The value as invariant text.</param>
    public static WorkbenchConfigEdit SetGasComponentMember(int gasId, string key, string member, string? value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(member);
        return new WorkbenchConfigEdit(
            $"set {member} of {key} on gas {gasId}",
            config => AtmosConfigEditor.SetGasComponentMember(config, gasId, key, member, value));
    }

    /// <summary>
    ///     Creates an edit that runs <see cref="AtmosConfigEditor.RemoveGasComponent" />.
    /// </summary>
    /// <param name="gasId">The registered gas id.</param>
    /// <param name="key">The gas component key.</param>
    /// <remarks>
    ///     A gas without the component is not an error, so the edit then changes nothing.
    /// </remarks>
    public static WorkbenchConfigEdit RemoveGasComponent(int gasId, string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return new WorkbenchConfigEdit(
            $"remove {key} from gas {gasId}",
            config => AtmosConfigEditor.RemoveGasComponent(config, gasId, key));
    }

    internal void ApplyTo(AtmosConfig config)
    {
        _apply(config);
    }

    /// <inheritdoc />
    public override string ToString()
    {
        return Description;
    }
}
