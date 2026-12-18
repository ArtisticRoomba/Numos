using Numos.API;
using Numos.Workbench;

namespace Numos.Viewer.Workspace;

internal sealed class MixtureViewportState
{
    internal int Page;
    internal bool Detailed;

    internal int Sync(IReadOnlyList<WorkbenchMixtureFrame> mixtures, GasMixtureId? selected, int pageSize, int pageCount)
    {
        Page = Math.Clamp(Page, 0, Math.Max(0, pageCount - 1));
        if (selected is not { } id)
        {
            Detailed = false;
            return -1;
        }

        int index = LowerBound(mixtures, id.Slot);
        if (index == mixtures.Count || mixtures[index].Id != id)
            return -1;

        Page = id.Slot / pageSize;
        return index;
    }

    internal static int LowerBound(IReadOnlyList<WorkbenchMixtureFrame> mixtures, int slot)
    {
        int lo = 0;
        int hi = mixtures.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (mixtures[mid].Id.Slot < slot)
                lo = mid + 1;
            else
                hi = mid;
        }

        return lo;
    }

    internal static int HitCell(float x, float y, float pitch, int columns, int pageSize)
    {
        if (x < 0 || y < 0 || x >= pitch * columns || y >= pitch * columns)
            return -1;

        int cell = (int)(y / pitch) * columns + (int)(x / pitch);
        return cell < pageSize ? cell : -1;
    }
}
