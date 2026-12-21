# 🐸 Walter Budget SaaS + SignalR

Track income, plan expenses and see which bills are paid. Share a workspace with family or teammates and watch changes appear live. Each budget has its own balance in Swedish kronor (SEK).

[Open Walter Budget](https://walter-budget-signalr.walters.nu/) · [Run locally](#run-locally) · [Budget guide](#working-with-budget-items) · [Docker](#docker) · [Tests](#tests)

![Walter Budget dashboard showing Home, Daily life, Winter trip and Studio budgets with income, costs, payments and balances](docs/dashboard.jpg)

*Desktop dashboard with fictional sample data. All screenshots come from the running app.*

**Built with** ASP.NET Core (.NET 10), SignalR, HTML, CSS and JavaScript. The server stores workspace data in private JSON files.

> [!IMPORTANT]
> This project is in development. Production hardening, automated billing, email verification, password recovery, MFA, audit logs and automated browser tests are still pending.

## Features

| Feature | Implementation |
| --- | --- |
| 👤 Accounts | Register/sign in/out with ASP.NET Core password hashing and secure cookie auth |
| 🏢 Workspaces | A private workspace per new user; owners can create additional ones |
| 🔒 Tenants | Server-side workspace access checks on every API endpoint and SignalR hub connection |
| 👥 Sharing | Owner adds a registered user **by account ID**, with Editor or Viewer access |
| 🖱️ SignalR | Live named cursors, online presence, and budget-update notifications |
| ✏️ Budget editing | Add/remove/rename budgets, add/remove items (20 per budget), amounts and paid checkboxes |
| ↕️ Item order | Drag items or use the arrow keys to reorder them within a budget |
| 💰 Totals | Total Income, Total costs, Total paid and Total sum in SEK |
| 📅 Monthly history | Archive the previous recorded month and reset paid flags for the new month |
| 💾 JSON | Account metadata and each workspace stored in separate private JSON files |
| 💎 SaaS plans | Free / Pro / Team limits; plans assigned manually by server-configured admin |
| 🛡️ Protection | Password hashing, anti-forgery headers on API writes, login rate limiting, role enforcement |
| 🔑 Account security | Password changes revoke existing login cookies and active SignalR memberships; private JSON export |
| 🧪 CI | GitHub Actions build and HTTP smoke test workflow included |

## Run locally

Requires the **.NET 10 SDK**.

```bash
git clone https://github.com/1x4x/29-walter-budget-saas-signalr.git
cd 29-walter-budget-saas-signalr
dotnet restore
dotnet run
```

Open **http://localhost:5110** (launch profile). Create an account with a password of at least 12 characters. Its default workspace contains the original sample salary, rent and electricity budget.

## Working with budget items

<img align="right" width="245" src="docs/mobile-budget.jpg" alt="Mobile Home budget with drag handles and paid checkboxes for rent and electricity">

Enter income as a positive amount and costs as negative amounts. Each budget updates its totals as you edit.

| Summary | What it includes |
| --- | --- |
| **Total Income** | All positive amounts |
| **Total costs** | All expenses, shown as a positive amount |
| **Total paid** | Only expenses marked as paid |
| **Total sum** | Total Income minus Total costs |

Marking an expense as paid changes **Total paid**. The expense is already included in **Total costs**, so **Total sum** stays the same.

**Example from the mobile view**
The Home budget has 36,000 kr in income and 13,524 kr in costs. That leaves **22,476 kr**. Rent and electricity are paid, leaving **674 kr** in unpaid bills for internet and insurance.

<br clear="all">

### ↕️ Reorder items

Owners and editors can drag the **⠿** handle beside an item up or down within the same budget. With a keyboard, press **Tab** to focus the handle, then press **↑** or **↓** to move the item one position at a time.

The new order saves automatically and syncs with other people viewing the workspace. Viewers and anyone browsing archived months see the saved order without drag handles.

## Share a budget by email or Discord

Select **↗ Share budget** on a current or archived card. Review the month, individual amounts, payment status and totals before sending. The message contains a snapshot of that card. It includes no workspace link and does not update after sending.

- **Email draft** opens your email app with the message filled in. Choose a recipient and send.
- **Copy for Discord** copies formatted text. Paste it into a DM or channel. For longer budgets, copy and send each numbered part in order.
- **Share via…** opens the device share menu when supported. Choose Discord if it appears there.
- **Download text file** saves the full message for attaching to an email or chat.

## Export and import budgets

1. Choose **Export budgets** above the current budgets to download the workspace’s current cards as JSON. This file excludes account details and history. Store it privately because it contains financial data.
2. Open the destination workspace and choose **Import budgets**. Select a budget JSON file or an **Export account JSON** file.
3. Review the source months and totals. Select the cards you want and choose **Import selected**.

Owners and editors can add copies up to the workspace plan limit. Copies retain item order, amounts and paid marks, even across months. Importing the same file twice creates duplicates. Existing cards, archived history and workspace access stay unchanged.

## Realtime collaboration

1. **👤 Collaborator** — Register, sign in and select **Copy my ID**. Send the ID to the workspace owner.
2. **🔑 Owner** — Open **Workspace members**, paste the account ID and choose **Editor** or **Viewer**.
3. **🤝 Both** — Open the shared workspace. The online count and named cursors show who is working on the board.

Editors can change amounts, mark payments and reorder items. Viewers have read-only access. Invitations use account IDs because email addresses are unverified.

The SignalR hub authenticates each browser and checks its workspace permission. Cursors and online status are visible to other users of that same workspace. Field edits are saved through individual backend operations, which broadcast change notifications; connected clients refetch the shared board. Different fields do not replace the entire board, but **simultaneous changes to the same field use last-write-wins**, not character-level merge. Cursor locations are proportional to each person's viewport, so they're approximate on different screen sizes.

## Monthly payments and historical rent comparisons

Select a month in **Payment history** to compare earlier amounts with the current budget. In this example, rent rose from 11,500 kr in November to 12,000 kr in December. The archived card keeps November’s amount and payment status.

![November payment history showing the read-only Home and Daily life budgets and the month selector](docs/history.jpg)

The backend uses the **Europe/Stockholm** calendar month. At the first API access in a new month, it copies the previous month into history and unchecks expenses for the current month; names and amounts carry forward. Old snapshots are read-only and preserve their original values even if rent later increases. Free users can view the last three archived months; Pro and Team users can view all months. No history is invented for months in which the app wasn't used.

## Import an existing Walter Budget JSON database

You can preserve older budgets and archived payment history from your previous standalone Walter Budget installation. Register a user in the SaaS **first**, stop the server, back up the entire `App_Data` directory, then run:

```bash
python3 scripts/import_legacy.py /path/to/old/Data/payment-ledger.json App_Data your@email.com --overwrite
```

This selects the first workspace you own, backs up the existing workspace JSON, creates new stable budget/item IDs and imports amounts, paid flags and historical snapshots. It also accepts the older `budgets.json` array format. Restart the server after import. Only run this script on a trusted local server with the app stopped; the legacy file may contain private finances.

## Plans

| Plan | Budgets per workspace | Members per workspace | Visible history |
| --- | ---: | ---: | --- |
| Free | 10 | 2 | Last 3 archived months |
| Pro | 25 | 5 | All |
| Team | 100 | 20 | All |

Every budget supports up to 20 items. **Plan changes are administrative; no payment checkout or subscription billing is connected.**

## Superadmin

Sign in, click **Copy my ID**, and set the environment variable `WALTER_ADMIN_USER_ID` on the server to that account ID, then restart it. This enables the admin panel to inspect counts/workspaces and assign plans. Admin privileges **cannot** be obtained by passing a URL parameter or registering an unverified email.

## Private JSON database

Data is stored at `App_Data/accounts.json` and `App_Data/workspaces/{workspaceId}.json`. Set `WALTER_DATA_DIR` to an absolute, private, writable server directory if you prefer another location. The folder is gitignored and is not in the publicly served `wwwroot`.

JSON writes use a process-local lock and temporary-file replacement. **Use exactly one application instance** with local persistent storage; running multiple server processes against this directory can cause lost updates. Back up the data folder regularly, secure filesystem permissions and test restoration.

## Docker

```bash
docker build -t walter-budget-saas .
docker run --rm -p 8080:8080 -v walter-budget-data:/app/App_Data walter-budget-saas
```

For Internet deployment, terminate HTTPS at a properly configured reverse proxy and review forwarded-header trust settings. This is a starting point, not a production-hardened setup. Horizontal scaling would require different persistence and a SignalR backplane.

## Tests

```bash
dotnet build -c Release
bash tests/smoke.sh
```

The test checks registration, CSRF, workspace isolation, read-only sharing, saving paid costs, month rollover, JSON export and password-rotation session revocation. The `.github/workflows/ci.yml` workflow is configured to perform these checks on pushes to `main`.

**Local verification** — The .NET 10 Release build passed with zero warnings and errors. Chrome checks covered income totals, marking a new expense as paid, drag-and-drop, keyboard reordering, live updates across two tabs and persistence after reload. These browser checks are separate from the HTTP smoke tests.

## Project structure

```text
Program.cs                    API endpoints, authentication, cookies and CSRF
Models.cs                     Users, workspaces, budgets, payments and requests
JsonBudgetStore.cs            Isolated JSON persistence and monthly snapshots
BudgetHub.cs                  SignalR workspace presence and cursors
wwwroot/index.html            Website structure
wwwroot/site.css              Glossy emerald UI
wwwroot/app.js                Frontend and native SignalR WebSocket JSON protocol client
wwwroot/walter-budget-logo.jpg Original Walter Budget favicon
scripts/import_legacy.py      Offline migration from the original JSON format
docs/                         Dashboard, mobile and payment history screenshots
tests/smoke.sh                HTTP integration smoke tests
.github/workflows/ci.yml      .NET 10 build and verification
Dockerfile                    Single-instance server container
```

The original Walter Budget repository has **not** been modified by this implementation.
