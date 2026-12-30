using System.Globalization;
using Numos.API;
using Numos.CoreSim;
using Numos.Maths;
using Numos.Viewer.Ui;
using Numos.Viewer.Workspace;
using Numos.Workbench;

namespace Numos.Viewer;

public partial class SimulationViewer
{
    /// <summary>
    ///     The gas id that the component editor uses for the add-gas form. The components of the form are on gas 0 of
    ///     <see cref="GasDraft.NewComponents" />.
    /// </summary>
    private const int NewGasId = -1;

    private void CreateSimulationProject(
        string projectName,
        int chunkWidth,
        int chunkHeight,
        int chunkDepth,
        bool includeDefaultGases,
        string? catalogPath,
        string? layoutName = null,
        int tickRate = AtmosWorld.DefaultTickRate)
    {
        var options = new WorkbenchProjectOptions(
            projectName,
            chunkWidth,
            chunkHeight,
            chunkDepth,
            includeDefaultGases,
            layoutName,
            tickRate);

        _createProjectPending = true;
        Send(
            session =>
            {
                if (catalogPath is null)
                    session.CreateProject(options);
                else
                    session.CreateProject(options, GasCatalogYaml.Load(catalogPath).ApplyTo);
                return true;
            },
            result =>
            {
                _createProjectPending = false;
                if (result.Exception is { } exception)
                {
                    _createProjectError = DescribeFailure(exception);
                    return;
                }

                _closeCreateProjectModal = true;
                _showTreePanel = true;
                _showPropertiesPanel = true;
            });
    }

    /// <summary>
    ///     Drops every presentation object tied to the project that closed. <see cref="UpdateHost" /> calls it on the
    ///     UI thread when the frame's project epoch changes, after the host has already replaced the world.
    /// </summary>
    private void ResetProjectPresentation()
    {
        _document.Dispose();
        _document = new ProjectDocument();
        ResetActiveSurfaceCaches();
    }

    /// <summary>
    ///     Sends a chunk edit for the active simulation and shows its outcome beside the chunk controls.
    /// </summary>
    /// <param name="edit">Runs on the host thread with the simulation id. It must capture only copied values.</param>
    /// <param name="success">The feedback on success.</param>
    /// <param name="failure">Builds the feedback from the failure message.</param>
    private void SendChunkEdit(
        Action<WorkbenchSession, AtmosSimulationId> edit,
        string success,
        Func<string, string> failure)
    {
        if (_simulation is not { } simulation)
            return;

        var id = simulation.Id;
        Send(
            session =>
            {
                edit(session, id);
                return true;
            },
            result => _document.ChunkFeedback = result.Exception is { } exception
                ? new FeedbackMessage(failure(DescribeFailure(exception)), true)
                : new FeedbackMessage(success, false));
    }

    private void AddProjectChunk(Int3 position, int roomId)
    {
        _frameSceneOnNextPresentation = true;
        string label = FormatChunkPosition(position);
        SendChunkEdit(
            (session, id) => session.AddChunk(position, roomId, id),
            Locale.GetString("message-project-add-chunk", ("position", label)),
            message => Locale.GetString(
                "message-project-add-chunk-failed",
                ("position", label),
                ("message", message)));
    }

    private void RemoveProjectChunk(AtmosChunkHandle chunk)
    {
        if (_simulation is not { } simulation)
            return;

        var id = simulation.Id;
        var position = chunk.Position;
        string label = FormatChunkPosition(position);
        Send(
            session => session.RemoveChunk(position, id),
            result => _document.ChunkFeedback = result switch
            {
                { Exception: { } exception } => new FeedbackMessage(
                    Locale.GetString(
                        "message-project-remove-chunk-failed",
                        ("position", label),
                        ("message", DescribeFailure(exception))),
                    true),
                { Value: true } => new FeedbackMessage(
                    Locale.GetString("message-project-remove-chunk", ("position", label)),
                    false),
                _ => new FeedbackMessage(
                    Locale.GetString("message-project-remove-chunk-not-found", ("position", label)),
                    true)
            });
    }

    private void SealProjectChunk(AtmosChunkHandle chunk)
    {
        var position = chunk.Position;
        var displacement = _document.Displacement;
        string label = FormatChunkPosition(position);
        SendChunkEdit(
            (session, id) => session.SealChunk(position, id, displacement),
            Locale.GetString("message-project-seal-chunk", ("position", label)),
            message => Locale.GetString(
                "message-project-seal-chunk-failed",
                ("position", label),
                ("message", message)));
    }

