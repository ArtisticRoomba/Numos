using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using Numos.API;
using Numos.Solvers.Transport;

namespace Numos.Solvers.Euler;

/// <summary>
///     The read buffer that holds the upwind cell of a face.
/// </summary>
internal enum EulerUpwindSide : byte
{
    /// <summary>
    ///     This chunk's read buffer.
    /// </summary>
    Self = 0,

    /// <summary>
    ///     The read buffer of the neighbour across the lower face of the sweep axis.
    /// </summary>
    LowerNeighbor = 1,

    /// <summary>
    ///     The read buffer of the neighbour across the upper face of the sweep axis.
    /// </summary>
    UpperNeighbor = 2
}

/// <summary>
///     The upwind cell of one voxel face for one substep.
/// </summary>
/// <remarks>
///     Species are not stored per face. The sweep keeps the species rate <c>A·Mass/m_upwind</c> of each face in a
///     scratch array, and the cell update multiplies it by each species' moles in the upwind cell of the
///     <em>read</em> buffer. Every species therefore moves in the proportion it has upwind, and
///     <c>Σ_k M_k·G_k = A·G_mass</c> holds to rounding, which is the Larrouturou-consistent transport that keeps mass
///     and moles from drifting apart. The upwind cell of a chunk-boundary face can belong to the neighbouring chunk, so
///     the face identifies the side and the index.
/// </remarks>
internal struct EulerFaceUpwind
{
    /// <summary>
    ///     Which read buffer holds the upwind cell.
    /// </summary>
    public EulerUpwindSide UpwindSide;

    /// <summary>
    ///     Voxel index of the upwind cell in the buffer <see cref="UpwindSide" /> names.
    /// </summary>
    public int UpwindIndex;
}

/// <summary>
///     Counts the repairs that a sweep makes. <see cref="AtmosFlowDiagnostics" /> shows these counts.
/// </summary>
internal struct EulerSweepCounters
{
    public int ClampedVelocity;
    public int NegativeMoles;
    public int NonFiniteCells;
}

/// <summary>
///     One dimensionally split first-order Godunov sweep along a grid axis for one chunk. It reads the read buffer of
///     the chunk (and the read buffers of its active neighbours at chunk faces) and writes each active cell of its
///     write buffer.
/// </summary>
/// <remarks>
///     <para>
///         The sweep divides the work into pencil bundles of lines along the sweep axis. <see cref="SweepBundle" />
///         has the passes of one bundle.
///     </para>
///     <para>
///         A chunk with <see cref="EulerChunkWorkspace.RestrictedFaces" /> or
///         <see cref="EulerChunkWorkspace.GasVolumeScales" /> gets a policy other than <see cref="OpenFaces" /> in
///         <see cref="RunPencils(EulerChunkWorkspace, int, int, int, Second, SquareMetre, TransportConfig)" />. It
///         calculates its faces in <see cref="SolveScaledFace" />, one at a time, because a face that is not fully
///         open gives its two cells different normal momentum rates. An occupied chunk without restricted faces is
///         the exception. Its faces have no wall part, so <see cref="SolveRun{TFaces}" /> scales the open flux and
///         adds each side's pressure lane by lane, with the bits of <see cref="SolveScaledFace" />. The species and
///         cell passes keep their vector kernels. The cell update reads the upper cell's rate from
///         <see cref="EulerCellRun.FaceNormalUpper" />.
///     </para>
///     <para>
///         The two chunks calculate a face shared with an active neighbouring chunk from the same inputs. Each side
///         projects the same two <see cref="EulerCellState" />s (its own from its read buffer, the other from the read
///         buffer of the neighbour, not calculated again from the channels of the neighbour). Then it calls
///         <see cref="HllcFlux.Solve" /> with the lower-coordinate cell on the left. The two calculations give the same
///         bits, and each side applies its own <c>F_right − F_left</c>. This makes a two-chunk run bitwise equal to the
///         same tube in one chunk. A face into a chunk that is not active this sweep is a wall. The sweep sets a wake
///         request for that chunk only when <see cref="WakesNeighbor" /> is true for the face. A wall is accurate while
///         the neighbour is at rest at the same pressure. Then the wall flux is <c>p</c>, the same as the internal flux
///         of a gas at rest, and the mass flux is zero in the two cases.
///     </para>
///     <para>
///         The result does not change with the pencil order or the worker count, because of three conditions. Each face
///         rate reads only read buffers, which no sweep writes. Mixture sums add the gases in the order of the
///         workspace gas list. No code uses <see cref="MathF.FusedMultiplyAdd" /> or other platform-dependent rounding.
///     </para>
/// </remarks>
internal static class EulerSweep
{
    /// <summary>
    ///     Per-worker scratch for <see cref="SweepBundle" />.
    /// </summary>
    [ThreadStatic]
    private static BundleScratch? t_scratch;

    /// <summary>
    ///     Number of pencil bundles an axis sweep of a chunk is made of: z-slabs for X and Y, y-sheets for Z.
    /// </summary>
    internal static int PencilCount(TransportChunk chunk, int axis)
    {
        return axis switch
        {
            0 or 1 => chunk.Depth,
            _ => chunk.Height
        };
    }

    /// <summary>
    ///     Sweeps a contiguous range of one chunk's pencils, in ascending pencil order, writing each pencil's
    ///     signal speed and repair counts into the workspace's per-pencil slots.
    /// </summary>
    /// <param name="workspace">The chunk's bound and gathered workspace.</param>
    /// <param name="axis">0 for X, 1 for Y, 2 for Z.</param>
    /// <param name="firstPencil">The first pencil of the range.</param>
    /// <param name="pencilCount">How many pencils to sweep.</param>
    /// <param name="timeStep">The substep length.</param>
    /// <param name="faceArea">Area of one voxel face, <c>Δx²</c>.</param>
    /// <param name="config">The tick's configuration snapshot.</param>
    /// <remarks>
    ///     Both parallel schedules call this: a whole chunk is the range <c>[0, PencilCount)</c> and a tile is a
    ///     sub-range. No pencil writes another pencil's cells or slots, so how a chunk's range is split cannot
    ///     change any bit.
    /// </remarks>
    internal static void RunPencils(
        EulerChunkWorkspace workspace, int axis, int firstPencil, int pencilCount,
        Second timeStep, SquareMetre faceArea, TransportConfig config)
    {
        bool occupied = workspace.GasVolumeScales != null;
        if (workspace.RestrictedFaces)
        {
            if (occupied)
            {
                RunPencils<OccupiedRestrictedFaces>(workspace, axis, firstPencil, pencilCount, timeStep, faceArea, config);
            }
            else
            {
                RunPencils<RestrictedFaces>(workspace, axis, firstPencil, pencilCount, timeStep, faceArea, config);
            }
        }
        else if (occupied)
        {
            RunPencils<OccupiedFaces>(workspace, axis, firstPencil, pencilCount, timeStep, faceArea, config);
        }
        else
        {
            RunPencils<OpenFaces>(workspace, axis, firstPencil, pencilCount, timeStep, faceArea, config);
        }
    }

    /// <typeparam name="TFaces">
    ///     The chunk's policy: <see cref="IFaceScaling.IsRestricted" /> for
    ///     <see cref="EulerChunkWorkspace.RestrictedFaces" /> and <see cref="IFaceScaling.IsOccupied" /> for
    ///     <see cref="EulerChunkWorkspace.GasVolumeScales" />. The <see cref="OpenFaces" /> copy of the sweep does no
    ///     per-face test for either.
    /// </typeparam>
    /// <inheritdoc cref="RunPencils(EulerChunkWorkspace, int, int, int, Second, SquareMetre, TransportConfig)" />
    private static void RunPencils<TFaces>(
        EulerChunkWorkspace workspace, int axis, int firstPencil, int pencilCount,
        Second timeStep, SquareMetre faceArea, TransportConfig config)
        where TFaces : struct, IFaceScaling
    {
        var scratch = t_scratch ??= new BundleScratch();
        bool[] planeHasAir = axis == 2 ? workspace.XZPlaneHasAir : workspace.XYPlaneHasAir;
        for (int pencil = firstPencil; pencil < firstPencil + pencilCount; pencil++)
        {
            workspace.PencilCounters[pencil] = default;
            // Only a local air cell can request a wake. The reduction still reads every pencil's slots.
            if (!planeHasAir[pencil])
            {
                workspace.PencilSignalSpeed[pencil] = 0f;
                continue;
            }

            workspace.PencilSignalSpeed[pencil] = SweepBundle<TFaces>(
                workspace,
                axis,
                pencil,
                timeStep,
                faceArea,
                config,
                scratch,
                ref workspace.PencilCounters[pencil]);
        }
    }

