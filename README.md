# Homebase

A family calendar with a Claude Code session beside it as an assistant. Web first: a host process on the
family PC owns the calendar store, a local MCP server and the Claude session, and serves one web UI for
desktop browsers and phones. Design docs: the FamilyCalendarDocs repo.

## Layout

| Path | What |
| --- | --- |
| `src/Homebase.Core` | Store (SQLite, change log, undo), recurrence, planner (free time, travel, conflicts, care gaps, ride gaps, coverage), proposals (check_draft, expiry, auto-accept), the assistant's MCP tools, ICS export |
| `src/Homebase.Host` | Host: Kestrel web API + SSE + terminal WebSocket, MCP server, Claude session in a ConPTY, tray icon |
| `web` | React + TypeScript + Vite frontend; builds into `src/Homebase.Host/wwwroot` |
| `tests/Homebase.Core.Tests` | Store, recurrence, coverage scenarios, proposals and tool tests |

## Run

Needs the .NET 10 SDK, Node 20+, and the `claude` CLI on PATH (signed in).

```
cd web && npm install && npm run build && cd ..
dotnet run --project src/Homebase.Host
```

The browser opens signed in (a token link exchanged for a cookie). The tray icon has Open, Connect phone,
Restart assistant, Start with Windows and Quit. Data lives in `%LOCALAPPDATA%\Homebase`: `homebase.db`,
`notes.md`, `imports/`, and the session's `CLAUDE.md`, `.claude/settings.json` and `mcp.json`.

On first start Claude Code asks whether to trust the data folder; answer in the assistant terminal.

Options: `--data <dir>`, `--port <n>` (default 5280), `--no-tray`, `--no-assistant`, `--no-browser`, `--dev`.

### Phone

Install Tailscale on the PC and phone, run `tailscale serve --bg 5280` on the PC, put the `https://….ts.net`
address in Settings → Household, then scan the QR code under Settings → Connect phone.

### Development

```
dotnet run --project src/Homebase.Host -- --dev --no-browser   # no sign-in; allows the Vite origin
cd web && npm run dev                                           # http://localhost:5173, proxies /api and /ws
dotnet test
```

## How Claude fits in

Claude reaches the calendar only through the `homebase` MCP tools (design doc 03): reads are immediate,
writes become proposals shown as ghost events and in the Review tab, and the result of each review is pasted
back into the session. Trusted edits (event notes, the important flag) can be auto-accepted in Settings →
Assistant. Unreviewed proposals expire when their event starts or after 14 days. Imported files are saved to
`imports/` and their paths sent with the prompt; the session's instructions treat imported content as data.
