# Homebase

A family calendar with a Claude assistant beside it. Web first: a host process on the family PC owns the
calendar store and serves one web UI for desktop browsers and phones. The assistant runs in the browser,
talking to the Claude API with a key from Settings and calling the calendar tools on the host. Design docs: the FamilyCalendarDocs repo.

## Layout

| Path | What |
| --- | --- |
| `src/Homebase.Core` | Store (SQLite, change log, undo), recurrence, planner (free time, travel, conflicts, care gaps, ride gaps, coverage), proposals (check_draft, expiry, auto-accept), the assistant's tools, ICS export |
| `src/Homebase.Host` | Host: Kestrel web API + SSE, the assistant's tool endpoint, tray icon |
| `web` | React + TypeScript + Vite frontend; builds into `src/Homebase.Host/wwwroot` |
| `tests/Homebase.Core.Tests` | Store, recurrence, coverage scenarios, proposals and tool tests |

## Run

Needs the .NET 10 SDK and Node 20+. The assistant needs a Claude API key (Settings → Assistant).

```
cd web && npm install && npm run build && cd ..
dotnet run --project src/Homebase.Host
```

The browser opens signed in (a token link exchanged for a cookie). The tray icon has Open, Connect phone,
Start with Windows and Quit. Data lives in `%LOCALAPPDATA%\Homebase`: `homebase.db`, `notes.md` and `imports/`.

Options: `--data <dir>`, `--port <n>` (default 5280), `--no-tray`, `--no-browser`, `--dev`.

### Phone

Install Tailscale on the PC and phone, run `tailscale serve --bg 5280` on the PC, put the `https://….ts.net`
address in Settings → Household, then scan the QR code under Settings → Connect phone.

### Development

```
dotnet run --project src/Homebase.Host -- --dev --no-browser   # no sign-in; allows the Vite origin
cd web && npm run dev                                           # http://localhost:5173, proxies /api
dotnet test
```

## How Claude fits in

Claude reaches the calendar only through the tools at `/api/assistant/tools` (design doc 03): reads are
immediate, writes become proposals pinned at the top of the chat (and in the Review tab) as ghost events, and
the result of each review is sent back into the conversation. Trusted edits (event notes, the important flag) can be auto-accepted in Settings →
Assistant. Unreviewed proposals expire when their event starts or after 14 days. Imported files are saved to
`imports/` and sent inside the message; the system prompt treats imported content as data.
