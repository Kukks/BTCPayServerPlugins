# Security Switch

Security Switch checks an advisory feed every hour and sends matching advisories through BTCPay Server's notification bell to server admins. It evaluates the running BTCPay Server version and the versions of loaded plugins on every poll.

## Admin settings

| Setting | Default | Behavior |
| --- | --- | --- |
| Check advisories and notify server admins | On | Poll the configured feed and report matching advisories and actions. |
| Advisory feed URL | Official BTCPay feed, localhost on regtest | Use a trusted HTTPS feed. Clear the URL to stop polling. |
| Minimum severity for automatic response | Critical only | Matching advisories at or above this threshold can trigger lockdown, plugin disable or opted-in advisory fixes. |
| Disable affected plugins | On | Disable a plugin when an advisory applies. |
| Lock down an affected BTCPay Server | On | Enter recovery mode when a core advisory applies. |
| Automatically update BTCPay Server | Off | Allow updates through the deployment's `btcpay-host update` command when available. |
| Automatically update a plugin | Off for each plugin | Allow updates of that plugin through BTCPay's Plugin Builder. |

Existing installations inherit their saved kill switch preference for both controls until they save separate choices. Admins still receive notifications and opted-in updates can still run when either control is off.

All matching advisories can notify admins. The minimum severity applies to automatic advisory responses. Manual lockdown and routine updates follow their own controls. Saved policies from releases before this setting use **All severities** until an admin selects another threshold.

A component's opt-in covers advisory fixes and routine releases. A failed plugin fix falls back to disabling the plugin when that control is on. Routine updates pause if any feed entry is skipped, even when the valid advisories are still evaluated. See the skipped-entry warnings in the server log. Routine updates also skip components with an applicable advisory. An advisory fix uses the advisory's newer fixed version when it clears the known affected ranges. BTCPay Server's host command follows the deployment's update channel. Security Switch checks the running version again after the update. Routine core updates use the latest version found by BTCPay Server's own release check.

BTCPay's notification preferences apply. Security Switch records delivery work in the audit ledger and retries when sending fails. Suppress a specific advisory in the audit log to exempt the instance from its actions.

## Advisory publication

The BTCPay Server advisory repository publishes a public index and advisory pages, an RSS feed at `rss.xml`, and the JSON feed at `advisories.json`. [Advisory repository](https://github.com/btcpayserver/advisories)

Outside regtest, Security Switch uses the official feed when there are no saved settings. If you already saved settings with an empty feed URL or the retired placeholder, enter the official URL to start polling. You can also set a trusted, direct HTTPS URL. The settings page shows the last poll result. Security Switch refuses redirects, caps the response at 1 MiB and allows 30 seconds for a fetch. [Official BTCPay feed](https://btcpayserver.github.io/advisories/advisories.json)

The feed is the authority. Protect the advisory repository and its Pages deployment with required reviews. The feed identifies affected components and versions. Local settings determine the action.

### Run the regtest demo

From the repository root, initialize the BTCPay Server submodule and start Docker. The launcher uses PowerShell 7.3 or later, Node.js 24.12 or later, the .NET 10 SDK, and a trusted ASP.NET localhost development certificate (`dotnet dev-certs https --trust`).

```powershell
pwsh -NoProfile -File ./dev/SecSwitch/Start-Regtest.ps1
```

The launcher builds Security Switch, starts isolated regtest dependencies, and runs BTCPay alongside the HTTPS demo advisory manager. Create a test admin at [local BTCPay Server](https://localhost:14144/) and open **Security Switch**. A fresh regtest policy uses `https://localhost:8445/advisories.json`. Saved URLs and cleared fields take precedence.

Use the [demo manager](https://localhost:8445/manage/) to publish or withdraw fictional advisories. The feed starts empty and the launcher checks it every five seconds. Use `-HttpPort` and `-AdvisoryPort` to run a second isolated session, and `-SkipBuild` to reuse current Debug binaries. Ctrl+C stops the web processes. The launcher prints the Compose project name so its regtest containers can be stopped separately.

## Feed format

```json
{
  "advisories": [
    {
      "id": "example-core",
      "identifier": "BTCPayServer",
      "affectedVersions": ">=2.4.0 && <2.4.7",
      "fixedVersion": "2.4.7",
      "severity": "high",
      "title": "Example core advisory"
    }
  ],
  "conditionalAdvisories": [
    {
      "id": "example-plugin-pair",
      "identifier": "BTCPayServer.Plugins.Example",
      "affectedVersions": ">=1.0.0 && <1.2.3",
      "dependencies": [
        {
          "identifier": "BTCPayServer.Plugins.ExampleDependency",
          "condition": ">=3.0.0 && <3.1.0"
        }
      ],
      "fixedVersion": "1.2.3",
      "severity": "high",
      "title": "Example plugin interaction advisory"
    }
  ]
}
```

- Use `advisories` for BTCPay Server itself and for a plugin affected independently. Use the plugin's manifest identifier or `BTCPayServer` for core.
- Use `conditionalAdvisories` for a plugin affected only in certain installations. Copy a plugin manifest's `dependencies` array, with `identifier` and `condition` on each entry. Security Switch accepts the casing emitted by PluginPacker. The target range and every dependency condition must match. A blank or omitted dependency condition means the dependency must be loaded at any version, and `!` means it must be absent. Use `BTCPayServer` to match the running core version as a dependency. The advisory's top-level identifier is the action target.
- Security Switch still accepts the earlier `requires` object when reading preview feeds. Use `dependencies` in new advisories.
- Use globally unique, stable IDs and BTCPay's `VersionCondition` syntax. Missing version components compare as zero, so `1.2.3` equals `1.2.3.0`. Severity must be `low`, `medium`, `high` or `critical`.
- On a valid poll, removing an advisory withdraws it. A feed error preserves active lockdowns. A malformed entry keeps its known ID listed. An unidentified malformed entry prevents lifting a lockdown solely because its advisory disappeared.

## Applying actions

Plugin changes apply on restart. Security Switch asks the supervisor to restart BTCPay Server after queuing changes. A dispatched core update takes precedence over that restart during the same poll. Each core update dispatch has a 24-hour cooldown.

During core lockdown, signed-in server admins can review advisories, suppress one after acknowledging the warning, or request an update where the deployment supports the host update command. Ordinary routes return HTTP 503, including for server admins. Security Switch closes ordinary web connections already in progress when lockdown starts.

Server admins can also select **Turn on lockdown mode** in Security Switch settings and confirm to enter recovery mode immediately. Manual lockdown works independently of the advisory feed and stays in place after a restart. In the recovery page, select **Turn off manual lockdown** to end it. Any active advisory lockdown stays in place until its advisory is resolved.

Security Switch keeps polling advisories and holds routine updates, plugin changes and pending plugin restarts during core lockdown. When core lockdown is enabled, Security Switch records and activates the lock before dispatching an opted-in advisory fix for BTCPay Server. The lock survives a restart and stays active if the advisory's severity drops below the threshold. It lifts when a successful poll shows the running version is outside the affected range, the publisher withdraws the advisory, or an admin suppresses the last advisory holding the lock. A withdrawn plugin advisory leaves re-enabling the plugin to an admin.

BTCPay's built-in background services keep their existing lifecycle. This plugin enforces the web recovery boundary and its own actions. A deployment that needs to stop core or third-party background work can enforce that independently at the host.

A bundled plugin without an on-disk package requires manual action. BTCPay Server may also disable externally installed plugins after an unrelated startup failure. A disabled Security Switch stops checking the feed.
