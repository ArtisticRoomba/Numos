using Numos.API;
using Numos.CoreSim;
using Numos.Viewer.Workspace;
using Numos.Workbench;

namespace Numos.Viewer.Tests;

[TestFixture]
public sealed class MixtureDraftTests
{
    private static readonly GasMixtureId First = new(0, 1);
    private static readonly GasMixtureId Second = new(1, 1);

    [TestCase(true, true, null)]
    [TestCase(true, false, "mixture-reactions-disabled")]
    [TestCase(false, true, "mixture-reactions-missing")]
    public void IgnitionWarningUsesPublishedReactionStep(bool present, bool enabled, string? warning)
    {
        string name = present ? NumosToolDefaults.ReactionStageName : "other-stage";
        AtmosWorldSolverStep step = new(name, AtmosWorldSolverKind.Catalog, enabled, null, 1);
        Assert.That(SimulationViewer.MixtureIgnitionWarning([step]), Is.EqualTo(warning));
    }

    private static WorkbenchMixtureFrame Frame(GasMixtureId id, float volume, float temperature)
    {
        return new WorkbenchMixtureFrame(id, volume, temperature, 0f, 0f, []);
    }

    [Test]
    public void Defaults_MatchTheHydrogenFireRecipe()
    {
        var draft = new MixtureDraft();

        Assert.Multiple(() =>
        {
            Assert.That(draft.NewVolume, Is.EqualTo(1f));
            Assert.That(draft.NewTemperature, Is.EqualTo(AtmosPhysicalConstants.RoomTemperature));
            Assert.That(draft.FillExtent, Is.EqualTo(10f));
            Assert.That(draft.IgnitionTemperature, Is.EqualTo(1500f));
            Assert.That(draft.IgnitionVolume, Is.EqualTo(0.01f));
            Assert.That(draft.ValidateNew(), Is.Null);
            Assert.That(draft.ValidateIgnition(), Is.Null);
            Assert.That(draft.LoadedId, Is.Null);
        });
    }

    [Test]
    public void FirstLoad_CopiesTheFrame()
    {
        var draft = new MixtureDraft();

        Assert.Multiple(() =>
        {
            Assert.That(draft.Load(Frame(First, 2f, 350f)), Is.True);
            Assert.That(draft.LoadedId, Is.EqualTo(First));
            Assert.That(draft.Volume, Is.EqualTo(2f));
            Assert.That(draft.Temperature, Is.EqualTo(350f));
            Assert.That(draft.IsEditDirty, Is.False);
        });
    }

    [Test]
    public void CleanFields_FollowTheFrame()
    {
        var draft = new MixtureDraft();
        draft.Load(Frame(First, 2f, 350f));

        Assert.Multiple(() =>
        {
            Assert.That(draft.Load(Frame(First, 2f, 900f)), Is.False);
            Assert.That(draft.Temperature, Is.EqualTo(900f));
            Assert.That(draft.Volume, Is.EqualTo(2f));
        });
    }

    [Test]
    public void TypedField_KeepsItsValue_WhileTheOtherFollows()
    {
        var draft = new MixtureDraft();
        draft.Load(Frame(First, 2f, 350f));
        draft.Temperature = 500f;

        draft.Load(Frame(First, 3f, 900f));

        Assert.Multiple(() =>
        {
            Assert.That(draft.Temperature, Is.EqualTo(500f));
            Assert.That(draft.Volume, Is.EqualTo(3f));
            Assert.That(draft.IsEditDirty, Is.True);
        });
    }

    [Test]
    public void ApplyingOneFieldPreservesOtherEditsAndLaterInput()
    {
        var draft = new MixtureDraft();
        draft.Load(Frame(First, 2f, 350f));
        draft.Volume = 4f;
        draft.Temperature = 400f;
        draft.AcceptVolume(4f);
        draft.Load(Frame(First, 4f, 360f));
        Assert.That(draft.VolumeChanged, Is.False);
        Assert.That(draft.Temperature, Is.EqualTo(400f));
        Assert.That(draft.TemperatureChanged, Is.True);

        draft.Temperature = 450f;
        draft.AcceptTemperature(400f);
        draft.Load(Frame(First, 4f, 401f));
        Assert.That(draft.Temperature, Is.EqualTo(450f));
        Assert.That(draft.TemperatureChanged, Is.True);
    }

    [Test]
    public void Revert_CopiesTheNextFrame()
    {
        var draft = new MixtureDraft();
        draft.Load(Frame(First, 2f, 350f));
        draft.Volume = 8f;
        draft.Temperature = 500f;

        draft.Revert();
        draft.Load(Frame(First, 2f, 360f));

        Assert.Multiple(() =>
        {
            Assert.That(draft.Volume, Is.EqualTo(2f));
            Assert.That(draft.Temperature, Is.EqualTo(360f));
            Assert.That(draft.IsEditDirty, Is.False);
        });
    }

    [Test]
    public void AnotherMixture_ReplacesTypedValues()
    {
        var draft = new MixtureDraft();
        draft.Load(Frame(First, 2f, 350f));
        draft.Volume = 8f;

        Assert.Multiple(() =>
        {
            Assert.That(draft.Load(Frame(Second, 4f, 100f)), Is.True);
            Assert.That(draft.LoadedId, Is.EqualTo(Second));
            Assert.That(draft.Volume, Is.EqualTo(4f));
            Assert.That(draft.Temperature, Is.EqualTo(100f));
        });
    }

