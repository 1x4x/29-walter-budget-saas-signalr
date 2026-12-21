using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;

namespace WalterBudget;

/// <summary>Single-instance, tenant-isolated JSON storage. Run one server process against this directory.</summary>
public sealed class JsonBudgetStore {
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _root;
    private readonly string _accountsPath;
    private readonly string? _adminId;
    private readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public JsonBudgetStore(IWebHostEnvironment environment, IConfiguration config) {
        _root = Path.GetFullPath(config["WALTER_DATA_DIR"] ?? Path.Combine(environment.ContentRootPath, "App_Data"));
        Directory.CreateDirectory(_root);
        _accountsPath = Path.Combine(_root, "accounts.json");
        _adminId = config["WALTER_ADMIN_USER_ID"];
    }

    private async Task<Accounts> AccountsUnsafe() =>
        File.Exists(_accountsPath)
            ? JsonSerializer.Deserialize<Accounts>(await File.ReadAllTextAsync(_accountsPath), _json) ?? throw new InvalidDataException("Invalid accounts.json")
            : new Accounts();

    private async Task WriteUnsafe<T>(string path, T value) {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try {
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(value, _json));
            File.Move(temp, path, true);
        } finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static string CurrentMonth() =>
        TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Europe/Stockholm")).ToString("yyyy-MM");

    private static BudgetBook DefaultBook() => new() {
        Month = CurrentMonth(),
        Budgets = Enumerable.Range(1, 4).Select(n => new BudgetCard {
            Name = "Budget " + n,
            Items = Enumerable.Range(0, 9).Select(i => new BudgetItem {
                Name = n == 1 && i == 0 ? "Salary" : n == 1 && i == 1 ? "Rent" : n == 1 && i == 2 ? "Electricity" : "",
                Amount = n == 1 && i == 0 ? 50000 : n == 1 && i == 1 ? -12000 : n == 1 && i == 2 ? -1000 : 0
            }).ToList()
        }).ToList()
    };

    private string BookPath(string workspaceId) => Path.Combine(_root, "workspaces", workspaceId + ".json");