    private void UnsleepProjectChunk(AtmosChunkHandle chunk)
    {
        var position = chunk.Position;
        SendChunkEdit(
            (session, id) => session.WakeChunk(position, id),
            Locale.GetString("message-project-unsleep-chunk", ("position", FormatChunkPosition(position))),
            static message => message);
    }

    private void FillProjectChunk(AtmosChunkHandle chunk, int classification)
    {
        var position = chunk.Position;
        var displacement = _document.Displacement;
        string label = FormatChunkPosition(position);
        SendChunkEdit(
            (session, id) => session.FillChunk(position, classification, id, displacement),
            Locale.GetString(
                "message-project-fill-chunk",
                ("position", label),
                ("classification", classification)),
            message => Locale.GetString(
                "message-project-fill-chunk-failed",
                ("position", label),
                ("message", message)));
    }

    private void AddProjectGas(GasProperties gas, GasComponentEntry[] components)
    {
        if (!_frame.HasProject)
            return;

        var configDraft = _document.ConfigDraft;
        int token = configDraft.BeginExternalApply();
        Send(
            session => session.AddGas(gas, components),
            result =>
            {
                configDraft.EndApply(token, result.Succeeded);
                _document.NewGasFeedback = result.Exception is { } exception
                    ? new FeedbackMessage(DescribeFailure(exception), true)
                    : new FeedbackMessage(
                        Locale.GetString("message-project-add-gas", ("name", gas.Name), ("id", result.Value)),
                        false);
            });
    }

    private void RemoveProjectGas(int gasId)
    {
        if (!_frame.HasProject || gasId < 0 || gasId >= Gases.Count)
            return;

        string name = Gases[gasId].Name;
        var configDraft = _document.ConfigDraft;
        int token = configDraft.BeginExternalApply();
        Send(
            session =>
            {
                session.RemoveGas(gasId);
                return true;
            },
            result =>
            {
                configDraft.EndApply(token, result.Succeeded);
                _document.GasRegistryFeedback = result.Exception is { } exception
                    ? new FeedbackMessage(DescribeFailure(exception), true)
                    : new FeedbackMessage(Locale.GetString("message-project-remove-gas", ("name", name)), false);
            });
    }

    /// <summary>
    ///     Stores one component member of a gas. The edit runs on the configuration draft first, so a value the
    ///     member rejects stays in the field, with the error below it. A registered gas then gets the same edit from
    ///     the host as one recorded change.
    /// </summary>
    /// <returns><see langword="true" /> if the member accepted the value.</returns>
    private bool SetGasComponentMember(int gasId, string key, WorkbenchStateMember member, string draftId, string? value)
    {
        var draft = _document.Gas;
        if (GetGasComponentConfig(gasId) is not { } config)
            return false;

        if (ConfigLabels.Validate(ConfigLabelKind.GasComponent, key, member, value) is { } invalid)
        {
            draft.TextDrafts[draftId] = value!;
            draft.FieldErrors[draftId] = invalid;
            return false;
        }

        WorkbenchStateMember result;
        try
        {
            result = AtmosConfigEditor.SetGasComponentMember(config, Math.Max(gasId, 0), key, member.Name, value);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            if (value != null)
                draft.TextDrafts[draftId] = value;

            draft.FieldErrors[draftId] = DescribeEditFailure(exception);
            return false;
        }

        draft.TextDrafts.Remove(draftId);
        draft.FieldErrors.Remove(draftId);
        if (gasId == NewGasId)
            return true;

        string gas = Gases[gasId].Name;
        string label = ConfigLabels.GetSectionTitle(ConfigLabelKind.GasComponent, key) +
                       ": " +
                       ConfigLabels.GetLabel(ConfigLabelKind.GasComponent, key, member);

        SendGasComponentEdit(
            session => session.SetGasComponentMember(gasId, key, member.Name, value),
            Locale.GetString(
                "message-gas-component-set",
                ("gas", gas),
                ("field", label),
                ("value", FormatMemberValue(result))));

        return true;
    }

