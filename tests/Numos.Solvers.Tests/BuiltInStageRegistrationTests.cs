using System.Reflection;
using System.Runtime.Loader;
using Numos.API;
using Numos.CoreSim;
using Numos.CoreSim.State;
using Numos.Solvers.Euler;

namespace Numos.Solvers.Tests;

[TestFixture]
public sealed class BuiltInStageRegistrationTests
{
    /// <summary>
    ///     The layout and solver catalogs are process-wide and never forget an entry, and this assembly registers
    ///     <c>Numos.Solvers</c> when it loads. A separate load context has its own copy of <c>Numos.API</c> with empty
    ///     catalogs, so a world made there has no default layout.
    /// </summary>
    [Test]
    public void AWorld_WithoutNumosSolversRegistered_ThrowsAndNamesTheCall()
    {
        string directory = Path.GetDirectoryName(typeof(AtmosWorld).Assembly.Location)!;
        var context = new IsolatedNumosContext(directory);
        try
        {
            Assembly api = context.LoadFromAssemblyName(new AssemblyName("Numos.API"));
            Type world = api.GetType(typeof(AtmosWorld).FullName!, throwOnError: true)!;
            Assert.That(world, Is.Not.SameAs(typeof(AtmosWorld)), "the test needs its own copy of Numos.API");

            var exception = Assert.Throws<TargetInvocationException>(() => Activator.CreateInstance(world));

            Assert.That(exception!.InnerException, Is.TypeOf<InvalidOperationException>());
            Assert.That(
                exception.InnerException!.Message,
                Does.Contain("default solver layout").And.Contain("NumosModule.EnsureRegistered()"));
            Assert.That(
                context.Assemblies.Select(static assembly => assembly.GetName().Name),
                Does.Not.Contain("Numos.Solvers"));
        }
        finally
        {
            context.Unload();
        }
    }

    /// <summary>
    ///     <c>NumosModule.EnsureRegistered()</c> runs every module initializer of <c>Numos.Solvers</c>: the generated
    ///     one that fills the solver catalog and the hand-written one in <see cref="NumosLayouts" /> that registers the
    ///     default layout. A fresh load context shows that the call alone is enough to create a world.
    /// </summary>
    [Test]
    public void EnsureRegistered_RegistersTheDefaultLayoutAndItsStages()
    {
        string directory = Path.GetDirectoryName(typeof(AtmosWorld).Assembly.Location)!;
        var context = new IsolatedNumosContext(directory);
        try
        {
            Assembly api = context.LoadFromAssemblyName(new AssemblyName("Numos.API"));
            Assembly solvers = context.LoadFromAssemblyName(new AssemblyName("Numos.Solvers"));
            Assert.That(solvers, Is.Not.SameAs(typeof(NumosLayouts).Assembly), "the test needs its own Numos.Solvers");

            solvers.GetType("Numos.Solvers.NumosModule", throwOnError: true)!
                .GetMethod("EnsureRegistered")!
                .Invoke(null, null);

            Type worldType = api.GetType(typeof(AtmosWorld).FullName!, throwOnError: true)!;
            using var world = (IDisposable)Activator.CreateInstance(worldType)!;
            object solversPipeline = worldType.GetProperty(nameof(AtmosWorld.Solvers))!.GetValue(world)!;
            var steps = (System.Collections.IEnumerable)solversPipeline.GetType()
                .GetProperty(nameof(AtmosWorldSolverPipeline.Steps))!
                .GetValue(solversPipeline)!;
            string[] names = steps.Cast<object>()
                .Select(static step => (string)step.GetType().GetProperty(nameof(AtmosWorldSolverStep.Name))!.GetValue(step)!)
                .ToArray();

            Assert.That(names, Is.EqualTo(NumosLayouts.Euler.Stages));
        }
        finally
        {
            context.Unload();
        }
    }

