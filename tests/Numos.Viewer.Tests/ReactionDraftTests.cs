using Numos.Viewer.Workspace;
using Numos.CoreSim;
using Numos.Workbench;

namespace Numos.Viewer.Tests;

[TestFixture]
public sealed class ReactionDraftTests
{
    private const int GasCount = 4;

    [OneTimeSetUp]
    public void LoadLocale() => Locale.SetCulture();

    private static readonly ReactionDefinition Linear = new()
    {
        Kind = ReactionKind.Linear,
        Inputs = [new ReactionGasAmount(0, 2f), new ReactionGasAmount(2, 1f)],
        Outputs = [new ReactionGasAmount(1, 1.5f)],
        EnergyBalance = -500f,
        RequiresIgnition = true,
        LowTemperature = 350f,
        HighTemperature = 900f,
        LowSpeed = 0.25f,
        HighSpeed = 4f,
        LowStrict = true,
        SpeedFactors =
        [
            new ReactionSpeedFactor(0, 0f, 1f, 1f, 2f, false, true),
            new ReactionSpeedFactor(0, 2f, 5f, 0.5f, 1f, true, false),
            new ReactionSpeedFactor(3, 0f, 10f, 1f, 1f, false, false)
        ]
    };

    /// <summary>
    ///     The reactions of a default project, read through the session the way the host frame reads them.
    /// </summary>
    private static IReadOnlyList<ReactionDefinition> DefaultReactions(out int gasCount)
    {
        var session = new WorkbenchSession();
        session.CreateProject(new WorkbenchProjectOptions("Reactions", 4, 4, 1, true, TickRate: 20));
        session.AddReaction(Linear);
        gasCount = session.Config!.GasRegistry.Count;
        return session.GetReactions();
    }

    [Test]
    public void LoadThenToDefinition_RoundTripsBothKinds()
    {
        var reactions = DefaultReactions(out int gasCount);
        Assert.That(reactions.Select(static reaction => reaction.Kind),
            Is.EqualTo(new[] { ReactionKind.Linear, ReactionKind.Standard }));

        for (int reactionId = 0; reactionId < reactions.Count; reactionId++)
        {
            var draft = new ReactionDraft();
            draft.Load(reactionId, reactions[reactionId]);

            Assert.Multiple(() =>
            {
                Assert.That(draft.ToDefinition(), Is.EqualTo(reactions[draft.LoadedId!.Value]));
                Assert.That(draft.IsDirty, Is.False);
                Assert.That(draft.Validate(gasCount), Is.Null);
            });
        }
    }

    [Test]
    public void LoadedLinearReaction_EqualsTheConfigForm()
    {
        var reactions = DefaultReactions(out _);
        var draft = new ReactionDraft();
        draft.Load(0, Linear);

        Assert.That(draft.ToDefinition(), Is.EqualTo(reactions[0]));
    }

