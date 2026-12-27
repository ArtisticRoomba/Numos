using Numos.CoreSim.Replay;

namespace Numos.CoreSim.Tests;

[TestFixture]
public sealed class AtmosGasMixturePoolTests
{
    private const int Hydrogen = 0;
    private const int Oxygen = 1;
    private const int Nitrogen = 2;
    private const int Water = 3;
    private const int GasCount = 4;

    private static AtmosConfigSnapshot CreateConfig()
    {
        var hydrogen = new GasProperties
        {
            Name = "Hydrogen",
            MolarHeatCapacityAtConstantVolume = AtmosPhysicalConstants.IdealDiatomicMolarHeatCapacityAtConstantVolume,
            MolarMass = 0.002016f
        };

        var oxygen = new GasProperties
        {
            Name = "Oxygen",
            MolarHeatCapacityAtConstantVolume = AtmosPhysicalConstants.IdealDiatomicMolarHeatCapacityAtConstantVolume,
            MolarMass = 0.031998f
        };

        var nitrogen = new GasProperties
        {
            Name = "Nitrogen",
            MolarHeatCapacityAtConstantVolume = AtmosPhysicalConstants.IdealDiatomicMolarHeatCapacityAtConstantVolume,
            MolarMass = 0.028014f
        };

        var water = new GasProperties
        {
            Name = "Water Vapour",
            MolarHeatCapacityAtConstantVolume = 28f,
            LiquidId = 0,
            MolarMass = 0.018015f
        };

        var config = new AtmosConfig
        {
            GasRegistry = [hydrogen, oxygen, nitrogen, water]
        };

        return config.CreateSnapshot();
    }

    [Test]
    public void Allocate_ReusesLowestFreeSlotAfterRelease()
    {
        using var pool = new AtmosGasMixturePool();
        var first = pool.Allocate(1f, 300f);
        var second = pool.Allocate(1f, 300f);
        var third = pool.Allocate(1f, 300f);
        Assert.That(new[] { first.Slot, second.Slot, third.Slot }, Is.EqualTo(new[] { 0, 1, 2 }));

        pool.Release(second.Slot, second.Generation);
        pool.Release(first.Slot, first.Generation);

        Assert.That(pool.Allocate(1f, 300f).Slot, Is.EqualTo(0));
        Assert.That(pool.Allocate(1f, 300f).Slot, Is.EqualTo(1));
        Assert.That(pool.Allocate(1f, 300f).Slot, Is.EqualTo(3));
        Assert.That(pool.AllocatedCount, Is.EqualTo(4));
    }

    [Test]
    public void Release_BumpsGenerationAndStalesTheOldHandle()
    {
        using var pool = new AtmosGasMixturePool();
        var handle = pool.Allocate(2f, 300f);
        pool.Release(handle.Slot, handle.Generation);

        Assert.That(pool.IsLive(handle.Slot, handle.Generation), Is.False);
        Assert.That(() => pool.GetVolume(handle.Slot, handle.Generation), Throws.InvalidOperationException);
        Assert.That(() => pool.Release(handle.Slot, handle.Generation), Throws.InvalidOperationException);

        var reused = pool.Allocate(3f, 300f);
        Assert.That(reused.Slot, Is.EqualTo(handle.Slot));
        Assert.That(reused.Generation, Is.Not.EqualTo(handle.Generation));
        Assert.That(() => pool.GetVolume(handle.Slot, handle.Generation), Throws.InvalidOperationException);
        Assert.That(pool.GetVolume(reused.Slot, reused.Generation), Is.EqualTo(3f));
    }

    [Test]
    public void Allocate_AppendsASecondPageAtTheNextSlotAfterAFullPage()
    {
        using var pool = new AtmosGasMixturePool();
        for (int i = 0; i < AtmosGasMixturePool.PageSize; i++)
            Assert.That(pool.Allocate(1f, 300f).Slot, Is.EqualTo(i));

        Assert.That(pool.PageCount, Is.EqualTo(1));
        Assert.That(pool.SlotCapacity, Is.EqualTo(AtmosGasMixturePool.PageSize));

        var next = pool.Allocate(1f, 300f);
        Assert.That(next.Slot, Is.EqualTo(AtmosGasMixturePool.PageSize));
        Assert.That(pool.PageCount, Is.EqualTo(2));
        Assert.That(pool.SlotCapacity, Is.EqualTo(2 * AtmosGasMixturePool.PageSize));

        (var page, ushort cell) = pool.Resolve(next.Slot, next.Generation);
        Assert.That(page, Is.SameAs(pool.GetPage(1)));
        Assert.That(cell, Is.EqualTo(0));
        Assert.That(page.IsAwake, Is.True);
    }

