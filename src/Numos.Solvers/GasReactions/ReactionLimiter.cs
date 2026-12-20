using Numos.Maths;
using GasQueue = System.Collections.Generic.PriorityQueue<int, (float Remaining, int GasId)>;

namespace Numos.Solvers.GasReactions;

/// <summary>
///     Reduces one cell's finite, nonnegative reaction extents to fit the available material and energy.
///     The search has an iteration budget.
/// </summary>
internal readonly ref struct ReactionLimiter(
    ReadOnlySpan<Mole> mixture, Span<Mole> extents, ReactionTables tables, bool limitToFlame, Scalar burningFraction)
{
    [ThreadStatic]
    private static GasQueue? _scratch;

    private readonly ReadOnlySpan<Mole> _mixture = mixture;
    private readonly Span<Mole> _extents = extents;

    internal bool TryLimit(Joule initialEnergy)
    {
        bool canQueue = tables.HasMonotoneConsumption && float.IsFinite(initialEnergy) && initialEnergy >= 0f &&
                        (!limitToFlame || FloatMath.IsFinitePositive(burningFraction));
        GasQueue? queue = null;
        int startGas = 0;
        int maxIterations = _mixture.Length + _extents.Length + 8;
        for (int iteration = 0; iteration < maxIterations; iteration++)
        {
            var (gasId, consumption) = tables.HasIndependentGasLimits
                ? FindFirstOverdraw(startGas)
                : FindCriticalGas(ref queue, ref canQueue);
            if (gasId >= 0)
            {
                // Independent gases scale disjoint sets of extents. Earlier gases stay within
                // their limits, but rounding can leave this gas overdrawn.
                startGas = gasId;
                Scalar scale = MathF.Min(1f, MathF.Max(0f, _mixture[gasId] / Math.Abs(consumption)));
                foreach (var (reactionId, _) in tables.GasData[gasId].ConsumingReactions)
                    Scale(reactionId, scale);

                if (!float.IsFinite(scale))
                {
                    queue = null;
                    canQueue = false;
                }

                continue;
            }

            Joule energyConsumption = 0f;
            for (int i = 0; i < _extents.Length; i++)
                energyConsumption += MathF.Min(0, tables.Reactions.GetEnergyBalance(i)) * _extents[i];

            if (initialEnergy + energyConsumption >= 0)
                return true;

            Scalar energyScale = MathF.Min(1f, MathF.Max(0f, initialEnergy / Math.Abs(energyConsumption)));
            for (int i = 0; i < _extents.Length; i++)
            {
                if (tables.Reactions.GetEnergyBalance(i) >= 0)
                    continue;

                Scale(i, energyScale);
            }

            // Confirm all constraints again, even if the energy scale was nonfinite.
            startGas = 0;
            queue = null;
            canQueue = false;
        }

        return false;
    }

    private void Scale(int reactionId, Scalar scale)
    {
        ref Mole extent = ref _extents[reactionId];
        extent = MathF.Min(extent, extent * scale);
        if (extent < 1e-10f)
            extent = 0f;
    }

    private Mole GrossConsumption(int gasId)
    {
        // Sum float products in reaction order. Subtracting a large term from a rounded sum
        // can lose the entire contribution of a smaller consumer.
        Mole64 sum = 0d;
        foreach (var (reactionId, consumed) in tables.GasData[gasId].ConsumingReactions)
        {
            Mole extent = _extents[reactionId];
            // A flame can burn only its share of each reactant.
            if (limitToFlame && tables.Reactions.GetReactionIsIgnition(reactionId))
                extent /= burningFraction;

            sum += consumed * extent;
        }

        return (Mole)sum;
    }

    private (int GasId, Mole Consumption) FindFirstOverdraw(int startGas)
    {
        for (int i = startGas; i < _mixture.Length; i++)
        {
            Mole consumption = GrossConsumption(i);
            if (_mixture[i] + consumption < 0f)
                return (i, consumption);
        }

        return (-1, 0f);
    }

    private (int GasId, Mole Consumption) FindCriticalGas(ref GasQueue? queue, ref bool canQueue)
    {
        if (queue != null)
        {
            // Each term is nonpositive and can only increase as extents decrease. The queued moles
            // are lower bounds, so a current minimum wins, with the lower gas ID first on a tie.
            // Leave the winner in the queue because rounding can leave a deficit after scaling.
            while (queue.TryPeek(out int gasId, out var key))
            {
                Mole consumption = GrossConsumption(gasId);
                Mole remaining = _mixture[gasId] + consumption;
                if (remaining >= 0f)
                    queue.Dequeue();
                else if (remaining == key.Remaining)
                    return (gasId, consumption);
                else if (remaining > key.Remaining)
                    queue.DequeueEnqueue(gasId, (remaining, gasId));
                else
                {
                    canQueue = false;
                    queue = null;
                    break;
                }
            }

            if (queue != null)
                return (-1, 0f);
        }

        int critical = -1;
        Mole lowest = 0f;
        Mole criticalConsumption = 0f;
        for (int i = 0; i < _mixture.Length; i++)
        {
            Mole consumption = GrossConsumption(i);
            Mole remaining = _mixture[i] + consumption;
            if (!float.IsFinite(_mixture[i]) || _mixture[i] < 0f || float.IsNaN(remaining))
                canQueue = false;

            if (!(remaining < 0f))
                continue;

            // The first overdraw needs no queue until a second gas competes with it.
            if (canQueue && critical >= 0)
            {
                if (queue == null)
                {
                    queue = _scratch ??= new GasQueue();
                    queue.Clear();
                    queue.Enqueue(critical, (lowest, critical));
                }

                queue.Enqueue(i, (remaining, i));
            }

            if (remaining < lowest)
            {
                lowest = remaining;
                criticalConsumption = consumption;
                critical = i;
            }
        }

        if (!canQueue)
            queue = null;

        return (critical, criticalConsumption);
    }
}
