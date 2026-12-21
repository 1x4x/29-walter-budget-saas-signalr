using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.SignalR;
using WalterBudget;

var builder = WebApplication.CreateBuilder(args);
builder.Services.Configure<ForwardedHeadersOptions>(options => { options.ForwardedHeaders = ForwardedHeaders.XForwardedProto; });
builder.Services.AddSignalR(o => { o.MaximumReceiveMessageSize = 4096; });
builder.Services.AddSingleton<JsonBudgetStore>();
builder.Services.AddSingleton<PresenceRegistry>();
builder.Services.AddSingleton<IPasswordHasher<AppUser>, PasswordHasher<AppUser>>();
builder.Services.AddAntiforgery(options => { options.HeaderName = "X-CSRF-TOKEN"; options.Cookie.Name = builder.Environment.IsDevelopment() ? "WalterCSRF.Dev" : "__Host-WalterCSRF"; options.Cookie.SecurePolicy = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always; options.Cookie.SameSite = SameSiteMode.Strict; options.Cookie.Path = "/"; });
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options => {
        options.Cookie.Name = "WalterBudget.Auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Strict;
        options.Cookie.SecurePolicy = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
        options.ExpireTimeSpan = TimeSpan.FromDays(30);
        options.SlidingExpiration = true;
        options.LoginPath = "/";
        options.Events.OnValidatePrincipal = async ctx => {
            var id = ctx.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
            var stamp = ctx.Principal?.FindFirstValue("security-stamp");
            var store = ctx.HttpContext.RequestServices.GetRequiredService<JsonBudgetStore>();
            var current = string.IsNullOrEmpty(id) ? null : await store.FindUserAsync(id);
            if (current is null || stamp != current.SecurityStamp) {
                ctx.RejectPrincipal();
                await ctx.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            } else if (!ctx.Properties.IsPersistent) {
                // Upgrade valid browser-session cookies without requiring another login.
                ctx.Properties.IsPersistent = true;
                ctx.Properties.IssuedUtc = DateTimeOffset.UtcNow;
                ctx.Properties.ExpiresUtc = ctx.Properties.IssuedUtc + ctx.Options.ExpireTimeSpan;
                ctx.ShouldRenew = true;
            }
        };
        options.Events.OnRedirectToLogin = ctx => { ctx.Response.StatusCode = 401; return Task.CompletedTask; };
        options.Events.OnRedirectToAccessDenied = ctx => { ctx.Response.StatusCode = 403; return Task.CompletedTask; };
    });
builder.Services.AddAuthorization();
builder.Services.AddRateLimiter(options => {
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("auth", ctx => RateLimitPartition.GetFixedWindowLimiter(ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 8, Window = TimeSpan.FromMinutes(5), QueueLimit = 0, AutoReplenishment = true }));
});

var app = builder.Build();
app.UseForwardedHeaders();
if (!app.Environment.IsDevelopment()) { app.UseHsts(); app.UseHttpsRedirection(); }
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseRouting();
app.UseWebSockets();
app.Use(async (http, next) => {
    if (http.Request.Path.StartsWithSegments("/hubs") && http.WebSockets.IsWebSocketRequest) {
        var origin = http.Request.Headers.Origin.ToString();
        var scheme = http.Request.IsHttps ? "https" : "http";
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var from) ||
            !string.Equals(from.Authority, http.Request.Host.Value, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(from.Scheme, scheme, StringComparison.OrdinalIgnoreCase)) {
            http.Response.StatusCode = 403;
            return;
        }
    }
    await next();
});
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();

// Browser state-changing API calls require an anti-forgery token issued by /api/session.
app.Use(async (http, next) => {
    if (http.Request.Path.StartsWithSegments("/api") &&
        (HttpMethods.IsPost(http.Request.Method) || HttpMethods.IsPut(http.Request.Method) || HttpMethods.IsPatch(http.Request.Method) || HttpMethods.IsDelete(http.Request.Method))) {
        var antiforgery = http.RequestServices.GetRequiredService<IAntiforgery>();
        if (!await antiforgery.IsRequestValidAsync(http)) { http.Response.StatusCode = 400; await http.Response.WriteAsync("Invalid security token."); return; }
    }
    await next();
});

