using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.HostedServices;
using BTCPayServer.Logging;
using BTCPayServer.Plugins.SecSwitch.Models;
using BTCPayServer.Plugins.SecSwitch.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using NBXplorer;
using NBitcoin;
using Xunit;

namespace BTCPayServer.Plugins.SecSwitch.Tests;

public class SecSwitchPluginTests
{
    [Theory]
    [InlineData(true, "Development", null, "https://localhost:8445/advisories.json")]
    [InlineData(true, "Development", "8446", "https://localhost:8446/advisories.json")]
    [InlineData(true, "Development", "65536", "https://localhost:8445/advisories.json")]
    [InlineData(true, "Production", "8446", "https://localhost:8445/advisories.json")]
    [InlineData(false, "Development", "8446", SecSwitchSettings.DefaultFeedUrl)]
    public async Task The_process_network_determines_the_default_feed_for_unsaved_settings(
        bool regtest, string environmentName, string? portOverride, string expectedFeedUrl)
    {
        var settings = new FakeSettingsRepository();
        var network = new NBXplorerNetworkProvider(regtest ? ChainName.Regtest : ChainName.Mainnet);
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["SECSWITCH_DEV_FEED_PORT"] = portOverride }).Build();
        var services = new ServiceCollection()
            .AddSingleton<ISettingsRepository>(settings)
            .AddSingleton(new BTCPayNetworkProvider([], network, new Logs()))
            .AddSingleton<IConfiguration>(config)
            .AddSingleton<IWebHostEnvironment>(new TestEnvironment { EnvironmentName = environmentName });
        new SecSwitchPlugin().Execute(services);
        using var provider = services.BuildServiceProvider();
        var ledger = provider.GetRequiredService<LedgerStore>();

        Assert.Equal(expectedFeedUrl, (await ledger.GetPolicyAsync()).FeedUrl);
        await settings.UpdateSetting(new SecSwitchSettings { FeedUrl = "https://custom.example/advisories.json" });
        Assert.Equal("https://custom.example/advisories.json", (await ledger.GetPolicyAsync()).FeedUrl);
        await settings.UpdateSetting(new SecSwitchSettings { FeedUrl = null });
        Assert.Null((await ledger.GetPolicyAsync()).FeedUrl);
    }

    sealed class TestEnvironment : IWebHostEnvironment
    {
        public string EnvironmentName { get; set; } = "";
        public string ApplicationName { get; set; } = "";
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = "";
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }

    static ServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();
        new SecSwitchPlugin().Execute(services);
        return services.BuildServiceProvider();
    }

    [Theory]
    [InlineData("layout-banner", "SecSwitch/AlertBanner")]
    [InlineData("server-nav", "SecSwitch/Nav")]
    public void Execute_registers_the_ui_extensions(string location, string partial)
    {
        using var provider = BuildProvider();

        Assert.Contains(provider.GetServices<IUIExtension>(), e => e.Location == location && e.Partial == partial);
    }

    [Fact]
    public void Execute_registers_the_periodic_task_hourly()
    {
        using var provider = BuildProvider();

        var task = Assert.Single(provider.GetServices<ScheduledTask>(), s => s.PeriodicTaskType == typeof(SecSwitchPeriodicTask));
        Assert.Equal(TimeSpan.FromHours(1), task.Every);
    }

    [Fact]
    public void Execute_registers_the_lockdown_startup_filter()
    {
        using var provider = BuildProvider();

        Assert.Contains(provider.GetServices<IStartupFilter>(), f => f is LockdownStartupFilter);
    }

    [Fact]
    public void Execute_registers_the_named_feed_client()
    {
        using var provider = BuildProvider();

        Assert.NotNull(provider.GetRequiredService<IHttpClientFactory>().CreateClient(SecSwitchPeriodicTask.HttpClientName));
    }
}