    /// <returns><see langword="true" /> if the editor added the component to the gas.</returns>
    private bool AddGasComponent(int gasId, string key)
    {
        if (GetGasComponentConfig(gasId) is not { } config)
            return false;

        try
        {
            AtmosConfigEditor.AddGasComponent(config, Math.Max(gasId, 0), key);
        }
        catch (Exception exception) when (exception is ArgumentException or KeyNotFoundException)
        {
            SetGasComponentFeedback(gasId, new FeedbackMessage(DescribeEditFailure(exception), true));
            return false;
        }

        if (gasId == NewGasId)
            return true;

        string title = ConfigLabels.GetSectionTitle(ConfigLabelKind.GasComponent, key);
        SendGasComponentEdit(
            session => session.AddGasComponent(gasId, key),
            Locale.GetString("message-gas-component-added", ("gas", Gases[gasId].Name), ("component", title)));

        return true;
    }

    /// <returns><see langword="true" /> if the gas had the component.</returns>
    private bool RemoveGasComponent(int gasId, string key, string title)
    {
        if (GetGasComponentConfig(gasId) is not { } config ||
            !AtmosConfigEditor.RemoveGasComponent(config, Math.Max(gasId, 0), key))
            return false;

        string prefix = GasDraft.GetMemberDraftId(gasId, key, string.Empty);
        foreach (string draftId in _document.Gas.TextDrafts.Keys.Where(id => id.StartsWith(prefix, StringComparison.Ordinal)).ToArray())
            _document.Gas.TextDrafts.Remove(draftId);

        foreach (string draftId in _document.Gas.FieldErrors.Keys.Where(id => id.StartsWith(prefix, StringComparison.Ordinal))
                     .ToArray())
            _document.Gas.FieldErrors.Remove(draftId);

        if (gasId == NewGasId)
            return true;

        SendGasComponentEdit(
            session => session.RemoveGasComponent(gasId, key),
            Locale.GetString("message-gas-component-removed", ("gas", Gases[gasId].Name), ("component", title)));

        return true;
    }

    // The add-gas form edits its own placeholder configuration. For a registered gas, the editor changes the
    // configuration draft. The next sync after the host applies the change replaces that draft.
    private AtmosConfig? GetGasComponentConfig(int gasId)
    {
        if (gasId == NewGasId)
            return _document.Gas.NewComponents;

        return _frame.HasProject && _document.ConfigDraft.Value is { } config && gasId < config.GasRegistry.Count
            ? config
            : null;
    }

    private void SetGasComponentFeedback(int gasId, FeedbackMessage feedback)
    {
        if (gasId == NewGasId)
            _document.NewGasFeedback = feedback;
        else
            _document.GasRegistryFeedback = feedback;
    }

    private void SendGasComponentEdit<T>(Func<WorkbenchSession, T> work, string success)
    {
        var configDraft = _document.ConfigDraft;
        int token = configDraft.BeginExternalApply();
        Send(
            work,
            result =>
            {
                configDraft.EndApply(token, result.Succeeded);
                _document.GasRegistryFeedback = result.Exception is { } exception
                    ? new FeedbackMessage(DescribeFailure(exception), true)
                    : new FeedbackMessage(success, false);
            });
    }

    /// <summary>
    ///     Adds a reaction and selects its node. The reaction editor starts clean with the added definition, so it
    ///     shows the outcome.
    /// </summary>
    /// <param name="definition">The reaction, as <see cref="ReactionDraft.ToDefinition" /> built it.</param>
    private void AddProjectReaction(ReactionDefinition definition)
    {
        if (!_frame.HasProject || !_document.TryBeginReactionEdit())
            return;

        string equation = ReactionDefinitions.FormatEquation(definition, Gases);
        var configDraft = _document.ConfigDraft;
        var document = _document;
        var selection = document.Selection.Current;
        var context = ReactionContext;
        int token = configDraft.BeginExternalApply();
        Send(
            session =>
            {
                RequireReactionContext(session, context);
                return (Id: session.AddReaction(definition), session.DefinitionRevision);
            },
            result =>
            {
                configDraft.EndApply(token, result.Succeeded);
                if (result.Exception is { } exception)
                {
                    document.ReactionApplyPending = false;
                    document.NewReactionFeedback = new FeedbackMessage(
                        Locale.GetString("message-reaction-add-failed", ("message", DescribeFailure(exception))),
                        true);

                    return;
                }

                int reactionId = result.Value.Id;
                document.NewReactionFeedback = null;
                var feedback = new FeedbackMessage(
                    Locale.GetString("message-reaction-added", ("id", reactionId), ("equation", equation)),
                    false);

                document.PendingReactionResult = new ReactionEditResult(
                    result.Value.DefinitionRevision, reactionId, definition, selection, feedback, context.BranchId);
            });
    }

