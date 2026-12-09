using System.Globalization;
using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Plugins.SecSwitch.Controllers;
using BTCPayServer.Plugins.SecSwitch.Models;
using BTCPayServer.Plugins.SecSwitch.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;
using Xunit;

namespace BTCPayServer.Plugins.SecSwitch.Tests;

public class SecSwitchControllerTests
{
    readonly SettingsRepositoryWithLedgerWriteHook _settings = new();
    readonly FakeSink _sink = new() { CanUpdateCore = true };
    readonly LedgerStore _ledger;
    readonly LockdownGate _gate;
    readonly SecSwitchController _controller;

    public SecSwitchControllerTests()
    {
        _ledger = new LedgerStore(_settings);
        _gate = new LockdownGate(_ledger, NullLogger<LockdownGate>.Instance);
        _controller = NewController();
    }

    SecSwitchController NewController() =>
        new(_ledger, _gate, _sink, NullLogger<SecSwitchController>.Instance)
        {
            TempData = new TempDataDictionary(new DefaultHttpContext(), new NullTempDataProvider())
        };

    sealed class SettingsRepositoryWithLedgerWriteHook : ISettingsRepository
    {
        readonly FakeSettingsRepository _inner = new();
        public Func<Task>? BeforeLedgerWrite { get; set; }
        public Func<Task>? BeforePolicyWrite { get; set; }
        public Action? BeforePolicyRead { get; set; }

        public Task<T?> GetSettingAsync<T>(string? name = null) where T : class
        {
            if (typeof(T) == typeof(SecSwitchSettings))
                BeforePolicyRead?.Invoke();
            return _inner.GetSettingAsync<T>(name);
        }

        public async Task UpdateSetting<T>(T obj, string? name = null) where T : class
        {
            if (obj is SecSwitchLedger && BeforeLedgerWrite is { } hook)
                await hook();
            if (obj is SecSwitchSettings && BeforePolicyWrite is { } policyHook)
                await policyHook();
            await _inner.UpdateSetting(obj, name);
        }

        public Task<T> WaitSettingsChanged<T>(CancellationToken cancellationToken = default) where T : class =>
            _inner.WaitSettingsChanged<T>(cancellationToken);
    }

    sealed class NullTempDataProvider : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    Task Lock() => _ledger.RecordAsync(
        new LedgerEntry { AdvisoryId = "core-1", Status = LedgerStatus.Acted, LockedDown = true, RecordedAt = DateTimeOffset.UtcNow });

    [Fact]
    public async Task Settings_get_shows_the_defaults_until_something_is_saved()
    {
        var model = Assert.IsType<SecSwitchSettings>(Assert.IsType<ViewResult>(await _controller.Settings()).Model);

        Assert.True(model.Enabled);
        Assert.Equal("https://btcpayserver.github.io/advisories/advisories.json", model.GetFeedUrl());
        Assert.Equal(AdvisorySeverity.Critical, model.MinimumAutomaticSeverity);
        Assert.True(model.AutoApply);
        Assert.True(model.AutoLockdown);
        Assert.False(model.AutoUpdateCore);
        Assert.Empty(model.AutoUpdatePlugins);
    }

    [Fact]
    public async Task Legacy_settings_preserve_the_kill_switch_preference_without_opt_in_to_updates()
    {
        const string legacySettings = """
            {
                "enabled": true,
                "autoApply": false,
                "autoUpdateAll": true,
                "preferUpdateOverDisable": true,
                "feedUrl": "https://raw.githubusercontent.com/btcpayserver/advisories/master/advisories.json"
            }
            """;
        await _settings.UpdateSetting(Newtonsoft.Json.JsonConvert.DeserializeObject<SecSwitchSettings>(legacySettings)!);

        var model = Assert.IsType<SecSwitchSettings>(Assert.IsType<ViewResult>(await _controller.Settings()).Model);
        Assert.True(model.Enabled);
        Assert.Equal(AdvisorySeverity.Low, model.MinimumAutomaticSeverity);
        Assert.False(model.AutoApply);
        Assert.False(model.AutoLockdown);
        Assert.False(model.AutoUpdateCore);
        Assert.Empty(model.AutoUpdatePlugins);
        Assert.Null(model.FeedUrl);
    }

