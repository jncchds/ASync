namespace ASync.App.Services;

/// <summary>No agent service on a phone: the agent runs in the app (the setup page never shows).</summary>
public sealed class NoAgentService(string platform) : IAgentServiceManager
{
    private string Text => $"The agent runs inside the app on {platform}.";
    public Task<AgentServiceState> GetStateAsync(CancellationToken ct) => Task.FromResult(AgentServiceState.Unsupported);
    public Task<string> InstallAndStartAsync(CancellationToken ct) => Task.FromResult(Text);
    public Task<string> StartAsync(CancellationToken ct) => Task.FromResult(Text);
    public Task<string> StopAsync(CancellationToken ct) => Task.FromResult(Text);
}
