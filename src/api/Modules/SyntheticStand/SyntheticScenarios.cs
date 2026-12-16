namespace MiGO.Api.Modules.SyntheticStand;

internal enum ScenarioState
{
    Ready,
    Empty
}

internal enum ScenarioMode
{
    Synthetic
}

internal sealed record SyntheticScenario(string Id, ScenarioState State, ScenarioMode Mode);

internal interface ISyntheticScenarios
{
    SyntheticScenario? Find(string id);
}

internal sealed class SyntheticScenarios : ISyntheticScenarios
{
    public SyntheticScenario? Find(string id)
    {
        return id switch
        {
            "ready" => new("ready", ScenarioState.Ready, ScenarioMode.Synthetic),
            "empty" => new("empty", ScenarioState.Empty, ScenarioMode.Synthetic),
            _ => null
        };
    }
}