    [Fact]
    public async Task Saving_valid_settings_persists_them_and_redirects()
    {
        var postedRevision = Guid.NewGuid();
        var posted = new SecSwitchSettings
        {
            Enabled = true,
            MinimumAutomaticSeverity = AdvisorySeverity.High,
            AutoApply = false,
            AutoLockdown = true,
            FeedUrl = " https://example.test/a.json ",
            AutoUpdateCore = true,
            AutoUpdatePlugins = ["BTCPayServer.Plugins.One", "btcpayserver.plugins.one", ""],
            PolicyRevision = postedRevision
        };

        var result = await _controller.Settings(posted);

        Assert.Equal(nameof(SecSwitchController.Settings), Assert.IsType<RedirectToActionResult>(result).ActionName);
        var saved = (await _settings.GetSettingAsync<SecSwitchSettings>())!;
        Assert.True(saved.Enabled);
        Assert.Equal(AdvisorySeverity.High, saved.MinimumAutomaticSeverity);
        Assert.False(saved.AutoApply);
        Assert.True(saved.AutoLockdown);
        Assert.True(saved.AutoUpdateCore);
        Assert.Equal(["BTCPayServer.Plugins.One"], saved.AutoUpdatePlugins);
        Assert.True(saved.IsPluginAutoUpdateEnabled("btcpayserver.plugins.one"));
        Assert.False(saved.IsPluginAutoUpdateEnabled("BTCPayServer.Plugins.Two"));
        Assert.Equal("https://example.test/a.json", saved.FeedUrl);
        Assert.NotNull(saved.PolicyRevision);
        Assert.NotEqual(postedRevision, saved.PolicyRevision);
        Assert.NotNull(_controller.TempData[WellKnownTempData.SuccessMessage]);
        var model = Assert.IsType<SecSwitchSettings>(Assert.IsType<ViewResult>(await NewController().Settings()).Model);
        Assert.Equal(saved.FeedUrl, model.GetFeedUrl());
        Assert.Equal(saved.MinimumAutomaticSeverity, model.MinimumAutomaticSeverity);
    }

