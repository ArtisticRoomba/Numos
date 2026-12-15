using Magnitudo;

namespace Numos.CoreSim;

/// <summary>
///     Represents a single gas type within an <see cref="AtmosChunk" /> using a Structure of Arrays (SoA) layout.
/// </summary>
/// <remarks>
///     A channel keeps the quantity of one gas for each voxel of a chunk in one continuous array, so reads of adjacent
///     voxels stay in the cache and do not use an object lookup.
/// </remarks>
internal struct GasChannel
{
    /// <summary>
    ///     The ID of the gas type this channel represents.
    /// </summary>
    public int GasId;

    /// <summary>
    ///     The amount of this gas in each voxel of the chunk, in moles (mol).
    /// </summary>
    /// <remarks>
    ///     The declaration has no nullable annotation, but the field is null until <see cref="Initialize" /> runs. Each
    ///     channel allocates its own array, with a length equal to the voxel count of the chunk.
    /// </remarks>
    // TODO Can C# nullable analysis mark Moles as null before Initialize, so code after Initialize does not monitor it
    // manually?
    [ElementQuantity("amount")]
    public Mole[] Moles;

    /// <summary>
    ///     Whether the <see cref="GasChannel" /> has been initialized and is ready for use.
    /// </summary>
    public bool IsInitialized => Moles != null;

    /// <summary>
    ///     Initializes the <see cref="GasChannel" /> with the specified gas ID and voxel count.
    /// </summary>
    /// <param name="gasId">The ID of the gas type this channel represents.</param>
    /// <param name="voxelCount">The number of voxels in the chunk.</param>
    public void Initialize(int gasId, int voxelCount)
    {
        GasId = gasId;
        Moles = new Mole[voxelCount];
    }

    /// <summary>
    ///     Releases the moles array.
    /// </summary>
    public void Release()
    {
        Moles = null!;
    }
}