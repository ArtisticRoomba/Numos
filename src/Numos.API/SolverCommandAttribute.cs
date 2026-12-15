using JetBrains.Annotations;

namespace Numos.API;

/// <summary>
///     Declares a recorded input of a class solver, as an instance partial method the <c>Numos.API</c> source
///     generator implements.
/// </summary>
/// <remarks>
///     <para>
///         Put the attribute on an instance <see langword="partial" /> <see langword="void" /> method declaration with
///         no body, in a <see langword="partial" /> class that implements <see cref="IAtmosWorldSolver" />. Every type
///         the class is nested in must be <see langword="partial" /> too. Write the body as an instance method named
///         <c>Apply{Name}</c> with the same parameter types. The method must not be generic, and no parameter can be
///         <see langword="ref" />, <see langword="out" />, <see langword="in" />, or <see langword="params" />.
///     </para>
///     <para>
///         <c>Apply{Name}</c> can take an <see cref="AtmosWorld" /> before the command's parameters. The generated
///         code then passes the world that holds the solver, live and in replay. The world is not recorded. A restore
///         or <see cref="AtmosWorldReplayTimeline.Import" /> can replace a catalog stage with a new instance, and this
///         parameter is how that instance reaches its simulations.
///     </para>
///     <para>
///         A parameter can have any type a <c>[NumosSerialize]</c> member can have: primitives, quantity aliases,
///         enums, strings, <c>Int3</c>, handles such as <see cref="AtmosCellRef" />, types with <c>[NumosSerialize]</c>
///         members, the supported collections, and gases, which the payload stores by name.
///     </para>
///     <para>
///         Between ticks, Numos records one operation for the command and none for the host calls in it.
///         During a tick or replay, or without active recording, <c>Apply{Name}</c> runs without a new operation.
///         While a tick runs, a different thread that calls a command gets an <see cref="InvalidOperationException" />
///         and does not wait.
///     </para>
///     <para>
///         When <c>Apply{Name}</c> throws, the host calls that it made before the throw keep their effect, and the
///         generated method throws the exception again. If the replayed call throws, Numos compares the exception
///         types. If the types agree and the recording contains a state digest, Numos also compares the digests.
///         If the replayed call returns or a comparison finds a difference, replay throws
///         <see cref="AtmosReplayCommandDivergedException" />.
///         If a step after <c>Apply{Name}</c> throws, you get an
///         <see cref="AggregateException" /> that contains the exception from <c>Apply{Name}</c> first.
///     </para>
///     <para>
///         A command cannot tick, update, replay, restore, or dispose the world, or start, stop, or continue recording.
///         Between ticks a command also cannot change the solver layout.
///     </para>
///     <para>
///         When you change the name of the method, give the previous name to the attribute, so earlier recordings
///         replay. Replay aligns arguments by parameter name. It gives <see langword="default" /> for a parameter that
///         the recording does not contain, and ignores a stored argument that has no parameter with its name.
///     </para>
/// </remarks>
/// <example>
///     <code>
///     public sealed partial class FireSolver : IAtmosWorldSolver
///     {
///         [SolverCommand]
///         public partial void Ignite(AtmosCellRef cell, float temperature);
///
///         private void ApplyIgnite(AtmosCellRef cell, float temperature)
///         {
///             if (temperature &lt;= 0f)
///                 throw new ArgumentOutOfRangeException(nameof(temperature));
///
///             _burning.Add(cell);
///         }
///
///         public void Solve(AtmosWorldSolverContext context) { /* ... */ }
///     }
///
///     fire.Ignite(cell, 900f); // between ticks: applied, then recorded as one operation
///     </code>
/// </example>
[PublicAPI]
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class SolverCommandAttribute : Attribute
{
    /// <summary>
    ///     Declares a command whose wire name is the method name.
    /// </summary>
    public SolverCommandAttribute()
    {
    }

    /// <summary>
    ///     Declares a command with an explicit wire name.
    /// </summary>
    /// <param name="wireName">
    ///     The name the command id hashes. Pass the old method name after a rename. A blank name is a build error
    ///     (<c>NUMOSCOMMAND006</c>).
    /// </param>
    public SolverCommandAttribute(string wireName)
    {
        WireName = wireName;
    }

    /// <summary>
    ///     Gets the explicit wire name, or <see langword="null" /> when the command uses its method name.
    /// </summary>
    public string? WireName { get; }
}