using System;
using System.Net.Http;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.HostedServices;
using BTCPayServer.Plugins.SecSwitch.Models;
using BTCPayServer.Plugins.SecSwitch.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NBitcoin;

namespace BTCPayServer.Plugins.SecSwitch;

public class SecSwitchPlugin : BaseBTCPayServerPlugin
{
    public override IBTCPayServerPlugin.PluginDependency[] Dependencies { get; } =
    [
        new() { Identifier = nameof(BTCPayServer), Condition = ">=2.4.7" }
    ];

    public override void Execute(IServiceCollection services)
    {
        services.AddUIExtension("server-nav", "SecSwitch/Nav");
        services.AddUIExtension("layout-banner", "SecSwitch/AlertBanner");

        // A named client rather than a typed one: the periodic task is a singleton, so a typed client
        // would pin one handler (and its DNS result) for the life of the process.
        services.AddHttpClient(SecSwitchPeriodicTask.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddSingleton(provider =>
        {
            var regtest = provider.GetRequiredService<BTCPayNetworkProvider>().NetworkType == ChainName.Regtest;
            var port = 8445;
            if (regtest && provider.GetService<IWebHostEnvironment>()?.IsDevelopment() is true &&
                int.TryParse(provider.GetService<IConfiguration>()?["SECSWITCH_DEV_FEED_PORT"], out var devPort) &&
                devPort is >= 1 and <= 65535)
                port = devPort;

            var feedUrl = regtest ? $"https://localhost:{port}/advisories.json" : SecSwitchSettings.DefaultFeedUrl;
            return new LedgerStore(provider.GetRequiredService<ISettingsRepository>(), feedUrl);
        });
        services.AddSingleton<LockdownGate>();
        services.AddTransient<IStartupFilter, LockdownStartupFilter>();
        services.AddSingleton<IActionSink, BtcPayActionSink>();
        services.AddSingleton<ActionExecutor>();
        services.AddSingleton<SecSwitchMonitor>();
        services.AddSingleton<INotificationHandler, SecSwitchNotification.Handler>();
        services.AddSingleton<SecSwitchPeriodicTask>();
        services.AddTransient(provider =>
        {
            var interval = TimeSpan.FromHours(1);
            if (provider.GetService<IWebHostEnvironment>()?.IsDevelopment() is true &&
                int.TryParse(Environment.GetEnvironmentVariable("SECSWITCH_DEV_POLL_SECONDS"), out var seconds) &&
                seconds is >= 1 and <= 3600)
            {
                interval = TimeSpan.FromSeconds(seconds);
            }
            return new ScheduledTask(typeof(SecSwitchPeriodicTask), interval);
        });

        base.Execute(services);
    }
}
