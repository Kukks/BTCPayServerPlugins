#nullable enable
using System;
using System.Net.Http;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Abstractions.Services;
using BTCPayServer.Lightning;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.Blink
{
   
    public class BlinkPlugin : BaseBTCPayServerPlugin
    {
        public override IBTCPayServerPlugin.PluginDependency[] Dependencies { get; } =
        {
            new() { Identifier = nameof(BTCPayServer), Condition = ">=2.5.0" }
            
        };

        public override void Execute(IServiceCollection applicationBuilder)
        {
            applicationBuilder.AddUIExtension("ln-payment-method-setup-tab", "Blink/LNPaymentMethodSetupTab");
            applicationBuilder.AddSingleton<Func<HttpClient, ILightningConnectionStringHandler>>(provider =>
                client => new BlinkLightningConnectionStringHandler(client, provider.GetRequiredService<ILoggerFactory>()));
            // Align served LNURL-pay metadata/bounds with Blink for non-custodial (ln-address) stores so
            // strict wallets accept the Blink-minted invoice (LUD-06 description-hash commitment).
            applicationBuilder.AddSingleton<Abstractions.Contracts.IPluginHookFilter, BlinkLnurlRequestFilter>();

            base.Execute(applicationBuilder);
        }
        
    }
}