    [Fact]
    public async Task Saving_an_undefined_severity_preserves_the_saved_policy()
    {
        await _settings.UpdateSetting(new SecSwitchSettings { MinimumAutomaticSeverity = AdvisorySeverity.High });
        var posted = new SecSwitchSettings { MinimumAutomaticSeverity = (AdvisorySeverity)100 };

        var result = await _controller.Settings(posted);

        Assert.Same(posted, Assert.IsType<ViewResult>(result).Model);
        Assert.Single(_controller.ModelState[nameof(SecSwitchSettings.MinimumAutomaticSeverity)]!.Errors);
        Assert.Equal(AdvisorySeverity.High, (await _ledger.GetPolicyAsync()).MinimumAutomaticSeverity);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task Clearing_the_feed_preserves_the_opt_out_when_settings_are_reloaded(string? feedUrl)
    {
        var posted = new SecSwitchSettings { FeedUrl = feedUrl };

        Assert.IsType<RedirectToActionResult>(await _controller.Settings(posted));

        var model = Assert.IsType<SecSwitchSettings>(Assert.IsType<ViewResult>(await NewController().Settings()).Model);
        Assert.True(model.Enabled);
        Assert.Null(model.GetFeedUrl());
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    public async Task Unavailable_host_blocks_new_core_update_opt_in(bool saved, bool requested, bool accepted)
    {
        _sink.CanUpdateCore = false;
        await _settings.UpdateSetting(new SecSwitchSettings { AutoUpdateCore = saved });
        var posted = new SecSwitchSettings { AutoUpdateCore = requested };

        var result = await _controller.Settings(posted);

        if (accepted)
            Assert.IsType<RedirectToActionResult>(result);
        else
        {
            Assert.False(Assert.IsType<SecSwitchSettings>(Assert.IsType<ViewResult>(result).Model).AutoUpdateCore);
            Assert.Single(_controller.ModelState[nameof(SecSwitchSettings.AutoUpdateCore)]!.Errors);
        }
        Assert.Equal(accepted ? requested : saved, (await _ledger.GetPolicyAsync()).AutoUpdateCore);
    }

    [Theory]
    [InlineData("http://example.test/a.json")]
    [InlineData("/relative")]
    [InlineData("https://raw.githubusercontent.com/btcpayserver/advisories/master/advisories.json")]
    [InlineData("https://RAW.githubusercontent.com:443/btcpayserver/advisories/master/advisories.json#feed")]
    public async Task Saving_an_invalid_or_retired_feed_url_is_rejected(string url)
    {
        var posted = new SecSwitchSettings { Enabled = true, FeedUrl = url };

        var result = await _controller.Settings(posted);

        Assert.Same(posted, Assert.IsType<ViewResult>(result).Model);
        Assert.False(_controller.ModelState.IsValid);
        Assert.Null(await _settings.GetSettingAsync<SecSwitchSettings>());
    }

    [Fact]
    public async Task Mvc_binding_accepts_protection_and_update_checkboxes_and_ignores_posted_policy_revision()
    {
        using var services = new ServiceCollection().AddLogging().AddMvcCore().Services.BuildServiceProvider();
        var metadata = services.GetRequiredService<IModelMetadataProvider>().GetMetadataForType(typeof(SecSwitchSettings));
        var fields = new Dictionary<string, StringValues>
        {
            [nameof(SecSwitchSettings.Enabled)] = "false",
            [nameof(SecSwitchSettings.MinimumAutomaticSeverity)] = "Medium",
            [nameof(SecSwitchSettings.AutoApply)] = new StringValues(["true", "false"]),
            [nameof(SecSwitchSettings.AutoLockdown)] = "false",
            [nameof(SecSwitchSettings.AutoUpdateCore)] = new StringValues(["true", "false"]),
            [nameof(SecSwitchSettings.AutoUpdatePlugins)] = new StringValues(["Example.Plugin.One", "Example.Plugin.Two"]),
            [nameof(SecSwitchSettings.PolicyRevision)] = Guid.NewGuid().ToString()
        };
        var settings = await BindFormAsync();
        Assert.False(settings.Enabled);
        Assert.Equal(AdvisorySeverity.Medium, settings.MinimumAutomaticSeverity);
        Assert.True(settings.AutoApply);
        Assert.False(settings.AutoLockdown);
        Assert.True(settings.AutoUpdateCore);
        Assert.Equal(["Example.Plugin.One", "Example.Plugin.Two"], settings.AutoUpdatePlugins);
        Assert.Null(settings.PolicyRevision);
        await _controller.Settings(settings);
        var saved = (await _settings.GetSettingAsync<SecSwitchSettings>())!;
        Assert.True(saved.AutoApply);
        Assert.Equal(AdvisorySeverity.Medium, saved.MinimumAutomaticSeverity);
        Assert.False(saved.AutoLockdown);
        Assert.Equal(settings.AutoUpdatePlugins, saved.AutoUpdatePlugins);

        fields.Remove(nameof(SecSwitchSettings.AutoUpdatePlugins));
        await _controller.Settings(await BindFormAsync());
        Assert.Empty((await _settings.GetSettingAsync<SecSwitchSettings>())!.AutoUpdatePlugins);

        async Task<SecSwitchSettings> BindFormAsync()
        {
            var context = new ActionContext(new DefaultHttpContext { RequestServices = services }, new RouteData(), new ActionDescriptor());
            var values = new FormValueProvider(BindingSource.Form, new FormCollection(fields), CultureInfo.InvariantCulture);
            var binding = DefaultModelBindingContext.CreateBindingContext(context, values, metadata, bindingInfo: null, modelName: "");
            var binder = services.GetRequiredService<IModelBinderFactory>()
                .CreateBinder(new ModelBinderFactoryContext { Metadata = metadata });
            await binder.BindModelAsync(binding);
            Assert.Equal(0, binding.ModelState.ErrorCount);
            return Assert.IsType<SecSwitchSettings>(binding.Result.Model);
        }
    }

    [Fact]
    public async Task Settings_cannot_be_viewed_or_changed_during_lockdown()
    {
        await _settings.UpdateSetting(new SecSwitchSettings { AutoApply = false, AutoLockdown = true });
        await Lock();
        await _gate.RefreshAsync();
        Assert.True(await _gate.IsActiveAsync());

        var page = Assert.IsType<StatusCodeResult>(await _controller.Settings());
        var save = Assert.IsType<StatusCodeResult>(await _controller.Settings(new SecSwitchSettings { AutoLockdown = false }));

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, page.StatusCode);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, save.StatusCode);
        Assert.True((await _settings.GetSettingAsync<SecSwitchSettings>())!.AutoLockdown);
        Assert.True(await _gate.IsActiveAsync());
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Disabling_checks_or_automatic_lockdown_clears_stale_locks(bool enabled, bool autoLockdown)
    {
        await _settings.UpdateSetting(new SecSwitchSettings { AutoLockdown = false });
        await Lock();

        await _controller.Settings(new SecSwitchSettings { Enabled = enabled, AutoLockdown = autoLockdown });
        Assert.False((await _ledger.GetAsync()).Entries["core-1"].LockedDown);

        await _controller.Settings(new SecSwitchSettings());
        Assert.False(await _gate.IsActiveAsync());
    }

    [Fact]
    public async Task Failed_cleanup_leaves_opt_out_effective_and_blocks_reenable_until_cleanup_succeeds()
    {
        await _settings.UpdateSetting(new SecSwitchSettings { AutoApply = false });
        await Lock();
        await _gate.RefreshAsync();
        Assert.False(await _gate.IsActiveAsync());
        _settings.BeforeLedgerWrite = () => throw new InvalidOperationException("Could not persist the ledger.");

        Assert.IsType<RedirectToActionResult>(await _controller.Settings(new SecSwitchSettings { AutoApply = false }));
        var optedOut = (await _settings.GetSettingAsync<SecSwitchSettings>())!;
        Assert.False(optedOut.AutoApply);
        Assert.NotNull(_controller.TempData[WellKnownTempData.ErrorMessage]);
        Assert.False(await _gate.IsActiveAsync());
        Assert.True((await _ledger.GetAsync()).Entries["core-1"].LockedDown);

        var reenable = NewController();
        Assert.IsType<RedirectToActionResult>(await reenable.Settings(new SecSwitchSettings()));
        Assert.NotNull(reenable.TempData[WellKnownTempData.ErrorMessage]);
        Assert.Equal(optedOut.PolicyRevision, (await _settings.GetSettingAsync<SecSwitchSettings>())!.PolicyRevision);
        Assert.False(await _gate.IsActiveAsync());

        _settings.BeforeLedgerWrite = null;
        await NewController().Settings(new SecSwitchSettings());
        var restored = (await _settings.GetSettingAsync<SecSwitchSettings>())!;
        Assert.True(restored.AutoApply);
        Assert.NotEqual(optedOut.PolicyRevision, restored.PolicyRevision);
        Assert.False(await _gate.IsActiveAsync());
        Assert.False((await _ledger.GetAsync()).Entries["core-1"].LockedDown);
    }

    [Fact]
    public async Task Reenable_waits_for_in_progress_opt_out_cleanup()
    {
        await _settings.UpdateSetting(new SecSwitchSettings { AutoApply = false });
        await Lock();
        var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _settings.BeforeLedgerWrite = () =>
        {
            cleanupStarted.TrySetResult();
            return releaseCleanup.Task;
        };

        var disable = _controller.Settings(new SecSwitchSettings { AutoApply = false });
        Task<IActionResult>? enable = null;
        try
        {
            await cleanupStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            enable = NewController().Settings(new SecSwitchSettings());
            Assert.False(enable.IsCompleted);
            Assert.False((await _settings.GetSettingAsync<SecSwitchSettings>())!.AutoApply);
        }
        finally
        {
            releaseCleanup.TrySetResult();
            await disable;
            if (enable is not null)
                await enable;
        }

        Assert.True((await _settings.GetSettingAsync<SecSwitchSettings>())!.AutoApply);
        Assert.False(await _gate.IsActiveAsync());
    }

    [Fact]
    public async Task Policy_reads_wait_for_a_policy_write_before_filling_the_repository_cache()
    {
        Assert.False(await _gate.IsActiveAsync());
        var writeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _settings.BeforePolicyWrite = () =>
        {
            writeStarted.TrySetResult();
            return releaseWrite.Task;
        };

        var save = _controller.Settings(new SecSwitchSettings { Enabled = false });
        Task<SecSwitchSettings> read;
        try
        {
            await writeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            read = _ledger.GetPolicyAsync();
            Assert.False(read.IsCompleted);
        }
        finally
        {
            releaseWrite.TrySetResult();
            await save;
        }

        var observed = await read;
        Assert.False(observed.Enabled);
        Assert.NotNull(observed.PolicyRevision);
    }

    [Fact]
    public async Task A_refresh_failure_is_reported_without_discarding_a_saved_opt_out()
    {
        _settings.BeforePolicyWrite = () =>
        {
            _settings.BeforePolicyRead = () => throw new InvalidOperationException("Could not refresh the policy.");
            return Task.CompletedTask;
        };

        Assert.IsType<RedirectToActionResult>(await _controller.Settings(new SecSwitchSettings { Enabled = false }));
        _settings.BeforePolicyRead = null;

        Assert.False((await _ledger.GetPolicyAsync()).Enabled);
        Assert.Null(_controller.TempData[WellKnownTempData.SuccessMessage]);
        Assert.Contains("will retry automatically", Assert.IsType<string>(_controller.TempData[WellKnownTempData.ErrorMessage]));
    }

    [Fact]
    public async Task A_settings_write_cannot_replace_the_feed_after_a_lock_has_been_persisted()
    {
        await _settings.UpdateSetting(new SecSwitchSettings { FeedUrl = "https://example.test/a.json" });
        Assert.False(await _gate.IsActiveAsync());
        await Lock();

        var result = Assert.IsType<StatusCodeResult>(await _controller.Settings(new SecSwitchSettings { FeedUrl = "" }));
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, result.StatusCode);
        Assert.Equal("https://example.test/a.json", (await _settings.GetSettingAsync<SecSwitchSettings>())!.FeedUrl);

        Assert.True(await _gate.IsActiveAsync());
        Assert.True((await _ledger.GetAsync()).Entries["core-1"].LockedDown);
    }

