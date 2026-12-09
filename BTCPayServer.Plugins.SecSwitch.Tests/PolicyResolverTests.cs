using BTCPayServer.Plugins.SecSwitch.Models;
using BTCPayServer.Plugins.SecSwitch.Services;
using Xunit;
using static BTCPayServer.Plugins.SecSwitch.Tests.Fixtures;

namespace BTCPayServer.Plugins.SecSwitch.Tests;

public class PolicyResolverTests
{
    static PolicyDecision Resolve(Advisory advisory, InstanceState state, SecSwitchSettings? settings = null)
        => PolicyResolver.Resolve(advisory, state, settings ?? Settings());

    [Fact]
    public void Disabled_never_acts()
    {
        var decision = Resolve(Adv(), State(), Settings(enabled: false));

        Assert.Equal(SecSwitchAction.None, decision.Action);
    }

    [Fact]
    public void Not_applicable_advisory_yields_no_action_and_carries_the_reason()
    {
        var decision = Resolve(Adv(), State("2.0.0"));

        Assert.Equal(SecSwitchAction.None, decision.Action);
        Assert.Contains("not affected", decision.Reason);
    }

    [Fact]
    public void Unknown_core_version_keeps_the_indeterminate_phrase_in_the_reason()
    {
        var decision = Resolve(Adv(identifier: "BTCPayServer", affected: "<9.0.0"), State(coreVersion: null));

        Assert.Equal(SecSwitchAction.None, decision.Action);
        Assert.Contains(AdvisoryApplicability.IndeterminateVersionPhrase, decision.Reason);
    }

    [Fact]
    public void A_fix_requires_an_explicit_opt_in_for_that_plugin()
    {
        Assert.Equal(SecSwitchAction.DisablePlugin, Resolve(Adv(fixedVersion: "1.2.3"), State()).Action);
        Assert.Equal(SecSwitchAction.UpdatePlugin, Resolve(Adv(fixedVersion: "1.2.3"), State(), Settings(autoUpdatePlugin: true)).Action);
    }

    [Fact]
    public void Plugin_without_a_fix_is_disabled()
    {
        Assert.Equal(SecSwitchAction.DisablePlugin, Resolve(Adv(), State()).Action);
    }

    [Fact]
    public void Opting_in_two_foreign_targets_does_not_opt_in_the_affected_plugin()
    {
        var decision = Resolve(Adv(fixedVersion: "1.2.3"), State(), new SecSwitchSettings { AutoUpdatePlugins = ["Other", "Third"], AutoUpdateCore = true });

        Assert.Equal(SecSwitchAction.DisablePlugin, decision.Action);
    }

    [Theory]
    [InlineData(true, true, SecSwitchAction.UpdateCore)]
    [InlineData(true, false, SecSwitchAction.Lockdown)]
    [InlineData(false, true, SecSwitchAction.Lockdown)]
    [InlineData(false, false, SecSwitchAction.Lockdown)]
    public void Core_updates_only_with_a_fix_and_host_support_otherwise_locks_down(bool hasFix, bool canUpdate, SecSwitchAction expected)
    {
        var advisory = Adv(identifier: "BTCPayServer", affected: "<9.0.0", fixedVersion: hasFix ? "9.0.0" : null);

        Assert.Equal(expected, Resolve(advisory, State(canUpdateCore: canUpdate), Settings(autoUpdateCore: true)).Action);
    }

    [Fact]
    public void Core_requires_its_own_opt_in_even_when_a_plugin_is_opted_in()
    {
        var advisory = Adv(identifier: "BTCPayServer", affected: "<9.0.0", fixedVersion: "9.0.0");

        Assert.Equal(SecSwitchAction.Lockdown, Resolve(advisory, State(canUpdateCore: true), Settings(autoUpdatePlugin: true)).Action);
    }

    [Theory]
    [InlineData("Plug", "<1.2.3", "1.2.3", SecSwitchAction.DisablePlugin, "The kill switch is off.")]
    [InlineData("Plug", "<1.2.3", null, SecSwitchAction.DisablePlugin, "The kill switch is off.")]
    [InlineData("BTCPayServer", "<9.0.0", null, SecSwitchAction.Lockdown, "Automatic lockdown is off.")]
    public void Manual_mode_downgrades_any_action_to_notify_and_keeps_the_intended_one(
        string identifier, string affected, string? fixedVersion, SecSwitchAction intended, string reason)
    {
        var decision = Resolve(Adv(identifier: identifier, affected: affected, fixedVersion: fixedVersion), State(), Settings(autoApply: false));

        Assert.Equal(SecSwitchAction.Notify, decision.Action);
        Assert.Equal(intended, decision.IntendedAction);
        Assert.StartsWith(reason, decision.Reason);
    }