    [Test]
    public void Allocate_GivesIdenticalHandlesForTheSameSequenceOnTwoPools()
    {
        static List<(int, uint)> Run()
        {
            using var pool = new AtmosGasMixturePool();
            var handles = new List<(int Slot, uint Generation)>();
            var live = new List<(int Slot, uint Generation)>();
            for (int step = 0; step < 700; step++)
            {
                if (step % 3 == 2 && live.Count > 0)
                {
                    int index = step * 7 % live.Count;
                    pool.Release(live[index].Slot, live[index].Generation);
                    live.RemoveAt(index);
                }

                var handle = pool.Allocate(1f + step % 5, 250f);
                handles.Add(handle);
                live.Add(handle);
            }

            return handles;
        }

        Assert.That(Run(), Is.EqualTo(Run()));
    }

    [Test]
    public void Allocate_RejectsInvalidVolumeAndTemperature()
    {
        using var pool = new AtmosGasMixturePool();
        Assert.That(() => pool.Allocate(0f, 300f), Throws.InstanceOf<ArgumentOutOfRangeException>());
        Assert.That(() => pool.Allocate(float.NaN, 300f), Throws.InstanceOf<ArgumentOutOfRangeException>());
        Assert.That(() => pool.Allocate(1f, -1f), Throws.InstanceOf<ArgumentOutOfRangeException>());
        Assert.That(() => pool.Allocate(1f, float.PositiveInfinity), Throws.InstanceOf<ArgumentOutOfRangeException>());
        Assert.That(pool.AllocatedCount, Is.Zero);
    }

    [Test]
    public void StructuralChanges_AreRejectedDuringATick()
    {
        using var pool = new AtmosGasMixturePool();
        var handle = pool.Allocate(1f, 300f);

        pool.BeginTick(1);
        Assert.That(() => pool.Allocate(1f, 300f), Throws.InvalidOperationException);
        Assert.That(() => pool.Release(handle.Slot, handle.Generation), Throws.InvalidOperationException);
        Assert.That(() => pool.BeginTick(2), Throws.InvalidOperationException);
        Assert.That(pool.Dispose, Throws.InvalidOperationException);
        Assert.That(() => pool.SetConfig(CreateConfig()), Throws.Nothing);
        pool.CompleteTick();

        Assert.That(() => pool.Release(handle.Slot, handle.Generation), Throws.Nothing);
    }

    [Test]
    public void MixtureOperations_UseTheCellVolume()
    {
        using var pool = new AtmosGasMixturePool();
        pool.SetConfig(CreateConfig());
        var small = pool.Allocate(1f, 300f);
        var large = pool.Allocate(4f, 300f);

        foreach (var cell in new[] { small, large })
            pool.AddGas(cell.Slot, cell.Generation, Nitrogen, 10f, 300f);

        float smallPressure = pool.GetPressure(small.Slot, small.Generation);
        float largePressure = pool.GetPressure(large.Slot, large.Generation);
        Assert.That(smallPressure, Is.EqualTo(10f * 300f * AtmosPhysicalConstants.MolarGasConstant / 1f).Within(1e-3f).Percent);
        Assert.That(largePressure, Is.EqualTo(smallPressure / 4f).Within(1e-5f).Percent);

        pool.SetVolume(large.Slot, large.Generation, 1f);
        Assert.That(pool.GetPressure(large.Slot, large.Generation), Is.EqualTo(smallPressure));
        (var page, ushort cell2) = pool.Resolve(large.Slot, large.Generation);
        Assert.That(page.TotalPressure[cell2], Is.EqualTo(smallPressure));

        Assert.That(() => pool.SetVolume(large.Slot, large.Generation, 0f), Throws.InstanceOf<ArgumentOutOfRangeException>());
        Assert.That(pool.GetVolume(large.Slot, large.Generation), Is.EqualTo(1f));

        var state = pool.Capture(large.Slot, large.Generation);
        Assert.That(state.Volume, Is.EqualTo(1f));
        Assert.That(state.Temperature, Is.EqualTo(300f));
        Assert.That(state.Gases, Is.EqualTo(new[] { KeyValuePair.Create(Nitrogen, 10f) }));
    }

    [Test]
    public void SetVolume_KeepsTheOldVolumeWhenPressureOverflows()
    {
        using var pool = new AtmosGasMixturePool();
        pool.SetConfig(CreateConfig());
        var cell = pool.Allocate(1f, 1e30f);
        pool.AddGas(cell.Slot, cell.Generation, Nitrogen, 1f, 1e30f);

        Assert.That(() => pool.SetVolume(cell.Slot, cell.Generation, 1e-30f), Throws.InvalidOperationException);
        Assert.That(pool.GetVolume(cell.Slot, cell.Generation), Is.EqualTo(1f));
    }

