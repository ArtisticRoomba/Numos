using Numos.CoreSim.Datatypes.Primitives;
using Numos.CoreSim.State;
using Numos.Maths;
using Numos.Serialization;

namespace Numos.API.Tests;

/// <summary>
///     What replay checks about a command recorded as thrown, and what the host gets when recording the throw fails.
/// </summary>
public sealed partial class SolverCommandTests
{
    public enum InjectorFailure : byte
    {
        AfterBoth,
        OtherTypeFirst,
        SameTypeAfterFirst
    }

    private const string InjectorName = "tests/commands/injector";

    [Test]
    public void ThrownCommand_FailsReplayWhenItThrowsAnotherType()
    {
        using var world = CreateInjectorWorld(out var injector, out var simulation, out var chunk);
        var start = world.CaptureCheckpoint();
        world.StartRecording();
        Assert.That(
            () => injector.InjectThenFail(simulation.GetCellRef(chunk, 0), simulation.GetCellRef(chunk, 1), 2f),
            Throws.ArgumentException);

        var recording = world.StopRecording();
        var before = world.ComputeStateHash();

        // The replayed body throws another type before it injects anything. This guards against a replay that
        // accepts any throw for a call recorded as thrown.
        injector.Failure = InjectorFailure.OtherTypeFirst;
        var diverged = Record.Exception(() => world.ReplayTo(start, recording));

        Assert.That(diverged, Is.TypeOf<AtmosReplayCommandDivergedException>());
        var command = (AtmosReplayCommandDivergedException)diverged!;
        Assert.Multiple(() =>
        {
            Assert.That(command.RecordedThrow, Is.True);
            Assert.That(command.RecordedExceptionType, Is.EqualTo(typeof(ArgumentException).FullName));
            Assert.That(command.ReplayedExceptionType, Is.EqualTo(typeof(InvalidOperationException).FullName));
            Assert.That(command.InnerException, Is.SameAs(injector.LastFailure));
            Assert.That(command.Position, Is.EqualTo(recording.Operations.Single().Position));
            Assert.That(world.ComputeStateHash(), Is.EqualTo(before));
        });
    }

    [Test]
    public void ThrownCommand_FailsReplayWhenItThrowsTheSameTypeAtAnotherPoint()
    {
        using var world = CreateInjectorWorld(out var injector, out var simulation, out var chunk);
        var start = world.CaptureCheckpoint();
        world.StartRecording();
        Assert.That(
            () => injector.InjectThenFail(simulation.GetCellRef(chunk, 0), simulation.GetCellRef(chunk, 1), 2f),
            Throws.ArgumentException);

        var recording = world.StopRecording();
        var before = world.ComputeStateHash();

        // The replayed body throws the same type after one gas injection, not two. Only the state hash after the throw
        // tells the two calls apart.
        injector.Failure = InjectorFailure.SameTypeAfterFirst;
        var diverged = Record.Exception(() => world.ReplayTo(start, recording));

        Assert.That(diverged, Is.TypeOf<AtmosReplayCommandDivergedException>());
        var command = (AtmosReplayCommandDivergedException)diverged!;
        Assert.Multiple(() =>
        {
            Assert.That(command.RecordedExceptionType, Is.EqualTo(typeof(ArgumentException).FullName));
            Assert.That(command.ReplayedExceptionType, Is.EqualTo(command.RecordedExceptionType));
            Assert.That(command.InnerException, Is.SameAs(injector.LastFailure));
            Assert.That(command.Message, Does.Contain("world state"));
            Assert.That(world.ComputeStateHash(), Is.EqualTo(before));
        });
    }

    [Test]
    public void ThrownCommand_ReplaysWhenItThrowsTheSameWay()
    {
        using var world = CreateInjectorWorld(out var injector, out var simulation, out var chunk);
        var start = world.CaptureCheckpoint();
        world.StartRecording();
        world.Tick();
        Assert.That(
            () => injector.InjectThenFail(simulation.GetCellRef(chunk, 0), simulation.GetCellRef(chunk, 1), 2f),
            Throws.ArgumentException);

        world.Tick();
        var recording = world.StopRecording();
        var live = world.ComputeStateHash();

        world.ReplayTo(start, recording);
        Assert.That(world.ComputeStateHash(), Is.EqualTo(live));
    }

