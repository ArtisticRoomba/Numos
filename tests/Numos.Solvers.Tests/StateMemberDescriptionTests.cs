using System.Reflection;
using Numos.CoreSim;
using Numos.CoreSim.State;

namespace Numos.Solvers.Tests;

[TestFixture]
public sealed class StateMemberDescriptionTests
{
    // This assembly has a generated NumosModule of its own, which hides the Numos.Solvers one.
    private static readonly Assembly Solvers = typeof(global::Numos.Solvers.NumosModule).Assembly;

    [Test]
    public void EditableMembers_OfNumosConfigurations_HaveADescription()
    {
        global::Numos.Solvers.NumosModule.EnsureRegistered();
        var registry = new SolverConfigurationTypes();
        var checkedMembers = new List<string>();
        Assert.Multiple(() =>
        {
            foreach (string key in registry.Keys)
            {
                if (!registry.TryCreateDefault(key, out IAtmosSolverConfiguration? configuration) ||
                    configuration.GetType().Assembly != Solvers)
                {
                    continue;
                }

                Assert.That(registry.TryGetMembers(key, out IReadOnlyList<AtmosStateMember>? members), Is.True, key);
                AssertEditableMembersDescribed(key, members!, checkedMembers);
            }
        });

        Assert.That(checkedMembers, Is.Not.Empty);
    }

    [Test]
    public void EditableMembers_OfNumosGasComponents_HaveADescription()
    {
        global::Numos.Solvers.NumosModule.EnsureRegistered();
        var registry = new GasComponentTypes();
        var checkedMembers = new List<string>();
        Assert.Multiple(() =>
        {
            foreach (string key in registry.Keys)
            {
                if (!registry.TryCreateDefault(key, out GasComponentEntry? entry) ||
                    entry.ComponentType.Assembly != Solvers)
                {
                    continue;
                }

                AssertEditableMembersDescribed(key, entry.Members, checkedMembers);
            }
        });

        Assert.That(checkedMembers, Is.Not.Empty);
    }

    // Tools show a member's description as its tooltip, so an editable member without one has no explanation.
    private static void AssertEditableMembersDescribed(
        string key, IReadOnlyList<AtmosStateMember> members, List<string> checkedMembers)
    {
        foreach (AtmosStateMember member in members)
        {
            if (member.WithValue is null)
                continue;

            checkedMembers.Add(key + "." + member.Name);
            Assert.That(string.IsNullOrWhiteSpace(member.Description), Is.False, checkedMembers[^1]);
        }
    }
}
