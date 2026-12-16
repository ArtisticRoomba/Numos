using Numos.Solvers;

/// <summary>
///     Registers the built-in Numos stages once for every test in the assembly, because each world needs them.
/// </summary>
/// <remarks>
///     The fixture has no namespace, so NUnit runs it before the tests of every namespace.
/// </remarks>
[SetUpFixture]
public sealed class NumosSolversSetUp
{
    [OneTimeSetUp]
    public void RegisterBuiltInStages()
    {
        NumosModule.EnsureRegistered();
    }
}