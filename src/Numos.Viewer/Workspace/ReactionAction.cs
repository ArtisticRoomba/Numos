using Numos.API;
using Numos.Workbench;

namespace Numos.Viewer.Workspace;

internal abstract record ReactionAction
{
    internal sealed record Remove(int Id, ReactionDefinition Definition, (int? BranchId, long Revision) Context) : ReactionAction;
    internal sealed record Clear(GasMixtureId Id) : ReactionAction;
    internal sealed record Release(GasMixtureId Id) : ReactionAction;

    internal bool IsCurrent(IReadOnlyList<ReactionDefinition> reactions, IReadOnlyList<WorkbenchMixtureFrame> mixtures)
    {
        return this switch
        {
            Remove remove => (uint)remove.Id < (uint)reactions.Count && remove.Definition.Equals(reactions[remove.Id]),
            Clear clear => mixtures.Any(m => m.Id == clear.Id && m.TotalMoles > 0f),
            Release release => mixtures.Any(m => m.Id == release.Id),
            _ => false
        };
    }
}