    [Fact]
    public async Task Audit_lists_entries_newest_first()
    {
        var now = DateTimeOffset.UtcNow;
        await _ledger.RecordAsync(new LedgerEntry { AdvisoryId = "old", RecordedAt = now.AddDays(-2) });
        await _ledger.RecordAsync(new LedgerEntry { AdvisoryId = "new", RecordedAt = now });

        var model = Assert.IsType<List<LedgerEntry>>(Assert.IsType<ViewResult>(await _controller.Audit()).Model);

        Assert.Equal(["new", "old"], model.Select(e => e.AdvisoryId));
    }

    [Fact]
    public async Task Audit_uses_recovery_mode_during_lockdown()
    {
        await _settings.UpdateSetting(new SecSwitchSettings());
        await Lock();

        var result = Assert.IsType<ViewResult>(await _controller.Audit());

        Assert.True(Assert.IsType<bool>(result.ViewData["SecSwitchRecoveryMode"]));
    }

    [Fact]
    public async Task Manual_lockdown_persists_without_an_advisory_feed_or_automatic_checks()
    {
        await _settings.UpdateSetting(new SecSwitchSettings { Enabled = false, AutoLockdown = false });
        Assert.IsType<ViewResult>(await _controller.ManualLockdownConfirm());
        Assert.Null((await _ledger.GetAsync()).ManualLockdownAt);
        Assert.False(await _gate.IsActiveAsync());

        var start = Assert.IsType<RedirectToActionResult>(await _controller.StartManualLockdown());

        Assert.Equal(nameof(SecSwitchController.Audit), start.ActionName);
        var startedAt = Assert.IsType<DateTimeOffset>((await _ledger.GetAsync()).ManualLockdownAt);
        Assert.True(await _gate.IsActiveAsync());
        var restartedGate = new LockdownGate(_ledger, NullLogger<LockdownGate>.Instance);
        Assert.True(await restartedGate.IsActiveAsync());

        var end = Assert.IsType<RedirectToActionResult>(await _controller.EndManualLockdown(startedAt));

        Assert.Equal(nameof(SecSwitchController.Audit), end.ActionName);
        Assert.Null((await _ledger.GetAsync()).ManualLockdownAt);
        Assert.False(await _gate.IsActiveAsync());
    }