    [Theory]
    [InlineData("1.0.9")]
    [InlineData("1.1.0")]
    [InlineData("1.2.0")]
    [InlineData("not a version")]
    public void A_fixed_version_that_would_downgrade_or_stay_affected_is_ignored_and_the_plugin_is_disabled(string fixedVersion)
    {
        var decision = Resolve(Adv(fixedVersion: fixedVersion), State("1.1.0"), Settings(autoUpdatePlugin: true));

        Assert.Equal(SecSwitchAction.DisablePlugin, decision.Action);
        Assert.Contains("is ignored", decision.Reason);
    }

    [Fact]
    public void A_blank_fixed_version_is_simply_no_fix_and_says_nothing_about_being_ignored()
    {
        var decision = Resolve(Adv(fixedVersion: "  "), State("1.1.0"));

        Assert.Equal(SecSwitchAction.DisablePlugin, decision.Action);
        Assert.DoesNotContain("ignored", decision.Reason);
    }

    [Fact]
    public void The_fix_is_compared_with_the_installed_version_part_for_part()
    {
        const string affected = ">=1.0.0 && <=1.2.3";

        Assert.Equal(SecSwitchAction.DisablePlugin, Resolve(Adv(affected: affected, fixedVersion: "1.2.3"), State("1.2.3.0"), Settings(autoUpdatePlugin: true)).Action);
        Assert.Equal(SecSwitchAction.UpdatePlugin, Resolve(Adv(affected: affected, fixedVersion: "1.2.4"), State("1.2.3.0"), Settings(autoUpdatePlugin: true)).Action);
    }

    [Theory]
    [InlineData("2.4.7")]
    [InlineData("2.4.0")]
    [InlineData("not a version")]
    public void A_core_fix_that_is_not_newer_leaves_the_server_locked_down_even_with_host_support(string fixedVersion)
    {
        var advisory = Adv(identifier: "BTCPayServer", affected: "<9.0.0", fixedVersion: fixedVersion);

        Assert.Equal(SecSwitchAction.Lockdown, Resolve(advisory, State(canUpdateCore: true), Settings(autoUpdateCore: true)).Action);
    }

    [Fact]
    public void An_automatic_decision_has_no_intended_action()
    {
        Assert.Null(Resolve(Adv(), State()).IntendedAction);
    }

    [Theory]
    [InlineData(AdvisorySeverity.Low)]
    [InlineData(AdvisorySeverity.Critical)]
    public void Legacy_policies_allow_an_automatic_response_at_every_severity(AdvisorySeverity severity)
    {
        Assert.Equal(SecSwitchAction.DisablePlugin, Resolve(Adv(severity: severity), State()).Action);
    }

    [Theory]
    [InlineData(AdvisorySeverity.High, AdvisorySeverity.Critical, SecSwitchAction.Notify)]
    [InlineData(AdvisorySeverity.Critical, AdvisorySeverity.Critical, SecSwitchAction.DisablePlugin)]
    [InlineData(AdvisorySeverity.High, AdvisorySeverity.High, SecSwitchAction.DisablePlugin)]
    [InlineData(AdvisorySeverity.Critical, AdvisorySeverity.High, SecSwitchAction.DisablePlugin)]
    public void Matching_advisories_can_act_at_or_above_the_minimum(
        AdvisorySeverity severity, AdvisorySeverity minimum, SecSwitchAction expected)
    {
        var settings = Settings();
        settings.MinimumAutomaticSeverity = minimum;

        var decision = Resolve(Adv(severity: severity), State(), settings);

        Assert.Equal(expected, decision.Action);
        if (expected == SecSwitchAction.Notify)
            Assert.Contains("below the minimum for automatic response", decision.Reason);
    }

    [Theory]
    [InlineData(AdvisorySeverity.High, SecSwitchAction.Notify, SecSwitchAction.Notify)]
    [InlineData(AdvisorySeverity.Critical, SecSwitchAction.UpdateCore, SecSwitchAction.UpdatePlugin)]
    public void The_minimum_also_gates_opted_in_advisory_fixes(
        AdvisorySeverity severity, SecSwitchAction coreAction, SecSwitchAction pluginAction)
    {
        var settings = Settings(autoUpdateCore: true, autoUpdatePlugin: true);
        settings.MinimumAutomaticSeverity = AdvisorySeverity.Critical;
        var state = State(canUpdateCore: true);

        Assert.Equal(coreAction, Resolve(Adv(identifier: "BTCPayServer", affected: "<9.0.0", fixedVersion: "9.0.0", severity: severity), state, settings).Action);
        Assert.Equal(pluginAction, Resolve(Adv(fixedVersion: "1.2.3", severity: severity), state, settings).Action);
    }
}
