# SXBR plugin

LabAPI plugin for **SXBR (SCP:SL Cross-server Ban Relay)**. Server owners group their servers in the SXBR dashboard,
agree to share with other groups, and pick bans to send to them. This plugin reports the bans, hands over the ones you pick,
and writes the bans you receive into the game's own ban list.

- Target: SCP:SL 15 dedicated server, LabAPI 2.0 (.NET Framework 4.8 / Unity Mono)
- Dashboard and API: https://sxbr.abmj.it.kr (`/api`)
- Status: **0.9.2** (plugin protocol 3; needs a central server with the same protocol). The dashboard is not live yet.

## How it works

SXBR uses the game's own ban system. The plugin does not hook pre-authentication or player join/leave; received bans are
written to the game's ban list and the game enforces them.

| Feature | Notes |
| --- | --- |
| Ban list | Bans in the game's ban files (`BanIssued` / `BanUpdated` / `BanRevoked`, plus the existing list at startup) are tracked in `Configs/<port>/SXBR-data/sxbr-data.json` with a scope and an origin. |
| Scope | `LOCAL` bans are never propagated and appear in the dashboard without content. `PUBLIC` bans can be picked in the dashboard and sent to groups you share with. Nothing is sent to other groups automatically. New bans (and bans imported the first time) get the group's default scope set in the dashboard; changing it there can also change existing bans issued on the group's servers if you choose so (received bans keep theirs). |
| Report (every 60 s) | One stateless HTTPS call with the server port and stats. Only the group's **main server** also sends the ban list, hands over the originals the dashboard asked for, applies approved bans from other groups, and sends relays. |
| Receiving from other groups | Always reviewed first: only bans your group approved reach the main server. Already banned (same normalized user ID or IP) → `DUPLICATE`. Otherwise the ban is added to the game's ban list with issuer `SXBR`, matching online players are disconnected (never Northwood staff), and the result is `APPLIED`. Bans your group issued from the dashboard or Discord (`/sxbr ban`) arrive the same way without review and are listed as *issued*, separate from bans received from other groups. A *test* ban only confirms delivery: it is logged and answered without touching the game's ban list. Single IPv4/IPv6 addresses only; the game matches IP bans by exact address. Results of one report are sent back in one call. |
| Group relay | Optional, off by default (your group may already share bans its own way). With *local relay* on, the main server sends every ban, unban, duration change (including permanent) and lift that happens on it to the group's other servers, each as its own kind (BAN, REVOKE, EXPIRY, LIFT). With *external relay* on, the central server relays bans the main server accepted from other groups. The other servers apply relays the same way and send nothing themselves. |
| Collection guard | While the plugin writes a received ban, the resulting game event is not taken as a ban of this server; the ban is stored with its origin (delivery or relay id) so it is not sent again as your own. |
| Duration changes and lifts | The dashboard can change when a ban on the main server expires (or make it permanent), or lift it softly: the expiry becomes the issue time, so the ban is over but its record stays. The request comes with the next report; the plugin rewrites that game ban in place (name, reason and issuer stay) and answers `APPLIED`, or `REJECTED` if the ban is gone. |
| Edit propagation | For each change the dashboard can also ask to apply it on the group's other servers (the main server relays it as `EXPIRY`/`LIFT`, whatever the local relay setting) and to send it to shared groups (after their review, like any propagation). A server that receives such a change only changes the ban it received for the same target; bans issued there stay. |
| Revokes | A received revoke lifts only a ban the plugin applied. Bans issued on your server are never lifted by someone else. |
| Protocol check | With a server key, the plugin first asks the central server for its protocol version (`GET /api/v1/plugin/protocol`) and starts nothing (no ban import, no ban collection, no report) until it matches. Every later response carries the version in the `X-SXBR-Protocol` header; if it ever differs, the plugin **stops completely** and logs an error until you install the matching build and restart the server. While the central server cannot be reached, the plugin waits and checks again every cycle. |

### How data is handled

- The dashboard list is a summary: user IDs and IPs are masked when `mask_in_dashboard` is on, and `LOCAL` bans carry no target or reason.
- A ban you pick for propagation, and a relayed ban (user ID or IP, nickname, reason, times), is sent over HTTPS to the central server, stored there encrypted (AES-256-GCM) only until the receivers handle it (7 days at most), and then deleted.
- Only groups you agreed to share with can receive your bans, and they review each one first.

## Install

1. Build (below) or download `SXBR.dll` from Releases.
2. Copy it to the LabAPI plugins folder (`%AppData%/SCP Secret Laboratory/LabAPI/plugins/<port>/`).
3. Start the server once to generate the config, then set `server_key` to a key issued in the dashboard. The first report links the server to your account.
4. Put the server in a group in the dashboard. The first server in a group is its main server.

Without a server key the plugin only tracks bans locally. With a key but no group it checks every cycle and does nothing else.

## Commands

Run in the Remote Admin console or the server console (game commands such as `/oban` need the `/` prefix there).

| Command | Permission | What it does |
| --- | --- | --- |
| `sxbr status` | `sxbr.view` | Server key, group, main-server and relay state, ban counts |
| `sxbr list [local\|received] [page]` | `sxbr.view` | Active bans with a short ref, scope, origin, masked target, expiry and reason |
| `sxbr scope <ref> <LOCAL\|PUBLIC>` | `sxbr.manage` | Whether the dashboard may propagate a ban. Groups that already received it keep it until a revoke is propagated. |

`sxbr.manage` includes `sxbr.view`. Grant them in LabAPI's `permissions.yml`. Bans from other groups arrive as `PUBLIC` (they can be passed on, but the dashboard does not preselect them); relayed bans cannot be changed.

## Config

| Key | Default | Meaning |
| --- | --- | --- |
| `api_base_url` | `https://sxbr.abmj.it.kr/api` | Central API |
| `server_key` | empty | Server API key from the dashboard. Keep it secret. |
| `default_scope` | `LOCAL` | Scope for new bans until the dashboard settings arrive: `LOCAL` or `PUBLIC`. After that the group's default scope (dashboard → Groups → group settings) is used. |
| `mask_in_dashboard` | `true` | Mask user IDs and IPs in the dashboard list |
| `report_interval_seconds` | `60` | Report interval (minimum 30) |
| `debug` | `false` | Debug logs |

## Build

The game assemblies are proprietary and are not in this repository. Point the build at your server install:

```bash
# Windows (default path C:\SCPSL15\SCPSL_Data\Managed)
dotnet build src/SXBR/SXBR.csproj -c Release

# Any OS
SL_MANAGED=/path/to/SCPSL_Data/Managed dotnet build src/SXBR/SXBR.csproj -c Release
```

The project compiles against the game's own `mscorlib` and its bundled `System.Text.Json` / `System.Net.Http`, so the plugin needs no extra dependency DLLs.

## License

[MIT](LICENSE)
