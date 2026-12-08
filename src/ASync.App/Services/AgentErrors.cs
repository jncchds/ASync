using ASync.Agent.Control;

namespace ASync.App.Services;

public static class AgentErrors
{
    /// <summary>
    /// A request to the agent failed in a way the app shows and survives: the agent refused it, the connection broke or went away,
    /// or an answer could not be read.
    /// </summary>
    public static bool IsTransient(Exception e) => e is ControlException or IOException or InvalidDataException or ObjectDisposedException;
}
