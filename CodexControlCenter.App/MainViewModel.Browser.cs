namespace CodexControlCenter.App;

public sealed partial class MainViewModel
{
    public async Task<byte[]> GetFirefoxViewAsync(string? address, CancellationToken cancellationToken)
    {
        if (SelectedControl is not { Ready: true } state || !state.Connection.IsConnected)
            throw new InvalidOperationException("Connect a chat with Firefox MCP to view its browser.");
        if (address is not null && (MonitorOnly || state.Busy))
            throw new InvalidOperationException("Wait for the chat’s current work to finish before changing its Firefox page.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var server = await state.Connection.FindFirefoxServerAsync(state.ThreadId, lifetime.Token);
        if (server is null) throw new InvalidOperationException("This chat hasn’t exposed Firefox MCP.");
        if (SelectedControl != state || !Registered(state) || (address is not null && (MonitorOnly || state.Busy)))
            throw new InvalidOperationException("The chat changed while connecting to Firefox.");
        return await state.Connection.GetFirefoxScreenshotAsync(state.ThreadId, server, address, lifetime.Token);
    }

    public async Task<string> GetFirefoxSnapshotAsync(CancellationToken cancellationToken)
    {
        if (SelectedControl is not { Ready: true } state || !state.Connection.IsConnected || MonitorOnly || state.Busy)
            throw new InvalidOperationException("Firefox interaction is unavailable while this chat is busy or monitor-only.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var server = await state.Connection.FindFirefoxServerAsync(state.ThreadId, lifetime.Token)
            ?? throw new InvalidOperationException("This chat has not exposed Firefox MCP.");
        if (SelectedControl != state || !Registered(state)) throw new InvalidOperationException("The chat changed while connecting to Firefox.");
        return await state.Connection.GetFirefoxSnapshotAsync(state.ThreadId, server, lifetime.Token);
    }

    public async Task InteractFirefoxAsync(string tool, object arguments, CancellationToken cancellationToken)
    {
        if (SelectedControl is not { Ready: true } state || !state.Connection.IsConnected || MonitorOnly || state.Busy)
            throw new InvalidOperationException("Firefox interaction is unavailable while this chat is busy or monitor-only.");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        var server = await state.Connection.FindFirefoxServerAsync(state.ThreadId, lifetime.Token)
            ?? throw new InvalidOperationException("This chat has not exposed Firefox MCP.");
        if (SelectedControl != state || !Registered(state) || MonitorOnly || state.Busy)
            throw new InvalidOperationException("The chat changed or became busy while connecting to Firefox.");
        await state.Connection.InteractFirefoxAsync(state.ThreadId, server, tool, arguments, lifetime.Token);
    }
}