    /// <summary>
    ///     Sweeps one pencil bundle and returns the fastest signal speed among the cells it wrote.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         An X or Y bundle is one z-slab, and a Z bundle is one y-sheet. The bundle runs in three passes. The
    ///         first pass calculates each face flux one time, into a scratch array. The second pass updates the species
    ///         of each air cell, one gas at a time, and calculates the mixture sums. The third pass updates momentum
    ///         and energy and calculates the primitive state again. The air spans from <see cref="AirSpans" /> use
    ///         <see cref="HllcFluxVector" /> and <see cref="EulerCellKernel" />, with the bits of the scalar path.
    ///     </para>
    ///     <para>
    ///         Face <c>(march, line)</c> is between positions <c>march − 1</c> and <c>march</c> of its line, so the
    ///         bundle has <c>marchCount + 1</c> rows of faces. The same loop calculates the trailing wall faces and the
    ///         interior faces. Cell <c>(march, line)</c> has the faces at <c>march</c> and <c>march + 1</c>.
    ///     </para>
    ///     <para>
    ///         The scratch arrays use the position in the bundle as the index, not the voxel index. In a Y or Z bundle,
    ///         the index is <c>march · lineCount + line</c>. An X bundle is line-major, with
    ///         <c>line · marchCount + march</c> for cells and <c>line · (marchCount + 1) + march</c> for faces. Only
    ///         the first and last face of a line can identify a neighbor chunk. The other faces identify one of their
    ///         own two cells.
    ///     </para>
    /// </remarks>
    /// <inheritdoc cref="RunPencils{TFaces}" path="/typeparam" />
    private static MetrePerSecond SweepBundle<TFaces>(
        EulerChunkWorkspace workspace, int axis, int bundle, Second timeStep, SquareMetre faceArea,
        TransportConfig config, BundleScratch scratch, ref EulerSweepCounters counters)
        where TFaces : struct, IFaceScaling
    {
        var chunk = workspace.Chunk;
        int width = chunk.Width;
        int height = chunk.Height;
        int baseIndex;
        int marchStride;
        int marchCount;
        int lineStride;
        int lineCount;
        switch (axis)
        {
            case 0:
                baseIndex = bundle * width * height;
                marchStride = 1;
                marchCount = width;
                lineStride = width;
                lineCount = height;
                break;
            case 1:
                baseIndex = bundle * width * height;
                marchStride = width;
                marchCount = height;
                lineStride = 1;
                lineCount = width;
                break;
            default:
                baseIndex = bundle * width;
                marchStride = width * height;
                marchCount = chunk.Depth;
                lineStride = 1;
                lineCount = width;
                break;
        }

        // A run is a stretch of cells that is contiguous in voxel memory: a line for X, a march row for Y and Z.
        // The scratch is laid out run by run, so a run is contiguous there too.
        bool alongMarch = axis == 0;
        int runLength = alongMarch ? marchCount : lineCount;
        int runCount = alongMarch ? lineCount : marchCount;
        int runVoxelStride = alongMarch ? lineStride : marchStride;
        int runFaceStride = alongMarch ? marchCount + 1 : lineCount;
        int aheadOffset = alongMarch ? 1 : lineCount;

        int cellCount = marchCount * lineCount;
        int faceCount = (marchCount + 1) * lineCount;
        scratch.EnsureCapacity(faceCount, cellCount);
        PerSecond[] faceRate = scratch.FaceSpeciesRate;
        int[] upperMask = scratch.FaceUpperMask;
        int[] fixupFaces = scratch.FixupFaces;
        EulerFaceUpwind[] faceUpwind = scratch.FaceUpwind;
        int[] airRunLength = workspace.AirRunLength;

        var settings = config.EulerFlow;
        var read = workspace.Read;

        int innerRunCount = alongMarch ? lineCount : marchCount - 1;
        int innerRunLength = alongMarch ? marchCount - 1 : lineCount;

        // The vector kernel calculates the internal faces that have their two cells in one stretch of air, and the loop
        // sets a flag for each of them. A stretch shorter than a vector runs through the spill buffer. The code
        // calculates all other faces one at a time. A chunk with restricted faces calculates each face one at a time,
        // because the vector kernel has no wall part.
        bool vectorFaces = !TFaces.IsRestricted && HllcFluxVector.Enabled && !settings.AllMachCorrection;
        bool[] vectorFace = scratch.VectorFace;
        Array.Clear(vectorFace, 0, faceCount);
        if (vectorFaces)
        {
            for (int run = 0; run < innerRunCount; run++)
            {
                int firstLower = baseIndex + run * runVoxelStride;
                int firstFace = FirstInnerFace(run, runFaceStride, aheadOffset);
                var spans = new AirSpans(airRunLength, firstLower, firstLower + marchStride, innerRunLength);
                while (spans.MoveNext())
                {
                    int lower = firstLower + spans.Start;
                    int face = firstFace + spans.Start;
                    SolveRun<TFaces>(
                        scratch,
                        read,
                        axis,
                        alongMarch,
                        lower,
                        read,
                        lower + marchStride,
                        spans.Length,
                        face,
                        faceArea,
                        workspace.GasVolumeScales,
                        workspace.GasVolumeScales);

                    Array.Fill(vectorFace, true, face, spans.Length);
                }
            }
        }

        // The faces on the chunk boundary of a Y or Z bundle are one contiguous row each, so a row whose cells and
        // neighbour cells are all full open air goes through the vector kernel too.
        int lowerNeighborFirst = 0;
        int upperNeighborFirst = 0;
        int upperSelfFirst = baseIndex + (marchCount - 1) * marchStride;
        bool lowerEdgeDone = vectorFaces &&
                             !alongMarch &&
                             SolveEdgeRow<TFaces>(
                                 workspace,
                                 read,
                                 scratch,
                                 axis,
                                 baseIndex,
                                 lineCount,
                                 0,
                                 faceArea,
                                 out lowerNeighborFirst);

        bool upperEdgeDone = vectorFaces &&
                             !alongMarch &&
                             SolveEdgeRow<TFaces>(
                                 workspace,
                                 read,
                                 scratch,
                                 axis,
                                 upperSelfFirst,
                                 lineCount,
                                 marchCount,
                                 faceArea,
                                 out upperNeighborFirst);

        SolveScalarFaces<TFaces>(
            workspace,
            read,
            scratch,
            axis,
            faceArea,
            settings,
            baseIndex,
            marchStride,
            marchCount,
            lineStride,
            lineCount,
            alongMarch,
            runFaceStride,
            lowerEdgeDone,
            upperEdgeDone);

        // The faces that can name a neighbour chunk are the first and last face of every line. They go to the
        // scalar fix-up list, as does any interior face whose upwind cell is not one of its own two cells.
        // Every other face gets a mask that picks its lower or upper cell. An edge row that the vector kernel
        // solved is the exception: the species pass reads both of its cell rows with vector loads instead.
        bool edgeRows = EulerSpeciesKernel.EdgeRowsEnabled && lineCount >= Vector<float>.Count;
        bool lowerEdgeRow = lowerEdgeDone && edgeRows;
        bool upperEdgeRow = upperEdgeDone && edgeRows;
        int fixupCount = 0;
        if (alongMarch)
        {
            for (int line = 0; line < lineCount; line++)
            {
                fixupFaces[fixupCount++] = line * runFaceStride;
                fixupFaces[fixupCount++] = line * runFaceStride + marchCount;
            }
        }
        else
        {
            for (int line = 0; line < lineCount; line++)
            {
                if (!lowerEdgeRow)
                    fixupFaces[fixupCount++] = line;

                if (!upperEdgeRow)
                    fixupFaces[fixupCount++] = marchCount * lineCount + line;
            }
        }

        for (int run = 0; run < innerRunCount; run++)
        {
            int firstFace = FirstInnerFace(run, runFaceStride, aheadOffset);
            int firstLower = baseIndex + run * runVoxelStride;
            for (int i = 0; i < innerRunLength; i++)
            {
                // The vector kernel set the mask of its faces and wrote no upwind cell for them.
                if (vectorFace[firstFace + i])
                    continue;

                ref readonly var upwind = ref faceUpwind[firstFace + i];
                int lower = firstLower + i;
                bool own = upwind.UpwindSide == EulerUpwindSide.Self;
                if (own && upwind.UpwindIndex == lower)
                {
                    upperMask[firstFace + i] = 0;
                }
                else if (own && upwind.UpwindIndex == lower + marchStride)
                {
                    upperMask[firstFace + i] = -1;
                }
                else
                {
                    upperMask[firstFace + i] = 0;
                    fixupFaces[fixupCount++] = firstFace + i;
                }
            }
        }

        Array.Clear(scratch.NonFiniteSpecies, 0, cellCount);
        Array.Clear(scratch.Mass, 0, cellCount);
        Array.Clear(scratch.TotalMoles, 0, cellCount);
        Array.Clear(scratch.HeatCapacity, 0, cellCount);

        // Every gas an upwind neighbour cell can hold is in this list (the tick thread merged the axis
        // neighbours' lists before the sweep), so a null upwind row is a gas that side does not have.
        var lowerNeighbor = workspace.NeighborWorkspaces[2 * axis];
        var upperNeighbor = workspace.NeighborWorkspaces[2 * axis + 1];
        int gasCount = workspace.GasCount;
        EulerSpeciesPass[] passes = scratch.Passes(gasCount);
        for (int present = 0; present < gasCount; present++)
        {
            int gasId = workspace.GasIds[present];
            Mole[] source = read.Species[gasId]!;
            Mole[]? lowerRows = NeighborRow(lowerNeighbor, gasId);
            Mole[]? upperRows = NeighborRow(upperNeighbor, gasId);
            MolePerSecond[] faceFlux = scratch.FluxOf(present, faceCount);
            passes[present] = new EulerSpeciesPass(
                source,
                workspace.Write.Species[gasId]!,
                faceFlux,
                scratch.NonFiniteSpecies,
                scratch.Mass,
                scratch.TotalMoles,
                scratch.HeatCapacity,
                timeStep,
                workspace.MolarMass[present],
                workspace.HeatCapacity[present]);

            for (int run = 0; run < innerRunCount; run++)
            {
                int firstFace = FirstInnerFace(run, runFaceStride, aheadOffset);
                EulerSpeciesKernel.FaceFluxRun(
                    faceRate,
                    upperMask,
                    source,
                    faceFlux,
                    firstFace,
                    baseIndex + run * runVoxelStride,
                    marchStride,
                    innerRunLength);
            }

            if (lowerEdgeRow)
            {
                EulerSpeciesKernel.EdgeFluxRow(
                    faceRate,
                    upperMask,
                    true,
                    source,
                    lowerRows,
                    faceFlux,
                    0,
                    baseIndex,
                    lowerNeighborFirst,
                    lineCount);
            }

            if (upperEdgeRow)
            {
                EulerSpeciesKernel.EdgeFluxRow(
                    faceRate,
                    upperMask,
                    false,
                    source,
                    upperRows,
                    faceFlux,
                    marchCount * lineCount,
                    upperSelfFirst,
                    upperNeighborFirst,
                    lineCount);
            }

            for (int k = 0; k < fixupCount; k++)
            {
                int face = fixupFaces[k];
                faceFlux[face] = faceRate[face] * UpwindMoles(in faceUpwind[face], source, lowerRows, upperRows);
            }
        }

        // Cells sum their gases in ascending list order whatever order the passes run in, so the cells of a run
        // take all the gases before the next run starts. The spans do not overlap, so each cell's sums are still
        // zero from the clear above when its span starts. The kernel relies on that.
        for (int run = 0; run < runCount; run++)
        {
            int firstVoxel = baseIndex + run * runVoxelStride;
            int firstCell = run * runLength;
            int firstBehind = run * runFaceStride;
            int firstAhead = firstBehind + aheadOffset;
            var spans = new AirSpans(airRunLength, firstVoxel, firstVoxel, runLength);
            while (spans.MoveNext())
            {
                // The kernel takes any span. Spans shorter than one vector go one cell at a time inside it.
                int start = spans.Start;
                EulerSpeciesKernel.UpdateRunGases(
                    passes,
                    gasCount,
                    firstVoxel + start,
                    firstCell + start,
                    firstBehind + start,
                    firstAhead + start,
                    spans.Length,
                    ref counters.NegativeMoles);
            }
        }

        var cellRun = CreateCellRun<TFaces>(workspace, axis, timeStep, config, scratch);
        MetrePerSecond maxSignalSpeed = 0f;
        for (int run = 0; run < runCount; run++)
        {
            int firstVoxel = baseIndex + run * runVoxelStride;
            int firstCell = run * runLength;
            int firstBehind = run * runFaceStride;
            var spans = new AirSpans(airRunLength, firstVoxel, firstVoxel, runLength);
            while (spans.MoveNext())
            {
                // The kernel takes any span of at least one vector. Shorter spans go one cell at a time.
                int start = spans.Start;
                int end = spans.Start + spans.Length;
                if (EulerCellKernel.Enabled && spans.Length >= EulerCellKernel.Width)
                {
                    EulerCellKernel.UpdateRun(
                        in cellRun,
                        firstVoxel + start,
                        firstCell + start,
                        firstBehind + start,
                        firstBehind + aheadOffset + start,
                        spans.Length,
                        ref counters.ClampedVelocity,
                        ref counters.NonFiniteCells,
                        ref maxSignalSpeed);

                    continue;
                }

                for (int i = start; i < end; i++)
                {
                    MetrePerSecond signalSpeed = EulerCellKernel.UpdateCell(
                        in cellRun,
                        firstVoxel + i,
                        firstCell + i,
                        firstBehind + i,
                        firstBehind + aheadOffset + i,
                        ref counters);

                    maxSignalSpeed = MathF.Max(maxSignalSpeed, signalSpeed);
                }
            }
        }

        return maxSignalSpeed;
    }