    private async Task<BudgetBook> BookUnsafe(Workspace workspace) {
        var path = BookPath(workspace.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var book = File.Exists(path)
            ? JsonSerializer.Deserialize<BudgetBook>(await File.ReadAllTextAsync(path), _json) ?? throw new InvalidDataException("Invalid workspace JSON")
            : DefaultBook();
        if (string.IsNullOrEmpty(book.Month)) book.Month = CurrentMonth();
        var now = CurrentMonth();
        if (string.CompareOrdinal(book.Month, now) < 0) {
            // Snapshot by deep-copy: editing current amounts will never change historical rent.
            var snapshot = JsonSerializer.Deserialize<List<BudgetCard>>(JsonSerializer.Serialize(book.Budgets, _json), _json)!;
            book.History[book.Month] = snapshot;
            foreach (var item in book.Budgets.SelectMany(x => x.Items)) item.Paid = false;
            book.Month = now;
            book.Revision++;
            await WriteUnsafe(path, book);
        } else if (!File.Exists(path)) await WriteUnsafe(path, book);
        return book;
    }

    private static string? Role(Workspace ws, string id) => ws.Members.FirstOrDefault(m => m.UserId == id)?.Role;
    private static bool CanEdit(Workspace ws, string id) => Role(ws, id) is "Owner" or "Editor";
    private static object WorkspaceView(Workspace ws, string userId, Accounts accounts) => new {
        ws.Id, ws.Name, ws.Plan, role = Role(ws, userId),
        maxBudgets = ws.Plan switch { "Team" => 100, "Pro" => 25, _ => 10 },
        maxMembers = ws.Plan switch { "Team" => 20, "Pro" => 5, _ => 2 },
        members = ws.Members.Select(m => new {
            m.UserId, m.Role,
            displayName = accounts.Users.FirstOrDefault(u => u.Id == m.UserId)?.DisplayName ?? "Unknown",
            email = accounts.Users.FirstOrDefault(u => u.Id == m.UserId)?.Email ?? ""
        })
    };

    public bool IsAdmin(AppUser u) => !string.IsNullOrWhiteSpace(_adminId) && string.Equals(u.Id, _adminId, StringComparison.Ordinal);


    public async Task<AppUser?> ChangePasswordAsync(string userId, string currentPassword, string newPassword, IPasswordHasher<AppUser> hasher) {
        await _gate.WaitAsync();
        try {
            var a = await AccountsUnsafe();
            var u = a.Users.FirstOrDefault(x => x.Id == userId);
            if (u is null || hasher.VerifyHashedPassword(u, u.PasswordHash, currentPassword) == PasswordVerificationResult.Failed)
                return null;
            u.PasswordHash = hasher.HashPassword(u, newPassword);
            u.SecurityStamp = Guid.NewGuid().ToString("N"); // revoke all older auth cookies
            await WriteUnsafe(_accountsPath, a);
            return u;
        } finally { _gate.Release(); }
    }

    public async Task<object?> ExportAccountAsync(string userId) {
        await _gate.WaitAsync();
        try {
            var a = await AccountsUnsafe();
            var u = a.Users.FirstOrDefault(x => x.Id == userId);
            if (u is null) return null;
            var owned = a.Workspaces.Where(w => w.OwnerId == userId).ToArray();
            var output = new List<object>();
            foreach (var ws in owned) {
                var book = await BookUnsafe(ws);
                output.Add(new {
                    workspace = WorkspaceView(ws, userId, a),
                    book.Month, book.Budgets, book.History
                });
            }
            return new { exportedAt = DateTimeOffset.UtcNow, account = new { u.Id, u.Email, u.DisplayName }, ownedWorkspaces = output };
        } finally { _gate.Release(); }
    }

    public async Task<bool> IsAdminAsync(string id) {
        await _gate.WaitAsync();
        try { var a = await AccountsUnsafe(); return a.Users.Any(u => u.Id == id && IsAdmin(u)); }
        finally { _gate.Release(); }
    }

    public async Task<AppUser?> FindUserAsync(string id) {
        await _gate.WaitAsync();
        try { return (await AccountsUnsafe()).Users.FirstOrDefault(u => u.Id == id); }
        finally { _gate.Release(); }
    }

    public async Task<AppUser?> FindByEmailAsync(string email) {
        await _gate.WaitAsync();
        try { return (await AccountsUnsafe()).Users.FirstOrDefault(u => u.Email == email); }
        finally { _gate.Release(); }
    }

    public async Task<bool> RegisterAsync(AppUser user) {
        await _gate.WaitAsync();
        try {
            var a = await AccountsUnsafe();
            if (a.Users.Any(u => string.Equals(u.Email, user.Email, StringComparison.OrdinalIgnoreCase))) return false;
            a.Users.Add(user);
            a.Workspaces.Add(new Workspace {
                Name = "My budget",
                OwnerId = user.Id,
                Members = [new WorkspaceMember { UserId = user.Id, Role = "Owner" }]
            });
            await WriteUnsafe(_accountsPath, a);
            return true;
        } finally { _gate.Release(); }
    }

    public async Task<object[]> GetWorkspacesAsync(string userId) {
        await _gate.WaitAsync();
        try {
            var a = await AccountsUnsafe();
            return a.Workspaces.Where(w => Role(w, userId) != null)
                .Select(w => WorkspaceView(w, userId, a)).ToArray();
        } finally { _gate.Release(); }
    }

    public async Task<object?> CreateWorkspaceAsync(string id, string name) {
        await _gate.WaitAsync();
        try {
            var a = await AccountsUnsafe();
            if (!a.Users.Any(u => u.Id == id)) throw new InvalidOperationException("Unknown account.");
            if (a.Workspaces.Count(w => w.OwnerId == id) >= 20) return null;
            var ws = new Workspace {
                Name = name, OwnerId = id,
                Members = [new WorkspaceMember { UserId = id, Role = "Owner" }]
            };
            a.Workspaces.Add(ws);
            await WriteUnsafe(_accountsPath, a);
            return WorkspaceView(ws, id, a);
        } finally { _gate.Release(); }
    }

    public async Task<object?> GetBoardAsync(string userId, string workspaceId) {
        await _gate.WaitAsync();
        try {
            var a = await AccountsUnsafe();
            var ws = a.Workspaces.FirstOrDefault(w => w.Id == workspaceId && Role(w, userId) != null);
            if (ws is null) return null;
            var book = await BookUnsafe(ws);
            return new { workspace = WorkspaceView(ws, userId, a), book.Month, book.Revision, book.Budgets };
        } finally { _gate.Release(); }
    }

    public async Task<object?> GetHistoryAsync(string userId, string workspaceId) {
        await _gate.WaitAsync();
        try {
            var a = await AccountsUnsafe();
            var ws = a.Workspaces.FirstOrDefault(w => w.Id == workspaceId && Role(w, userId) != null);
            if (ws is null) return null;
            var book = await BookUnsafe(ws);
            var view = ws.Plan == "Free" ? book.History.OrderByDescending(x => x.Key).Take(3) : book.History.OrderByDescending(x => x.Key);
            return view.ToDictionary(x => x.Key, x => x.Value);
        } finally { _gate.Release(); }
    }

    public async Task<bool> CanViewAsync(string userId, string workspaceId) {
        await _gate.WaitAsync();
        try {
            var a = await AccountsUnsafe();
            return a.Workspaces.Any(w => w.Id == workspaceId && Role(w, userId) != null);
        } finally { _gate.Release(); }
    }

    public async Task<OperationResult> ApplyOperationAsync(string userId, string workspaceId, BudgetOperation op) {
        await _gate.WaitAsync();
        try {
            var a = await AccountsUnsafe();
            var ws = a.Workspaces.FirstOrDefault(w => w.Id == workspaceId);
            if (ws is null || Role(ws, userId) is null) return new(false, 404, "Workspace not found.");
            if (!CanEdit(ws, userId)) return new(false, 403, "Read-only access.");
            if (op is null || string.IsNullOrWhiteSpace(op.Type)) return new(false, 400, "Operation missing.");
            var book = await BookUnsafe(ws);
            var budget = book.Budgets.FirstOrDefault(b => b.Id == op.BudgetId);
            var item = budget?.Items.FirstOrDefault(i => i.Id == op.ItemId);
            var quota = ws.Plan switch { "Team" => 100, "Pro" => 25, _ => 10 };
            switch (op.Type) {
                case "importBudgets":
                    if (op.Budgets is not { Count: > 0 }) return new(false, 400, "Select a budget to import.");
                    if (op.Budgets.Count > quota - book.Budgets.Count)
                        return new(false, 400, "Not enough space in this workspace. Select fewer budgets.");
                    var copies = new List<BudgetCard>();
                    foreach (var source in op.Budgets) {
                        if (source?.Name is null || source.Name.Length > 100 || source.Items is not { Count: <= 20 })
                            return new(false, 400, "Invalid budget name or item count.");
                        var copy = new BudgetCard { Name = source.Name };
                        foreach (var entry in source.Items) {
                            if (entry?.Name is null || entry.Name.Length > 200 || entry.Amount is not decimal amount ||
                                amount is < -1000000000000m or > 1000000000000m || decimal.Round(amount, 2) != amount ||
                                entry.Paid is null || (entry.Paid.Value && amount >= 0))
                                return new(false, 400, "Invalid item name, amount or paid status.");
                            copy.Items.Add(new BudgetItem { Name = entry.Name, Amount = amount, Paid = entry.Paid.Value });
                        }
                        copies.Add(copy);
                    }
                    book.Budgets.AddRange(copies);
                    break;
                case "duplicateBudget":
                    if (budget is null) return new(false, 404, "Budget not found.");
                    if (book.Budgets.Count >= quota) return new(false, 400, "Budget limit reached for your plan.");
                    const string suffix = " (copy)";
                    var length = Math.Min(budget.Name.Length, 100 - suffix.Length);
                    if (length > 0 && char.IsHighSurrogate(budget.Name[length - 1])) length--;
                    book.Budgets.Insert(book.Budgets.IndexOf(budget) + 1, new BudgetCard {
                        Name = budget.Name[..length] + suffix,
                        Items = budget.Items.Select(row => new BudgetItem {
                            Name = row.Name, Amount = row.Amount, Paid = row.Paid
                        }).ToList()
                    });
                    break;
                case "addBudget":
                    if (book.Budgets.Count >= quota) return new(false, 400, "Budget limit reached for your plan.");
                    book.Budgets.Add(new BudgetCard { Name = "Budget " + (book.Budgets.Count + 1), Items = Enumerable.Range(0, 9).Select(_ => new BudgetItem()).ToList() });
                    break;
                case "removeBudget":
                    if (budget is null) return new(false, 404, "Budget not found.");
                    book.Budgets.Remove(budget);
                    break;
                case "renameBudget":
                    if (budget is null || op.Value is null || op.Value.Length > 100) return new(false, 400, "Invalid budget name.");
                    budget.Name = op.Value;
                    break;
                case "addItem":
                    if (budget is null) return new(false, 404, "Budget not found.");
                    if (budget.Items.Count >= 20) return new(false, 400, "Maximum 20 items per budget.");
                    budget.Items.Add(new BudgetItem());
                    break;
                case "moveItem":
                    if (budget is null || item is null) return new(false, 404, "Item not found.");
                    // Value is the next item's ID, or empty to append.
                    if (op.Value is null || op.Value == item.Id) return new(false, 400, "Invalid destination.");
                    var before = budget.Items.FirstOrDefault(i => i.Id == op.Value);
                    if (op.Value.Length > 0 && before is null) return new(false, 409, "Destination item no longer exists.");
                    budget.Items.Remove(item);
                    budget.Items.Insert(before is null ? budget.Items.Count : budget.Items.IndexOf(before), item);
                    break;
                case "removeItem":
                    if (budget is null || item is null) return new(false, 404, "Item not found.");
                    budget.Items.Remove(item);
                    break;
                case "renameItem":
                    if (item is null || op.Value is null || op.Value.Length > 200) return new(false, 400, "Invalid item name.");
                    item.Name = op.Value;
                    break;
                case "setAmount":
                    if (item is null || op.Amount is null || op.Amount < -1000000000000m || op.Amount > 1000000000000m)
                        return new(false, 400, "Amount must be between -1 trillion and +1 trillion.");
                    item.Amount = decimal.Round(op.Amount.Value, 2);
                    if (item.Amount >= 0) item.Paid = false;
                    break;
                case "setPaid":
                    if (item is null || op.Paid is null || item.Amount >= 0) return new(false, 400, "Only expenses can be marked paid.");
                    item.Paid = op.Paid.Value;
                    break;
                case "resetPaid":
                    if (budget is null) return new(false, 404, "Budget not found.");
                    foreach (var i in budget.Items) i.Paid = false;
                    break;
                default: return new(false, 400, "Unknown operation.");
            }
            book.Revision++;
            await WriteUnsafe(BookPath(ws.Id), book);
            return new(true, Revision: book.Revision);
        } finally { _gate.Release(); }
    }

    public async Task<OperationResult> AddMemberAsync(string userId, string workspaceId, string memberUserId, string role) {
        await _gate.WaitAsync();
        try {
            var a = await AccountsUnsafe();
            var ws = a.Workspaces.FirstOrDefault(w => w.Id == workspaceId);
            if (ws is null || Role(ws, userId) is null) return new(false, 404, "Workspace not found.");
            if (ws.OwnerId != userId) return new(false, 403, "Only the owner can manage members.");
            if (role is not ("Editor" or "Viewer")) return new(false, 400, "Select Editor or Viewer.");
            var account = a.Users.FirstOrDefault(u => u.Id == memberUserId);
            if (account is null) return new(false, 404, "This user ID does not belong to a registered account.");
            if (ws.Members.Any(m => m.UserId == account.Id)) return new(false, 409, "Already a member.");
            var limit = ws.Plan switch { "Team" => 20, "Pro" => 5, _ => 2 };
            if (ws.Members.Count >= limit) return new(false, 400, "Member limit reached for your plan.");
            ws.Members.Add(new WorkspaceMember { UserId = account.Id, Role = role });
            await WriteUnsafe(_accountsPath, a);
            return new(true);
        } finally { _gate.Release(); }
    }

    public async Task<OperationResult> RemoveMemberAsync(string userId, string workspaceId, string memberId) {
        await _gate.WaitAsync();
        try {
            var a = await AccountsUnsafe();
            var ws = a.Workspaces.FirstOrDefault(w => w.Id == workspaceId);
            if (ws is null || Role(ws, userId) is null) return new(false, 404, "Workspace not found.");
            if (ws.OwnerId != userId) return new(false, 403, "Only the owner can manage members.");
            if (ws.OwnerId == memberId) return new(false, 400, "Owner cannot be removed.");
            if (ws.Members.RemoveAll(m => m.UserId == memberId) == 0) return new(false, 404, "Member not found.");
            await WriteUnsafe(_accountsPath, a);
            return new(true);
        } finally { _gate.Release(); }
    }

    public async Task<object> AdminOverviewAsync() {
        await _gate.WaitAsync();
        try {
            var a = await AccountsUnsafe();
            return new { users = a.Users.Count, workspaces = a.Workspaces.Select(w => new { w.Id, w.Name, w.Plan, memberCount = w.Members.Count }) };
        } finally { _gate.Release(); }
    }

    public async Task<bool> SetPlanAsync(string workspaceId, string? plan) {
        if (plan is not ("Free" or "Pro" or "Team")) return false;
        await _gate.WaitAsync();
        try {
            var a = await AccountsUnsafe();
            var ws = a.Workspaces.FirstOrDefault(w => w.Id == workspaceId);
            if (ws is null) return false;
            ws.Plan = plan;
            await WriteUnsafe(_accountsPath, a);
            return true;
        } finally { _gate.Release(); }
    }
}