    /// <summary>
    ///     Replaces a reaction. If a kind change moves the reaction to another ID, the selection follows the ID
    ///     that the session returns.
    /// </summary>
    private void SetProjectReaction(int reactionId, ReactionDefinition definition)
    {
        var document = _document;
        var draft = document.Reaction;
        if (!_frame.HasProject || draft.LoadedId != reactionId || draft.Loaded is not { } expected ||
            !document.TryBeginReactionEdit())
            return;

        var context = ReactionContext;
        var configDraft = _document.ConfigDraft;
        int token = configDraft.BeginExternalApply();
        Send(
            session =>
            {
                RequireReaction(session, reactionId, expected);
                RequireReactionContext(session, context);
                return (Id: session.SetReaction(reactionId, definition), session.DefinitionRevision);
            },
            result =>
            {
                configDraft.EndApply(token, result.Succeeded);
                bool stillSelected = ReferenceEquals(document, _document) &&
                                     document.Selection.Current == TreeNodeId.ForReaction(reactionId) &&
                                     ReferenceEquals(document.Reaction, draft);
                if (result.Exception is { } exception)
                {
                    document.ReactionApplyPending = false;
                    if (stillSelected)
                        document.ReactionFeedback = ReactionEditFailure(reactionId, exception);
                    return;
                }

                int newId = result.Value.Id;
                document.AcceptReactionEdit(reactionId, expected, draft);
                var feedback = new FeedbackMessage(
                    newId == reactionId
                        ? Locale.GetString("message-reaction-applied", ("id", reactionId))
                        : Locale.GetString("message-reaction-applied-moved", ("old", reactionId), ("id", newId)),
                    false);

                document.PendingReactionResult = new ReactionEditResult(
                    result.Value.DefinitionRevision, newId, definition, TreeNodeId.ForReaction(reactionId), feedback, context.BranchId);
            });
    }

    /// <summary>
    ///     Selects Reactions, then removes a reaction. Reaction nodes use list positions, so after removal the same ID
    ///     can identify a different reaction. Reactions shows the result of the removal.
    /// </summary>
    private void RemoveProjectReaction(int reactionId)
    {
        if (!_frame.HasProject || reactionId < 0 || reactionId >= _frame.Reactions.Count)
            return;

        var expected = _frame.Reactions[reactionId];
        string equation = ReactionDefinitions.FormatEquation(expected, Gases);
        var context = ReactionContext;
        SelectTreeNode(TreeNodeId.Reactions);
        var configDraft = _document.ConfigDraft;
        var document = _document;
        int token = configDraft.BeginExternalApply();
        Send(
            session =>
            {
                RequireReaction(session, reactionId, expected);
                RequireReactionContext(session, context);
                session.RemoveReaction(reactionId);
                return true;
            },
            result =>
            {
                configDraft.EndApply(token, result.Succeeded);
                if (!ReferenceEquals(document, _document) || document.Selection.Current != TreeNodeId.Reactions)
                    return;

                document.ReactionFeedback = result.Exception is { } exception
                    ? ReactionEditFailure(reactionId, exception)
                    : new FeedbackMessage(
                        Locale.GetString("message-reaction-removed", ("id", reactionId), ("equation", equation)),
                        false);
            });
    }

    private static FeedbackMessage ReactionEditFailure(int reactionId, Exception exception)
    {
        return new FeedbackMessage(
            Locale.GetString(
                "message-reaction-edit-failed",
                ("id", reactionId),
                ("message", DescribeFailure(exception))),
            true);
    }

    private void InjectProjectGas(
        AtmosChunkHandle chunk,
        int x,
        int y,
        int z,
        int gasId,
        float moles,
        float temperature)
    {
        if (_simulation is not { } simulation)
            return;

        if (gasId < 0 || gasId >= Gases.Count)
        {
            _document.InjectionFeedback = Report(Locale.GetString("message-project-inject-gas-not-selected"), true);
            return;
        }

        var id = simulation.Id;
        var position = chunk.Position;
        string success = Locale.GetString(
            "message-project-inject-gas",
            ("moles", $"{moles:G}"),
            ("name", Gases[gasId].Name),
            ("pos", new Int3(x, y, z).ToString()));

        Send(
            session =>
            {
                var cell = session.GetCell(position, x, y, z, id);
                session.AddVoxelGas(cell, gasId, moles, temperature, id);
                return true;
            },
            result => _document.InjectionFeedback = result.Exception is { } exception
                ? new FeedbackMessage(
                    Locale.GetString("message-project-inject-gas-failed", ("message", DescribeFailure(exception))),
                    true)
                : new FeedbackMessage(success, false));
    }

