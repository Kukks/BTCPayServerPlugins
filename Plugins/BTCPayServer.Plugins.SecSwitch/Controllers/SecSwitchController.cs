using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Client;
using BTCPayServer.Plugins.SecSwitch.Models;
using BTCPayServer.Plugins.SecSwitch.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.SecSwitch.Controllers;

[Authorize(AuthenticationSchemes = AuthenticationSchemes.Cookie)]
[Authorize(Policy = Policies.CanModifyServerSettings, AuthenticationSchemes = AuthenticationSchemes.Cookie)]
[Route("~/plugins/secswitch")]
public class SecSwitchController(
    LedgerStore ledger,
    LockdownGate lockdown,
    IActionSink actionSink,
    ILogger<SecSwitchController> logger) : Controller
{
    [HttpGet("")]
    public async Task<IActionResult> Settings()
    {
        if (await lockdown.IsActiveAsync())
            return StatusCode(StatusCodes.Status503ServiceUnavailable);

        var settings = await ledger.GetPolicyAsync();
        settings.FeedUrl = settings.GetFeedUrl();
        return View(settings);
    }

    [HttpPost("")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Settings(SecSwitchSettings settings)
    {
        if (await lockdown.IsActiveAsync())
            return StatusCode(StatusCodes.Status503ServiceUnavailable);

        var feedUrl = settings.GetFeedUrl();
        if (settings.HasLegacyPlaceholderFeedUrl())
            ModelState.AddModelError(nameof(settings.FeedUrl), "This placeholder URL has been retired. Enter a trusted advisory feed URL or leave the field blank.");
        else if (feedUrl is not null && !AdvisoryFeed.IsSupportedFeedUrl(feedUrl))
            ModelState.AddModelError(nameof(settings.FeedUrl), "The advisory feed URL must be an absolute https:// URL.");
        if (!Enum.IsDefined(settings.MinimumAutomaticSeverity))
            ModelState.AddModelError(nameof(settings.MinimumAutomaticSeverity), "Select a valid advisory severity.");
        var saved = false;
        var completed = false;
        try
        {
            var rejection = await ledger.WithPolicyAsync<IActionResult?>(async previous =>
            {
                if (await HasActiveLockdownAsync(previous))
                {
                    await lockdown.ActivateAsync();
                    return StatusCode(StatusCodes.Status503ServiceUnavailable);
                }

                if (settings.AutoUpdateCore && !previous.AutoUpdateCore && !actionSink.CanUpdateCore)
                {
                    settings.AutoUpdateCore = false;
                    ModelState.Remove(nameof(settings.AutoUpdateCore));
                    ModelState.AddModelError(nameof(settings.AutoUpdateCore), "The host cannot update BTCPay Server right now.");
                }
                if (!ModelState.IsValid)
                    return View(settings);

                if (settings.LockdownEnabled && !previous.LockdownEnabled)
                    await ledger.ClearLocksAsync("Cleared an earlier lockdown before re-enabling automatic lockdown.");

                settings.FeedUrl = feedUrl;
                settings.AutoUpdatePlugins = (settings.AutoUpdatePlugins ?? [])
                    .Where(identifier => !string.IsNullOrWhiteSpace(identifier))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                settings.PolicyRevision = Guid.NewGuid();
                await ledger.SavePolicyAsync(settings);
                saved = true;

                if (!settings.LockdownEnabled)
                    await ledger.ClearLocksAsync("The server admin turned off advisory checks or automatic lockdown.");
                return null;
            });
            if (rejection is not null)
                return rejection;

            completed = true;
        }
        catch (Exception e)
        {
            logger.LogError(e, "SecSwitch could not complete the settings change");
            TempData[WellKnownTempData.ErrorMessage] = saved
                ? "Settings saved and automatic lockdown is off. Security Switch could not clear the previous lockdown record."
                : "Could not save Security Switch settings.";
        }
        if (await lockdown.RefreshAsync())
        {
            if (completed)
                TempData[WellKnownTempData.SuccessMessage] = "Security Switch settings saved";
        }
        else if (completed)
            TempData[WellKnownTempData.ErrorMessage] = "Settings saved. Security Switch could not refresh the lockdown status and will retry automatically.";

        return RedirectToAction(nameof(Settings));
    }

    [HttpGet("audit")]
    public async Task<IActionResult> Audit()
    {
        var snapshot = await ledger.GetAsync();
        ViewData["SecSwitchRecoveryMode"] = await lockdown.IsActiveAsync();
        ViewData["SecSwitchManualLockdownAt"] = snapshot.ManualLockdownAt;
        ViewData["SecSwitchAdvisoryLockdown"] = LockdownGate.HasAdvisoryLockdown(await ledger.GetPolicyAsync(), snapshot);
        return View(snapshot.Entries.Values.OrderByDescending(e => e.RecordedAt).ToList());
    }

    [HttpGet("lockdown")]
    public async Task<IActionResult> ManualLockdownConfirm()
    {
        if (await lockdown.IsActiveAsync())
            return RedirectToAction(nameof(Audit));

        return View("Confirm", new ConfirmActionViewModel
        {
            Title = "Turn on lockdown mode",
            Description = "BTCPay Server will immediately pause checkout and ordinary web and API requests. " +
                          "Lockdown stays on after a restart. Server admins can turn it off from the recovery screen.",
            FormAction = nameof(StartManualLockdown),
            ButtonLabel = "Turn on lockdown mode",
            CancelAction = nameof(Settings),
            CancelLabel = "Back to settings",
            Dangerous = true
        });
    }

    [HttpPost("lockdown")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> StartManualLockdown()
    {
        try
        {
            return await ledger.WithPolicyAsync<IActionResult>(async _ =>
            {
                if (await ledger.StartManualLockdownAsync())
                    logger.LogInformation("A server administrator started SecSwitch manual lockdown.");
                await lockdown.ActivateAsync();
                return Report(true, "Manual lockdown is on.", "");
            });
        }
        catch (Exception e)
        {
            logger.LogError(e, "SecSwitch could not start manual lockdown");
            return Report(false, "", "Could not turn on manual lockdown.");
        }
    }

    [HttpPost("unlock")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> EndManualLockdown(DateTimeOffset? startedAt)
    {
        try
        {
            return await ledger.WithPolicyAsync<IActionResult>(async _ =>
            {
                if (startedAt is null || !await ledger.EndManualLockdownAsync(startedAt.Value))
                    return Report(false, "", "The manual lockdown changed. Review the current recovery status.");

                logger.LogInformation("A server administrator ended SecSwitch manual lockdown.");
                if (!await lockdown.RefreshAsync())
                    return Report(false, "", "Manual lockdown ended. Security Switch could not refresh the recovery status.");
                var message = await lockdown.IsActiveAsync()
                    ? "Manual lockdown ended. An advisory is still holding BTCPay Server in lockdown."
                    : "Manual lockdown ended.";
                return Report(true, message, "");
            });
        }
        catch (Exception e)
        {
            logger.LogError(e, "SecSwitch could not end manual lockdown");
            return Report(false, "", "Could not turn off manual lockdown.");
        }
    }

    [HttpGet("suppress")]
    public Task<IActionResult> SuppressConfirm(string advisoryId) => ConfirmAsync(advisoryId, suppress: true);

    [HttpGet("unsuppress")]
    public async Task<IActionResult> UnsuppressConfirm(string advisoryId) => await lockdown.IsActiveAsync()
        ? StatusCode(StatusCodes.Status503ServiceUnavailable)
        : await ConfirmAsync(advisoryId, suppress: false);

    [HttpPost("suppress")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Suppress(string advisoryId, bool acknowledgeRisk = false)
    {
        if (!acknowledgeRisk)
        {
            TempData[WellKnownTempData.ErrorMessage] = "Acknowledge the warning before suppressing this advisory.";
            return RedirectToAction(nameof(SuppressConfirm), new { advisoryId });
        }

        var done = await ledger.WithPolicyAsync(_ => ledger.SuppressAsync(advisoryId));
        if (!await lockdown.RefreshAsync() && done)
            return Report(false, "", "Advisory suppressed. Security Switch could not refresh the lockdown status and will retry automatically.");
        return Report(done, $"Advisory {advisoryId} suppressed on this instance.", $"No advisory '{advisoryId}' to suppress.");
    }

    [HttpPost("unsuppress")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Unsuppress(string advisoryId)
    {
        var done = await ledger.WithPolicyAsync<bool?>(async settings =>
            await HasActiveLockdownAsync(settings) ? null : await ledger.UnsuppressAsync(advisoryId));
        if (done is not { } succeeded)
            return StatusCode(StatusCodes.Status503ServiceUnavailable);

        return Report(succeeded, $"Advisory '{advisoryId}' un-suppressed. Security Switch will check it on the next poll.",
            $"Advisory '{advisoryId}' is not currently suppressed.");
    }

    [HttpPost("update")]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Update([FromServices] SecSwitchMonitor monitor, CancellationToken cancellationToken)
    {
        var outcome = await monitor.RecoverWithCoreUpdateAsync(cancellationToken);
        return Report(outcome.Succeeded, outcome.Message, outcome.Message);
    }

    async Task<bool> HasActiveLockdownAsync(SecSwitchSettings settings) =>
        LockdownGate.HasActiveLockdown(settings, await ledger.GetAsync());

    async Task<IActionResult> ConfirmAsync(string advisoryId, bool suppress)
    {
        var snapshot = await ledger.GetAsync();
        if (!snapshot.Entries.TryGetValue(advisoryId ?? "", out var entry) || entry.Suppressed == suppress)
            return Report(false, "", suppress
                ? $"No advisory '{advisoryId}' to suppress."
                : $"Advisory '{advisoryId}' is not currently suppressed.");

        ViewData["SecSwitchRecoveryMode"] = await lockdown.IsActiveAsync();
        ViewData["SecSwitchManualLockdownAt"] = snapshot.ManualLockdownAt;
        return View("Confirm", new ConfirmActionViewModel
        {
            Title = suppress ? "Suppress advisory" : "Un-suppress advisory",
            AdvisoryTitle = entry.Title,
            Description = suppress
                ? $"Suppress advisory \"{entry.AdvisoryId}\" on this instance?"
                : $"Un-suppress advisory \"{advisoryId}\"? Security Switch will evaluate it again on the next poll and, if it " +
                  "still applies, act on it as your settings dictate.",
            FormAction = suppress ? nameof(Suppress) : nameof(Unsuppress),
            FieldName = "advisoryId",
            FieldValue = entry.AdvisoryId,
            ButtonLabel = suppress ? "Suppress advisory" : "Un-suppress",
            CancelAction = nameof(Audit),
            RequireAcknowledgement = suppress
        });
    }

    IActionResult Report(bool success, string successMessage, string errorMessage)
    {
        TempData[success ? WellKnownTempData.SuccessMessage : WellKnownTempData.ErrorMessage] = success ? successMessage : errorMessage;
        return RedirectToAction(nameof(Audit));
    }

    public sealed class ConfirmActionViewModel
    {
        public string Title { get; set; } = "";
        public string AdvisoryTitle { get; set; } = "";
        public string Description { get; set; } = "";
        public string FormAction { get; set; } = "";
        public string FieldName { get; set; } = "";
        public string FieldValue { get; set; } = "";
        public string ButtonLabel { get; set; } = "Confirm";
        public string CancelAction { get; set; } = "";
        public string CancelLabel { get; set; } = "Back to advisories";
        public bool Dangerous { get; set; }
        public bool RequireAcknowledgement { get; set; }
    }
}