    /// <summary>
    ///     Calculates each face of the bundle that the vector kernel and the edge rows did not calculate, one at a
    ///     time: <see cref="SolveFace" /> with <see cref="OpenFaces" />, or <see cref="SolveScaledFace" /> with a
    ///     scaling policy.
    /// </summary>
    /// <remarks>
    ///     The loop is not in <see cref="SweepBundle" />, because the JIT spills registers around each face call in a
    ///     method with that many live values. On a station of 3x3 rooms of 16x16x4 voxels with a leak in one room, that
    ///     adds approximately 0.7% to the instructions for each tick.
    /// </remarks>
    private static void SolveScalarFaces<TFaces>(
        EulerChunkWorkspace workspace, EulerChunkState read, BundleScratch scratch, int axis, SquareMetre faceArea,
        EulerFlowConfig settings, int baseIndex, int marchStride, int marchCount, int lineStride, int lineCount,
        bool alongMarch, int runFaceStride, bool lowerEdgeDone, bool upperEdgeDone)
        where TFaces : struct, IFaceScaling
    {
        bool[] vectorFace = scratch.VectorFace;
        for (int march = 0; march <= marchCount; march++)
        {
            if (march == 0 && lowerEdgeDone || march == marchCount && upperEdgeDone)
                continue;

            int lowerRow = march > 0 ? baseIndex + (march - 1) * marchStride : -1;
            int upperRow = march < marchCount ? baseIndex + march * marchStride : -1;
            for (int line = 0; line < lineCount; line++)
            {
                int face = alongMarch ? line * runFaceStride + march : march * lineCount + line;
                if (vectorFace[face])
                    continue;

                int lowerIndex = lowerRow < 0 ? -1 : lowerRow + line * lineStride;
                int upperIndex = upperRow < 0 ? -1 : upperRow + line * lineStride;
                if (TFaces.IsRestricted || TFaces.IsOccupied)
                {
                    SolveScaledFace<TFaces>(workspace, read, axis, lowerIndex, upperIndex, faceArea, settings, scratch, face);
                }
                else
                {
                    SolveFace(workspace, read, axis, lowerIndex, upperIndex, faceArea, settings, scratch, face);
                }
            }
        }
    }

    /// <summary>
    ///     Scratch index of the first interior face of an inner run, which is the face ahead of the run's first cell.
    /// </summary>
    /// <param name="run">The inner run.</param>
    /// <param name="runFaceStride">Distance between the first faces of consecutive runs.</param>
    /// <param name="aheadOffset">Distance from a cell's face behind to its face ahead.</param>
    private static int FirstInnerFace(int run, int runFaceStride, int aheadOffset)
    {
        return run * runFaceStride + aheadOffset;
    }

    /// <summary>
    ///     The row of one gas in a neighbour's read buffer, or <see langword="null" /> if the neighbour is not
    ///     active or has no row for the gas.
    /// </summary>
    /// <remarks>
    ///     The id comes from this chunk's list and the buffer is a neighbour's, whose row table is only as wide as
    ///     the registry plus the ids it lists itself. An id past its end (a channel restored from a checkpoint with
    ///     an id the registry never saw, listed here via another neighbour) is a gas that buffer holds none of, so
    ///     it reads as a null row rather than as an index fault. A null row reads as zero, the exact value a zero
    ///     row would give.
    /// </remarks>
    private static Mole[]? NeighborRow(EulerChunkWorkspace? neighbor, int gasId)
    {
        if (neighbor == null)
            return null;

        Mole[]?[] table = neighbor.Read.Species;
        return gasId < table.Length ? table[gasId] : null;
    }

    /// <summary>
    ///     Moles of one gas in a face's upwind cell, from the row of the buffer the face names.
    /// </summary>
    private static Mole UpwindMoles(
        in EulerFaceUpwind upwind, Mole[] selfRow, Mole[]? lowerRow, Mole[]? upperRow)
    {
        Mole[]? row = upwind.UpwindSide switch
        {
            EulerUpwindSide.Self => selfRow,
            EulerUpwindSide.LowerNeighbor => lowerRow,
            _ => upperRow
        };

        return row == null ? 0f : row[upwind.UpwindIndex];
    }

    /// <summary>
    ///     Finds the type of the face between a lower-coordinate cell and the next cell along the axis and calculates
    ///     its flux, in the <see cref="OpenFaces" /> copy of the sweep.
    /// </summary>
    /// <param name="workspace">The chunk's workspace, for the face masks and neighbour slots.</param>
    /// <param name="read">The buffer the sweep reads cell states from.</param>
    /// <param name="axis">The sweep axis, which is the face normal.</param>
    /// <param name="lowerIndex">The lower cell, or -1 if it is not in the chunk.</param>
    /// <param name="upperIndex">The upper cell, or -1 if it is not in the chunk.</param>
    /// <param name="faceArea">The area of one voxel face.</param>
    /// <param name="settings">The stage's settings.</param>
    /// <param name="scratch">The worker's scratch, which receives the face's rates and upwind cell.</param>
    /// <param name="face">The index of the face in the scratch face arrays.</param>
    /// <remarks>
    ///     Without scaled faces, all air-to-air faces in the chunk are fully open, so two air cells use one flux. A
    ///     face with one air cell is one-sided and goes to <see cref="SolveOneSided{TFaces}" />, which also scales a
    ///     face into an occupied neighbour. A face with no air cell gets no flux.
    /// </remarks>
    private static void SolveFace(
        EulerChunkWorkspace workspace, EulerChunkState read, int axis,
        int lowerIndex, int upperIndex, SquareMetre faceArea, EulerFlowConfig settings,
        BundleScratch scratch, int face)
    {
        bool lowerAir = lowerIndex >= 0 && workspace.AirMap[lowerIndex];
        bool upperAir = upperIndex >= 0 && workspace.AirMap[upperIndex];
        if (lowerAir && upperAir)
        {
            Debug.Assert(
                EulerFaceTopology.IsOpen(workspace.OpenMask[lowerIndex], 2 * axis + 1) &&
                EulerFaceTopology.IsOpen(workspace.OpenMask[upperIndex], 2 * axis),
                "A chunk without restricted faces opens every face between two of its air voxels.");

            var left = EulerFaceState.FromCell(read, lowerIndex, axis);
            var right = EulerFaceState.FromCell(read, upperIndex, axis);
            HllcFlux.Solve(in left, in right, settings.AllMachCorrection, out var flux);
            Store(in flux, EulerUpwindSide.Self, flux.UpwindIsLeft ? lowerIndex : upperIndex, faceArea, scratch, face);
        }
        else if (lowerAir)
        {
            SolveOneSided<OpenFaces>(workspace, read, axis, lowerIndex, 2 * axis + 1, faceArea, settings, scratch, face);
        }
        else if (upperAir)
        {
            SolveOneSided<OpenFaces>(workspace, read, axis, upperIndex, 2 * axis, faceArea, settings, scratch, face);
        }
        else
        {
            StoreNone(scratch, face);
        }
    }

