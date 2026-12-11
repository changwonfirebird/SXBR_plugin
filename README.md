# SXBR plugin

LabAPI plugin for **SXBR (SCP:SL Cross-server Ban Relay)**. It lets SCP:SL servers that agreed to share bans
deliver them to each other, and enforces the bans it receives.

- Target: SCP:SL 15 dedicated server, LabAPI 1.2.0 (.NET Framework 4.8 / Unity Mono)
- Dashboard and API: https://sxbr.abmj.it.kr (`/api`)
- Status: **0.2.0, basic implementation**. The dashboard is not live yet.

## What it does

| Feature | Notes |
| --- | --- |
| Local ban store | Every ban issued on this server (`BanIssued` / `BanUpdated` / `BanRevoked`) is kept in `Configs/<port>/SXBR-data/sxbr-data.json`. Ban originals stay on your machine. |
| Propagation | `LOCAL` bans never leave this host and are listed in the dashboard without content. `PUBLIC` bans are queued and delivered to partner hosts. |
| Report (every 60 s) | One stateless HTTPS call: server stats, queued PUBLIC bans, the dashboard summary. The response carries dashboard settings and incoming deliveries. |
| Incoming deliveries | Auto route: the plugin first compares the delivery's entry HMAC with its own bans, hashed with that sharing relation's key. No overlap → fetch, verify, apply. Overlap → reported as a conflict and moved to manual review. Review route: kept until an admin decides in the dashboard. |
| Enforcement | Players matching a received ban are rejected at pre-authentication. Players whose central auth flags say bans must be ignored (`IgnoreBans`, `NorthwoodStaff`) are never blocked. |

The plugin does **not** collect player join/leave history.

### How data is handled

- A `PUBLIC` ban (user ID or IP, nickname, reason, times) is sent over HTTPS to the central server, stored there encrypted (AES-256-GCM) only until the receiving host handles it (7 days at most), and then deleted.
- Only hosts you set up a sharing relationship with in the dashboard receive it.
- Each sharing relation has its own HMAC key (from the dashboard settings), so an entry HMAC means nothing outside that relation. Local matching uses no hash.
- `PUBLIC` bans wait in the outbox until this host has at least one sharing relation.
- The dashboard summary is controlled by `ShowBansInDashboard` and `MaskInDashboard`.

## Install

1. Build (below) or download `SXBR.dll` from Releases.
2. Copy it to the LabAPI plugins folder (`%AppData%/SCP Secret Laboratory/LabAPI/plugins/<port>/`).
3. Start the server once to generate the config, then set `server_key` from the dashboard.

Without a server key the plugin only records bans locally. With a key but no dashboard settings it checks for settings every cycle and does nothing else.

## Commands

Run in the Remote Admin console or the server console.

| Command | Permission | What it does |
| --- | --- | --- |
| `sxbr status` | `sxbr.view` | Server key, dashboard settings, ban and queue counts |
| `sxbr list [local\|remote] [page]` | `sxbr.view` | Active bans with a short ref, propagation, masked target, expiry and reason |
| `sxbr propagate <ref> <LOCAL\|PUBLIC>` | `sxbr.manage` | Change how a ban issued on this server may travel. `PUBLIC` sends it to partner hosts in the next report. Back to `LOCAL` stops delivery if it was not sent yet; partners that already received it keep it until the ban is revoked. |

`sxbr.manage` includes `sxbr.view`. Grant them in LabAPI's `permissions.yml`. Received bans cannot be forwarded.

## Config

| Key | Default | Meaning |
| --- | --- | --- |
| `api_base_url` | `https://sxbr.abmj.it.kr/api` | Central API |
| `server_key` | empty | Server API key from the dashboard. Keep it secret. |
| `default_propagation` | `LOCAL` | Propagation for new bans: `LOCAL` or `PUBLIC` |
| `show_bans_in_dashboard` | `true` | Send a ban summary to the dashboard |
| `mask_in_dashboard` | `true` | Mask user IDs and IPs in that summary |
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
