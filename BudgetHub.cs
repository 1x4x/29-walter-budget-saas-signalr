using System.Collections.Concurrent;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace WalterBudget;

public sealed class PresenceRegistry {
    private readonly ConcurrentDictionary<string, ConnectionState> _connections = new();
    public void Add(string id, string workspace, string userId, string name) =>
        _connections[id] = new ConnectionState(id, workspace, userId, name);
    public ConnectionState? Get(string id) => _connections.GetValueOrDefault(id);
    public ConnectionState? Remove(string id) => _connections.TryRemove(id, out var value) ? value : null;
    public object[] Snapshot(string workspace) => _connections.Values.Where(x => x.WorkspaceId == workspace)
        .Select(x => (object)new { x.ConnectionId, x.UserId, x.Name }).ToArray();
    public ConnectionState[] ConnectionsForUser(string userId) => _connections.Values.Where(x => x.UserId == userId).ToArray();
    public string[] ConnectionsFor(string workspace, string userId) => _connections.Values
        .Where(x => x.WorkspaceId == workspace && x.UserId == userId).Select(x => x.ConnectionId).ToArray();
}
public sealed record ConnectionState(string ConnectionId, string WorkspaceId, string UserId, string Name);

[Authorize]
public sealed class BudgetHub(JsonBudgetStore store, PresenceRegistry registry) : Hub {
    public override async Task OnConnectedAsync() {
        var workspaceId = Context.GetHttpContext()?.Request.Query["workspaceId"].ToString() ?? "";
        var userId = Context.User?.FindFirstValue(ClaimTypes.NameIdentifier) ?? "";
        if (!await store.CanViewAsync(userId, workspaceId)) { Context.Abort(); return; }
        var name = Context.User?.Identity?.Name ?? "Guest";
        await Groups.AddToGroupAsync(Context.ConnectionId, workspaceId);
        registry.Add(Context.ConnectionId, workspaceId, userId, name);
        await Clients.Group(workspaceId).SendAsync("PresenceChanged", registry.Snapshot(workspaceId));
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception) {
        var state = registry.Remove(Context.ConnectionId);
        if (state is not null) {
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, state.WorkspaceId);
            await Clients.Group(state.WorkspaceId).SendAsync("PresenceChanged", registry.Snapshot(state.WorkspaceId));
            await Clients.Group(state.WorkspaceId).SendAsync("CursorLeft", Context.ConnectionId);
        }
        await base.OnDisconnectedAsync(exception);
    }

    public async Task MoveCursor(float x, float y) {
        var state = registry.Get(Context.ConnectionId);
        if (state is null || !await store.CanViewAsync(state.UserId, state.WorkspaceId)) { Context.Abort(); return; }
        if (!float.IsFinite(x) || !float.IsFinite(y) || x < 0 || x > 100 || y < 0 || y > 100) return;
        await Clients.OthersInGroup(state.WorkspaceId).SendAsync("CursorMoved", new {
            state.ConnectionId, state.UserId, state.Name, x, y
        });
    }
}
