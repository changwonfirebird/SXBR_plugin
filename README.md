# SXBR plugin

LabAPI plugin for **SXBR (SCP:SL Cross-server Ban Relay)**. Server owners group their servers in the SXBR dashboard,
agree to share with other groups, and pick bans to send to them. This plugin reports the bans, hands over the ones you pick,
and writes the bans you receive into the game's own ban list.

- Target: SCP:SL 15 dedicated server, LabAPI 1.2.0 (.NET Framework 4.8 / Unity Mono)
- Dashboard and API: https://sxbr.abmj.it.kr (`/api`)
- Status: **0.3.0**. The dashboard is not live yet.

## How it works

| Feature | Notes |
| --- | --- |
| Ban list | Bans in the game's ban files (`BanIssued` / `BanUpdated` / `BanRevoked`, plus the existing list at startup) are tracked in `Configs/<port>/SXBR-data/sxbr-data.json` with a scope and a source. |
| Scope | `LOCAL` bans are never propagated and appear in the dashboard without content. `PUBLIC` bans can be picked in the dashboard and sent to groups you share with. Nothing is sent automatically, not even inside your own group. |
| Report (every 60 s) | One stateless HTTPS call with the server port and stats. Only the group's **main server** also sends the ban list, hands over the originals the dashboard asked for, and receives bans. |
| Receiving | The main server compares each received ban with the game's ban list (normalized user ID or IP). Already banned → `DUPLICATE`. Otherwise it is added to the game's ban list with issuer `SXBR`, matching online players are disconnected, and the result is `APPLIED`. Your other servers pick it up the way they already share bans. |
| Revokes | A received revoke lifts only a ban that came through SXBR. Bans issued on your server are never lifted by someone else. |
| Enforcement | The game's own ban check. Players whose central auth lets them ignore bans (e.g. Northwood staff) are let in by the game, and SXBR never disconnects Northwood staff. |

The plugin does **not** collect player join/leave history.

### How data is handled

- The dashboard list is a summary: user IDs and IPs are masked when `mask_in_dashboard` is on, and `LOCAL` bans carry no target or reason.
- A ban you pick for propagation (user ID or IP, nickname, reason, times) is sent over HTTPS to the central server, stored there encrypted (AES-256-GCM) only until the receiving groups handle it (7 days at most), and then deleted.
- Only groups you agreed to share with can receive it. A receiving group may require review before it is applied.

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
| `sxbr status` | `sxbr.view` | Server key, group and main-server state, ban counts |
| `sxbr list [local\|sxbr] [page]` | `sxbr.view` | Active bans with a short ref, scope, masked target, expiry and reason |
| `sxbr scope <ref> <LOCAL\|PUBLIC>` | `sxbr.manage` | Whether the dashboard may propagate a ban issued on this server. Groups that already received it keep it until a revoke is propagated. |

`sxbr.manage` includes `sxbr.view`. Grant them in LabAPI's `permissions.yml`. Bans received through SXBR cannot be propagated again.

## Config

| Key | Default | Meaning |
| --- | --- | --- |
| `api_base_url` | `https://sxbr.abmj.it.kr/api` | Central API |
| `server_key` | empty | Server API key from the dashboard. Keep it secret. |
| `default_scope` | `LOCAL` | Scope for new bans: `LOCAL` or `PUBLIC` |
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