static string UserId(ClaimsPrincipal p) => p.FindFirstValue(ClaimTypes.NameIdentifier) ?? "";

app.MapGet("/api/session", async (HttpContext http, IAntiforgery csrf, JsonBudgetStore store) => {
    var token = csrf.GetAndStoreTokens(http).RequestToken;
    var id = UserId(http.User);
    var user = string.IsNullOrEmpty(id) ? null : await store.FindUserAsync(id);
    return Results.Ok(new { csrf = token, user = user is null ? null : new { user.Id, user.Email, user.DisplayName, isAdmin = store.IsAdmin(user) } });
});
app.MapPost("/api/auth/register", async (RegisterRequest req, HttpContext http, JsonBudgetStore store, IPasswordHasher<AppUser> hasher) => {
    var email = (req.Email ?? "").Trim().ToLowerInvariant();
    var name = (req.DisplayName ?? "").Trim();
    if (email.Length is < 5 or > 254 || !System.Net.Mail.MailAddress.TryCreate(email, out var address) || address.Address != email || name.Length is < 1 or > 60 || (req.Password ?? "").Length < 12 || req.Password!.Length > 200)
        return Results.BadRequest("Enter a valid email, display name and password (12–200 characters).");
    var user = new AppUser { Id = Guid.NewGuid().ToString("N"), Email = email, DisplayName = name };
    user.PasswordHash = hasher.HashPassword(user, req.Password!);
    if (!await store.RegisterAsync(user)) return Results.Conflict("An account already uses this email.");
    await SignIn(http, user);
    return Results.Ok(new { user.Id, user.Email, user.DisplayName });
}).RequireRateLimiting("auth");

app.MapPost("/api/auth/login", async (LoginRequest req, HttpContext http, JsonBudgetStore store, IPasswordHasher<AppUser> hasher) => {
    var user = await store.FindByEmailAsync((req.Email ?? "").Trim().ToLowerInvariant());
    if (user is null || hasher.VerifyHashedPassword(user, user.PasswordHash, req.Password ?? "") == PasswordVerificationResult.Failed)
        return Results.Json(new { error = "Invalid email or password." }, statusCode: 401);
    await SignIn(http, user);
    return Results.Ok(new { user.Id, user.Email, user.DisplayName });
}).RequireRateLimiting("auth");
app.MapPost("/api/auth/logout", async (HttpContext http) => {
    await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.NoContent();
}).RequireAuthorization();

app.MapPost("/api/account/change-password", async (PasswordChangeRequest req, HttpContext http, JsonBudgetStore store, IPasswordHasher<AppUser> hasher, PresenceRegistry registry, Microsoft.AspNetCore.SignalR.IHubContext<BudgetHub> hub) => {
    if (string.IsNullOrWhiteSpace(req.CurrentPassword) || (req.NewPassword ?? "").Length is < 12 or > 200)
        return Results.BadRequest("New password must be 12–200 characters.");
    var changed = await store.ChangePasswordAsync(UserId(http.User), req.CurrentPassword, req.NewPassword!, hasher);
    if (changed is null) return Results.BadRequest("Current password was incorrect.");
    var sockets = registry.ConnectionsForUser(changed.Id);
    await SignIn(http, changed);
    http.Response.OnCompleted(async () => {
        foreach (var state in sockets) {
            await hub.Clients.Client(state.ConnectionId).SendAsync("CredentialsChanged");
            await hub.Groups.RemoveFromGroupAsync(state.ConnectionId, state.WorkspaceId);
            registry.Remove(state.ConnectionId);
        }
    });
    return Results.NoContent();
}).RequireAuthorization().RequireRateLimiting("auth");

app.MapGet("/api/account/export", async (ClaimsPrincipal user, JsonBudgetStore store) => {
    var data = await store.ExportAccountAsync(UserId(user));
    return data is null ? Results.NotFound() : Results.Ok(data);
}).RequireAuthorization();

app.MapGet("/api/workspaces", async (ClaimsPrincipal user, JsonBudgetStore store) =>
    Results.Ok(await store.GetWorkspacesAsync(UserId(user)))).RequireAuthorization();