    [Test]
    public void ThrownCommandWhoseDigestFails_RecordsItWithoutTheDigestAndReleasesTheGates()
    {
        using var world = CreateInjectorWorld(out var injector, out var simulation, out var chunk);
        var start = world.CaptureCheckpoint();
        world.StartRecording();

        var caught = Record.Exception(() => injector.BreakStateThenFail());
        injector.StateBroken = false;

        // Monitors are re-entrant, so only another thread shows that the command released the gates.
        var later = Task.Run(() =>
        {
            injector.Inject(simulation.GetCellRef(chunk, 0), 1f);
            world.Tick();
        });

        Assert.That(later.Wait(TimeSpan.FromSeconds(30)), Is.True);
        var recording = world.StopRecording();
        var live = world.ComputeStateHash();

        // This guards against the getter's exceptions hiding the command's own. The digest capture reads the getter
        // first and the baseline refresh reads it again, so both fail.
        Assert.That(caught, Is.TypeOf<AggregateException>());
        var inner = ((AggregateException)caught!).InnerExceptions;
        Assert.Multiple(() =>
        {
            Assert.That(inner, Has.Count.EqualTo(3));
            Assert.That(inner[0], Is.SameAs(injector.LastFailure));
            Assert.That(inner.Skip(1), Is.EqualTo(injector.GetterFailures));
            Assert.That(
                recording.Operations.Select(static op => op.Code),
                Is.EqualTo(
                    new[]
                    {
                        AtmosWorldOperationCode.InvokeSolverCommandThrown,
                        AtmosWorldOperationCode.InvokeSolverCommand
                    }));
        });

        var thrown = (InvokeAtmosSolverCommandThrownOperation)recording.Operations[0].Operation;
        Assert.Multiple(() =>
        {
            Assert.That(thrown.ExceptionType, Is.EqualTo(typeof(InvalidOperationException).FullName));
            Assert.That(thrown.StateDigest, Is.Null);
        });

        // The golden bytes pin only an operation with a digest, so this covers the absent one through the serializer.
        using var stream = new MemoryStream();
        NumosWorldReplaySerializer.Serialize(
            stream,
            new NumosWorldReplayDocument(
                new NumosReplayMetadata("Thrown without digest", DateTimeOffset.UnixEpoch, "tests", "1.0.0", "1.0.0"),
                new AtmosWorldReplayArchive(start, recording, start.ComputeStateHash(), live)));

        stream.Position = 0;
        var read = (InvokeAtmosSolverCommandThrownOperation)NumosWorldReplaySerializer.Deserialize(stream)
            .Replay.Recording.Operations[0].Operation;

        Assert.That(read.StateDigest, Is.Null);

        // The replayed body breaks the getter again. Replay has no digest to compare for the call, so it checks only
        // the exception type and never reads the getter.
        injector.GetterFailures.Clear();
        world.ReplayTo(start, recording);
        injector.StateBroken = false;
        Assert.Multiple(() =>
        {
            Assert.That(injector.GetterFailures, Is.Empty);
            Assert.That(world.ComputeStateHash(), Is.EqualTo(live));
        });
    }