    private void IgniteProjectSource(
        AtmosChunkHandle chunk,
        int x,
        int y,
        int z,
        float temperature,
        float volume)
    {
        if (_simulation is not { } simulation)
            return;

        var id = simulation.Id;
        var position = chunk.Position;
        string success = Locale.GetString(
            "message-project-ignition-queued",
            ("pos", new Int3(x, y, z).ToString()),
            ("chunk", FormatChunkPosition(position)),
            ("temperature", temperature.ToString("G", CultureInfo.InvariantCulture)),
            ("volume", volume.ToString("G", CultureInfo.InvariantCulture)));

        Send(
            session => session.TryQueueVoxelIgnition(session.GetCell(position, x, y, z, id), temperature, volume, id),
            result => _document.VoxelFeedback = result.Exception is { } exception
                ? new FeedbackMessage(DescribeFailure(exception), true)
                : result.Value
                    ? new FeedbackMessage(success, false)
                    : new FeedbackMessage(Locale.GetString("message-project-ignite-source-skipped"), true));
    }

    /// <summary>
    ///     Creates a standalone mixture and selects its node once a frame lists it.
    /// </summary>
    private void CreateProjectMixture(float volume, float temperature)
    {
        if (!_frame.HasProject)
            return;

        var document = _document;
        Send(
            session => session.CreateMixture(volume, temperature),
            result =>
            {
                if (!ReferenceEquals(document, _document))
                    return;

                if (result.Exception is { } exception)
                {
                    _document.NewMixtureFeedback = new FeedbackMessage(
                        Locale.GetString("message-mixture-create-failed", ("message", DescribeFailure(exception))),
                        true);

                    return;
                }

                _document.NewMixtureFeedback = null;
                _document.MixtureFeedbackId = result.Value;
                _document.MixtureFeedback = new FeedbackMessage(
                    Locale.GetString("message-mixture-created", ("number", result.Value.Slot + 1)),
                    false);

                SelectTreeNode(TreeNodeId.ForMixture(result.Value), _host.Frame.Sequence);
            });
    }

    private void SetProjectMixtureVolume(GasMixtureId id, float volume)
    {
        SendMixtureEdit(
            id,
            session => session.SetMixtureVolume(id, volume),
            Locale.GetString("message-mixture-volume-set", ("volume", QuantityFormat.Format(volume, "m³", 3))),
            draft => draft.AcceptVolume(volume));
    }

    private void SetProjectMixtureTemperature(GasMixtureId id, float temperature)
    {
        SendMixtureEdit(
            id,
            session => session.SetMixtureTemperature(id, temperature),
            Locale.GetString("message-mixture-temperature-set", ("temperature", QuantityFormat.Temperature(temperature))),
            draft => draft.AcceptTemperature(temperature));
    }

    private void AddProjectMixtureGas(GasMixtureId id, int gasId, float moles, float temperature)
    {
        SendMixtureEdit(
            id,
            session => session.AddMixtureGas(id, gasId, moles, temperature),
            Locale.GetString(
                "message-mixture-gas-added",
                ("amount", QuantityFormat.Amount(moles)),
                ("gas", FormatGas(gasId)),
                ("temperature", QuantityFormat.Temperature(temperature))));
    }

    private void SetProjectMixtureGas(GasMixtureId id, int gasId, float moles)
    {
        SendMixtureEdit(
            id,
            session => session.SetMixtureGas(id, gasId, moles),
            Locale.GetString(
                "message-mixture-gas-set",
                ("gas", FormatGas(gasId)),
                ("amount", QuantityFormat.Amount(moles))));
    }

    private void ClearProjectMixture(GasMixtureId id)
    {
        SendMixtureEdit(id, session => session.ClearMixture(id), Locale.GetString("message-mixture-cleared"));
    }

    private void IgniteProjectMixture(GasMixtureId id, float temperature, float volume)
    {
        SendMixtureEdit(
            id,
            session => session.IgniteMixture(id, temperature, volume),
            Locale.GetString(
                "message-mixture-ignited",
                ("temperature", QuantityFormat.Temperature(temperature)),
                ("volume", QuantityFormat.Format(volume, "m³", 3))));
    }

