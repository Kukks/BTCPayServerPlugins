using System;
using System.Linq;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace BTCPayServer.Plugins.SecSwitch.Models;

public sealed class SecSwitchSettings
{
    public const string DefaultFeedUrl = "https://btcpayserver.github.io/advisories/advisories.json";
    static readonly Uri LegacyPlaceholderFeedUrl = new("https://raw.githubusercontent.com/btcpayserver/advisories/master/advisories.json");
    bool? _autoLockdown;

    public bool Enabled { get; set; } = true;
    public string? FeedUrl { get; set; }
    public bool AutoApply { get; set; } = true;
    public bool AutoLockdown
    {
        // Existing settings used AutoApply for both mitigations.
        get => _autoLockdown ?? AutoApply;
        set => _autoLockdown = value;
    }
    public bool AutoUpdateCore { get; set; }
    public string[] AutoUpdatePlugins { get; set; } = [];
    // Policies saved before the threshold applied to every severity.
    [BindRequired]
    public AdvisorySeverity MinimumAutomaticSeverity { get; set; } = AdvisorySeverity.Low;
    [BindNever]
    public Guid? PolicyRevision { get; set; }

    internal bool LockdownEnabled => Enabled && AutoLockdown;

    internal bool AllowsAutomaticResponse(Advisory advisory) => advisory.Severity >= MinimumAutomaticSeverity;

    public bool IsPluginAutoUpdateEnabled(string identifier) =>
        !string.IsNullOrWhiteSpace(identifier) &&
        AutoUpdatePlugins?.Contains(identifier, StringComparer.OrdinalIgnoreCase) == true;

    public bool HasLegacyPlaceholderFeedUrl() =>
        Uri.TryCreate(FeedUrl?.Trim(), UriKind.Absolute, out var url) && url.Equals(LegacyPlaceholderFeedUrl);

    public string? GetFeedUrl()
    {
        var url = FeedUrl?.Trim();
        return string.IsNullOrEmpty(url) || HasLegacyPlaceholderFeedUrl() ? null : url;
    }
}
