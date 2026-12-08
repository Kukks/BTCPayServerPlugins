using System;
using System.Net.Http;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.HostedServices;
using BTCPayServer.Plugins.SecSwitch.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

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
        services.AddSingleton<LedgerStore>();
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
