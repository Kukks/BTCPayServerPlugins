#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
using BTCPayServer.Abstractions.Constants;
using BTCPayServer.Abstractions.Extensions;
using BTCPayServer.Client;
using BTCPayServer.Client.Models;
using BTCPayServer.Controllers;
using BTCPayServer.Controllers.Greenfield;
using BTCPayServer.Models.StoreViewModels;
using BTCPayServer.Payments;
using BTCPayServer.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Newtonsoft.Json.Linq;
using NNostr.Client.Protocols;

namespace BTCPayServer.Plugins.NIP05;

public sealed class NwcConnectionStringFilter : IAsyncActionFilter
{
    private static readonly PaymentMethodId BitcoinLightning = PaymentTypes.LN.GetPaymentMethodId("BTC");
    private readonly IAuthorizationService _authorization;

    public NwcConnectionStringFilter(IAuthorizationService authorization)
    {
        _authorization = authorization;
    }

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (context.ActionDescriptor is ControllerActionDescriptor action)
        {
            var controllerType = action.ControllerTypeInfo.AsType();
            var arguments = context.ActionArguments;

            if (controllerType == typeof(UIStoresController) &&
                action.MethodInfo.Name == nameof(UIStoresController.SetupLightningNode) &&
                arguments.TryGetValue("cryptoCode", out var cryptoCode) &&
                string.Equals(cryptoCode as string, "BTC", StringComparison.OrdinalIgnoreCase) &&
                arguments.TryGetValue("command", out var command) && command is ("test" or "save") &&
                arguments.TryGetValue("vm", out var vm) &&
                vm is LightningNodeViewModel { LightningNodeType: LightningNodeType.Custom } model &&
                WrapBareUri(model.ConnectionString) is { } wrapped)
            {
                if (!await CanConfigureNwc(context))
                {
                    context.Result = new ForbidResult(AuthenticationSchemes.Cookie);
                    return;
                }
                model.ConnectionString = wrapped;
            }
            else if (controllerType == typeof(GreenfieldStorePaymentMethodsController) &&
                     action.MethodInfo.Name == nameof(GreenfieldStorePaymentMethodsController.UpdateStorePaymentMethod) &&
                     arguments.TryGetValue("paymentMethodId", out var paymentMethodId) &&
                     paymentMethodId is PaymentMethodId id && id == BitcoinLightning &&
                     arguments.TryGetValue("request", out var body) && body is UpdatePaymentMethodRequest request)
            {
                var property = (request.Config as JObject)?.Properties().LastOrDefault(p =>
                    p.Name.Equals("connectionString", StringComparison.OrdinalIgnoreCase) &&
                    p.Value.Type is not (JTokenType.Null or JTokenType.Undefined));
                var connection = property?.Value ?? request.Config;
                if (connection is JValue { Type: JTokenType.String } && WrapBareUri(connection.Value<string>()) is { } wrappedApi)
                {
                    if (!await CanConfigureNwc(context))
                    {
                        context.Result = ((ControllerBase)context.Controller).CreateAPIPermissionError(Policies.CanModifyServerSettings);
                        return;
                    }

                    if (property is null)
                        request.Config = new JValue(wrappedApi);
                    else
                        property.Value = new JValue(wrappedApi);
                }
            }
        }

        await next();
    }

    // Core's safe connection check reads semicolon-separated options, not NWC relay URLs.
    private async Task<bool> CanConfigureNwc(ActionExecutingContext context) =>
        (await _authorization.AuthorizeAsync(context.HttpContext.User, null,
            new PolicyRequirement(Policies.CanModifyServerSettings))).Succeeded;

    private static string? WrapBareUri(string? connectionString)
    {
        var trimmed = connectionString?.Trim();
        if (trimmed is null || !trimmed.StartsWith(NIP47.UriScheme + "://", StringComparison.OrdinalIgnoreCase) ||
            !Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) || uri.Host.Length != 64 || !uri.Host.All(Uri.IsHexDigit))
            return null;

        return NostrWalletConnectLightningConnectionStringHandler.WrappedPrefix + trimmed;
    }
}
