using Numos.API;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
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
///     and moles from drifting apart. The upwind cell of a chunk-boundary face can belong to the neighbouring chunk,
///     so the face names the side as well as the index. The struct holds no references, so a scratch array of faces
///     costs the garbage collector nothing to scan.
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
///     Counts the repairs a sweep had to make, surfaced through <see cref="AtmosFlowDiagnostics" />.
/// </summary>
internal struct EulerSweepCounters
{
    public int ClampedVelocity;
    public int NegativeMoles;
    public int NonFiniteCells;
}

/// <summary>
///     One dimensionally split first-order Godunov sweep along a grid axis for one chunk, reading the chunk's
///     read buffer (and its active neighbours' read buffers at chunk faces) and writing every active cell of its
///     write buffer.
/// </summary>
/// <remarks>
///     <para>
///         Work is cut into pencil bundles. A bundle is a set of parallel lines that each march along the sweep
///         axis: an X sweep takes one z-slab (the <c>H</c> rows of one <c>z</c>), a Y sweep takes one z-slab (the
///         <c>W</c> columns of one <c>z</c>), and a Z sweep takes one y-sheet (the <c>W</c> columns of one
///         <c>y</c>). Bundle data is stored march-major, so the cells and faces at one march position are
///         contiguous. A bundle runs in three passes. The first solves every face of the bundle once into
///         a scratch array. Interior faces inside a stretch of air go through
///         <see cref="HllcFluxVector" />, which gives the same bits as <see cref="HllcFlux.Solve" />. The second
///         updates the species of every air cell, one gas at a time, and sums the mixture as it goes. The third
///         updates momentum and energy per cell and rebuilds its primitive state. Stretches of air at least one
///         vector wide use <see cref="EulerCellKernel" /> for this, with the same bits as the scalar update. Each
///         pass finds its stretches with <see cref="AirSpans" />, so a wall voxel takes only its own cells and
///         faces off the vector path.
///         Going gas by gas keeps one source row, one target row, and the two neighbour rows in hand for a whole
///         bundle instead of looking them up again per cell.
///     </para>
///     <para>
///         A chunk with <see cref="EulerChunkWorkspace.RestrictedFaces" /> solves every face one at a time, in
///         <see cref="SolveRestrictedFace" />, because a partly open face gives its two cells different normal
///         momentum rates. The species and cell passes keep their vector kernels. The cell update reads the upper
///         cell's rate from <see cref="EulerCellRun.FaceNormalUpper" />.
///     </para>
///     <para>
///         A face shared with an active neighbouring chunk is solved by both chunks from identical inputs: each
///         side projects the same two <see cref="EulerCellState" />s (its own from its read buffer, the other from
///         the neighbour's read buffer, never recomputed from the neighbour's channels) and calls
///         <see cref="HllcFlux.Solve" /> with the lower-coordinate cell on the left. The two evaluations are the
///         same bits and each side applies its own <c>F_right − F_left</c>, which is what makes a two-chunk run
///         bitwise equal to the same tube in one chunk. A face into a chunk that is not active this sweep is a
///         wall, and the sweep raises an activation request for it. A wall is exact while the neighbour is at
///         rest at the same pressure: the wall flux is then <c>p</c>, the same as the interior flux of a gas at
///         rest, and the mass flux is zero either way.
///     </para>
///     <para>
///         Determinism rests on three things. A cell's update is a two-term difference of the rates of its own two
///         faces, each rate computed from read buffers no sweep writes, so the order pencils run in, or which worker
///         runs them, cannot change a result. Mixture sums run in the workspace's ascending gas list, because the
///         second pass visits the gases in that order. Nothing uses <see cref="MathF.FusedMultiplyAdd" /> or any call
///         whose rounding is platform dependent beyond what <see cref="HllcFlux" /> already documents. Each pencil
///         writes its maximum signal speed and repair counts into its own slot, and the tick thread reduces them with
///         max and sum, which are order free.
///     </para>
/// </remarks>
internal static class EulerSweep
{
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
        BundleScratch scratch = t_scratch ??= new BundleScratch();
        for (int pencil = firstPencil; pencil < firstPencil + pencilCount; pencil++)
        {
            workspace.PencilCounters[pencil] = default;
            workspace.PencilSignalSpeed[pencil] = SweepBundle(
                workspace, axis, pencil, timeStep, faceArea, config,
                scratch, ref workspace.PencilCounters[pencil]);
        }
    }

    /// <summary>
    ///     Sweeps one pencil bundle and returns the fastest signal speed among the cells it wrote.
    /// </summary>
    /// <remarks>
    ///     Face <c>(march, line)</c> lies between positions <c>march − 1</c> and <c>march</c> of its line, so the
    ///     bundle has <c>marchCount + 1</c> rows of faces, and the trailing wall faces are solved by the same loop
    ///     as the interior ones. Cell <c>(march, line)</c> has the faces at <c>march</c> and <c>march + 1</c>. The
    ///     scratch arrays are indexed by position in the bundle, not by voxel index. A Y or Z bundle is
    ///     <c>march · lineCount + line</c>. An X bundle is line-major, with <c>line · marchCount + march</c> for
    ///     cells and <c>line · (marchCount + 1) + march</c> for faces. Only the first and last face of a line can
    ///     name a neighbour chunk. The other faces name one of their own two cells.
    /// </remarks>
    private static MetrePerSecond SweepBundle(
        EulerChunkWorkspace workspace, int axis, int bundle, Second timeStep, SquareMetre faceArea,
        TransportConfig config, BundleScratch scratch, ref EulerSweepCounters counters)
    {
        TransportChunk chunk = workspace.Chunk;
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

        EulerFlowConfig settings = config.EulerFlow;
        EulerChunkState read = workspace.Read;

        int innerRunCount = alongMarch ? lineCount : marchCount - 1;
        int innerRunLength = alongMarch ? marchCount - 1 : lineCount;

        // Interior faces whose two cells share a stretch of air go through the vector kernel and are flagged. A
        // stretch shorter than a vector runs through the spill buffer. Every other face is solved one at a time.
        // The vector kernel assumes every air-to-air face is open, so a chunk with restricted faces solves every
        // face one at a time.
        bool restricted = workspace.RestrictedFaces;
        bool vectorFaces = !restricted && HllcFluxVector.Enabled && !settings.AllMachCorrection;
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
                    SolveRun(
                        scratch, read, axis, alongMarch, lower, read, lower + marchStride, spans.Length, face,
                        faceArea);

                    Array.Fill(vectorFace, true, face, spans.Length);
                }
            }
        }

        // The faces on the chunk boundary of a Y or Z bundle are one contiguous row each, so a row whose cells and
        // neighbour cells are all open air goes through the vector kernel too.
        int lowerNeighborFirst = 0;
        int upperNeighborFirst = 0;
        int upperSelfFirst = baseIndex + (marchCount - 1) * marchStride;
        bool lowerEdgeDone = vectorFaces && !alongMarch &&
                             SolveEdgeRow(
                                 workspace, read, scratch, axis, baseIndex, lineCount, 0, faceArea,
                                 out lowerNeighborFirst);
        bool upperEdgeDone = vectorFaces && !alongMarch &&
                             SolveEdgeRow(
                                 workspace, read, scratch, axis, upperSelfFirst, lineCount,
                                 marchCount, faceArea, out upperNeighborFirst);

        if (restricted)
        {
            for (int march = 0; march <= marchCount; march++)
            {
                int lowerRow = march > 0 ? baseIndex + (march - 1) * marchStride : -1;
                int upperRow = march < marchCount ? baseIndex + march * marchStride : -1;
                for (int line = 0; line < lineCount; line++)
                {
                    SolveRestrictedFace(
                        workspace, read, axis,
                        lowerRow < 0 ? -1 : lowerRow + line * lineStride,
                        upperRow < 0 ? -1 : upperRow + line * lineStride,
                        faceArea, settings, scratch,
                        alongMarch ? line * runFaceStride + march : march * lineCount + line);
                }
            }
        }
        else
        {
            for (int march = 0; march <= marchCount; march++)
            {
                if ((march == 0 && lowerEdgeDone) || (march == marchCount && upperEdgeDone))
                    continue;

                int lowerRow = march > 0 ? baseIndex + (march - 1) * marchStride : -1;
                int upperRow = march < marchCount ? baseIndex + march * marchStride : -1;
                for (int line = 0; line < lineCount; line++)
                {
                    int face = alongMarch ? line * runFaceStride + march : march * lineCount + line;
                    if (vectorFace[face])
                        continue;

                    SolveFace(
                        workspace, read, axis,
                        lowerRow < 0 ? -1 : lowerRow + line * lineStride,
                        upperRow < 0 ? -1 : upperRow + line * lineStride,
                        faceArea, settings, scratch, face);
                }
            }
        }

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

                ref readonly EulerFaceUpwind upwind = ref faceUpwind[firstFace + i];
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
        EulerChunkWorkspace? lowerNeighbor = workspace.NeighborWorkspaces[2 * axis];
        EulerChunkWorkspace? upperNeighbor = workspace.NeighborWorkspaces[2 * axis + 1];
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
                source, workspace.Write.Species[gasId]!, faceFlux, scratch.NonFiniteSpecies,
                scratch.Mass, scratch.TotalMoles, scratch.HeatCapacity,
                timeStep, workspace.MolarMass[present], workspace.HeatCapacity[present]);

            for (int run = 0; run < innerRunCount; run++)
            {
                int firstFace = FirstInnerFace(run, runFaceStride, aheadOffset);
                EulerSpeciesKernel.FaceFluxRun(
                    faceRate, upperMask, source, faceFlux,
                    firstFace, baseIndex + run * runVoxelStride, marchStride, innerRunLength);
            }

            if (lowerEdgeRow)
            {
                EulerSpeciesKernel.EdgeFluxRow(
                    faceRate, upperMask, true, source, lowerRows, faceFlux, 0, baseIndex, lowerNeighborFirst,
                    lineCount);
            }

            if (upperEdgeRow)
            {
                EulerSpeciesKernel.EdgeFluxRow(
                    faceRate, upperMask, false, source, upperRows, faceFlux, marchCount * lineCount,
                    upperSelfFirst, upperNeighborFirst, lineCount);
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
                    passes, gasCount, firstVoxel + start, firstCell + start, firstBehind + start,
                    firstAhead + start, spans.Length, ref counters.NegativeMoles);
            }
        }

        EulerCellRun cellRun = CreateCellRun(workspace, axis, timeStep, config, scratch);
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
                        in cellRun, firstVoxel + start, firstCell + start, firstBehind + start,
                        firstBehind + aheadOffset + start, spans.Length, ref counters.ClampedVelocity,
                        ref counters.NonFiniteCells, ref maxSignalSpeed);
                    continue;
                }

                for (int i = start; i < end; i++)
                {
                    MetrePerSecond signalSpeed = EulerCellKernel.UpdateCell(
                        in cellRun, firstVoxel + i, firstCell + i, firstBehind + i, firstBehind + aheadOffset + i,
                        ref counters);

                    maxSignalSpeed = MathF.Max(maxSignalSpeed, signalSpeed);
                }
            }
        }

        return maxSignalSpeed;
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
    ///     Classifies and solves the face between a lower-coordinate cell and the next cell along the axis, in a
    ///     chunk without <see cref="EulerChunkWorkspace.RestrictedFaces" />.
    /// </summary>
    /// <param name="workspace">The chunk's workspace, for the face masks and neighbour slots.</param>
    /// <param name="read">The buffer the sweep reads cell states from.</param>
    /// <param name="axis">The sweep axis, which is the face normal.</param>
    /// <param name="lowerIndex">The lower cell, or -1 outside the chunk.</param>
    /// <param name="upperIndex">The upper cell, or -1 outside the chunk.</param>
    /// <param name="faceArea">Area of one voxel face.</param>
    /// <param name="settings">The stage's settings.</param>
    /// <param name="scratch">The worker's scratch, which receives the face's rates and upwind cell.</param>
    /// <param name="face">Index of the face in the scratch face arrays.</param>
    /// <remarks>
    ///     Without restricted faces every air-to-air face inside the chunk is open, so two air cells share one flux.
    ///     Every other face is one-sided and goes to <see cref="SolveOneSided{TFaces}" />.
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

            EulerFaceState left = EulerFaceState.FromCell(read, lowerIndex, axis);
            EulerFaceState right = EulerFaceState.FromCell(read, upperIndex, axis);
            HllcFlux.Solve(in left, in right, settings.AllMachCorrection, out EulerFaceFlux flux);
            Store(in flux, EulerUpwindSide.Self, flux.UpwindIsLeft ? lowerIndex : upperIndex, faceArea, scratch, face);
        }
        else if (lowerAir)
        {
            SolveOneSided<OpenFaces>(
                workspace, read, axis, lowerIndex, 2 * axis + 1, faceArea, settings, scratch, face);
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
    ///     Classifies and solves the face between a lower-coordinate cell and the next cell along the axis, in a
    ///     chunk with <see cref="EulerChunkWorkspace.RestrictedFaces" />. Writes the normal momentum rate of both
    ///     sides, <see cref="BundleScratch.FaceNormal" /> for the lower cell and
    ///     <see cref="BundleScratch.FaceNormalUpper" /> for the upper one.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         A face with factor <c>k</c> is split by area. The part <c>k·A</c> is open and takes the two-sided flux.
    ///         The part <c>(1 − k)·A</c> is a wall, and each side takes the wall flux of its own cell over it, as it
    ///         would against a solid voxel. The wall flux carries no mass, species, tangential momentum or energy,
    ///         so those cross only through the open part and both cells see the same rate. Only the normal momentum
    ///         differs, because each side pushes on the wall with its own pressure.
    ///         <see cref="SplitNormalMomentum" /> adds the two parts for each side.
    ///     </para>
    ///     <para>
    ///         <c>k = 1</c> takes the path of <see cref="SolveFace" /> exactly, so a face that the restriction does
    ///         not reach gives the bits of an open chunk. <c>k = 0</c> is a wall on each side and solves no open
    ///         flux. A one-sided face writes the same rate to both arrays.
    ///     </para>
    /// </remarks>
    /// <inheritdoc cref="SolveFace" path="/param" />
    private static void SolveRestrictedFace(
        EulerChunkWorkspace workspace, EulerChunkState read, int axis,
        int lowerIndex, int upperIndex, SquareMetre faceArea, EulerFlowConfig settings,
        BundleScratch scratch, int face)
    {
        bool lowerAir = lowerIndex >= 0 && workspace.AirMap[lowerIndex];
        bool upperAir = upperIndex >= 0 && workspace.AirMap[upperIndex];
        if (lowerAir && upperAir)
        {
            Scalar faceFactor = workspace.FaceFactors[lowerIndex * FaceDirections.Count + 2 * axis + 1];
            EulerFaceState left = EulerFaceState.FromCell(read, lowerIndex, axis);
            EulerFaceState right = EulerFaceState.FromCell(read, upperIndex, axis);
            if (faceFactor == 1f)
            {
                HllcFlux.Solve(in left, in right, settings.AllMachCorrection, out EulerFaceFlux flux);
                Store(
                    in flux, EulerUpwindSide.Self, flux.UpwindIsLeft ? lowerIndex : upperIndex, faceArea, scratch,
                    face);

                scratch.FaceNormalUpper[face] = scratch.FaceNormal[face];
                return;
            }

            HllcFlux.SolveWall(in left, wallIsOnRight: true, out EulerFaceFlux lowerWall);
            HllcFlux.SolveWall(in right, wallIsOnRight: false, out EulerFaceFlux upperWall);
            if (faceFactor > 0f)
            {
                HllcFlux.Solve(in left, in right, settings.AllMachCorrection, out EulerFaceFlux flux);
                SquareMetre openArea = faceFactor * faceArea;
                Store(
                    in flux, EulerUpwindSide.Self, flux.UpwindIsLeft ? lowerIndex : upperIndex, openArea, scratch,
                    face);

                scratch.FaceNormal[face] =
                    SplitNormalMomentum(flux.NormalMomentum, lowerWall.NormalMomentum, faceArea, openArea);
                scratch.FaceNormalUpper[face] =
                    SplitNormalMomentum(flux.NormalMomentum, upperWall.NormalMomentum, faceArea, openArea);
            }
            else
            {
                StoreNone(scratch, face);
                scratch.FaceUpwind[face].UpwindIndex = lowerIndex;
                scratch.FaceNormal[face] = lowerWall.NormalMomentum * faceArea;
                scratch.FaceNormalUpper[face] = upperWall.NormalMomentum * faceArea;
            }

            return;
        }

        if (lowerAir)
        {
            SolveOneSided<RestrictedFaces>(
                workspace, read, axis, lowerIndex, 2 * axis + 1, faceArea, settings, scratch, face);
        }
        else if (upperAir)
        {
            SolveOneSided<RestrictedFaces>(
                workspace, read, axis, upperIndex, 2 * axis, faceArea, settings, scratch, face);
        }
        else
        {
            StoreNone(scratch, face);
        }

        scratch.FaceNormalUpper[face] = scratch.FaceNormal[face];
    }

    /// <summary>
    ///     Solves the face of an air cell whose other side is not an air cell of this chunk: an air cell of the
    ///     neighbouring chunk, a void, or a wall.
    /// </summary>
    /// <param name="workspace">The chunk's workspace.</param>
    /// <param name="read">This chunk's read buffer.</param>
    /// <param name="axis">The sweep axis.</param>
    /// <param name="cellIndex">The air cell.</param>
    /// <param name="direction">The direction slot of the face, seen from the cell.</param>
    /// <param name="faceArea">Area of one voxel face.</param>
    /// <param name="settings">The stage's settings.</param>
    /// <param name="scratch">The worker's scratch, which receives the face's rates and upwind cell.</param>
    /// <param name="face">Index of the face in the scratch face arrays.</param>
    /// <remarks>
    ///     <para>
    ///         An open bit on a face that reaches here means the face leaves the chunk into an air voxel of a
    ///         registered neighbour. If that neighbour has a workspace this sweep, the face is the shared-face
    ///         Riemann problem described on the class, with the lower global coordinate on the left regardless of
    ///         which chunk this is. Otherwise the face is a wall for this sweep, and the neighbour is requested for
    ///         activation when the pressures differ by more than <see cref="EulerFlowConfig.WakePressureDelta" /> or
    ///         this cell moves normal to the face faster than <see cref="EulerFlowConfig.WakeSpeed" />. Slower
    ///         motion reflects off the wall and carries no gas into the neighbour. The neighbour's pressure is its live <see cref="AtmosSolverChunk.Pressure" />, which nothing writes while
    ///         the chunk has no workspace, and its momentum is zero by invariant.
    ///     </para>
    ///     <para>
    ///         Gas that crosses into a void cell is gone. The void cell is never updated. A trace cell presents as
    ///         the vacuum state, so the face is an expansion into vacuum and the trace cell can only receive.
    ///     </para>
    ///     <para>
    ///         Under <see cref="RestrictedFaces" />, a face into an active neighbour or a void with factor
    ///         <c>k &lt; 1</c> is split by area as <see cref="SolveRestrictedFace" /> describes. The neighbour's own
    ///         sweep reads the same <c>k</c> and solves the same open flux, so the mass, species and energy that
    ///         cross the chunk face still match bit for bit. A face into an inactive neighbour is a wall whatever
    ///         its factor.
    ///     </para>
    /// </remarks>
    private static void SolveOneSided<TFaces>(
        EulerChunkWorkspace workspace, EulerChunkState read, int axis,
        int cellIndex, int direction, SquareMetre faceArea, EulerFlowConfig settings,
        BundleScratch scratch, int face)
        where TFaces : struct, IFaceScaling
    {
        bool cellIsLeft = (direction & 1) == 1;
        EulerFaceState cell = EulerFaceState.FromCell(read, cellIndex, axis);
        EulerFaceFlux flux;
        if (EulerFaceTopology.IsOpen(workspace.OpenMask[cellIndex], direction))
        {
            ushort neighborIndex = EulerFaceTopology.NeighborIndexAcrossFace(workspace.Chunk, (ushort)cellIndex, direction);
            EulerChunkWorkspace? neighbor = workspace.NeighborWorkspaces[direction];
            if (neighbor != null)
            {
                EulerChunkState neighborRead = neighbor.Read;
                EulerFaceState other = EulerFaceState.FromCell(neighborRead, neighborIndex, axis);
                if (cellIsLeft)
                    HllcFlux.Solve(in cell, in other, settings.AllMachCorrection, out flux);
                else
                    HllcFlux.Solve(in other, in cell, settings.AllMachCorrection, out flux);

                EulerUpwindSide upwindSide = EulerUpwindSide.Self;
                int upwindIndex = cellIndex;
                if (flux.UpwindIsLeft != cellIsLeft)
                {
                    upwindSide = (direction & 1) == 1 ? EulerUpwindSide.UpperNeighbor : EulerUpwindSide.LowerNeighbor;
                    upwindIndex = neighborIndex;
                }

                if (TFaces.IsRestricted)
                {
                    StorePorous(
                        in flux, upwindSide, upwindIndex, in cell, cellIsLeft,
                        workspace.FaceFactors[cellIndex * FaceDirections.Count + direction], faceArea, scratch, face);
                }
                else
                {
                    Store(in flux, upwindSide, upwindIndex, faceArea, scratch, face);
                }

                return;
            }

            Pascal neighborPressure = workspace.NeighborChunks[direction]!.Solver.Pressure[neighborIndex];
            if (WakesNeighbor(
                    cell.NormalVelocity, cell.Pressure - neighborPressure, settings.WakeSpeed,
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

            if (TFaces.IsRestricted)
            {
                StorePorous(
                    in flux, EulerUpwindSide.Self, cellIndex, in cell, cellIsLeft,
                    workspace.FaceFactors[cellIndex * FaceDirections.Count + direction], faceArea, scratch, face);

                return;
            }
        }
        else
        {
            HllcFlux.SolveWall(in cell, cellIsLeft, out flux);
        }

        Store(in flux, EulerUpwindSide.Self, cellIndex, faceArea, scratch, face);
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
    ///     Solves the row of faces between a chunk-boundary row of a Y or Z bundle and the facing row of the active
    ///     neighbour chunk with <see cref="HllcFluxVector" />, if every face of the row is an open air-to-air face.
    /// </summary>
    /// <param name="workspace">The chunk's workspace.</param>
    /// <param name="read">This chunk's read buffer.</param>
    /// <param name="scratch">The worker's scratch.</param>
    /// <param name="axis">The sweep axis, 1 for Y or 2 for Z.</param>
    /// <param name="selfFirst">Voxel index of the first cell of this chunk's boundary row.</param>
    /// <param name="count">Number of faces in the row, which is the chunk width.</param>
    /// <param name="march">0 for the lower boundary of the bundle, or the march count for the upper one.</param>
    /// <param name="faceArea">Area of one voxel face.</param>
    /// <param name="neighborFirst">Voxel index of the first facing cell in the neighbour's read buffer.</param>
    /// <returns>
    ///     <see langword="true" /> if the row is solved. <see langword="false" /> leaves every face of the row to
    ///     <see cref="SolveFace" />, which also raises the wake requests of faces into an inactive neighbour.
    /// </returns>
    /// <remarks>
    ///     The row takes the path of <see cref="SolveOneSided{TFaces}" /> for an active neighbour: the
    ///     lower-coordinate cell is on the left, the neighbour's cell comes from its read buffer, and an upwind cell
    ///     on the neighbour's side is named by side and index. The neighbour has a workspace, so no wake request can
    ///     come from this row. A chunk with <see cref="EulerChunkWorkspace.RestrictedFaces" /> never calls it,
    ///     because a face of the row can be partly open.
    /// </remarks>
    private static bool SolveEdgeRow(
        EulerChunkWorkspace workspace, EulerChunkState read, BundleScratch scratch, int axis, int selfFirst,
        int count, int march, SquareMetre faceArea, out int neighborFirst)
    {
        neighborFirst = 0;
        TransportChunk chunk = workspace.Chunk;
        bool lowerBoundary = march == 0;
        int direction = lowerBoundary ? 2 * axis : 2 * axis + 1;
        EulerChunkWorkspace? neighbor = workspace.NeighborWorkspaces[direction];
        if (neighbor == null)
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

        EulerChunkState neighborRead = neighbor.Read;
        int firstFace = march * count;
        if (lowerBoundary)
        {
            SolveRun(
                scratch, neighborRead, axis, false, neighborFirst, read, selfFirst, count, firstFace,
                faceArea);
        }
        else
        {
            SolveRun(
                scratch, read, axis, false, selfFirst, neighborRead, neighborFirst, count, firstFace,
                faceArea);
        }

        // The species pass finds the upwind cell of an edge face through its side and index.
        int[] upperMask = scratch.FaceUpperMask;
        EulerFaceUpwind[] faceUpwind = scratch.FaceUpwind;
        EulerUpwindSide neighborSide = lowerBoundary ? EulerUpwindSide.LowerNeighbor : EulerUpwindSide.UpperNeighbor;
        for (int i = 0; i < count; i++)
        {
            // The mask is set where the upwind cell is the higher-coordinate one. That is this chunk's cell on the
            // lower boundary and the neighbour's cell on the upper one.
            bool upwindIsSelf = (upperMask[firstFace + i] != 0) == lowerBoundary;
            ref EulerFaceUpwind upwind = ref faceUpwind[firstFace + i];
            upwind.UpwindSide = upwindIsSelf ? EulerUpwindSide.Self : neighborSide;
            upwind.UpwindIndex = upwindIsSelf ? selfFirst + i : neighborFirst + i;
        }

        return true;
    }

    /// <summary>
    ///     Solves a run of interior faces whose cells are all air with <see cref="HllcFluxVector" /> and stores the
    ///     rates exactly as <see cref="Store" /> does, into the bundle's per-field face arrays.
    /// </summary>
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
    private static void SolveRun(
        BundleScratch scratch, EulerChunkState cells, int axis, bool alongMarch, int firstLower,
        EulerChunkState upperCells, int upperFirst, int count, int firstFace, SquareMetre faceArea)
    {
        var lowerFields = new CellLanes(cells, axis);
        var upperFields = new CellLanes(upperCells, axis);
        int upperOffset = alongMarch ? firstLower + 1 : upperFirst;
        if (alongMarch)
            upperFields = lowerFields;

        PerSecond[] speciesRate = scratch.FaceSpeciesRate;
        Newton[] normalRate = scratch.FaceNormal;
        Newton[] tangential1Rate = scratch.FaceTangential1;
        Newton[] tangential2Rate = scratch.FaceTangential2;
        Watt[] energyRate = scratch.FaceEnergy;
        int[] upperMask = scratch.FaceUpperMask;

        int width = HllcFluxVector.Width;
        Vector<SquareMetre> area = new((float)faceArea);
        Span<float> spill = stackalloc float[width];
        Span<int> maskSpill = stackalloc int[width];
        for (int first = 0; first < count; first += width)
        {
            HllcLanes left = lowerFields.Load(firstLower + first);
            HllcLanes right = upperFields.Load(upperOffset + first);
            HllcLaneFlux flux = HllcFluxVector.Solve(in left, in right);
            Vector<PerSecond> species = flux.SpeciesWeight * area;
            Vector<Newton> normal = flux.NormalMomentum * area;
            Vector<Newton> tangential1 = flux.Tangential1Momentum * area;
            Vector<Newton> tangential2 = flux.Tangential2Momentum * area;
            Vector<Watt> energy = flux.Energy * area;
            Vector<int> upwindIsUpper = ~flux.UpwindIsLeft;

            int face = firstFace + first;
            if (first + width <= count)
            {
                species.CopyTo(speciesRate, face);
                normal.CopyTo(normalRate, face);
                tangential1.CopyTo(tangential1Rate, face);
                tangential2.CopyTo(tangential2Rate, face);
                energy.CopyTo(energyRate, face);
                upwindIsUpper.CopyTo(upperMask, face);
                continue;
            }

            // One spill buffer carries five quantities in turn, so it stays a plain float span and each store
            // into it drops the unit. The typed copy out of it restores the unit.
#pragma warning disable QNT002
            int lanes = count - first;
            species.CopyTo(spill);
            spill[..lanes].CopyTo(speciesRate.AsSpan(face));
            normal.CopyTo(spill);
            spill[..lanes].CopyTo(normalRate.AsSpan(face));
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

    /// <summary>
    ///     The eight cell field arrays the face kernel reads, picked for one sweep axis.
    /// </summary>
    /// <remarks>
    ///     The normal and tangential velocities follow <see cref="EulerFaceState.FromCell(EulerChunkState, int, int)" />'s cyclic order.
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

    private static void Store(
        in EulerFaceFlux flux, EulerUpwindSide upwindSide, int upwindIndex, SquareMetre faceArea,
        BundleScratch scratch, int face)
    {
        scratch.FaceSpeciesRate[face] = flux.SpeciesWeight * faceArea;
        scratch.FaceNormal[face] = flux.NormalMomentum * faceArea;
        scratch.FaceTangential1[face] = flux.Tangential1Momentum * faceArea;
        scratch.FaceTangential2[face] = flux.Tangential2Momentum * faceArea;
        scratch.FaceEnergy[face] = flux.Energy * faceArea;
        ref EulerFaceUpwind upwind = ref scratch.FaceUpwind[face];
        upwind.UpwindSide = upwindSide;
        upwind.UpwindIndex = upwindIndex;
    }

    /// <summary>
    ///     Stores a one-sided face with factor <paramref name="faceFactor" />: the open flux over <c>k·A</c> and the
    ///     wall flux of <paramref name="cell" /> over <c>(1 − k)·A</c>.
    /// </summary>
    /// <remarks>
    ///     <c>k = 1</c> stores the open flux alone, with the bits of <see cref="Store" />.
    /// </remarks>
    private static void StorePorous(
        in EulerFaceFlux open, EulerUpwindSide upwindSide, int upwindIndex, in EulerFaceState cell, bool cellIsLeft,
        Scalar faceFactor, SquareMetre faceArea, BundleScratch scratch, int face)
    {
        if (faceFactor == 1f)
        {
            Store(in open, upwindSide, upwindIndex, faceArea, scratch, face);
            return;
        }

        SquareMetre openArea = faceFactor * faceArea;
        Store(in open, upwindSide, upwindIndex, openArea, scratch, face);
        HllcFlux.SolveWall(in cell, cellIsLeft, out EulerFaceFlux wall);
        scratch.FaceNormal[face] = SplitNormalMomentum(open.NormalMomentum, wall.NormalMomentum, faceArea, openArea);
    }

    /// <summary>
    ///     Adds the normal momentum rate of one side of a partly open face, in newtons: the open flux over
    ///     <paramref name="openArea" /> and the side's wall flux over the rest of <paramref name="faceArea" />.
    /// </summary>
    /// <param name="open">The normal momentum flux of the open part, in pascals.</param>
    /// <param name="wall">The wall flux of the side's own cell, in pascals.</param>
    /// <param name="faceArea">The area <c>A</c> of the whole face.</param>
    /// <param name="openArea">The open area <c>k·A</c>, as the caller passes it to <see cref="Store" />.</param>
    /// <remarks>
    ///     The sum is <c>wall·A + (open − wall)·k·A</c>. Gas at rest has <c>open = wall = p</c> bitwise, so the
    ///     second term is exactly 0 and the rate has the bits of an open face, <c>p·A</c>. Do not write it as
    ///     <c>open·k·A + wall·(1 − k)·A</c>, because the two products round on their own and can miss <c>p·A</c> by
    ///     an ulp. That gives resting gas momentum, so a uniform chunk never keeps its bits.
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
    ///     <see cref="EulerFaceState.FromCell(EulerChunkState, int, int)" />'s cyclic order: <c>(axis + 1) mod 3</c> and <c>(axis + 2) mod 3</c>.
    /// </remarks>
    private static EulerCellRun CreateCellRun(
        EulerChunkWorkspace workspace, int axis, Second timeStep, TransportConfig config,
        BundleScratch scratch)
    {
        EulerChunkState read = workspace.Read;
        EulerChunkState write = workspace.Write;
        return new EulerCellRun(
            axis, timeStep, config.EulerFlow.MaxVelocity, config.VoxelVolume, config.PressurePerMoleKelvin,
            Momentum(read, axis), Momentum(read, (axis + 1) % 3), Momentum(read, (axis + 2) % 3), read.Energy,
            Momentum(write, axis), Momentum(write, (axis + 1) % 3), Momentum(write, (axis + 2) % 3), write.Energy,
            write.Mass, write.TotalMoles, write.HeatCapacity, write,
            scratch.FaceNormal, workspace.RestrictedFaces ? scratch.FaceNormalUpper : scratch.FaceNormal,
            scratch.FaceTangential1, scratch.FaceTangential2, scratch.FaceEnergy,
            scratch.Mass, scratch.TotalMoles, scratch.HeatCapacity, scratch.NonFiniteSpecies);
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
    ///     Per-worker scratch for <see cref="SweepBundle" />.
    /// </summary>
    [ThreadStatic]
    private static BundleScratch? t_scratch;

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

        /// <summary>
        ///     Per face, all bits set if the upwind cell is the upper one, else zero.
        /// </summary>
        /// <remarks>
        ///     This array and <see cref="FaceSpeciesRate" /> are one vector longer than the face count. A species flux
        ///     run shorter than a vector loads a whole vector of both (<see cref="EulerSpeciesKernel.FaceFluxRun" />),
        ///     and the pad keeps the load inside the array.
        /// </remarks>
        public int[] FaceUpperMask = [];
        public int[] FixupFaces = [];

        /// <summary>
        ///     The upwind cell of every face the scalar solver handled.
        /// </summary>
        public EulerFaceUpwind[] FaceUpwind = [];

        /// <summary>
        ///     Species, momentum, and energy rates of every face, indexed like <see cref="FaceUpwind" />. They are
        ///     per-second rates, positive from the lower-coordinate cell to the higher one, already multiplied by the
        ///     face area. The cell update reads these. Both the scalar solver and the vector kernel write them directly.
        /// </summary>
        public PerSecond[] FaceSpeciesRate = [];
        public Newton[] FaceNormal = [];

        /// <summary>
        ///     The normal momentum rate of each face as its upper cell takes it. Only a chunk with
        ///     <see cref="EulerChunkWorkspace.RestrictedFaces" /> writes it.
        /// </summary>
        public Newton[] FaceNormalUpper = [];
        public Newton[] FaceTangential1 = [];
        public Newton[] FaceTangential2 = [];
        public Watt[] FaceEnergy = [];
        public JoulePerKelvin64[] HeatCapacity = [];
        public Kilogram[] Mass = [];
        public bool[] NonFiniteSpecies = [];
        public Mole[] TotalMoles = [];

        /// <summary>
        ///     Whether the vector kernel solved each interior face, indexed like <see cref="FaceUpwind" />. A bundle
        ///     clears its faces before the face solve.
        /// </summary>
        public bool[] VectorFace = [];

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
