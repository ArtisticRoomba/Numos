using JetBrains.Annotations;

namespace Numos.API;

/// <summary>
///     Declares a <see langword="partial" /> struct as a chunk component: a group of chunk fields that has a name. The
///     <c>Numos.API</c> source generator registers these fields and supplies them as one view.
/// </summary>
/// <remarks>
///     <para>
///         The struct is a schema. Numos does not store an array of it. Each instance field becomes one
///         <see cref="ChunkField{T}" />, with the key <c>{key}/{wire name}</c>. The wire name is the field name, or
///         the name that you give to <c>[NumosSerialize("...")]</c>. Each instance field must have one of two marks:
///     </para>
///     <list type="bullet">
///         <item>
///             <description>
///                 <c>[NumosSerialize]</c> makes a saved field. Replay files, checkpoints, and hashes include it.
///                 The replay file writer can encode only specific element types. For these types, see
///                 <see cref="AtmosWorldReplayArchive.UnsupportedFeatures" />.
///             </description>
///         </item>
///         <item>
///             <description>
///                 <c>[NumosScratch]</c> makes a transient field. A restore clears it, and Numos does not save it. Its
///                 element type must be unmanaged.
///             </description>
///         </item>
///     </list>
///     <para>
///         A field holds one value for each voxel. With <see cref="PerChunkAttribute" />, it holds a specified number
///         of values for each chunk. An instance field with no mark causes a build warning, and the generator does not
///         include it. A static field, a property, or a field with <c>[NumosIgnore]</c> cannot be a component field.
///     </para>
///     <para>
///         The generator adds two nested types to the struct. <c>Fields</c> holds one <see cref="ChunkField{T}" />
///         property for each field, for host code and for <see cref="AtmosSolverChunk.Get{T}" />. <c>View</c> is a
///         <see langword="ref struct" /> with one <see cref="Span{T}" /> on the storage of each field. No member of
///         the struct can have the name <c>Fields</c> or <c>View</c>.
///     </para>
///     <para>
///         For a struct with the name <c>Fire</c>, the generator also adds the extension members
///         <c>chunk.GetFire()</c>, <c>chunk.TryGetFire(out Fire.View view)</c>, <c>chunk.HasFire</c>, and
///         <c>chunks.WithFire()</c> on <see cref="AtmosSolverChunks" />. <see cref="AtmosSolverGasMixturePage" /> gets
///         the first three. <c>GetFire</c> makes the storage that the chunk does not have. <c>TryGetFire</c> and
///         <c>HasFire</c> return <see langword="false" /> when the chunk does not have the component, and make no saved
///         storage.
///     </para>
///     <para>
///         A module initializer registers the fields when the assembly loads. A field that
///         <see cref="ChunkField{T}.Register" /> registers with the same key and definition is the same field.
///     </para>
/// </remarks>
/// <example>
///     <code>
///     [ChunkComponent("my-mod/fire", ClearOnVacuum = true)]
///     public partial struct Fire
///     {
///         [NumosSerialize] public float Exposure;          // my-mod/fire/Exposure, per voxel, saved
///         [NumosSerialize, PerChunk] public int BurnCount; // my-mod/fire/BurnCount, one per chunk, saved
///         [NumosScratch] public float Heat;                // my-mod/fire/Heat, per voxel, cleared on restore
///     }
///
///     foreach (var (chunk, fire) in context.Chunks(simulation).WithFire())
///     {
///         for (int voxel = 0; voxel &lt; fire.Exposure.Length; voxel++)
///             fire.Exposure[voxel] += fire.Heat[voxel];
///
///         fire.BurnCount[0]++;
///     }
///
///     simulation.SetChunkData(handle, Fire.Fields.BurnCount, 0, 0);
///     </code>
/// </example>
/// <param name="key">
///     The prefix of every field key. Namespace it (for example <c>my-mod/fire</c>), because the field registry is
///     shared by every assembly in the process. Saved keys are a compatibility contract with checkpoints and files. The
///     key must not be blank.
/// </param>
[PublicAPI]
[AttributeUsage(AttributeTargets.Struct, Inherited = false)]
public sealed class ChunkComponentAttribute(string key) : Attribute
{
    /// <summary>
    ///     Gets the prefix of every field key.
    /// </summary>
    public string Key { get; } = key;

    /// <summary>
    ///     Gets or sets whether every field of the component resets to default values when the chunk goes to sleep.
    /// </summary>
    public bool ClearOnSleep { get; set; }

    /// <summary>
    ///     Gets or sets <see langword="true" /> if each field of the component resets to default values when the chunk
    ///     wakes.
    /// </summary>
    /// <remarks>
    ///     A chunk wakes through <see cref="AtmosSimulation.WakeChunk" />, through each gas or temperature write of
    ///     the host, through a stage's <see cref="AtmosSolverChunk.Wake" /> or
    ///     <see cref="AtmosSolverChunk.QueueWake" />, or through a commit that queues a wake. A host wake or a host
    ///     gas or temperature write to an awake chunk also resets the field. A stage can thus keep a timer here
    ///     that starts again at each host write. A stage wake and stage writes only reset the field when the chunk
    ///     wakes.
    /// </remarks>
    public bool ClearOnWake { get; set; }

    /// <summary>
    ///     Gets or sets whether vacuuming resets the values of every field of the component.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         Each of these events resets one voxel's element of each per-voxel field:
    ///     </para>
    ///     <list type="bullet">
    ///         <item>
    ///             <description>
    ///                 The voxel becomes a vacuum, for example through <see cref="AtmosChunkWriter.ClearToVacuum" />.
    ///             </description>
    ///         </item>
    ///         <item>
    ///             <description>
    ///                 A write through <see cref="VoxelGasMixture" /> or <see cref="GasMixture" /> leaves the voxel
    ///                 or the mixture without gas. A temperature or volume write to an empty one counts.
    ///             </description>
    ///         </item>
    ///         <item>
    ///             <description>
    ///                 A <see cref="AtmosSimulation.EditVoxelBox" /> edit with
    ///                 <see cref="AtmosVoxelBoxEdit.ClearGas" /> covers the voxel, even when the same edit adds gas
    ///                 back.
    ///             </description>
    ///         </item>
    ///     </list>
    ///     <para>
    ///         A <see cref="PerChunkAttribute" /> field keeps its values on these events. When a whole chunk
    ///         becomes a vacuum, each field resets, and also a per-chunk field.
    ///     </para>
    /// </remarks>
    public bool ClearOnVacuum { get; set; }

    /// <summary>
    ///     Gets or sets the name in the generated extension members, when it should differ from the struct name.
    /// </summary>
    /// <remarks>
    ///     <c>AccessorName = "Burn"</c> gives <c>GetBurn()</c>, <c>TryGetBurn</c>, <c>HasBurn</c>, and
    ///     <c>WithBurn()</c>. Use it when the default names clash with a member of the chunk view or with another
    ///     accessor in the same namespace.
    /// </remarks>
    public string? AccessorName { get; set; }
}

/// <summary>
///     Gives a field of a <see cref="ChunkComponentAttribute" /> struct a fixed number of values per chunk, in place of
///     one value per voxel.
/// </summary>
/// <remarks>
///     On a mixture page it holds <see cref="Length" /> values per page.
/// </remarks>
[PublicAPI]
[AttributeUsage(AttributeTargets.Field, Inherited = false)]
public sealed class PerChunkAttribute : Attribute
{
    /// <summary>
    ///     Gets or sets the number of values per chunk. The default is 1, and zero is allowed.
    /// </summary>
    public int Length { get; set; } = 1;
}