    /// <summary>
    ///     Finds the type of the face between a lower-coordinate cell and the next cell along the axis and calculates
    ///     its flux, in a copy of the sweep with a policy other than <see cref="OpenFaces" />. The method writes the
    ///     normal momentum rate of the two sides: <see cref="BundleScratch.FaceNormal" /> for the lower cell and
    ///     <see cref="BundleScratch.FaceNormalUpper" /> for the upper cell.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         A face with factor <c>k</c> between cells with open fractions <c>s_a</c> and <c>s_b</c> has the open
    ///         area <c>A_o = (k·o)·A</c>, with <c>o = min(s_a, s_b)</c>. The open area gets the two-sided flux. Mass,
    ///         species, tangential momentum, and energy go across only through it, so the two cells get the same rate.
    ///         Each side <c>i</c> also pushes with the wall flux of its own cell on <c>A_w,i = ((1 − k)·s_i)·A</c>, as
    ///         against a solid voxel, and with its own pressure on the rest of the face.
    ///         <see cref="SideNormalMomentum" /> adds the parts for each side.
    ///     </para>
    ///     <para>
    ///         <c>k = 1</c> and <c>o = 1</c> use the same path as <see cref="SolveFace" />, so a face that neither the
    ///         restriction nor the occupied volume changes gives the bits of an open chunk. <c>k = 0</c> is a wall on
    ///         each side, and the method calculates no open flux. For a one-sided face, the method writes the same rate
    ///         to the two arrays.
    ///     </para>
    /// </remarks>
    /// <inheritdoc cref="SolveFace" path="/param" />
    /// <inheritdoc cref="SolveOneSided{TFaces}" path="/typeparam" />
    private static void SolveScaledFace<TFaces>(
        EulerChunkWorkspace workspace, EulerChunkState read, int axis,
        int lowerIndex, int upperIndex, SquareMetre faceArea, EulerFlowConfig settings,
        BundleScratch scratch, int face)
        where TFaces : struct, IFaceScaling
    {
        bool lowerAir = lowerIndex >= 0 && workspace.AirMap[lowerIndex];
        bool upperAir = upperIndex >= 0 && workspace.AirMap[upperIndex];
        if (lowerAir && upperAir)
        {
            Scalar faceFactor = FaceFactor<TFaces>(workspace, lowerIndex, 2 * axis + 1);
            Scalar lowerScale = CellScale<TFaces>(workspace, lowerIndex);
            Scalar upperScale = CellScale<TFaces>(workspace, upperIndex);
            var left = EulerFaceState.FromCell(read, lowerIndex, axis);
            var right = EulerFaceState.FromCell(read, upperIndex, axis);
            if (faceFactor > 0f)
            {
                HllcFlux.Solve(in left, in right, settings.AllMachCorrection, out var flux);
                Scalar openFraction = MathF.Min(lowerScale, upperScale);
                SquareMetre openArea = faceFactor * openFraction * faceArea;
                Store(
                    in flux,
                    EulerUpwindSide.Self,
                    flux.UpwindIsLeft ? lowerIndex : upperIndex,
                    openArea,
                    scratch,
                    face);

                scratch.FaceNormal[face] = SideNormalMomentum(
                    flux.NormalMomentum,
                    in left,
                    true,
                    faceFactor,
                    lowerScale,
                    openFraction,
                    faceArea,
                    openArea);

                scratch.FaceNormalUpper[face] = SideNormalMomentum(
                    flux.NormalMomentum,
                    in right,
                    false,
                    faceFactor,
                    upperScale,
                    openFraction,
                    faceArea,
                    openArea);
            }
            else
            {
                HllcFlux.SolveWall(in left, true, out var lowerWall);
                HllcFlux.SolveWall(in right, false, out var upperWall);
                StoreNone(scratch, face);
                scratch.FaceUpwind[face].UpwindIndex = lowerIndex;
                scratch.FaceNormal[face] =
                    WallNormalMomentum(lowerWall.NormalMomentum, left.Pressure, lowerScale, faceArea);

                scratch.FaceNormalUpper[face] =
                    WallNormalMomentum(upperWall.NormalMomentum, right.Pressure, upperScale, faceArea);
            }

            return;
        }

        if (lowerAir)
            SolveOneSided<TFaces>(workspace, read, axis, lowerIndex, 2 * axis + 1, faceArea, settings, scratch, face);
        else if (upperAir)
            SolveOneSided<TFaces>(workspace, read, axis, upperIndex, 2 * axis, faceArea, settings, scratch, face);
        else
            StoreNone(scratch, face);

        scratch.FaceNormalUpper[face] = scratch.FaceNormal[face];
    }

