using System.Reflection;
using Numos.Tests;

namespace Numos.Solvers.Tests;

/// <summary>
///     Pins the shape of the state types in <c>Numos.Solvers</c>.
/// </summary>
[TestFixture]
public sealed class SolversSchemaFingerprintTests
{
    /// <summary>
    ///     The combined schema fingerprint of the generated state types in <c>Numos.Solvers</c>. Only this test reads
    ///     it, and no checkpoint stores it.
    /// </summary>
    private const ulong PinnedFingerprint = 0xF6394F0C32DDA464UL;

    /// <summary>
    ///     A built-in solver state or configuration type changed shape. Decide whether
    ///     <c>AtmosWorldCheckpoint.CurrentFormatVersion</c> moves, then update <see cref="PinnedFingerprint" />.
    /// </summary>
    [Test]
    public void SolverSchemas_MatchThePinnedFingerprint()
    {
        var (combined, types) = SchemaFingerprints.Combine(typeof(Numos.Solvers.Euler.EulerFlowConfig).Assembly);

        Assert.That(types.Select(static entry => entry.Type), Does.Contain(typeof(Numos.Solvers.Euler.EulerFlowConfig)));

        if (combined != PinnedFingerprint)
            SchemaFingerprints.Print(types);

        Assert.That(
            combined,
            Is.EqualTo(PinnedFingerprint),
            $"The Numos.Solvers state schema changed. Set PinnedFingerprint to 0x{combined:X16}, and decide whether " +
            "AtmosWorldCheckpoint.CurrentFormatVersion must move. The test output lists each type's fingerprint.");
    }
}
