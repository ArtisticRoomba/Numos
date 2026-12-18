using Numos.API;
using Numos.Headless.Protocol;
using Numos.Workbench;

namespace Numos.Headless;

internal sealed partial class HeadlessOperations
{
    // Mixtures and reactions.

    private CommandExecution IgniteVoxel(HeadlessRequest request)
    {
        var cell = Cell(request);
        _session.IgniteVoxel(
            cell,
            Require(request.TemperatureK, "temperatureK"),
            Require(request.VolumeM3, "volumeM3"),
            ResolveSimulation(request.Simulation));

        return new CommandExecution();
    }

    private CommandExecution CreateMixture(HeadlessRequest request)
    {
        float volume = Require(request.VolumeM3, "volumeM3");
        var id = request.TemperatureK is { } temperature
            ? _session.CreateMixture(volume, temperature)
            : _session.CreateMixture(volume);

        return Result(new CommandResult { Mixture = ToInfo(id) });
    }

    private CommandExecution ReleaseMixture(HeadlessRequest request)
    {
        var id = MixtureId(request);
        OnMixture(() => _session.ReleaseMixture(id), id);
        return new CommandExecution();
    }

    private CommandExecution ClearMixture(HeadlessRequest request)
    {
        var id = MixtureId(request);
        OnMixture(() => _session.ClearMixture(id), id);
        return new CommandExecution();
    }

    private CommandExecution ListMixtures()
    {
        var mixtures = _session.GetMixtures()
            .Select(static frame => new MixtureInfo
            {
                Mixture = ToInfo(frame.Id),
                VolumeM3 = frame.Volume,
                TemperatureK = frame.Temperature,
                PressurePa = frame.Pressure,
                TotalMoles = frame.TotalMoles,
                Gases = frame.Gases
                    .Select(static gas => new MixtureGasInfo { GasId = gas.GasId, Moles = (float)gas.Moles })
                    .ToArray()
            })
            .ToArray();

        return Result(new CommandResult { Mixtures = mixtures });
    }

    private CommandExecution SetMixtureVolume(HeadlessRequest request)
    {
        var id = MixtureId(request);
        float volume = Require(request.VolumeM3, "volumeM3");
        OnMixture(() => _session.SetMixtureVolume(id, volume), id);
        return new CommandExecution();
    }

    private CommandExecution SetMixtureTemperature(HeadlessRequest request)
    {
        var id = MixtureId(request);
        float temperature = Require(request.TemperatureK, "temperatureK");
        OnMixture(() => _session.SetMixtureTemperature(id, temperature), id);
        return new CommandExecution();
    }

    private CommandExecution AddMixtureGas(HeadlessRequest request)
    {
        var id = MixtureId(request);
        int gasId = Require(request.GasId, "gasId");
        RequireRegisteredGas(gasId);
        float moles = Require(request.Moles, "moles");
        float temperature = Require(request.TemperatureK, "temperatureK");
        OnMixture(() => _session.AddMixtureGas(id, gasId, moles, temperature), id);
        return new CommandExecution();
    }

    private CommandExecution SetMixtureGas(HeadlessRequest request)
    {
        var id = MixtureId(request);
        int gasId = Require(request.GasId, "gasId");
        RequireRegisteredGas(gasId);
        float moles = Require(request.Moles, "moles");
        OnMixture(() => _session.SetMixtureGas(id, gasId, moles), id);
        return new CommandExecution();
    }

    private CommandExecution FillMixtureFromReaction(HeadlessRequest request)
    {
        var id = MixtureId(request);
        int reactionId = RequireReactionId(request);
        float extent = Require(request.Extent, "extent");
        OnMixture(() => _session.FillMixtureFromReaction(id, reactionId, extent), id);
        return new CommandExecution();
    }

    private CommandExecution IgniteMixture(HeadlessRequest request)
    {
        var id = MixtureId(request);
        float temperature = Require(request.TemperatureK, "temperatureK");
        float volume = Require(request.VolumeM3, "volumeM3");
        OnMixture(() => _session.IgniteMixture(id, temperature, volume), id);
        return new CommandExecution();
    }

    private CommandExecution ListReactions()
    {
        var reactions = _session.GetReactions().Select(ReactionPayload.FromDefinition).ToArray();
        return Result(new CommandResult { Reactions = reactions });
    }

    private CommandExecution AddReaction(HeadlessRequest request)
    {
        var definition = Require(request.Reaction, "reaction").ToDefinition();
        return Result(new CommandResult { ReactionId = _session.AddReaction(definition) });
    }

    private CommandExecution SetReaction(HeadlessRequest request)
    {
        int reactionId = RequireReactionId(request);
        var definition = Require(request.Reaction, "reaction").ToDefinition();
        return Result(new CommandResult { ReactionId = _session.SetReaction(reactionId, definition) });
    }

    private CommandExecution RemoveReaction(HeadlessRequest request)
    {
        _session.RemoveReaction(RequireReactionId(request));
        return new CommandExecution();
    }

    private static GasMixtureId MixtureId(HeadlessRequest request)
    {
        var handle = Require(request.Mixture, "mixture");
        return new GasMixtureId(
            Require(handle.Slot, "mixture.slot"),
            Require(handle.Generation, "mixture.generation"));
    }

    private int RequireReactionId(HeadlessRequest request)
    {
        int reactionId = Require(request.ReactionId, "reactionId");
        int count = _session.GetReactions().Count;
        if (reactionId < 0 || reactionId >= count)
            throw new HeadlessRequestException("reactionNotFound", $"No reaction has ID {reactionId}.");

        return reactionId;
    }

    /// <summary>
    ///     Runs a session mixture command and reports a dead id as <c>mixtureNotFound</c>.
    /// </summary>
    private static void OnMixture(Action command, GasMixtureId id)
    {
        try
        {
            command();
        }
        catch (KeyNotFoundException)
        {
            throw new HeadlessRequestException(
                "mixtureNotFound",
                $"No live mixture has slot {id.Slot} and generation {id.Generation}.");
        }
    }

    private static MixtureHandleInfo ToInfo(GasMixtureId id)
    {
        return new MixtureHandleInfo { Slot = id.Slot, Generation = id.Generation };
    }
}