    /// <summary>
    ///     Calculates the flux of the face of an air cell when the other side is not an air cell of this chunk: an air
    ///     cell of the neighbouring chunk, a void, or a wall.
    /// </summary>
    /// <typeparam name="TFaces">
    ///     The chunk's policy. A policy with <see cref="IFaceScaling.IsRestricted" /> reads the face factor <c>k</c>
    ///     of the face. A policy with <see cref="IFaceScaling.IsOccupied" /> reads the open fraction <c>s_i</c> of the
    ///     cell from <see cref="EulerChunkWorkspace.GasVolumeScales" />. Other policies use 1 for each.
    /// </typeparam>
    /// <param name="workspace">The chunk's workspace.</param>
    /// <param name="read">This chunk's read buffer.</param>
    /// <param name="axis">The sweep axis.</param>
    /// <param name="cellIndex">The air cell.</param>
    /// <param name="direction">The direction slot of the face, from the side of the cell.</param>
    /// <param name="faceArea">The area of one voxel face.</param>
    /// <param name="settings">The stage's settings.</param>
    /// <param name="scratch">The worker's scratch, which receives the face's rates and upwind cell.</param>
    /// <param name="face">The index of the face in the scratch face arrays.</param>
    /// <remarks>
    ///     <para>
    ///         If a face that gets to this method has an open bit, the face goes out of the chunk into an air voxel of
    ///         a registered neighbour. If that neighbour has a workspace in this sweep, the face is the shared-face
    ///         Riemann problem in the class remarks. The lower global coordinate is on the left in the two chunks. If
    ///         the neighbour has no workspace, the face is a wall for this sweep. The sweep sets a wake request for the
    ///         neighbour when the pressure difference is more than <see cref="EulerFlowConfig.WakePressureDelta" />, or
    ///         when this cell moves normal to the face faster than <see cref="EulerFlowConfig.WakeSpeed" />. The wall
    ///         sends slower movement back, and no gas goes into the neighbour. The neighbour's pressure is its live
    ///         <see cref="AtmosSolverChunk.Pressure" />, which no code writes while the chunk has no workspace. Its
    ///         momentum is zero by invariant.
    ///     </para>
    ///     <para>
    ///         The simulation removes gas that goes into a void cell. The sweep does not update the void cell. A trace
    ///         cell has the vacuum state, so the face is an expansion into vacuum and the trace cell can only receive
    ///         gas.
    ///     </para>
    ///     <para>
    ///         A face into an active neighbour or a void divides by area as in <see cref="SolveScaledFace" />. The open
    ///         fraction takes the neighbour cell's <see cref="EulerChunkWorkspace.GasVolumeScales" />, and a void
    ///         counts as 1. With <see cref="OpenFaces" />, <c>k = 1</c>. The sweep of the neighbour reads the same
    ///         <c>k</c> and <c>o</c> and calculates the same open flux, so the mass, species, and energy that go across
    ///         the chunk face agree bit for bit. Every other face is a wall for all factors, with the rate of
    ///         <see cref="WallNormalMomentum" />.
    ///     </para>
    /// </remarks>
    private static void SolveOneSided<TFaces>(
        EulerChunkWorkspace workspace, EulerChunkState read, int axis,
        int cellIndex, int direction, SquareMetre faceArea, EulerFlowConfig settings,
        BundleScratch scratch, int face)
        where TFaces : struct, IFaceScaling
    {
        bool cellIsLeft = (direction & 1) == 1;
        var cell = EulerFaceState.FromCell(read, cellIndex, axis);
        EulerFaceFlux flux;
        if (EulerFaceTopology.IsOpen(workspace.OpenMask[cellIndex], direction))
        {
            ushort neighborIndex = EulerFaceTopology.NeighborIndexAcrossFace(workspace.Chunk, (ushort)cellIndex, direction);
            var neighbor = workspace.NeighborWorkspaces[direction];
            if (neighbor != null)
            {
                var neighborRead = neighbor.Read;
                var other = EulerFaceState.FromCell(neighborRead, neighborIndex, axis);
                if (cellIsLeft)
                    HllcFlux.Solve(in cell, in other, settings.AllMachCorrection, out flux);
                else
                    HllcFlux.Solve(in other, in cell, settings.AllMachCorrection, out flux);

                var upwindSide = EulerUpwindSide.Self;
                int upwindIndex = cellIndex;
                if (flux.UpwindIsLeft != cellIsLeft)
                {
                    upwindSide = (direction & 1) == 1 ? EulerUpwindSide.UpperNeighbor : EulerUpwindSide.LowerNeighbor;
                    upwindIndex = neighborIndex;
                }

                Scalar[]? neighborScales = neighbor.GasVolumeScales;
                if (TFaces.IsRestricted || TFaces.IsOccupied || neighborScales != null)
                {
                    Scalar cellScale = CellScale<TFaces>(workspace, cellIndex);
                    Scalar openFraction = neighborScales == null
                        ? cellScale
                        : MathF.Min(cellScale, neighborScales[neighborIndex]);

                    StoreScaled(
                        in flux,
                        upwindSide,
                        upwindIndex,
                        in cell,
                        cellIsLeft,
                        FaceFactor<TFaces>(workspace, cellIndex, direction),
                        cellScale,
                        openFraction,
                        faceArea,
                        scratch,
                        face);
                }
                else
                {
                    Store(in flux, upwindSide, upwindIndex, faceArea, scratch, face);
                }

                return;
            }

            Pascal neighborPressure = workspace.NeighborChunks[direction]!.Solver.Pressure[neighborIndex];
            if (WakesNeighbor(
                    cell.NormalVelocity,
                    cell.Pressure - neighborPressure,
                    settings.WakeSpeed,
                    settings.WakePressureDelta))
                workspace.WakeRequests[direction] = true;

            HllcFlux.SolveWall(in cell, cellIsLeft, out flux);
        }
        else if (EulerFaceTopology.IsVoid(workspace.VoidMask[cellIndex], direction))
        {
            if (cellIsLeft)
                HllcFlux.Solve(in cell, default, settings.AllMachCorrection, out flux);
            else
                HllcFlux.Solve(default, in cell, settings.AllMachCorrection, out flux);

            if (TFaces.IsRestricted || TFaces.IsOccupied)
            {
                Scalar cellScale = CellScale<TFaces>(workspace, cellIndex);
                StoreScaled(
                    in flux,
                    EulerUpwindSide.Self,
                    cellIndex,
                    in cell,
                    cellIsLeft,
                    FaceFactor<TFaces>(workspace, cellIndex, direction),
                    cellScale,
                    cellScale,
                    faceArea,
                    scratch,
                    face);

                return;
            }
        }
        else
        {
            HllcFlux.SolveWall(in cell, cellIsLeft, out flux);
        }

        // The wall flux moves only normal momentum, so the other rates are 0 at any area.
        Store(in flux, EulerUpwindSide.Self, cellIndex, faceArea, scratch, face);
        if (TFaces.IsOccupied)
        {
            Scalar cellScale = workspace.GasVolumeScales![cellIndex];
            if (cellScale != 1f)
                scratch.FaceNormal[face] = WallNormalMomentum(flux.NormalMomentum, cell.Pressure, cellScale, faceArea);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Scalar FaceFactor<TFaces>(EulerChunkWorkspace workspace, int cellIndex, int direction)
        where TFaces : struct, IFaceScaling
    {
        return TFaces.IsRestricted ? workspace.FaceFactors[cellIndex * FaceDirections.Count + direction] : 1f;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Scalar CellScale<TFaces>(EulerChunkWorkspace workspace, int cellIndex)
        where TFaces : struct, IFaceScaling
    {
        return TFaces.IsOccupied ? workspace.GasVolumeScales![cellIndex] : 1f;
    }

    /// <summary>
    ///     Whether an open face into a chunk without a workspace asks for that chunk's activation. It does when the
    ///     cell moves normal to the face faster than <paramref name="wakeSpeed" /> or the two sides differ in
    ///     pressure by more than <paramref name="wakeDelta" />.
    /// </summary>
    /// <param name="normalVelocity">The cell's velocity along the face normal.</param>
    /// <param name="pressureDelta">The cell's pressure minus the neighbour's pressure.</param>
    /// <param name="wakeSpeed">The stage's <see cref="EulerFlowConfig.WakeSpeed" />.</param>
    /// <param name="wakeDelta">The stage's <see cref="EulerFlowConfig.WakePressureDelta" />.</param>
    /// <remarks>
    ///     The sweep and the activation pre-pass both call this. The pre-pass passes the live pressure difference.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool WakesNeighbor(
        MetrePerSecond normalVelocity, Pascal pressureDelta, MetrePerSecond wakeSpeed, Pascal wakeDelta)
    {
        return MathF.Abs(normalVelocity) > wakeSpeed || MathF.Abs(pressureDelta) > wakeDelta;
    }

    /// <summary>
    ///     Calculates the row of faces between a chunk-boundary row of a Y or Z bundle and the facing row of the active
    ///     neighbour chunk with <see cref="HllcFluxVector" />, if all faces of the row are open air-to-air faces.
    /// </summary>
    /// <typeparam name="TFaces">
    ///     <see cref="OccupiedFaces" /> for a chunk with <see cref="EulerChunkWorkspace.GasVolumeScales" />, or
    ///     <see cref="OpenFaces" />, which takes the row only when the neighbour has no
    ///     <see cref="EulerChunkWorkspace.GasVolumeScales" />.
    /// </typeparam>
    /// <param name="workspace">The chunk's workspace.</param>
    /// <param name="read">This chunk's read buffer.</param>
    /// <param name="scratch">The worker's scratch.</param>
    /// <param name="axis">The sweep axis, 1 for Y or 2 for Z.</param>
    /// <param name="selfFirst">The voxel index of the first cell of this chunk's boundary row.</param>
    /// <param name="count">The number of faces in the row, which is the chunk width.</param>
    /// <param name="march">0 for the lower boundary of the bundle, or the march count for the upper one.</param>
    /// <param name="faceArea">The area of one voxel face.</param>
    /// <param name="neighborFirst">The voxel index of the first facing cell in the neighbour's read buffer.</param>
    /// <returns>
    ///     <see langword="true" /> if the method calculated the row. If it returns <see langword="false" />,
    ///     <see cref="SolveFace" /> or <see cref="SolveScaledFace" /> calculates each face of the row and also sets the
    ///     wake requests of faces into a neighbour that is not active.
    /// </returns>
    /// <remarks>
    ///     The row uses the path of <see cref="SolveOneSided{TFaces}" /> for an active neighbour. The lower-coordinate
    ///     cell is on the left, the cell of the neighbour is from its read buffer, and the upwind cell on the side of
    ///     the neighbour has a side and an index. The neighbour has a workspace, so this row cannot set a wake request.
    ///     A chunk with <see cref="EulerChunkWorkspace.RestrictedFaces" /> does not call this method, because a face
    ///     of the row can have a wall part.
    ///     <see cref="SolveOneSided{TFaces}" /> writes this chunk's normal momentum rate to both arrays. The row writes
    ///     the neighbour's rate to the array of the neighbour's side instead, which no cell of this chunk reads.
    /// </remarks>
    private static bool SolveEdgeRow<TFaces>(
        EulerChunkWorkspace workspace, EulerChunkState read, BundleScratch scratch, int axis, int selfFirst,
        int count, int march, SquareMetre faceArea, out int neighborFirst)
        where TFaces : struct, IFaceScaling
    {
        neighborFirst = 0;
        var chunk = workspace.Chunk;
        bool lowerBoundary = march == 0;
        int direction = lowerBoundary ? 2 * axis : 2 * axis + 1;
        var neighbor = workspace.NeighborWorkspaces[direction];
        if (neighbor == null || !TFaces.IsOccupied && neighbor.GasVolumeScales != null)
            return false;

        neighborFirst = EulerFaceTopology.NeighborIndexAcrossFace(chunk, (ushort)selfFirst, direction);
        int width = chunk.Width;
        if (workspace.AirRunLength[selfFirst] != width || neighbor.AirRunLength[neighborFirst] != width)
            return false;

        byte[] openMask = workspace.OpenMask;
        for (int i = 0; i < count; i++)
        {
            if (!EulerFaceTopology.IsOpen(openMask[selfFirst + i], direction))
                return false;
        }

        var neighborRead = neighbor.Read;
        int firstFace = march * count;
        if (lowerBoundary)
        {
            SolveRun<TFaces>(
                scratch,
                neighborRead,
                axis,
                false,
                neighborFirst,
                read,
                selfFirst,
                count,
                firstFace,
                faceArea,
                neighbor.GasVolumeScales,
                workspace.GasVolumeScales);
        }
        else
        {
            SolveRun<TFaces>(
                scratch,
                read,
                axis,
                false,
                selfFirst,
                neighborRead,
                neighborFirst,
                count,
                firstFace,
                faceArea,
                workspace.GasVolumeScales,
                neighbor.GasVolumeScales);
        }

        // The species pass finds the upwind cell of an edge face through its side and index.
        int[] upperMask = scratch.FaceUpperMask;
        EulerFaceUpwind[] faceUpwind = scratch.FaceUpwind;
        var neighborSide = lowerBoundary ? EulerUpwindSide.LowerNeighbor : EulerUpwindSide.UpperNeighbor;
        for (int i = 0; i < count; i++)
        {
            // The mask is set where the upwind cell is the higher-coordinate one. That is this chunk's cell on the
            // lower boundary and the neighbour's cell on the upper one.
            bool upwindIsSelf = upperMask[firstFace + i] != 0 == lowerBoundary;
            ref var upwind = ref faceUpwind[firstFace + i];
            upwind.UpwindSide = upwindIsSelf ? EulerUpwindSide.Self : neighborSide;
            upwind.UpwindIndex = upwindIsSelf ? selfFirst + i : neighborFirst + i;
        }

        return true;
    }

    /// <summary>
    ///     Solves a run of faces between air cells with <see cref="HllcFluxVector" /> and stores the rates with the
    ///     bits of <see cref="Store" />, or of <see cref="SolveScaledFace" /> and <see cref="StoreScaled" /> for an
    ///     occupied chunk, into the bundle's per-field face arrays.
    /// </summary>
    /// <typeparam name="TFaces">
    ///     <see cref="OccupiedFaces" /> for a chunk with <see cref="EulerChunkWorkspace.GasVolumeScales" />, or
    ///     <see cref="OpenFaces" />. With <see cref="OccupiedFaces" />, each lane scales its open flux by
    ///     <c>o = min(s_a, s_b)</c> and writes the upper cell's normal momentum rate to
    ///     <see cref="BundleScratch.FaceNormalUpper" />, as <see cref="SideNormalMomentum" /> does for <c>k = 1</c>.
    /// </typeparam>
    /// <param name="scratch">The worker's scratch, holding the staging arrays and the face arrays.</param>
    /// <param name="cells">The read buffer that holds the lower cells.</param>
    /// <param name="axis">The sweep axis.</param>
    /// <param name="alongMarch">Whether the lower and upper cells of the run are neighbours in one voxel row.</param>
    /// <param name="firstLower">Index of the lower cell of the first face in <paramref name="cells" />.</param>
    /// <param name="upperCells">
    ///     The buffer that holds the upper cells. Ignored when <paramref name="alongMarch" /> is set, because the
    ///     upper cell is then the next one in <paramref name="cells" />.
    /// </param>
    /// <param name="upperFirst">Index of the upper cell of the first face in <paramref name="upperCells" />.</param>
    /// <param name="count">Number of faces. Face <c>i</c> has its lower cell at <c>firstLower + i</c>.</param>
    /// <param name="firstFace">Index of the first face in the scratch face arrays.</param>
    /// <param name="faceArea">Area of one voxel face.</param>
    /// <param name="lowerScales">
    ///     The <see cref="EulerChunkWorkspace.GasVolumeScales" /> of the chunk that holds the lower cells, or
    ///     <see langword="null" /> when all of them are 1. Read only with <see cref="OccupiedFaces" />.
    /// </param>
    /// <param name="upperScales">The same for the chunk that holds the upper cells.</param>
    /// <remarks>
    ///     <para>
    ///         The vector loads read the cell field arrays directly, so each load is contiguous. Lanes past
    ///         <paramref name="count" /> read the next cells in memory or the array pad. Their results are dropped.
    ///     </para>
    ///     <para>
    ///         The run writes no <see cref="EulerFaceUpwind" />. Its upwind cell is always the lower or the upper cell,
    ///         so the species pass needs only the upper-cell mask. A vector that covers lanes past
    ///         <paramref name="count" /> goes through a spill buffer, so no lane writes a face of another run.
    ///     </para>
    /// </remarks>
    private static void SolveRun<TFaces>(
        BundleScratch scratch, EulerChunkState cells, int axis, bool alongMarch, int firstLower,
        EulerChunkState upperCells, int upperFirst, int count, int firstFace, SquareMetre faceArea,
        Scalar[]? lowerScales, Scalar[]? upperScales)
        where TFaces : struct, IFaceScaling
    {
        var lowerFields = new CellLanes(cells, axis);
        var upperFields = new CellLanes(upperCells, axis);
        int upperOffset = alongMarch ? firstLower + 1 : upperFirst;
        if (alongMarch)
            upperFields = lowerFields;

        PerSecond[] speciesRate = scratch.FaceSpeciesRate;
        Newton[] normalRate = scratch.FaceNormal;
        Newton[] normalUpper = TFaces.IsOccupied ? scratch.FaceNormalUpper : normalRate;
        Newton[] tangential1Rate = scratch.FaceTangential1;
        Newton[] tangential2Rate = scratch.FaceTangential2;
        Watt[] energyRate = scratch.FaceEnergy;
        int[] upperMask = scratch.FaceUpperMask;

        int width = HllcFluxVector.Width;
        Vector<SquareMetre> area = new(faceArea);
        Span<float> spill = stackalloc float[width];
        Span<int> maskSpill = stackalloc int[width];
        for (int first = 0; first < count; first += width)
        {
            var left = lowerFields.Load(firstLower + first);
            var right = upperFields.Load(upperOffset + first);
            var flux = HllcFluxVector.Solve(in left, in right);
            Vector<SquareMetre> openArea = area;
            Vector<Newton> normal = flux.NormalMomentum * area;
            Vector<Newton> upperNormal = normal;
            if (TFaces.IsOccupied)
            {
                Vector<Scalar> openFraction = OpenFraction(lowerScales, firstLower + first, upperScales, upperOffset + first);

                // A vector with o = 1 in every lane already has the rates of the open path. In a room with a small
                // number of occupied voxels, most vectors are of this type. On a moving tank scene with a small number
                // of occupied voxels, the test decreases the time for each tick by approximately 0.3%.
                if (!Vector.EqualsAll(openFraction, Vector<Scalar>.One))
                {
                    openArea = openFraction * area;
                    normal = SideNormalMomentumLanes(flux.NormalMomentum, left.Pressure, openFraction, area, openArea);
                    upperNormal = SideNormalMomentumLanes(flux.NormalMomentum, right.Pressure, openFraction, area, openArea);
                }
            }

            Vector<PerSecond> species = flux.SpeciesWeight * openArea;
            Vector<Newton> tangential1 = flux.Tangential1Momentum * openArea;
            Vector<Newton> tangential2 = flux.Tangential2Momentum * openArea;
            Vector<Watt> energy = flux.Energy * openArea;
            Vector<int> upwindIsUpper = ~flux.UpwindIsLeft;

            int face = firstFace + first;
            if (first + width <= count)
            {
                species.CopyTo(speciesRate, face);
                normal.CopyTo(normalRate, face);
                if (TFaces.IsOccupied)
                    upperNormal.CopyTo(normalUpper, face);

                tangential1.CopyTo(tangential1Rate, face);
                tangential2.CopyTo(tangential2Rate, face);
                energy.CopyTo(energyRate, face);
                upwindIsUpper.CopyTo(upperMask, face);
                continue;
            }

            // One spill buffer carries each float quantity in turn, so it stays a plain float span and each store
            // into it drops the unit. The typed copy out of it restores the unit.
#pragma warning disable QNT002
            int lanes = count - first;
            species.CopyTo(spill);
            spill[..lanes].CopyTo(speciesRate.AsSpan(face));
            normal.CopyTo(spill);
            spill[..lanes].CopyTo(normalRate.AsSpan(face));
            if (TFaces.IsOccupied)
            {
                upperNormal.CopyTo(spill);
                spill[..lanes].CopyTo(normalUpper.AsSpan(face));
            }

            tangential1.CopyTo(spill);
            spill[..lanes].CopyTo(tangential1Rate.AsSpan(face));
            tangential2.CopyTo(spill);
            spill[..lanes].CopyTo(tangential2Rate.AsSpan(face));
            energy.CopyTo(spill);
            spill[..lanes].CopyTo(energyRate.AsSpan(face));
            upwindIsUpper.CopyTo(maskSpill);
            maskSpill[..lanes].CopyTo(upperMask.AsSpan(face));
#pragma warning restore QNT002
        }
    }

    private static void Store(
        in EulerFaceFlux flux, EulerUpwindSide upwindSide, int upwindIndex, SquareMetre faceArea,
        BundleScratch scratch, int face)
    {
        scratch.FaceSpeciesRate[face] = flux.SpeciesWeight * faceArea;
        scratch.FaceNormal[face] = flux.NormalMomentum * faceArea;
        scratch.FaceTangential1[face] = flux.Tangential1Momentum * faceArea;
        scratch.FaceTangential2[face] = flux.Tangential2Momentum * faceArea;
        scratch.FaceEnergy[face] = flux.Energy * faceArea;
        ref var upwind = ref scratch.FaceUpwind[face];
        upwind.UpwindSide = upwindSide;
        upwind.UpwindIndex = upwindIndex;
    }

    /// <summary>
    ///     Stores a one-sided face with factor <paramref name="faceFactor" /> and open fraction
    ///     <paramref name="openFraction" />: the open flux on <c>A_o = (k·o)·A</c> and the normal momentum rate of
    ///     <paramref name="cell" /> from <see cref="SideNormalMomentum" />.
    /// </summary>
    /// <remarks>
    ///     For <c>k = 1</c> and <c>o = 1</c>, the method stores only the open flux, with the bits of <see cref="Store" />.
    /// </remarks>
    private static void StoreScaled(
        in EulerFaceFlux open, EulerUpwindSide upwindSide, int upwindIndex, in EulerFaceState cell, bool cellIsLeft,
        Scalar faceFactor, Scalar cellScale, Scalar openFraction, SquareMetre faceArea, BundleScratch scratch,
        int face)
    {
        SquareMetre openArea = faceFactor * openFraction * faceArea;
        Store(in open, upwindSide, upwindIndex, openArea, scratch, face);
        if (faceFactor != 1f || openFraction != 1f)
        {
            scratch.FaceNormal[face] = SideNormalMomentum(
                open.NormalMomentum,
                in cell,
                cellIsLeft,
                faceFactor,
                cellScale,
                openFraction,
                faceArea,
                openArea);
        }
    }

    /// <summary>
    ///     Gets the normal momentum rate of one side of a face with an open part, in newtons.
    /// </summary>
    /// <param name="open">The normal momentum flux <c>O</c> of the open part, in pascals.</param>
    /// <param name="cell">The side's own cell, which gives <c>p_i</c> and the wall flux <c>W_i</c>.</param>
    /// <param name="cellIsLeft"><see langword="true" /> if the cell is on the lower-coordinate side.</param>
    /// <param name="faceFactor">The face factor <c>k</c>, in (0, 1].</param>
    /// <param name="cellScale">The open fraction <c>s_i</c> of the cell, in (0, 1].</param>
    /// <param name="openFraction">The open fraction <c>o = min(s_a, s_b)</c> of the face.</param>
    /// <param name="faceArea">The area <c>A</c> of the full face.</param>
    /// <param name="openArea">The open area <c>A_o = (k·o)·A</c>, as the caller gives it to <see cref="Store" />.</param>
    /// <remarks>
    ///     <para>
    ///         For <c>o &lt; 1</c> the rate is <c>p_i·A + (W_i − p_i)·A_w,i + (O − p_i)·A_o</c>, added left to right,
    ///         with <c>A_w,i = ((1 − k)·s_i)·A</c>. At <c>k = 1</c> the method leaves out the wall term and does not
    ///         solve the wall flux. The cell pushes with its own pressure on the rest of the face. That is the
    ///         <c>p·dA</c> term of a duct that narrows, so it moves no mass. Gas at rest has <c>O = W_i = p_i</c>
    ///         bitwise, so the two differences are 0 and the rate has the bits of <c>p_i·A</c>.
    ///     </para>
    ///     <para>
    ///         For <c>o = 1</c> the rate is <see cref="SplitNormalMomentum" />, or <c>O·A</c> at <c>k = 1</c>. These are
    ///         the bits of a chunk without occupied volume. The sweeps of the two chunks at a chunk face call this
    ///         method with the same <c>k</c> and <c>o</c>, so a two-chunk run gives the bits of one chunk.
    ///     </para>
    /// </remarks>
    internal static Newton SideNormalMomentum(
        Pascal open, in EulerFaceState cell, bool cellIsLeft, Scalar faceFactor, Scalar cellScale,
        Scalar openFraction, SquareMetre faceArea, SquareMetre openArea)
    {
        Pascal pressure = cell.Pressure;
        if (faceFactor == 1f)
            return openFraction == 1f ? open * faceArea : pressure * faceArea + (open - pressure) * openArea;

        HllcFlux.SolveWall(in cell, cellIsLeft, out var wall);
        if (openFraction == 1f)
            return SplitNormalMomentum(open, wall.NormalMomentum, faceArea, openArea);

        SquareMetre wallArea = (1f - faceFactor) * cellScale * faceArea;
        return pressure * faceArea + (wall.NormalMomentum - pressure) * wallArea + (open - pressure) * openArea;
    }

    /// <summary>
    ///     Gets the <c>k = 1</c> rate of <see cref="SideNormalMomentum" /> for each lane, with the same operations in
    ///     the same order, so a lane has the bits of the scalar face.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<Newton> SideNormalMomentumLanes(
        Vector<Pascal> open, Vector<Pascal> pressure, Vector<Scalar> openFraction, Vector<SquareMetre> faceArea,
        Vector<SquareMetre> openArea)
    {
        return Vector.ConditionalSelect(
            Vector.Equals(openFraction, Vector<Scalar>.One),
            open * faceArea,
            pressure * faceArea + (open - pressure) * openArea);
    }

    /// <summary>
    ///     Loads <c>o = min(s_a, s_b)</c> for the lanes of <see cref="SolveRun{TFaces}" />. A side with
    ///     <see langword="null" /> scales has <c>s = 1</c>, so <c>o</c> is the other side's <c>s</c>, as in
    ///     <see cref="SolveOneSided{TFaces}" />.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector<Scalar> OpenFraction(Scalar[]? lowerScales, int lower, Scalar[]? upperScales, int upper)
    {
        if (lowerScales == null)
            return new Vector<Scalar>(upperScales!, upper);

        if (upperScales == null)
            return new Vector<Scalar>(lowerScales, lower);

        return Vector.Min(new Vector<Scalar>(lowerScales, lower), new Vector<Scalar>(upperScales, upper));
    }

    /// <summary>
    ///     Gets the normal momentum rate of a cell against a wall face, in newtons: a solid voxel, the grid edge, a
    ///     blocked face, or a neighbour without a workspace.
    /// </summary>
    /// <param name="wall">The wall flux <c>W_i</c> of the cell, in pascals.</param>
    /// <param name="pressure">The cell's pressure <c>p_i</c>.</param>
    /// <param name="cellScale">The open fraction <c>s_i</c> of the cell, in (0, 1].</param>
    /// <param name="faceArea">The area <c>A</c> of the full face.</param>
    /// <remarks>
    ///     For <c>s_i &lt; 1</c> the rate is <c>p_i·A + (W_i − p_i)·(s_i·A)</c>. The wall flux acts on the gas
    ///     cross-section of the cell, and the rest of the face carries the cell's pressure. Gas at rest has
    ///     <c>W_i = p_i</c>, so the rate has the bits of <c>p_i·A</c>. For <c>s_i = 1</c> the rate is <c>W_i·A</c>.
    /// </remarks>
    internal static Newton WallNormalMomentum(Pascal wall, Pascal pressure, Scalar cellScale, SquareMetre faceArea)
    {
        return cellScale == 1f ? wall * faceArea : pressure * faceArea + (wall - pressure) * (cellScale * faceArea);
    }

    /// <summary>
    ///     Adds the normal momentum rate of one side of a face that is not fully open, in newtons: the open flux on
    ///     <paramref name="openArea" /> and the wall flux of the side on the remaining part of
    ///     <paramref name="faceArea" />.
    /// </summary>
    /// <param name="open">The normal momentum flux of the open part, in pascals.</param>
    /// <param name="wall">The wall flux of the side's own cell, in pascals.</param>
    /// <param name="faceArea">The area <c>A</c> of the full face.</param>
    /// <param name="openArea">The open area <c>k·A</c>, as the caller gives it to <see cref="Store" />.</param>
    /// <remarks>
    ///     The sum is <c>wall·A + (open − wall)·k·A</c>. Gas at rest has <c>open = wall = p</c> bitwise, so the
    ///     second term is 0 and the rate has the bits of an open face, <c>p·A</c>. Do not write it as
    ///     <c>
    ///         open·k·A +
    ///         wall·(1 − k)·A
    ///     </c>
    ///     , because each of the two products rounds, and the sum can be one ulp different from
    ///     <c>p·A</c>. That gives momentum to gas at rest, so a chunk with a constant state does not keep its bits.
    /// </remarks>
    internal static Newton SplitNormalMomentum(Pascal open, Pascal wall, SquareMetre faceArea, SquareMetre openArea)
    {
        return wall * faceArea + (open - wall) * openArea;
    }

    /// <summary>
    ///     Stores a face between two cells that are not air: no flux and the default upwind cell.
    /// </summary>
    private static void StoreNone(BundleScratch scratch, int face)
    {
        scratch.FaceSpeciesRate[face] = 0f;
        scratch.FaceNormal[face] = 0f;
        scratch.FaceTangential1[face] = 0f;
        scratch.FaceTangential2[face] = 0f;
        scratch.FaceEnergy[face] = 0f;
        scratch.FaceUpwind[face] = default;
    }

    /// <summary>
    ///     Resolves the buffers and constants of the cell update once for a bundle.
    /// </summary>
    /// <remarks>
    ///     The normal and tangential momentum arrays are picked from the sweep axis here, so the cell loop does not
    ///     branch on the axis to read them. The tangential pair follows
    ///     <see cref="EulerFaceState.FromCell(EulerChunkState, int, int)" />'s cyclic order: <c>(axis + 1) mod 3</c> and
    ///     <c>(axis + 2) mod 3</c>.
    /// </remarks>
    private static EulerCellRun CreateCellRun<TFaces>(
        EulerChunkWorkspace workspace, int axis, Second timeStep, TransportConfig config,
        BundleScratch scratch)
        where TFaces : struct, IFaceScaling
    {
        var read = workspace.Read;
        var write = workspace.Write;
        return new EulerCellRun(
            axis,
            timeStep,
            config.EulerFlow.MaxVelocity,
            config.VoxelVolume,
            config.PressurePerMoleKelvin,
            workspace.GasVolumes,
            workspace.PressurePerMoleKelvin,
            Momentum(read, axis),
            Momentum(read, (axis + 1) % 3),
            Momentum(read, (axis + 2) % 3),
            read.Energy,
            Momentum(write, axis),
            Momentum(write, (axis + 1) % 3),
            Momentum(write, (axis + 2) % 3),
            write.Energy,
            write.Mass,
            write.TotalMoles,
            write.HeatCapacity,
            write,
            scratch.FaceNormal,
            TFaces.IsRestricted || TFaces.IsOccupied ? scratch.FaceNormalUpper : scratch.FaceNormal,
            scratch.FaceTangential1,
            scratch.FaceTangential2,
            scratch.FaceEnergy,
            scratch.Mass,
            scratch.TotalMoles,
            scratch.HeatCapacity,
            scratch.NonFiniteSpecies);
    }

    private static KilogramMetrePerSecond[] Momentum(EulerChunkState buffer, int axis)
    {
        return axis switch
        {
            0 => buffer.MomentumX,
            1 => buffer.MomentumY,
            _ => buffer.MomentumZ
        };
    }

    /// <summary>
    ///     Walks the stretches of air shared by two x-row segments of equal length, in ascending order.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         A stretch <c>[Start, Start + Length)</c> holds the positions where both segments hold air, and it ends
    ///         where either segment's air span ends. Pass the same first voxel twice to walk the air spans of one
    ///         segment, which is what the species and cell passes do. The face pass passes the lower and upper cell
    ///         of the first face, so a stretch is a run of faces with air on both sides.
    ///     </para>
    ///     <para>
    ///         Along an x-row the upper cell is the next voxel. Its span is one shorter than the lower cell's span,
    ///         so a stretch stops one face before the last air cell, as it should.
    ///     </para>
    /// </remarks>
    private struct AirSpans
    {
        private readonly int[] _airRunLength;
        private readonly int _lowerFirst;
        private readonly int _upperFirst;
        private readonly int _count;
        private int _next;

        /// <param name="airRunLength">The workspace's <see cref="EulerChunkWorkspace.AirRunLength" />.</param>
        /// <param name="lowerFirst">Voxel index of the first position of one segment.</param>
        /// <param name="upperFirst">Voxel index of the first position of the other segment.</param>
        /// <param name="count">Number of positions in each segment.</param>
        public AirSpans(int[] airRunLength, int lowerFirst, int upperFirst, int count)
        {
            _airRunLength = airRunLength;
            _lowerFirst = lowerFirst;
            _upperFirst = upperFirst;
            _count = count;
        }

        /// <summary>
        ///     Position of the current stretch's first entry within the segments.
        /// </summary>
        public int Start { get; private set; }

        /// <summary>
        ///     Number of positions in the current stretch, at least one.
        /// </summary>
        public int Length { get; private set; }

        /// <summary>
        ///     Moves to the next stretch, or returns <see langword="false" /> past the last one.
        /// </summary>
        public bool MoveNext()
        {
            while (_next < _count)
            {
                int span = Math.Min(_airRunLength[_lowerFirst + _next], _airRunLength[_upperFirst + _next]);
                if (span == 0)
                {
                    _next++;
                    continue;
                }

                Start = _next;
                Length = Math.Min(span, _count - _next);
                _next += Length;
                return true;
            }

            return false;
        }
    }

    /// <summary>
    ///     The eight cell field arrays the face kernel reads, picked for one sweep axis.
    /// </summary>
    /// <remarks>
    ///     The normal and tangential velocities follow <see cref="EulerFaceState.FromCell(EulerChunkState, int, int)" />'s
    ///     cyclic order.
    /// </remarks>
    private readonly struct CellLanes
    {
        private readonly KilogramPerCubicMetre[] _density;
        private readonly MetrePerSecond[] _normal;
        private readonly MetrePerSecond[] _tangential1;
        private readonly MetrePerSecond[] _tangential2;
        private readonly Pascal[] _pressure;
        private readonly JoulePerCubicMetre[] _energy;
        private readonly MetrePerSecond[] _sound;
        private readonly PerKilogram[] _inverseMass;

        public CellLanes(EulerChunkState cells, int axis)
        {
            _density = cells.CellDensity;
            _normal = cells.CellVelocity(axis);
            _tangential1 = cells.CellVelocity((axis + 1) % 3);
            _tangential2 = cells.CellVelocity((axis + 2) % 3);
            _pressure = cells.CellPressure;
            _energy = cells.CellEnergyDensity;
            _sound = cells.CellSoundSpeed;
            _inverseMass = cells.CellInverseMass;
        }

        /// <summary>
        ///     Loads the cells <c>[first, first + Width)</c>. Lanes past the end of a run read the next cells in
        ///     memory or the array pad, and the caller discards their results.
        /// </summary>
        public HllcLanes Load(int first)
        {
            return new HllcLanes(
                new Vector<float>(_density, first),
                new Vector<float>(_normal, first),
                new Vector<float>(_tangential1, first),
                new Vector<float>(_tangential2, first),
                new Vector<float>(_pressure, first),
                new Vector<float>(_energy, first),
                new Vector<float>(_sound, first),
                new Vector<float>(_inverseMass, first));
        }
    }

    /// <summary>
    ///     Scratch arrays for one bundle, owned by one worker thread and grown on demand.
    /// </summary>
    /// <remarks>
    ///     The face array holds <c>(marchCount + 1) · lineCount</c> faces. The other arrays hold one entry per cell
    ///     of the bundle, indexed by position in the bundle. A bundle zeroes the entries it uses before it adds to
    ///     them, so stale values from an earlier bundle never reach a sum.
    /// </remarks>
    private sealed class BundleScratch
    {
        public Watt[] FaceEnergy = [];
        public Newton[] FaceNormal = [];

        /// <summary>
        ///     Only <see cref="SolveScaledFace" /> writes the normal momentum rate for the cell with the higher
        ///     coordinate. The sweep uses this array for faces in chunks with restrictions or occupied volume.
        /// </summary>
        public Newton[] FaceNormalUpper = [];

        /// <summary>
        ///     Species, momentum, and energy rates of every face, indexed like <see cref="FaceUpwind" />. They are
        ///     per-second rates, positive from the lower-coordinate cell to the higher one, already multiplied by the
        ///     face area. The cell update reads these. Both the scalar solver and the vector kernel write them directly.
        /// </summary>
        public PerSecond[] FaceSpeciesRate = [];
        public Newton[] FaceTangential1 = [];
        public Newton[] FaceTangential2 = [];

        /// <summary>
        ///     Per face, all bits set if the upwind cell is the upper one, else zero.
        /// </summary>
        /// <remarks>
        ///     This array and <see cref="FaceSpeciesRate" /> are one vector longer than the face count. A species flux
        ///     run shorter than a vector loads a whole vector of both (<see cref="EulerSpeciesKernel.FaceFluxRun" />),
        ///     and the pad keeps the load inside the array.
        /// </remarks>
        public int[] FaceUpperMask = [];

        /// <summary>
        ///     The upwind cell of every face the scalar solver handled.
        /// </summary>
        public EulerFaceUpwind[] FaceUpwind = [];
        public int[] FixupFaces = [];
        public JoulePerKelvin64[] HeatCapacity = [];
        public Kilogram[] Mass = [];
        public bool[] NonFiniteSpecies = [];
        public Mole[] TotalMoles = [];

        /// <summary>
        ///     Whether the vector kernel solved each interior face, indexed like <see cref="FaceUpwind" />. A bundle
        ///     clears its faces before the face solve.
        /// </summary>
        public bool[] VectorFace = [];

        private MolePerSecond[][] _fluxByGas = [];
        private EulerSpeciesPass[] _passes = [];

        /// <summary>
        ///     The species pass of each gas in the list, sized for at least <paramref name="gasCount" /> gases.
        /// </summary>
        public EulerSpeciesPass[] Passes(int gasCount)
        {
            if (_passes.Length < gasCount)
                _passes = new EulerSpeciesPass[gasCount];

            return _passes;
        }

        /// <summary>
        ///     The species flux of every face for the gas at list position <paramref name="present" />. Each gas has
        ///     its own array because the cell update reads all gases of a run after every flux is known.
        /// </summary>
        public MolePerSecond[] FluxOf(int present, int faceCount)
        {
            if (_fluxByGas.Length <= present)
                Array.Resize(ref _fluxByGas, Math.Max(present + 1, 2 * _fluxByGas.Length));

            MolePerSecond[]? flux = _fluxByGas[present];
            if (flux == null || flux.Length < faceCount)
                _fluxByGas[present] = flux = new MolePerSecond[faceCount];

            return flux;
        }

        public void EnsureCapacity(int faceCount, int cellCount)
        {
            if (FaceUpwind.Length < faceCount)
            {
                FaceUpwind = new EulerFaceUpwind[faceCount];
                FaceNormal = new Newton[faceCount];
                FaceNormalUpper = new Newton[faceCount];
                FaceTangential1 = new Newton[faceCount];
                FaceTangential2 = new Newton[faceCount];
                FaceEnergy = new Watt[faceCount];
                FaceSpeciesRate = new PerSecond[faceCount + Vector<float>.Count];
                FaceUpperMask = new int[faceCount + Vector<float>.Count];
                FixupFaces = new int[faceCount];
                VectorFace = new bool[faceCount];
            }

            if (Mass.Length < cellCount)
            {
                HeatCapacity = new JoulePerKelvin64[cellCount];
                Mass = new Kilogram[cellCount];
                NonFiniteSpecies = new bool[cellCount];
                TotalMoles = new Mole[cellCount];
            }
        }
    }
}