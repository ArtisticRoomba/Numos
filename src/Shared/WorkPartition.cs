namespace Numos;

internal static class WorkPartition
{
    // Subtract before division so a partial group at int.MaxValue still fits.
    internal static int DivideRoundUp(int itemCount, int itemSize)
    {
        return itemCount == 0 ? 0 : (itemCount - 1) / itemSize + 1;
    }
}