    [Test]
    public void ToDefinition_SortsRowsByGasId_AndLeavesOutTheOtherKind()
    {
        var draft = new ReactionDraft();
        draft.Inputs.Clear();
        draft.Inputs.Add(new ReactionGasRow { GasId = 2, Value = 1f });
        draft.Inputs.Add(new ReactionGasRow { GasId = 0, Value = 3f });
        draft.Exponents.Add(new ReactionGasRow { GasId = 3, Value = 0.5f });
        draft.Exponents.Add(new ReactionGasRow { GasId = 1, Value = 2f });
        draft.ArrheniusFactor = 7f;
        draft.LowSpeed = 5f;
        draft.AddSpeedFactor();

        var standard = draft.ToDefinition();
        draft.Kind = ReactionKind.Linear;
        var linear = draft.ToDefinition();

        Assert.Multiple(() =>
        {
            Assert.That(standard.Inputs, Is.EqualTo(new[] { new ReactionGasAmount(0, 3f), new ReactionGasAmount(2, 1f) }));
            Assert.That(standard.Exponents, Is.EqualTo(new[] { new ReactionGasAmount(1, 2f), new ReactionGasAmount(3, 0.5f) }));
            Assert.That(standard.ArrheniusFactor, Is.EqualTo(7f));
            Assert.That(standard.LowSpeed, Is.Zero);
            Assert.That(standard.LowTemperature, Is.Zero);
            Assert.That(standard.SpeedFactors, Is.Empty);

            Assert.That(linear.Kind, Is.EqualTo(ReactionKind.Linear));
            Assert.That(linear.ArrheniusFactor, Is.Zero);
            Assert.That(linear.Exponents, Is.Empty);
            Assert.That(linear.LowSpeed, Is.EqualTo(5f));
            Assert.That(linear.SpeedFactors, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public void EqualSpeedFactorRows_FailValidation()
    {
        var draft = new ReactionDraft { Kind = ReactionKind.Linear };
        draft.AddSpeedFactor();
        draft.AddSpeedFactor();

        Assert.That(draft.Validate(GasCount), Is.EqualTo(ReactionDraft.FactorDuplicateKey));
    }

    [Test]
    public void RowEdits_MakeTheDraftDirty_AndResetRestoresIt()
    {
        var draft = new ReactionDraft();
        draft.Load(0, Linear);

        draft.Inputs[0].Value = 3f;
        Assert.That(draft.IsDirty, Is.True);

        draft.Reset();
        Assert.Multiple(() =>
        {
            Assert.That(draft.IsDirty, Is.False);
            Assert.That(draft.Inputs[0].Value, Is.EqualTo(2f));
        });

        ReactionDraft.AddGasRow(draft.Outputs, GasCount);
        Assert.That(draft.IsDirty, Is.True);

        draft.Outputs.RemoveAt(draft.Outputs.Count - 1);
        Assert.That(draft.IsDirty, Is.False);

        draft.SpeedFactors.RemoveAt(0);
        Assert.That(draft.IsDirty, Is.True);
    }

    [Test]
    public void ReorderedRows_AreNotAnEdit()
    {
        var draft = new ReactionDraft();
        draft.Load(0, Linear);
        draft.Inputs.Reverse();
        draft.SpeedFactors.Reverse();

        Assert.That(draft.IsDirty, Is.False);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void SpeedFactorStrictness_IsAnEdit(bool low)
    {
        var draft = new ReactionDraft();
        draft.Load(0, Linear);

        if (low)
            draft.SpeedFactors[0].LowStrict = !draft.SpeedFactors[0].LowStrict;
        else
            draft.SpeedFactors[0].HighStrict = !draft.SpeedFactors[0].HighStrict;

        Assert.That(draft.IsDirty, Is.True);
    }

    [Test]
    public void Validate_PicksInvalidGasBeforeDuplicatesAndNonFiniteValuesBeforeEqualBounds()
    {
        var draft = new ReactionDraft();
        draft.Load(0, Linear);
        draft.Inputs.Add(new ReactionGasRow { GasId = draft.Inputs[0].GasId });
        draft.SpeedFactors[0].GasId = -1;
        Assert.That(draft.Validate(GasCount), Is.EqualTo(ReactionDraft.GasInvalidKey));

        draft.Reset();
        draft.HighTemperature = draft.LowTemperature;
        draft.SpeedFactors[0].HighBound = draft.SpeedFactors[0].LowBound;
        draft.SpeedFactors[1].LowFactor = float.NaN;
        Assert.That(draft.Validate(GasCount), Is.EqualTo(ReactionDraft.ValueInvalidKey));

        draft.SpeedFactors[1].LowFactor = 1f;
        Assert.That(draft.Validate(GasCount), Is.EqualTo(ReactionDraft.TemperaturesEqualKey));
    }

    [Test]
    public void AddGasRow_TakesTheLowestUnusedGas()
    {
        var rows = new List<ReactionGasRow> { new() { GasId = 0 }, new() { GasId = 2 } };

        ReactionDraft.AddGasRow(rows, 3);
        ReactionDraft.AddGasRow(rows, 3);

        Assert.Multiple(() =>
        {
            Assert.That(rows.Select(static row => row.GasId), Is.EqualTo(new[] { 0, 2, 1, 0 }));
            Assert.That(rows[2].Value, Is.EqualTo(1f));
        });
    }

    [Test]
    public void KindSwitch_OnALoadedStandardReaction_StartsFromValidLinearValues()
    {
        var reactions = DefaultReactions(out int gasCount);
        var draft = new ReactionDraft();
        draft.Load(1, reactions[1]);

        draft.Kind = ReactionKind.Linear;

        Assert.Multiple(() =>
        {
            Assert.That(draft.LowTemperature, Is.EqualTo(ReactionDraft.DefaultLowTemperature));
            Assert.That(draft.HighTemperature, Is.EqualTo(ReactionDraft.DefaultHighTemperature));
            Assert.That(draft.Validate(gasCount), Is.Null);
            Assert.That(draft.IsDirty, Is.True);
        });

        draft.Kind = ReactionKind.Standard;
        Assert.That(draft.IsDirty, Is.False);
    }

    [Test]
    public void NewDraft_IsAValidInertStandardReaction()
    {
        var draft = new ReactionDraft();
        var definition = draft.ToDefinition();

        Assert.Multiple(() =>
        {
            Assert.That(draft.LoadedId, Is.Null);
            Assert.That(draft.IsDirty, Is.False);
            Assert.That(definition.Kind, Is.EqualTo(ReactionKind.Standard));
            Assert.That(definition.Inputs, Is.EqualTo(new[] { new ReactionGasAmount(0, 1f) }));
            Assert.That(definition.ArrheniusFactor, Is.Zero);
            Assert.That(draft.Validate(GasCount), Is.Null);
            Assert.That(ReactionDefinitions.Validate(definition, GasCount), Is.Null);
        });

        draft.EnergyBalance = 5f;
        draft.Reset();
        Assert.That(draft.EnergyBalance, Is.Zero);
    }

    /// <summary>
    ///     Edits of a draft loaded from <see cref="Linear" />, keyed by case name, with the key each one should give.
    /// </summary>
    private static readonly Dictionary<string, (string? Key, Action<ReactionDraft> Edit)> Edits = BuildEdits();

    private static IEnumerable<TestCaseData> DraftEdits()
    {
        foreach (var (name, (key, _)) in Edits)
            yield return new TestCaseData(name, key).SetArgDisplayNames(name);
    }

    private static Dictionary<string, (string? Key, Action<ReactionDraft> Edit)> BuildEdits()
    {
        var edits = new Dictionary<string, (string? Key, Action<ReactionDraft> Edit)>();
        Case("no inputs", ReactionDraft.InputsRequiredKey, static draft => draft.Inputs.Clear());
        Case(
            "unregistered input",
            ReactionDraft.GasInvalidKey,
            static draft => draft.Inputs[0].GasId = GasCount);

        Case(
            "unregistered speed factor gas",
            ReactionDraft.GasInvalidKey,
            static draft => draft.SpeedFactors[0].GasId = -1);

        Case(
            "duplicate output",
            ReactionDraft.GasDuplicateKey,
            static draft => draft.Outputs.Add(new ReactionGasRow { GasId = 1 }));

        Case("zero input", ReactionDraft.AmountInvalidKey, static draft => draft.Inputs[1].Value = 0f);
        Case(
            "infinite output",
            ReactionDraft.AmountInvalidKey,
            static draft => draft.Outputs[0].Value = float.PositiveInfinity);

        Case("NaN energy", ReactionDraft.ValueInvalidKey, static draft => draft.EnergyBalance = float.NaN);
        Case("NaN speed", ReactionDraft.ValueInvalidKey, static draft => draft.HighSpeed = float.NaN);
        Case(
            "NaN factor",
            ReactionDraft.ValueInvalidKey,
            static draft => draft.SpeedFactors[1].LowFactor = float.NaN);

        Case(
            "equal temperatures",
            ReactionDraft.TemperaturesEqualKey,
            static draft => draft.HighTemperature = draft.LowTemperature);

        Case(
            "equal factor bounds",
            ReactionDraft.FactorBoundsEqualKey,
            static draft => draft.SpeedFactors[2].HighBound = draft.SpeedFactors[2].LowBound);

        Case(
            "duplicate exponent",
            ReactionDraft.GasDuplicateKey,
            static draft =>
            {
                draft.Kind = ReactionKind.Standard;
                draft.Exponents.Add(new ReactionGasRow { GasId = 2 });
                draft.Exponents.Add(new ReactionGasRow { GasId = 2 });
            });

        Case(
            "NaN Arrhenius factor",
            ReactionDraft.ValueInvalidKey,
            static draft =>
            {
                draft.Kind = ReactionKind.Standard;
                draft.ArrheniusFactor = float.NaN;
            });

        Case(
            "zero exponent",
            null,
            static draft =>
            {
                draft.Kind = ReactionKind.Standard;
                draft.Exponents.Add(new ReactionGasRow { GasId = 2, Value = 0f });
            });

        Case(
            "repeated speed factor gas",
            null,
            static draft => draft.SpeedFactors.Add(new ReactionSpeedFactorRow { GasId = 3, HighBound = 4f }));

        Case(
            "duplicate exponent on a linear reaction",
            null,
            static draft =>
            {
                draft.Exponents.Add(new ReactionGasRow { GasId = 2 });
                draft.Exponents.Add(new ReactionGasRow { GasId = 2 });
            });

        return edits;

        void Case(string name, string? key, Action<ReactionDraft> edit)
        {
            edits.Add(name, (key, edit));
        }
    }

    [TestCaseSource(nameof(DraftEdits))]
    public void Validate_ReturnsItsKey_AndAgreesWithTheWorkbench(string name, string? key)
    {
        var draft = new ReactionDraft();
        draft.Load(0, Linear);
        Edits[name].Edit(draft);

        Assert.Multiple(() =>
        {
            Assert.That(draft.Validate(GasCount), Is.EqualTo(key));
            Assert.That(ReactionDefinitions.Validate(draft.ToDefinition(), GasCount) == null, Is.EqualTo(key == null));
        });
    }

    [TestCase(0)]
    [TestCase(1)]
    public void SelectionRestoresEditsOnlyForTheOriginalPositionAndDefinition(int otherId)
    {
        using var document = new ProjectDocument();
        document.SelectReaction(0, Linear);
        document.Reaction.HighSpeed = 9f;
        var other = Linear with { EnergyBalance = 123f };
        document.SelectReaction(otherId, other);
        Assert.That(document.Reaction.IsDirty, Is.False);
        document.Reaction.HighSpeed = 7f;
        document.SelectReaction(0, Linear);
        Assert.That(document.Reaction.HighSpeed, Is.EqualTo(9f));
        document.SelectReaction(otherId, other);
        Assert.That(document.Reaction.HighSpeed, Is.EqualTo(7f));
    }

    [Test]
    public void QueuedEditRejectsAReplacementAtTheSubmittedId()
    {
        using var session = new WorkbenchSession();
        session.CreateProject(new WorkbenchProjectOptions("Reactions", 4, 4, 1, true));
        var expected = session.GetReactions()[0];
        var updated = expected with { EnergyBalance = expected.EnergyBalance + 100f };
        session.SetReaction(0, updated);
        Assert.Catch<InvalidOperationException>(() => SimulationViewer.RequireReaction(session, 0, expected));
        Assert.That(session.GetReactions()[0], Is.EqualTo(updated));
    }

    [Test]
    public void BranchAtAnEarlierTickRestoresTheDefinitionAtTheSelectedId()
    {
        using var session = new WorkbenchSession();
        using var document = new ProjectDocument();
        session.CreateProject(new WorkbenchProjectOptions("Branch", 4, 4, 1, true, TickRate: 20));
        var original = session.GetReactions()[0];
        var next = original with { Inputs = [new ReactionGasAmount(2, 1f)], EnergyBalance = 2000f };
        session.AddReaction(next);
        session.Tick();
        session.RemoveReaction(0);
        document.SelectReaction(0, session.GetReactions()[0]);
        document.Reaction.EnergyBalance = 3000f;

        session.CreateBranch();
        document.SelectReaction(0, session.GetReactions()[0]);
        Assert.That(document.Reaction.Loaded, Is.EqualTo(original));
        Assert.That(document.Reaction.IsDirty, Is.False);
        Assert.Catch<InvalidOperationException>(() => SimulationViewer.RequireReaction(session, 0, next));
    }

    [Test]
    public void SupersededEditReleasesPendingStateWithoutSelectingItsTarget()
    {
        using var document = new ProjectDocument();
        Assert.That(document.TryBeginReactionEdit(), Is.True);
        Assert.That(document.TryBeginReactionEdit(), Is.False);
        document.PendingReactionResult = new ReactionEditResult(5, 0, Linear, document.Selection.Current,
            new FeedbackMessage("Applied", false));
        Assert.That(document.FinishReactionEdit(4, [Linear]), Is.Null);
        Assert.That(document.ReactionApplyPending, Is.True);
        Assert.That(document.FinishReactionEdit(6, []), Is.Null);
        Assert.That(document.ReactionApplyPending, Is.False);
        Assert.That(document.ReactionFeedback, Is.Null);
    }

    [Test]
    public void MatchingResultSelectsAppliedDefinitionAndKeepsFeedback()
    {
        using var document = new ProjectDocument();
        var feedback = new FeedbackMessage("Applied", false);
        document.TryBeginReactionEdit();
        document.PendingReactionResult = new ReactionEditResult(3, 0, Linear, document.Selection.Current, feedback);
        Assert.That(document.FinishReactionEdit(2, []), Is.Null);
        Assert.That(document.TryBeginReactionEdit(), Is.False);
        Assert.That(document.FinishReactionEdit(3, [Linear]), Is.EqualTo(0));
        Assert.That(document.SelectReaction(0, Linear), Is.False);
        Assert.That(document.ReactionFeedback, Is.EqualTo(feedback));
        Assert.That(document.TryBeginReactionEdit(), Is.True);
    }

    [Test]
    public void InsertingLinearReactionMovesParkedStandardDraft()
    {
        using var document = new ProjectDocument();
        GasProperties[] gases = [new() { Name = "A" }];
        var standard = new ReactionDraft().ToDefinition();
        document.SyncReactionDefinitions([standard], gases);
        document.SelectReaction(0, standard);
        document.Reaction.EnergyBalance = 123f;
        document.SyncReactionDefinitions([Linear, standard], gases);
        document.SelectReaction(0, Linear);
        document.SelectReaction(1, standard);
        Assert.That(document.Reaction.LoadedId, Is.EqualTo(1));
        Assert.That(document.Reaction.EnergyBalance, Is.EqualTo(123f));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ReusingADraftOnlyGasIdInvalidatesItsRows(bool park)
    {
        using var document = new ProjectDocument();
        GasProperties[] gases = [new() { Name = "Original" }, new() { Name = "A" }];
        var standard = new ReactionDraft().ToDefinition();
        var other = standard with { EnergyBalance = 4f };
        ReactionDefinition[] reactions = [standard, other];
        document.SyncReactionDefinitions(reactions, gases);
        document.SelectReaction(0, standard);
        document.Reaction.Outputs.Add(new ReactionGasRow { GasId = 1, Value = 2f });
        document.NewReaction.Outputs.Add(new ReactionGasRow { GasId = 1, Value = 2f });
        if (park)
            document.SelectReaction(1, other);
        document.SyncReactionDefinitions(reactions, [gases[0], new GasProperties { Name = "B" }]);
        document.SelectReaction(0, standard);
        Assert.That(document.Reaction.Outputs, Is.Empty);
        Assert.That(document.NewReaction.Outputs, Is.Empty);
    }

    [Test]
    public void HostRejectsQueuedEditsAfterBranchOrConfigurationChanges()
    {
        using var session = new WorkbenchSession();
        session.CreateProject(new WorkbenchProjectOptions("Branch", 4, 4, 1, true));
        var submittedBranch = session.Branches!.SelectedBranchId;
        var revision = session.DefinitionRevision;
        session.ApplyConfiguration();
        Assert.Catch<InvalidOperationException>(() =>
            SimulationViewer.RequireReactionContext(session, (submittedBranch, revision)));
        session.CreateBranch();
        Assert.Catch<InvalidOperationException>(() =>
            SimulationViewer.RequireReactionContext(session, (submittedBranch, session.DefinitionRevision)));
    }
}