    [Test]
    public void ThrownCommandWhoseRefreshFails_RecordsItWithTheDigestAndReleasesTheGates()
    {
        using var world = CreateInjectorWorld(out var injector, out var simulation, out var chunk);
        world.StartRecording();

        // The digest capture takes the one read that the getter allows, so only the baseline refresh fails.
        injector.ReadsBeforeBreak = 1;
        var caught = Record.Exception(() => injector.BreakStateThenFail());
        injector.StateBroken = false;

        // Monitors are re-entrant, so only another thread shows that the command released the gates.
        var later = Task.Run(() =>
        {
            injector.Inject(simulation.GetCellRef(chunk, 0), 1f);
            world.Tick();
        });

        Assert.That(later.Wait(TimeSpan.FromSeconds(30)), Is.True);
        var recording = world.StopRecording();

        // This guards against a refresh failure that hides the command's exception or drops the recorded throw.
        Assert.That(caught, Is.TypeOf<AggregateException>());
        var inner = ((AggregateException)caught!).InnerExceptions;
        Assert.Multiple(() =>
        {
            Assert.That(injector.GetterFailures, Has.Count.EqualTo(1));
            Assert.That(inner, Has.Count.EqualTo(2));
            Assert.That(inner[0], Is.SameAs(injector.LastFailure));
            Assert.That(inner[1], Is.SameAs(injector.GetterFailures.Single()));
            Assert.That(
                recording.Operations.Select(static op => op.Code),
                Is.EqualTo(
                    new[]
                    {
                        AtmosWorldOperationCode.InvokeSolverCommandThrown,
                        AtmosWorldOperationCode.InvokeSolverCommand
                    }));

            Assert.That(
                ((InvokeAtmosSolverCommandThrownOperation)recording.Operations[0].Operation).StateDigest,
                Is.Not.Null);
        });
    }

    private static AtmosWorld CreateInjectorWorld(
        out InjectorSolver injector,
        out AtmosSimulation simulation,
        out AtmosChunkHandle chunk)
    {
        var world = new AtmosWorld(new TestAtmosConfig());
        simulation = world.CreateSimulation(2, 2, 1);
        chunk = simulation.CreateAndRegisterChunk(Int3.Zero);
        simulation.SetChunkClassification(chunk, new VoxelClassification(1));
        injector = new InjectorSolver { World = world };
        world.Solvers.Register(InjectorName, injector);
        return world;
    }

    /// <summary>
    ///     Injects gas through host calls, then throws at a point that a field outside the recording picks.
    /// </summary>
    public sealed partial class InjectorSolver : IAtmosWorldSolver
    {
        [NumosIgnore]
        public InjectorFailure Failure = InjectorFailure.AfterBoth;
        [NumosIgnore]
        public List<Exception> GetterFailures = [];
        [NumosIgnore]
        public Exception? LastFailure;
        [NumosIgnore]
        public int ReadsBeforeBreak;
        [NumosIgnore]
        public bool StateBroken;

        [NumosIgnore]
        public AtmosWorld? World;
        [NumosIgnore]
        private int _fragile;

        // While StateBroken is set, the getter returns ReadsBeforeBreak more times and then throws on each read. So the
        // work after a command fails to read the solver state from a read that the test picks.
        [NumosSerialize]
        public int Fragile
        {
            get
            {
                if (!StateBroken)
                    return _fragile;

                if (ReadsBeforeBreak > 0)
                {
                    ReadsBeforeBreak--;
                    return _fragile;
                }

                var failure = new InvalidOperationException("The fragile getter failed.");
                GetterFailures.Add(failure);
                throw failure;
            }
            set => _fragile = value;
        }

        public void Solve(AtmosWorldSolverContext context)
        {
        }

        [SolverCommand]
        public partial void InjectThenFail(AtmosCellRef first, AtmosCellRef second, float moles);

        [SolverCommand]
        public partial void Inject(AtmosCellRef cell, float moles);

        [SolverCommand]
        public partial void BreakStateThenFail();

        private void ApplyInjectThenFail(AtmosCellRef first, AtmosCellRef second, float moles)
        {
            if (Failure == InjectorFailure.OtherTypeFirst)
                throw LastFailure = new InvalidOperationException("The injector failed before the first inject.");

            ApplyInject(first, moles);
            if (Failure == InjectorFailure.SameTypeAfterFirst)
                throw LastFailure = new ArgumentException("The injector failed after the first inject.");

            ApplyInject(second, moles);
            throw LastFailure = new ArgumentException("The injector failed after both injects.");
        }

        private void ApplyInject(AtmosCellRef cell, float moles)
        {
            World!.TryGetSimulation(cell.Simulation, out var simulation);
            simulation!.AddGasToVoxel(cell.Chunk, cell.LocalVoxelIndex, 0, moles, 300f);
        }

        private void ApplyBreakStateThenFail()
        {
            StateBroken = true;
            throw LastFailure = new InvalidOperationException("The command failed.");
        }
    }
}