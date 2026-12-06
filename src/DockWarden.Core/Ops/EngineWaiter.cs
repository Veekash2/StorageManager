using DockWarden.Core.Docker;

namespace DockWarden.Core.Ops;

public static class EngineWaiter
{
    /// <summary>Polls `docker ps` (each call has its own timeout) until it answers or the overall limit passes.</summary>
    public static async Task<(bool Up, TimeSpan Waited)> WaitAsync(
        DockerCli docker, ISystemOps ops, TimeSpan limit, Action<TimeSpan>? tick, CancellationToken ct)
    {
        var start = ops.Now;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (await docker.PingAsync(ct).ConfigureAwait(false)) return (true, ops.Now - start);
            var waited = ops.Now - start;
            if (waited >= limit) return (false, waited);
            tick?.Invoke(waited);
            await ops.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
        }
    }
}
