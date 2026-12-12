namespace ASync.Agent.Control;

/// <summary>The agent's state in words, as the app's status pill and <c>async-cli status</c> show it.</summary>
public static class AgentStates
{
    public static string Describe(AgentState state) => state switch
    {
        AgentState.Connected => "Connected",
        AgentState.Connecting => "Connecting…",
        AgentState.Reconnecting => "Reconnecting…",
        AgentState.Offline => "Offline",
        AgentState.Revoked => "Removed from the account",
        AgentState.Stopping => "Stopping…",
        _ => "Not enrolled",
    };
}