    [Test]
    public void SetMolesBatch_AppendsChannelsOnTheFirstPositiveAmount()
    {
        using var pool = new AtmosGasMixturePool();
        pool.SetConfig(CreateConfig());
        var target = pool.Allocate(1f, 300f);
        pool.SetMoles(target.Slot, target.Generation, Oxygen, 2f);

        pool.SetMoles(target.Slot, target.Generation,
            [new(Hydrogen, 0f), new(Nitrogen, 1f), new(Hydrogen, 3f), new(Nitrogen, 0f), new(Water, 0f)]);

        var content = pool.CaptureContent(target.Slot, target.Generation);
        AtmosGasAmount[] expected = [new(Oxygen, 2f), new(Nitrogen, 0f), new(Hydrogen, 3f)];
        Assert.That(content.Gases, Is.EqualTo(expected));
        Assert.That(content.Pressure, Is.EqualTo(pool.GetPressure(target.Slot, target.Generation)));
    }

    [TestCase(3)]
    [TestCase(65)]
    public void Replace_ReusesTheGasArrayWithoutAllocatingForExistingChannels(int channels)
    {
        using var pool = new AtmosGasMixturePool();
        var config = new AtmosConfig();
        for (int id = 0; id < channels; id++)
            config.GasRegistry.Add(new GasProperties { Name = $"Gas{id}" });

        pool.SetConfig(config.CreateSnapshot());
        var target = pool.Allocate(1f, 300f);
        for (int id = 0; id < channels; id++)
            pool.SetMoles(target.Slot, target.Generation, id, 1f);

        AtmosGasAmount[] gases = [new(Hydrogen, 2f), new(Oxygen, 1f)];
        pool.Replace(target.Slot, target.Generation,
            pool.PrepareReplacement(target.Slot, target.Generation, 300f, gases));

        pool.SetMoles(target.Slot, target.Generation, Nitrogen, 2f);
        long before = GC.GetAllocatedBytesForCurrentThread();
        var prepared = pool.PrepareReplacement(target.Slot, target.Generation, 300f, gases);
        pool.Replace(target.Slot, target.Generation, prepared);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.That(allocated, Is.Zero);
        Assert.That(pool.GetMoles(target.Slot, target.Generation, Nitrogen), Is.Zero);
        Assert.That(pool.GetTotalMoles(target.Slot, target.Generation), Is.EqualTo(3f));
    }

    [Test]
    public void MixtureOperations_RoundTripThroughCaptureAndReplace()
    {
        using var pool = new AtmosGasMixturePool();
        pool.SetConfig(CreateConfig());
        var source = pool.Allocate(2f, 300f);
        pool.AddGas(source.Slot, source.Generation, Oxygen, 3f, 400f);
        pool.AddGas(source.Slot, source.Generation, Hydrogen, 1f, 200f);
        pool.AdjustMoles(source.Slot, source.Generation, Nitrogen, 5f);
        pool.AdjustMoles(source.Slot, source.Generation, Nitrogen, -50f);
        pool.SetMoles(source.Slot, source.Generation, Water, 0.5f);

        Assert.That(pool.GetActiveGasCount(source.Slot, source.Generation), Is.EqualTo(3));
        Assert.That(pool.GetMoles(source.Slot, source.Generation, Nitrogen), Is.Zero);
        Assert.That(pool.GetTotalMoles(source.Slot, source.Generation), Is.EqualTo(4.5f));

        var state = pool.Capture(source.Slot, source.Generation);
        Assert.That(state.Gases.Select(gas => gas.Key), Is.EqualTo(new[] { Hydrogen, Oxygen, Water }));

        var target = pool.Allocate(2f, 100f);
        var prepared = pool.PrepareReplacement(target.Slot, target.Generation, state.Temperature,
            [.. state.Gases.Select(gas => new AtmosGasAmount(gas.Key, gas.Value))]);
        pool.Replace(target.Slot, target.Generation, prepared);
        var copy = pool.Capture(target.Slot, target.Generation);
        Assert.That(copy.Temperature, Is.EqualTo(state.Temperature));
        Assert.That(copy.Gases, Is.EqualTo(state.Gases));
        Assert.That(
            pool.GetPressure(target.Slot, target.Generation),
            Is.EqualTo(pool.GetPressure(source.Slot, source.Generation)));

        pool.Clear(target.Slot, target.Generation);
        Assert.That(pool.GetTotalMoles(target.Slot, target.Generation), Is.Zero);
        Assert.That(pool.GetPressure(target.Slot, target.Generation), Is.Zero);
    }
}
