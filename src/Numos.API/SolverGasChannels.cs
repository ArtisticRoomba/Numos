using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Numos.CoreSim;

namespace Numos.API;

/// <summary>
///     Gas channel reads shared by the solver views.
/// </summary>
internal static class SolverGasChannels
{
    internal static ReadOnlySpan<float> Read(AtmosChunk chunk, int gasId)
    {
        int channel = chunk.FindGasChannel(gasId);
        return channel < 0 ? ReadOnlySpan<float>.Empty : chunk.ActiveGases[channel].Moles.AsSpan(0, chunk.VoxelCount);
    }

    // The chunk allocates each channel array with exactly VoxelCount entries, so the span is the whole array. An
    // active channel always has its array, so the span skips the null test of the array conversion.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ReadOnlySpan<float> Column(GasChannel channel)
    {
        float[] moles = channel.Moles;
        return MemoryMarshal.CreateReadOnlySpan(ref MemoryMarshal.GetArrayDataReference(moles), moles.Length);
    }
}
