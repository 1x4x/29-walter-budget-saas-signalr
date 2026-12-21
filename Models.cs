namespace WalterBudget;

public sealed class AppUser {
    public string Id { get; set; } = "";
    public string Email { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public string SecurityStamp { get; set; } = Guid.NewGuid().ToString("N");
}
public sealed class Workspace {
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string OwnerId { get; set; } = "";
    public string Plan { get; set; } = "Free";
    public List<WorkspaceMember> Members { get; set; } = [];
}
public sealed class WorkspaceMember {
    public string UserId { get; set; } = "";
    public string Role { get; set; } = "Viewer";
}
public sealed class Accounts {
    public List<AppUser> Users { get; set; } = [];
    public List<Workspace> Workspaces { get; set; } = [];
}
public sealed class BudgetBook {
    public string Month { get; set; } = "";
    public long Revision { get; set; }
    public List<BudgetCard> Budgets { get; set; } = [];
    public Dictionary<string, List<BudgetCard>> History { get; set; } = [];
}
public sealed class BudgetCard {
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "Budget";
    public List<BudgetItem> Items { get; set; } = [];
}
public sealed class BudgetItem {
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public decimal Amount { get; set; }
    public bool Paid { get; set; }
}
public sealed record RegisterRequest(string? Email, string? DisplayName, string? Password);
public sealed record LoginRequest(string? Email, string? Password);
public sealed record PasswordChangeRequest(string? CurrentPassword, string? NewPassword);
public sealed record NameRequest(string? Name);
public sealed record InviteRequest(string? UserId, string? Role);
public sealed record PlanRequest(string? Plan);
public sealed record BudgetOperation(string? Type, string? BudgetId, string? ItemId, string? Value, decimal? Amount, bool? Paid, List<ImportCard>? Budgets = null);
public sealed record ImportCard(string? Name, List<ImportItem>? Items);
public sealed record ImportItem(string? Name, decimal? Amount, bool? Paid);
public sealed record OperationResult(bool Success, int Status = 200, string Error = "", long Revision = 0);