    /// <summary>
    ///     Sets each input gas of a reaction to its coefficient times <paramref name="extent" />.
    /// </summary>
    /// <param name="id">The mixture.</param>
    /// <param name="reactionId">The reaction id in the frame's list.</param>
    /// <param name="extent">The moles of reaction to prepare for.</param>
    /// <param name="equation">The reaction's equation, for the feedback.</param>
    private void FillProjectMixture(GasMixtureId id, int reactionId, float extent, string equation)
    {
        var context = ReactionContext;
        var expected = _frame.Reactions[reactionId];
        SendMixtureEdit(
            id,
            session =>
            {
                RequireReaction(session, reactionId, expected);
                RequireReactionContext(session, context);
                session.FillMixtureFromReaction(id, reactionId, extent);
            },
            Locale.GetString(
                "message-mixture-filled",
                ("equation", equation),
                ("extent", QuantityFormat.Amount(extent))));
    }

    internal static void RequireReaction(WorkbenchSession session, int id, ReactionDefinition expected)
    {
        var reactions = session.GetReactions();
        if ((uint)id >= (uint)reactions.Count || !expected.Equals(reactions[id]))
            throw new ReactionChangedException();
    }

    private (int? BranchId, long Revision) ReactionContext => (_frame.Timeline?.SelectedBranchId, _frame.DefinitionRevision);

    internal static void RequireReactionContext(WorkbenchSession session, (int? BranchId, long Revision) context)
    {
        if (session.Branches?.SelectedBranchId != context.BranchId || session.DefinitionRevision != context.Revision)
            throw new ReactionChangedException();
    }

    private sealed class ReactionChangedException() : InvalidOperationException("The reaction changed before the edit was applied.");

    /// <summary>
    ///     Releases a mixture. After success, the current project selects Mixtures if the released mixture is still
    ///     selected. Mixtures shows the result.
    /// </summary>
    private void ReleaseProjectMixture(GasMixtureId id)
    {
        if (!_frame.HasProject)
            return;

        var document = _document;
        Send(
            session =>
            {
                session.ReleaseMixture(id);
                return true;
            },
            result =>
            {
                if (!ReferenceEquals(document, _document) || document.Selection.Current != TreeNodeId.ForMixture(id))
                    return;

                document.MixtureFeedbackId = id;
                if (result.Exception is { } exception)
                {
                    _document.MixtureFeedback = MixtureEditFailure(id, exception);
                    return;
                }

                SelectTreeNode(TreeNodeId.Mixtures);
                document.MixtureFeedbackId = null;
                _document.MixtureFeedback = new FeedbackMessage(
                    Locale.GetString("message-mixture-released", ("number", id.Slot + 1)),
                    false);
            });
    }

    /// <summary>
    ///     Sends one mixture edit and shows its outcome beside the mixture controls.
    /// </summary>
    /// <param name="id">The mixture the edit names.</param>
    /// <param name="edit">Runs on the host thread. It must capture only copied values.</param>
    /// <param name="success">The feedback on success.</param>
    /// <param name="onSuccess">
    ///     If the edit causes no exception, the viewer calls this callback when the project document is the same.
    ///     The selection and draft must also be for the edited mixture.
    /// </param>
    private void SendMixtureEdit(
        GasMixtureId id,
        Action<WorkbenchSession> edit,
        string success,
        Action<MixtureDraft>? onSuccess = null)
    {
        if (!_frame.HasProject)
            return;

        var document = _document;
        Send(
            session =>
            {
                edit(session);
                return true;
            },
            result =>
            {
                if (!ReferenceEquals(document, _document) || document.Selection.Current != TreeNodeId.ForMixture(id))
                    return;

                document.MixtureFeedbackId = id;
                if (result.Exception is { } exception)
                {
                    _document.MixtureFeedback = MixtureEditFailure(id, exception);
                    return;
                }

                if (document.Mixture.LoadedId == id)
                    onSuccess?.Invoke(document.Mixture);

                _document.MixtureFeedback = new FeedbackMessage(success, false);
            });
    }

    private static FeedbackMessage MixtureEditFailure(GasMixtureId id, Exception exception)
    {
        return new FeedbackMessage(
            Locale.GetString(
                "message-mixture-edit-failed",
                ("number", id.Slot + 1),
                ("message", DescribeFailure(exception))),
            true);
    }

    /// <summary>
    ///     Logs <paramref name="message" /> and returns it for display beside the control that caused it.
    /// </summary>
    private FeedbackMessage Report(string message, bool isError)
    {
        SetProjectMessage(message, isError);
        return new FeedbackMessage(message, isError);
    }
}