    [Test]
    public void AWorld_WithNumosSolversRegistered_HasEveryDefaultStage()
    {
        foreach (AtmosTransportModel model in Enum.GetValues<AtmosTransportModel>())
        {
            using var world = new AtmosWorld(new AtmosConfig(), NumosLayouts.Get(model));
            Assert.That(
                world.Solvers.Steps.Select(static step => step.Name),
                Is.EqualTo(NumosLayouts.Get(model).Stages),
                model.ToString());
        }
    }

    /// <summary>
    ///     The Numos stages are catalog stages, so a mod's <see cref="SolverDependencyAttribute" /> member finds one by
    ///     its class, as it finds another mod's stage.
    /// </summary>
    [Test]
    public void AModStage_InjectsANumosStage()
    {
        using var world = new AtmosWorld(new AtmosConfig());
        world.CreateSimulation(1, 1, 1);
        FlowReaderSolver reader = world.Solvers.Add<FlowReaderSolver>();

        world.Tick();

        Assert.That(reader.Seen, Is.SameAs(world.Solvers.Get<EulerFlowStage>()));
    }

    /// <summary>
    ///     A layout edit that keeps a Numos stage keeps its instance. A removal and a later layout that names the stage
    ///     again put the same instance back, as for a mod's catalog stage.
    /// </summary>
    [Test]
    public void ANumosStage_KeepsItsInstanceAcrossLayoutEditsAndRemovals()
    {
        using var world = new AtmosWorld(new AtmosConfig());
        world.CreateSimulation(1, 1, 1);
        EulerFlowStage flow = world.Solvers.Get<EulerFlowStage>();
        var defaults = world.Solvers.Steps
            .Select(static step => new AtmosWorldSolverLayoutEntry(step.Name, step.IsEnabled))
            .ToArray();

        world.Solvers.SetLayout(defaults.Reverse().ToArray());
        world.Solvers.SetInterval(NumosStages.EulerFlow, 32);
        world.Solvers.SetEnabled(NumosStages.EulerFlow, false);
        world.Solvers.SetEnabled(NumosStages.EulerFlow, true);
        world.Solvers.SetLayout(defaults);
        world.Tick();
        var kept = world.Solvers.Steps.Single(static step => step.Name == NumosStages.EulerFlow);
        Assert.Multiple(() =>
        {
            Assert.That(world.Solvers.Get<EulerFlowStage>(), Is.SameAs(flow));
            Assert.That(kept.Interval, Is.EqualTo(32), "a layout entry with interval zero keeps the interval");
        });

        Assert.That(world.Solvers.Remove<EulerFlowStage>(), Is.True);
        Assert.That(world.Solvers.TryGet(out EulerFlowStage? _), Is.False);
        world.Solvers.SetLayout(defaults);
        Assert.That(world.Solvers.Get<EulerFlowStage>(), Is.SameAs(flow));
    }

    /// <summary>
    ///     Loads each Numos assembly again from the test output, so its static state, such as the solver catalog, starts
    ///     empty. Other assemblies come from the default context.
    /// </summary>
    private sealed class IsolatedNumosContext(string directory) : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (assemblyName.Name is not { } name || !name.StartsWith("Numos.", StringComparison.Ordinal))
                return null;

            string path = Path.Combine(directory, name + ".dll");
            return File.Exists(path) ? LoadFromAssemblyPath(path) : null;
        }
    }
}

/// <summary>
///     A mod stage that depends on the Numos <c>euler-flow</c> stage.
/// </summary>
[AtmosSolver("numos-solvers-tests/flow-reader", Interval = 1)]
internal sealed partial class FlowReaderSolver : IAtmosWorldSolver
{
    [NumosIgnore]
    internal EulerFlowStage? Seen;

    [SolverDependency]
    private partial EulerFlowStage Flow { get; }

    public void Solve(AtmosWorldSolverContext context)
    {
        Seen = Flow;
    }
}