    [Fact]
    public async Task Manual_lockdown_can_only_be_ended_by_a_matching_start_time()
    {
        await _controller.StartManualLockdown();
        var startedAt = Assert.IsType<DateTimeOffset>((await _ledger.GetAsync()).ManualLockdownAt);

        await _controller.EndManualLockdown(null);
        await _controller.EndManualLockdown(startedAt.AddMinutes(-1));

        Assert.Equal(startedAt, (await _ledger.GetAsync()).ManualLockdownAt);
        Assert.True(await _gate.IsActiveAsync());
    }

    [Fact]
    public async Task Ending_manual_lockdown_does_not_clear_an_advisory_lockdown()
    {
        await _controller.StartManualLockdown();
        var startedAt = Assert.IsType<DateTimeOffset>((await _ledger.GetAsync()).ManualLockdownAt);
        await Lock();

        await _controller.EndManualLockdown(startedAt);

        var policy = await _ledger.GetAsync();
        Assert.Null(policy.ManualLockdownAt);
        Assert.True(policy.Entries["core-1"].LockedDown);
        Assert.False(policy.Entries["core-1"].Suppressed);
        Assert.True(await _gate.IsActiveAsync());
    }

    [Fact]
    public async Task Suppressing_the_advisory_that_holds_a_lockdown_lifts_it()
    {
        await _settings.UpdateSetting(new SecSwitchSettings { Enabled = true });
        await Lock();
        await _gate.RefreshAsync();

        var result = await _controller.Suppress("core-1", acknowledgeRisk: true);

        Assert.Equal(nameof(SecSwitchController.Audit), Assert.IsType<RedirectToActionResult>(result).ActionName);
        Assert.True((await _ledger.GetAsync()).Entries["core-1"].Suppressed);
        Assert.False(await _gate.IsActiveAsync());
        Assert.NotNull(_controller.TempData[WellKnownTempData.SuccessMessage]);
    }

