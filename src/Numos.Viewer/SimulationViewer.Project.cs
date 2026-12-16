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
                session.CreateProject(options);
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
            "message-project-ignite-source-success",
            ("pos", new Int3(x, y, z).ToString()),
            ("chunk", FormatChunkPosition(position)),
            ("temperature", temperature.ToString("G", CultureInfo.InvariantCulture)));

        Send(
            session =>
            {
                session.IgniteVoxel(session.GetCell(position, x, y, z, id), temperature, volume, id);
                return true;
            },
            result => _document.VoxelFeedback = result.Exception is { } exception
                ? new FeedbackMessage(DescribeFailure(exception), true)
                : Report(success, false));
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