    [TestCase(0f)]
    [TestCase(-1f)]
    [TestCase(float.NaN)]
    [TestCase(float.PositiveInfinity)]
    public void InvalidVolume_IsRejected(float volume)
    {
        var draft = new MixtureDraft { NewVolume = volume, Volume = volume };

        Assert.Multiple(() =>
        {
            Assert.That(draft.ValidateNew(), Is.EqualTo(MixtureDraft.VolumeInvalidKey));
            Assert.That(draft.ValidateEditVolume(), Is.EqualTo(MixtureDraft.VolumeInvalidKey));
        });
    }

    [TestCase(-1f)]
    [TestCase(float.NaN)]
    public void InvalidTemperature_IsRejected(float temperature)
    {
        var draft = new MixtureDraft { NewTemperature = temperature, Temperature = temperature };

        Assert.Multiple(() =>
        {
            Assert.That(draft.ValidateNew(), Is.EqualTo(MixtureDraft.TemperatureInvalidKey));
            Assert.That(draft.ValidateEditTemperature(), Is.EqualTo(MixtureDraft.TemperatureInvalidKey));
        });
    }

    [Test]
    public void ZeroKelvin_IsAValidTemperature()
    {
        var draft = new MixtureDraft { NewTemperature = 0f, Temperature = 0f };

        Assert.Multiple(() =>
        {
            Assert.That(draft.ValidateNew(), Is.Null);
            Assert.That(draft.ValidateEditTemperature(), Is.Null);
        });
    }

    [Test]
    public void ZeroMoles_CanBeSetButNotAdded()
    {
        var draft = new MixtureDraft { GasId = 1, GasMoles = 0f };

        Assert.Multiple(() =>
        {
            Assert.That(draft.ValidateSetGas(2), Is.Null);
            Assert.That(draft.ValidateAddGas(2), Is.EqualTo(MixtureDraft.AddAmountInvalidKey));
        });
    }

    [Test]
    public void NegativeMoles_AreRejectedByBoth()
    {
        var draft = new MixtureDraft { GasMoles = -1f };

        Assert.Multiple(() =>
        {
            Assert.That(draft.ValidateSetGas(1), Is.EqualTo(MixtureDraft.SetAmountInvalidKey));
            Assert.That(draft.ValidateAddGas(1), Is.EqualTo(MixtureDraft.AddAmountInvalidKey));
        });
    }

    [TestCase(-1)]
    [TestCase(2)]
    public void UnregisteredGas_IsRejected(int gasId)
    {
        var draft = new MixtureDraft { GasId = gasId };

        Assert.Multiple(() =>
        {
            Assert.That(draft.ValidateAddGas(2), Is.EqualTo(MixtureDraft.GasInvalidKey));
            Assert.That(draft.ValidateSetGas(2), Is.EqualTo(MixtureDraft.GasInvalidKey));
        });
    }

    [Test]
    public void AddedGas_NeedsAValidTemperature()
    {
        var draft = new MixtureDraft { GasTemperature = float.NaN };

        Assert.That(draft.ValidateAddGas(1), Is.EqualTo(MixtureDraft.TemperatureInvalidKey));
    }

    [TestCase(0f, 0.01f)]
    [TestCase(1500f, 0f)]
    [TestCase(float.NaN, 0.01f)]
    [TestCase(1500f, float.PositiveInfinity)]
    public void InvalidIgnition_IsRejected(float temperature, float volume)
    {
        var draft = new MixtureDraft { IgnitionTemperature = temperature, IgnitionVolume = volume };

        Assert.That(draft.ValidateIgnition(), Is.EqualTo(MixtureDraft.IgnitionInvalidKey));
    }

    [Test]
    public void Fill_NeedsAReactionAndAValidExtent()
    {
        var draft = new MixtureDraft();

        Assert.Multiple(() =>
        {
            Assert.That(draft.ValidateFill(0), Is.EqualTo(MixtureDraft.ReactionInvalidKey));
            Assert.That(draft.ValidateFill(1), Is.Null);
            draft.FillExtent = 0f;
            Assert.That(draft.ValidateFill(1), Is.Null);
            draft.FillExtent = -1f;
            Assert.That(draft.ValidateFill(1), Is.EqualTo(MixtureDraft.ExtentInvalidKey));
            draft.FillExtent = 1f;
            draft.FillReactionId = 1;
            Assert.That(draft.ValidateFill(1), Is.EqualTo(MixtureDraft.ReactionInvalidKey));
        });
    }

    [Test]
    public void DefaultDraft_FillsAndIgnitesTheDefaultHydrogenFire()
    {
        using var session = new WorkbenchSession();
        session.CreateProject(new WorkbenchProjectOptions("Draft", 4, 4, 1, true, TickRate: 20));
        var draft = new MixtureDraft();
        int hydrogen = session.GetReactions()[0].Inputs[0].GasId;

        var id = session.CreateMixture(draft.NewVolume, draft.NewTemperature);
        session.FillMixtureFromReaction(id, draft.FillReactionId, draft.FillExtent);
        session.IgniteMixture(id, draft.IgnitionTemperature, draft.IgnitionVolume);
        float before = MolesOf(session.GetMixtures()[0], hydrogen);
        session.Tick(20);
        var after = session.GetMixtures()[0];

        Assert.Multiple(() =>
        {
            Assert.That(MolesOf(after, hydrogen), Is.LessThan(before));
            Assert.That(after.Temperature, Is.GreaterThan(draft.NewTemperature));
        });
    }

    private static float MolesOf(WorkbenchMixtureFrame mixture, int gasId)
    {
        foreach (var gas in mixture.Gases)
        {
            if (gas.GasId == gasId)
                return gas.Moles;
        }

        return 0f;
    }
}