    [Fact]
    public async Task Suppression_without_risk_acknowledgement_keeps_the_lockdown()
    {
        await _settings.UpdateSetting(new SecSwitchSettings());
        await Lock();

        var result = Assert.IsType<RedirectToActionResult>(await _controller.Suppress("core-1"));

        Assert.Equal(nameof(SecSwitchController.SuppressConfirm), result.ActionName);
        Assert.Equal("core-1", result.RouteValues!["advisoryId"]);
        Assert.NotNull(_controller.TempData[WellKnownTempData.ErrorMessage]);
        Assert.False((await _ledger.GetAsync()).Entries["core-1"].Suppressed);
        Assert.True(await _gate.IsActiveAsync());
    }

    [Fact]
    public async Task Suppressing_an_unknown_advisory_reports_an_error()
    {
        await _controller.Suppress("nope", acknowledgeRisk: true);

        Assert.NotNull(_controller.TempData[WellKnownTempData.ErrorMessage]);
        Assert.Empty((await _ledger.GetAsync()).Entries);
    }

    [Fact]
    public async Task An_existing_suppression_cannot_be_reversed_during_lockdown()
    {
        await _settings.UpdateSetting(new SecSwitchSettings());
        await Lock();
        await _ledger.RecordAsync(new LedgerEntry { AdvisoryId = "ignored", Suppressed = true });

        var page = Assert.IsType<StatusCodeResult>(await _controller.UnsuppressConfirm("ignored"));
        var save = Assert.IsType<StatusCodeResult>(await _controller.Unsuppress("ignored"));

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, page.StatusCode);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, save.StatusCode);
        Assert.True((await _ledger.GetAsync()).Entries["ignored"].Suppressed);
    }

    [Fact]
    public async Task Unsuppressing_forgets_the_entry_and_refuses_one_that_is_not_suppressed()
    {
        await _ledger.RecordAsync(new LedgerEntry { AdvisoryId = "a1", Status = LedgerStatus.Acted });
        await _controller.Unsuppress("a1");
        Assert.NotNull(_controller.TempData[WellKnownTempData.ErrorMessage]);
        Assert.Single((await _ledger.GetAsync()).Entries);

        await _ledger.SuppressAsync("a1");
        await _controller.Unsuppress("a1");

        Assert.Empty((await _ledger.GetAsync()).Entries);
    }

    [Fact]
    public async Task Suppress_confirmation_names_the_advisory_and_posts_to_Suppress()
    {
        await _ledger.RecordAsync(new LedgerEntry { AdvisoryId = "a1", Status = LedgerStatus.Acted });

        var view = Assert.IsType<ViewResult>(await _controller.SuppressConfirm("a1"));

        Assert.Equal("Confirm", view.ViewName);
        var model = Assert.IsType<SecSwitchController.ConfirmActionViewModel>(view.Model);
        Assert.Equal(nameof(SecSwitchController.Suppress), model.FormAction);
        Assert.Equal("a1", model.FieldValue);
        Assert.Contains("a1", model.Description);
        Assert.True(model.RequireAcknowledgement);
    }

    [Fact]
    public async Task Confirmations_for_unknown_or_already_handled_advisories_redirect_with_an_error()
    {
        await _ledger.RecordAsync(new LedgerEntry { AdvisoryId = "a1", Status = LedgerStatus.Acted });

        Assert.IsType<RedirectToActionResult>(await _controller.SuppressConfirm("nope"));
        Assert.IsType<RedirectToActionResult>(await _controller.SuppressConfirm(null!));
        Assert.IsType<RedirectToActionResult>(await _controller.UnsuppressConfirm("a1"));
    }

    [Fact]
    public async Task Unsuppress_confirmation_posts_to_Unsuppress()
    {
        await _ledger.RecordAsync(new LedgerEntry { AdvisoryId = "a1", Status = LedgerStatus.Acted });
        await _ledger.SuppressAsync("a1");

        var view = Assert.IsType<ViewResult>(await _controller.UnsuppressConfirm("a1"));

        Assert.Equal(nameof(SecSwitchController.Unsuppress),
            Assert.IsType<SecSwitchController.ConfirmActionViewModel>(view.Model).FormAction);
    }
}