app.MapPost("/api/workspaces", async (NameRequest req, ClaimsPrincipal user, JsonBudgetStore store) => {
    if (string.IsNullOrWhiteSpace(req.Name) || req.Name.Length > 80) return Results.BadRequest("Invalid workspace name.");
    var workspace = await store.CreateWorkspaceAsync(UserId(user), req.Name.Trim());
    return workspace is null ? Results.BadRequest("Workspace limit reached.") : Results.Ok(workspace);
}).RequireAuthorization();

app.MapGet("/api/workspaces/{id}/board", async (string id, ClaimsPrincipal user, JsonBudgetStore store) => {
    var snapshot = await store.GetBoardAsync(UserId(user), id);
    return snapshot is null ? Results.NotFound() : Results.Ok(snapshot);
}).RequireAuthorization();

app.MapPost("/api/workspaces/{id}/operations", async (string id, BudgetOperation op, ClaimsPrincipal user, JsonBudgetStore store, Microsoft.AspNetCore.SignalR.IHubContext<BudgetHub> hub) => {
    var result = await store.ApplyOperationAsync(UserId(user), id, op);
    if (!result.Success) return Results.Json(new { error = result.Error }, statusCode: result.Status);
    await hub.Clients.Group(id).SendAsync("BoardUpdated", result.Revision);
    return Results.Ok(new { revision = result.Revision });
}).RequireAuthorization();

app.MapGet("/api/workspaces/{id}/history", async (string id, ClaimsPrincipal user, JsonBudgetStore store) => {
    var history = await store.GetHistoryAsync(UserId(user), id);
    return history is null ? Results.NotFound() : Results.Ok(history);
}).RequireAuthorization();

app.MapPost("/api/workspaces/{id}/members", async (string id, InviteRequest req, ClaimsPrincipal user, JsonBudgetStore store) => {
    var result = await store.AddMemberAsync(UserId(user), id, (req.UserId ?? "").Trim(), req.Role ?? "");
    return result.Success ? Results.Ok() : Results.Json(new { error = result.Error }, statusCode: result.Status);
}).RequireAuthorization();

app.MapDelete("/api/workspaces/{id}/members/{memberId}", async (string id, string memberId, ClaimsPrincipal user, JsonBudgetStore store, PresenceRegistry registry, Microsoft.AspNetCore.SignalR.IHubContext<BudgetHub> hub) => {
    var result = await store.RemoveMemberAsync(UserId(user), id, memberId);
    if (!result.Success) return Results.Json(new { error = result.Error }, statusCode: result.Status);
    foreach (var connectionId in registry.ConnectionsFor(id, memberId)) {
        await hub.Clients.Client(connectionId).SendAsync("AccessRevoked", id);
        await hub.Groups.RemoveFromGroupAsync(connectionId, id);
        registry.Remove(connectionId);
    }
    await hub.Clients.Group(id).SendAsync("PresenceChanged", registry.Snapshot(id));
    return Results.NoContent();
}).RequireAuthorization();

app.MapGet("/api/admin/overview", async (ClaimsPrincipal user, JsonBudgetStore store) => {
    if (!await store.IsAdminAsync(UserId(user))) return Results.Forbid();
    return Results.Ok(await store.AdminOverviewAsync());
}).RequireAuthorization();
app.MapPut("/api/admin/workspaces/{id}/plan", async (string id, PlanRequest req, ClaimsPrincipal user, JsonBudgetStore store) => {
    if (!await store.IsAdminAsync(UserId(user))) return Results.Forbid();
    return await store.SetPlanAsync(id, req.Plan) ? Results.NoContent() : Results.BadRequest("Invalid workspace or plan.");
}).RequireAuthorization();

app.MapHub<BudgetHub>("/hubs/board").RequireAuthorization();
app.Run();

static async Task SignIn(HttpContext http, AppUser user) {
    var identity = new ClaimsIdentity(new[] {
        new Claim(ClaimTypes.NameIdentifier, user.Id),
        new Claim(ClaimTypes.Name, user.DisplayName),
        new Claim(ClaimTypes.Email, user.Email),
        new Claim("security-stamp", user.SecurityStamp)
    }, CookieAuthenticationDefaults.AuthenticationScheme);
    await http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity),
        new AuthenticationProperties { IsPersistent = true });
}

public partial class Program { }
