using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Client.Models;
using BTCPayServer.Configuration;
using BTCPayServer.Data;
using BTCPayServer.Data.Payouts.LightningLike;
using BTCPayServer.Events;
using BTCPayServer.HostedServices;
using BTCPayServer.Lightning;
using BTCPayServer.Payments;
using BTCPayServer.Payments.Lightning;
using BTCPayServer.Payouts;
using BTCPayServer.Services;
using BTCPayServer.Services.Apps;
using BTCPayServer.Services.Invoices;
using BTCPayServer.Services.Stores;
using BTCPayServer.Services.Wallets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NBitcoin;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Prism
{
    internal class PrismPlaceholderClaimDestination:IClaimDestination
    {
        public PrismPlaceholderClaimDestination(string id)
        {
            Id = id;
        }

        public string Id { get; }
        public decimal? Amount { get; } = null;
        
        public override string ToString()
        {
            return Id;
        }
    }
    
    /// <summary>
    /// monitors stores that have prism enabled and detects incoming payments based on the lightning address splits the funds to the destinations once the threshold is reached
    /// </summary>
    public class SatBreaker : EventHostedServiceBase, IPeriodicTask
    {
        private readonly StoreRepository _storeRepository;
        private readonly ILogger<SatBreaker> _logger;
        private readonly PullPaymentHostedService _pullPaymentHostedService;
        private readonly BTCPayNetworkProvider _btcPayNetworkProvider;
        private readonly LightningClientFactoryService _lightningClientFactoryService;
        private readonly IOptions<LightningNetworkOptions> _lightningNetworkOptions;
        private readonly BTCPayNetworkJsonSerializerSettings _btcPayNetworkJsonSerializerSettings;
        private readonly PaymentMethodHandlerDictionary _paymentMethodHandlerDictionary;
        private readonly PayoutMethodHandlerDictionary _payoutMethodHandlerDictionary;
        private readonly ISettingsRepository _settingsRepository;
        private readonly IPluginHookService _pluginHookService;
        private readonly BTCPayWalletProvider _walletProvider;

        private ConcurrentDictionary<string, PrismSettings> _prismSettings;

        public event EventHandler<PrismPaymentDetectedEventArgs> PrismUpdated;

        public SatBreaker(StoreRepository storeRepository,
            EventAggregator eventAggregator,
            ILogger<SatBreaker> logger,
            PullPaymentHostedService pullPaymentHostedService,
            BTCPayNetworkProvider btcPayNetworkProvider,
            LightningClientFactoryService lightningClientFactoryService,
            IOptions<LightningNetworkOptions> lightningNetworkOptions,
            BTCPayNetworkJsonSerializerSettings btcPayNetworkJsonSerializerSettings,
            PaymentMethodHandlerDictionary paymentMethodHandlerDictionary,
            PayoutMethodHandlerDictionary payoutMethodHandlerDictionary,
            ISettingsRepository settingsRepository,
            IPluginHookService pluginHookService,
            BTCPayWalletProvider walletProvider
            ) : base(eventAggregator, logger)
        {
            _storeRepository = storeRepository;
            _logger = logger;
            _btcPayNetworkProvider = btcPayNetworkProvider;
            _lightningNetworkOptions = lightningNetworkOptions;
            _pullPaymentHostedService = pullPaymentHostedService;
            _lightningClientFactoryService = lightningClientFactoryService;
            _btcPayNetworkJsonSerializerSettings = btcPayNetworkJsonSerializerSettings;
            _paymentMethodHandlerDictionary = paymentMethodHandlerDictionary;
            _payoutMethodHandlerDictionary = payoutMethodHandlerDictionary;
            _settingsRepository = settingsRepository;
            _pluginHookService = pluginHookService;
            _walletProvider = walletProvider;
        }

        public override async Task StartAsync(CancellationToken cancellationToken)
        {
            _prismSettings = new ConcurrentDictionary<string, PrismSettings>(
                await _storeRepository.GetSettingsAsync<PrismSettings>(nameof(PrismSettings)));
            foreach (var keyValuePair in _prismSettings)
            {
                keyValuePair.Value.Splits ??= new List<Split>();
                keyValuePair.Value.Destinations ??= new Dictionary<string, PrismDestination>();
                keyValuePair.Value.PendingPayouts ??= new Dictionary<string, PendingPayout>();
            }

            await base.StartAsync(cancellationToken);
            PushEvent(new CheckPayoutsEvt());
        }

        public override async Task StopAsync(CancellationToken cancellationToken)
        {
            await base.StopAsync(cancellationToken);
            foreach (var kvp in _storeLocks)
            {
                kvp.Value.Dispose();
            }
            _storeLocks.Clear();
        }

        public record GlobalPrismSettings
        {
            public DateTimeOffset? LastProcessedDate  { get; set; }
        }
        public record ScheduleDayEvent(string forceSplitSource = null);

        public enum TransferFrequency { Daily, Weekly, Monthly }

        public record TransferSchedule(TransferFrequency Frequency, int DayValue = 1)
        {
            public bool IsToday(DateTimeOffset now)
            {
                return Frequency switch
                {
                    TransferFrequency.Daily => true,
                    TransferFrequency.Weekly => (int)now.DayOfWeek == DayValue, // 0=Sunday, 1=Monday, etc.
                    TransferFrequency.Monthly => now.Day == DayValue,
                    _ => false
                };
            }

            public override string ToString()
            {
                return Frequency switch
                {
                    TransferFrequency.Daily => "D",
                    TransferFrequency.Weekly => $"W:{DayValue}",
                    TransferFrequency.Monthly => $"M:{DayValue}",
                    _ => "D"
                };
            }

            public static TransferSchedule Parse(string s)
            {
                if (string.IsNullOrEmpty(s) || s == "D")
                    return new TransferSchedule(TransferFrequency.Daily);

                if (s.StartsWith("W:") && int.TryParse(s[2..], out var weekDay))
                    return new TransferSchedule(TransferFrequency.Weekly, weekDay);

                if (s.StartsWith("M:") && int.TryParse(s[2..], out var monthDay))
                    return new TransferSchedule(TransferFrequency.Monthly, monthDay);

                // Legacy format: comma-separated days (treat as monthly on first day)
                if (s.Contains(',') || int.TryParse(s, out var legacyDay))
                {
                    var days = s.Split(',', StringSplitOptions.RemoveEmptyEntries);
                    if (days.Length > 0 && int.TryParse(days[0], out var firstDay))
                        return new TransferSchedule(TransferFrequency.Monthly, firstDay);
                }

                return new TransferSchedule(TransferFrequency.Daily);
            }
        }

        public async Task Do(CancellationToken cancellationToken)
        {

            var globalPrismSettings = await _settingsRepository.GetSettingAsync<GlobalPrismSettings>()??new GlobalPrismSettings();

            if (globalPrismSettings.LastProcessedDate.HasValue && globalPrismSettings.LastProcessedDate.Value.Date == DateTimeOffset.UtcNow.Date)
            {
                return;
            } 
            PushEvent(new ScheduleDayEvent());
            
            
            globalPrismSettings.LastProcessedDate = DateTimeOffset.UtcNow;
            await _settingsRepository.UpdateSetting(globalPrismSettings);
            
        }

        protected override void SubscribeToEvents()
        {
            base.SubscribeToEvents();
            Subscribe<InvoiceEvent>();
            Subscribe<PayoutEvent>();
            Subscribe<ScheduleDayEvent>();
            Subscribe<StoreEvent.Removed>();
        }

        class CheckPayoutsEvt
        {
        }

        private TaskCompletionSource _checkPayoutTcs = new();
        
        private async Task<ILightningClient> ConstructLightningClient(string storeId)
        {
            var store = await _storeRepository.FindStore(storeId);
            if (store is null)
            {
                return null;
            }

            var network = _btcPayNetworkProvider.GetNetwork<BTCPayNetwork>("BTC");
            var id = PaymentTypes.LN.GetPaymentMethodId("BTC");
            var existing =
                store.GetPaymentMethodConfig<LightningPaymentMethodConfig>(id,
                    _paymentMethodHandlerDictionary);
            if (existing?.GetExternalLightningUrl() is { } connectionString)
            {
                return _lightningClientFactoryService.Create(connectionString,
                    network);
            }
            else if (existing?.IsInternalNode is true &&
                     _lightningNetworkOptions.Value.InternalLightningByCryptoCode
                         .TryGetValue(network.CryptoCode,
                             out var internalLightningNode))
            {
                return _lightningClientFactoryService.Create(internalLightningNode, network);
            }
            return null;
   
        }
        

        /// <summary>
        /// Go through generated payouts and check if they are completed or cancelled, and then remove them from the list.
        /// If the fee can be fetched, we compute what the difference was from the original fee we computed (hardcoded 2% of the balance)
        /// and we adjust the balance with the difference( credit if the fee was lower, debit if the fee was higher)
        /// </summary>
        /// <param name="cancellationToken"></param>
        private async Task CheckPayouts(CancellationToken cancellationToken)
        {
            try
            {
                _checkPayoutTcs = new TaskCompletionSource();

                var payoutsToCheck =
                    _prismSettings.ToDictionary(pair => pair.Key, pair => pair.Value.PendingPayouts);
                var payoutIds = payoutsToCheck
                    .SelectMany(pair => pair.Value?.Keys.ToArray() ?? Array.Empty<string>()).ToArray();
                var payouts = (await _pullPaymentHostedService.GetPayouts(new PullPaymentHostedService.PayoutQuery()
                {
                    PayoutIds = payoutIds,
                    States = new[] {PayoutState.Cancelled, PayoutState.Completed}
                }));
                var lnClients = new Dictionary<string, ILightningClient>();
                var payoutsByStore = payouts.GroupBy(data => data.StoreDataId);
                foreach (var storePayouts in payoutsByStore)
                {
                    await WaitAndLock(storePayouts.Key, cancellationToken);
                    try
                    {
                        if (!_prismSettings.TryGetValue(storePayouts.Key, out var prismSettings))
                        {
                            continue;
                        }

                        if (!payoutsToCheck.TryGetValue(storePayouts.Key, out var pendingPayouts))
                        {
                            continue;
                        }

                        var dirty = false;
                        foreach (var payout in storePayouts)
                        {

                            if (!pendingPayouts.TryGetValue(payout.Id, out var pendingPayout))
                            {
                                continue;
                            }

                            if(payout.GetPayoutMethodId() is not { } payoutMethodId)
                                continue;

                            if (!_payoutMethodHandlerDictionary.TryGetValue(payoutMethodId, out var handler))
                            {
                                continue;
                            }
                            long toCredit = 0;
                            switch (payout.State)
                            {
                                case PayoutState.Completed:

                                    var proof = handler.ParseProof(payout) as PayoutLightningBlob;

                                    long? feePaid = null;
                                    if (!string.IsNullOrEmpty(proof?.PaymentHash))
                                    {
                                        if (!lnClients.TryGetValue(payout.StoreDataId, out var lnClient))
                                        {
                                            lnClient = await ConstructLightningClient(payout.StoreDataId);

                                            lnClients.Add(payout.StoreDataId, lnClient);
                                        }

                                        if (lnClient is not null && proof?.PaymentHash is not null)
                                        {
                                            try
                                            {
                                                var p = await lnClient.GetPayment(proof.PaymentHash, CancellationToken);
                                                feePaid = (long) p?.Fee?.ToUnit(LightMoneyUnit.Satoshi);
                                            }
                                            catch (Exception e)
                                            {
                                                _logger.LogError(e,
                                                    "The payment fee could not be fetched from the lightning node due to an error, so we will use the allocated 2% as the fee.");
                                            }
                                        }
                                    }

                                    if (feePaid is not null)
                                    {
                                        toCredit = pendingPayout.FeeCharged - feePaid.Value;
                                    }

                                    break;
                                case PayoutState.Cancelled:
                                    toCredit = pendingPayout.PayoutAmount + pendingPayout.FeeCharged - pendingPayout.ScheduledTransferAmount;
                                    break;
                            }

                            var destinationId = pendingPayout.DestinationId ??
                                                payout.GetBlob(_btcPayNetworkJsonSerializerSettings).Destination;
                            if (prismSettings.DestinationBalance.TryGetValue(destinationId,
                                    out var currentBalance))
                            {
                                prismSettings.DestinationBalance[destinationId] =
                                    currentBalance + (toCredit * 1000);
                            }
                            else
                            {
                                prismSettings.DestinationBalance.Add(destinationId,
                                    (toCredit * 1000));
                            }

                            prismSettings.PendingPayouts.Remove(payout.Id);
                            dirty = true;
                        }

                        if (await CreatePayouts(storePayouts.Key, prismSettings, new()) || dirty)
                        {
                            await UpdatePrismSettingsForStore(storePayouts.Key, prismSettings, true);
                        }
                    }
                    finally
                    {
                        Unlock(storePayouts.Key);
                    }
                }

            }
            catch (Exception e)
            {
                _logger.LogError(e, "Error while checking payouts");
            }

            _ = Task.WhenAny(_checkPayoutTcs.Task, Task.Delay(TimeSpan.FromMinutes(1), cancellationToken)).ContinueWith(
                task =>
                {
                    if (!task.IsCanceled)
                        PushEvent(new CheckPayoutsEvt());
                }, cancellationToken);
        }

        private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(30);
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _storeLocks = new();

        private SemaphoreSlim GetStoreLock(string storeId)
        {
            return _storeLocks.GetOrAdd(storeId, _ => new SemaphoreSlim(1, 1));
        }

        public async Task WaitAndLock(string storeId, CancellationToken cancellationToken = default)
        {
            var storeLock = GetStoreLock(storeId);
            _logger.LogDebug("Acquiring lock for store {StoreId}", storeId);
            if (!await storeLock.WaitAsync(LockTimeout, cancellationToken))
            {
                _logger.LogError("Lock acquisition TIMED OUT for store {StoreId} after {Timeout}s", storeId, LockTimeout.TotalSeconds);
                throw new TimeoutException($"Failed to acquire lock for store {storeId} within {LockTimeout.TotalSeconds}s");
            }
            _logger.LogDebug("Lock acquired for store {StoreId}", storeId);
        }

        public void Unlock(string storeId)
        {
            var storeLock = GetStoreLock(storeId);
            _logger.LogDebug("Releasing lock for store {StoreId}", storeId);
            storeLock.Release();
        }

        public async Task<PrismSettings> Get(string storeId)
        {
            await WaitAndLock(storeId);
            try
            {
                return GetInternal(storeId);
            }
            finally
            {
                Unlock(storeId);
            }
        }

        public PrismSettings GetInternal(string storeId)
        {
            return JObject
                .FromObject(_prismSettings.TryGetValue(storeId, out var settings) && settings is not null
                    ? settings
                    : new PrismSettings()).ToObject<PrismSettings>();
        }


        public async Task<bool> UpdatePrismSettingsForStore(string storeId, PrismSettings updatedSettings,
            bool skipLock = false)
        {
            try
            {
                if (!skipLock)
                    await WaitAndLock(storeId);
                // Always use GetInternal — we already hold the lock (or the caller does when skipLock=true)
                var currentSettings = GetInternal(storeId);

                if (currentSettings.Version != updatedSettings.Version)
                {
                    _logger.LogWarning("Version mismatch for store {StoreId}: current={Current}, update={Update}",
                        storeId, currentSettings.Version, updatedSettings.Version);
                    return false; // Indicate that the update failed due to a version mismatch
                }

                updatedSettings.Version++; // Increment the version number

                // Update the settings in the dictionary
                _prismSettings[storeId] = updatedSettings;

                // Update the settings in the StoreRepository
                await _storeRepository.UpdateSetting(storeId, nameof(PrismSettings), updatedSettings);
            }

            finally
            {
                if (!skipLock)
                    Unlock(storeId);
            }

            var prismPaymentDetectedEventArgs = new PrismPaymentDetectedEventArgs()
            {
                StoreId = storeId,
                Settings = updatedSettings
            };
            PrismUpdated?.Invoke(this, prismPaymentDetectedEventArgs);
            return true; // Indicate that the update succeeded
        }


        private (Split, LightMoney)[] DetermineMatches(PrismSettings prismSettings, InvoiceEntity entity)
        {
            //first check the primary thing - ln address
            var explicitPMI = PaymentTypes.LNURL.GetPaymentMethodId("BTC");
            var pm = entity.GetPaymentPrompt(explicitPMI);
            
            var payments = entity.GetPayments(true).GroupBy(paymentEntity => paymentEntity.PaymentMethodId).ToArray();
            List<(Split, LightMoney)> result = new();
            if(_paymentMethodHandlerDictionary.TryGetValue(explicitPMI, out var handler) && pm is not null)
            {
                var pmd = handler.ParsePaymentPromptDetails(pm.Details) as LNURLPayPaymentMethodDetails;
                
            
                if (pmd?.ConsumedLightningAddress is not null)
                {
                    var address = pmd.ConsumedLightningAddress.Split("@")[0];
                    var matchedExplicit = prismSettings.Splits.FirstOrDefault(s =>
                        s.Source.Equals(address, StringComparison.InvariantCultureIgnoreCase));

                    if (matchedExplicit is not null)
                    {
                        var explicitPayments = payments.FirstOrDefault(grouping =>
                            grouping.Key == explicitPMI)?.Sum(paymentEntity => paymentEntity.PaidAmount.Net);
                        payments = payments.Where(grouping => grouping.Key != explicitPMI).ToArray();

                        if (explicitPayments > 0)
                        {
                            result.Add((matchedExplicit, LightMoney.FromUnit(explicitPayments.Value, LightMoneyUnit.BTC)));
                        }
                    }
                } 
            }
            
            var catchAlls = prismSettings.Splits.Where(split => split.Source.StartsWith("*")).Select(split =>
            {
                PaymentMethodId pmi = null;
                var valid = true;

                switch (split.Source)
                {
                    case "*":
                        pmi = PaymentTypes.LN.GetPaymentMethodId("BTC");
                        break;
                    case "*All":
                        break;
                    case var s when s.StartsWith("*") && s.Substring(1) ==PaymentTypes.CHAIN.ToString():
                        pmi = PaymentTypes.CHAIN.GetPaymentMethodId("BTC");
                        break;
                    case var s2 when s2.StartsWith("*") && s2.Substring(1) ==PaymentTypes.LN.ToString():
                        pmi = PaymentTypes.LN.GetPaymentMethodId("BTC");
                        break;
                    case var s3 when s3.StartsWith("*") && s3.Substring(1) ==PaymentTypes.LNURL.ToString():
                        pmi = PaymentTypes.LNURL.GetPaymentMethodId("BTC");
                        break;
                    case var s when !PaymentMethodId.TryParse(s.Substring(1), out pmi):
                        valid = false;
                        break;
                }

                if (pmi is not null && !pmi.ToString().StartsWith("BTC-"))
                {
                    valid = false;
                }

                return (pmi, valid, split);
            }).Where(tuple => tuple.valid).ToDictionary(split => split.pmi, split => split.split);


            var posSplits = prismSettings.Splits
                .Where(split => split.Source.StartsWith("pos:", StringComparison.OrdinalIgnoreCase))
                .Select(split =>
                {
                    // Parse source: pos:{appId}:{productId} or pos:{appId}:{productId}:{paymentMethod}
                    var parts = split.Source.Split(':');
                    if (parts.Length < 3) return (split, appId: (string)null, productId: (string)null, paymentMethodFilter: (PaymentMethodId)null);
                    
                    var appId = parts[1];
                    var productId = parts[2];
                    PaymentMethodId paymentMethodFilter = null;
                    
                    if (parts.Length >= 4 && !string.IsNullOrEmpty(parts[3]))
                    {
                        PaymentMethodId.TryParse(parts[3], out paymentMethodFilter);
                    }
                    
                    return (split, appId, productId, paymentMethodFilter);
                })
                .Where(x => x.appId != null)
                .ToList();
                
            var appItems = GetInvoiceAppIds(entity);
            if (posSplits.Count > 0 && appItems?.Count > 0)
            {
                var settledPayments = entity.GetPayments(true).Where(p => p.Status == PaymentStatus.Settled).ToList();
                if (!settledPayments.Any()) goto SkipPos;
                
                foreach (var (posId, items) in appItems)
                {
                    if (items is null || !items.Any()) continue;
                    foreach (var item in items)
                    {
                        // Find matching splits for this app/product (may have multiple with different payment method filters)
                        var matchingSplits = posSplits
                            .Where(x => x.appId.Equals(posId, StringComparison.OrdinalIgnoreCase) 
                                     && x.productId.Equals(item.Id, StringComparison.OrdinalIgnoreCase)
                                     && x.split.Destinations.Count > 0)
                            .ToList();
                        
                        if (!matchingSplits.Any()) continue;

                        var itemTotal = item.Count * item.Price;
                        
                        foreach (var (split, _, _, paymentMethodFilter) in matchingSplits)
                        {
                            // Filter payments by method if specified
                            var relevantPayments = paymentMethodFilter != null
                                ? settledPayments.Where(p => p.PaymentMethodId == paymentMethodFilter).ToList()
                                : settledPayments;
                            
                            if (!relevantPayments.Any()) continue;
                            
                            // Calculate the proportion of the item paid by relevant payment methods
                            var totalPaid = settledPayments.Sum(p => p.PaidAmount.Net);
                            var relevantPaid = relevantPayments.Sum(p => p.PaidAmount.Net);
                            
                            if (totalPaid <= 0 || relevantPaid <= 0) continue;
                            
                            // Pro-rate the item total based on payment method proportion
                            var itemPortion = itemTotal * (relevantPaid / totalPaid);
                            
                            // Use the first relevant payment for rate conversion
                            var payment = relevantPayments.First();
                            var itemPortionInSats = entity.Currency switch
                            {
                                "BTC" => (long)(itemPortion * 100_000_000m),
                                "SATS" => (long)itemPortion,
                                _ => (long)((itemPortion / payment.Rate) * 100_000_000m)
                            };
                            
                            if (itemPortionInSats > 0)
                            {
                                result.Add((split, LightMoney.FromUnit(itemPortionInSats, LightMoneyUnit.Satoshi)));
                            }
                        }
                    }
                }
            }
            SkipPos:


            while (payments.Any() && catchAlls.Any())
            {
                decimal paymentSum;
                Split catchAllSplit;
                //check if all catachalls do not match to all payments.key and then check if there is a catch all with a null key, that will take all the payments
                if (catchAlls.All(catchAll => payments.All(payment => payment.Key != catchAll.Key)) && catchAlls.TryGetValue(null, out catchAllSplit))
                {

                    paymentSum = payments.Sum(paymentEntity =>
                        paymentEntity.Sum(paymentEntity => paymentEntity.PaidAmount.Net));

                    payments = Array.Empty<IGrouping<PaymentMethodId, PaymentEntity>>();
                }
                else
                {
                    var paymentGroup = payments.First();
                    if (!catchAlls.Remove(paymentGroup.Key, out catchAllSplit))
                    {
                        //no catch-all matches this group and no null-key catch-all exists to drain it;
                        //drop it so the loop makes progress instead of rotating the same group forever.
                        payments = payments.Where(grouping => grouping.Key != paymentGroup.Key).ToArray();
                        continue;
                    }

                    paymentSum = paymentGroup.Sum(paymentEntity => paymentEntity.PaidAmount.Net);
                    payments = payments.Where(grouping => grouping.Key != paymentGroup.Key).ToArray();
                }
                if (paymentSum > 0)
                {
                    result.Add((catchAllSplit, LightMoney.FromUnit(paymentSum, LightMoneyUnit.BTC)));
                }
            }

            return result.ToArray();
        }


        public static (TransferSchedule schedule, PaymentMethodId paymentMethod, LightMoney amount)? ParseSource(string source)
        {
            return TryParseSource(source, out var dest) ? dest : null;
        }

        public static string EncodeSource(TransferSchedule schedule, PaymentMethodId paymentMethod, LightMoney amount)
        {
            return $"storetransfer:{paymentMethod}:{amount}:{schedule}";
        }

        public static bool TryParseSource(string source, out (TransferSchedule schedule, PaymentMethodId paymentMethod, LightMoney? amount)? dest)
        {
            dest = null;

            if (string.IsNullOrEmpty(source) || !source.StartsWith("storetransfer:"))
            {
                return false;
            }

            var parts = source.Split(':');
            if (parts.Length < 4)
            {
                return false;
            }

            try
            {
                var scheduleStr = parts.Length >= 5 ? $"{parts[3]}:{parts[4]}" : parts[3];
                var schedule = TransferSchedule.Parse(scheduleStr);

                var paymentMethod = string.IsNullOrEmpty(parts[1]) ? PaymentTypes.LN.GetPaymentMethodId("BTC") : PaymentMethodId.Parse(parts[1]);
                var amount = string.IsNullOrEmpty(parts[2]) ? null : LightMoney.Parse(parts[2]);

                // Validate amount is positive if specified
                if (amount != null && amount <= LightMoney.Zero)
                {
                    return false;
                }

                dest = (schedule, paymentMethod, amount);
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }
        

        /// <summary>
        /// if an invoice is completed, check if it was created through a lightning address, and if the store has prism enabled and one of the splits' source is the same lightning address, grab the paid amount, split it based on the destination percentages, and credit it inside the prism destbalances.
        /// When the threshold is reached (plus a 2% reserve fee to account for fees), create a payout and deduct the balance. 
        /// </summary>
        /// <param name="evt"></param>
        /// <param name="cancellationToken"></param>
        protected override async Task ProcessEvent(object evt, CancellationToken cancellationToken)
        {
            try
            {
                switch (evt)
                {
                    case StoreEvent.Removed storeRemovedEvent:
                        await WaitAndLock(storeRemovedEvent.StoreId, cancellationToken);
                        try
                        {
                            _prismSettings.TryRemove(storeRemovedEvent.StoreId, out _);
                        }
                        finally
                        {
                            Unlock(storeRemovedEvent.StoreId);
                        }
                        if (_storeLocks.TryRemove(storeRemovedEvent.StoreId, out var removedLock))
                            removedLock.Dispose();
                        return;

                    case ScheduleDayEvent scheduleDayEvent:
                        // Use ToList() to create a snapshot, preventing "Collection was modified" if stores are removed during async iteration
                        foreach (var (storeId, prismSettings) in _prismSettings.ToList())
                        {
                            await WaitAndLock(storeId, cancellationToken);
                            try
                            {
                                if (!prismSettings.EnableScheduledAutomation && string.IsNullOrEmpty(scheduleDayEvent.forceSplitSource)) continue;

                                var prisms = await DetermineMatches(storeId, prismSettings, DateTimeOffset.UtcNow, scheduleDayEvent.forceSplitSource);
                                Dictionary<string,LightMoney> destinationAmounts = new();
                                foreach (var prism in prisms)
                                {
                                    if (prism.Item2 is not { } msats || msats <= 0)
                                        continue;
                                    var splits = prism.Item1?.Destinations;
                                    if (splits?.Any() is not true)
                                        continue;

                                    //compute the sats for each destination  based on splits percentage
                                    var msatsPerDestination =
                                        splits.ToDictionary(s => s.Destination,
                                            s => (long) (msats.MilliSatoshi * (s.Percentage / 100)));

                                    foreach (var (destination, splitMSats) in msatsPerDestination)
                                    {
                                        if (destinationAmounts.TryGetValue(destination,
                                                out var currentBalance))
                                        {
                                            destinationAmounts[destination] = currentBalance + splitMSats;
                                        }
                                        else if (splitMSats > 0)
                                        {
                                            destinationAmounts.Add(destination, splitMSats);
                                        }
                                    }
                                }

                                if (await CreatePayouts(storeId, prismSettings, destinationAmounts))
                                {
                                    await UpdatePrismSettingsForStore(storeId, prismSettings, true);
                                }
                            }
                            finally
                            {
                                Unlock(storeId);
                            }
                        }
                        break;

                    case InvoiceEvent invoiceEvent when
                        new[] {InvoiceEventCode.Confirmed, InvoiceEventCode.MarkedCompleted}.Contains(
                            invoiceEvent.EventCode):
                    {
                        var invoiceStoreId = invoiceEvent.Invoice.StoreId;
                        await WaitAndLock(invoiceStoreId, cancellationToken);
                        try
                        {
                            if (_prismSettings.TryGetValue(invoiceStoreId, out var prismSettings) && prismSettings.Enabled)
                            {
                                var prisms = DetermineMatches(prismSettings, invoiceEvent.Invoice);
                                foreach (var prism in prisms)
                                {
                                    if (prism.Item2 is not { } msats || msats <= 0)
                                        continue;
                                    var splits = prism.Item1?.Destinations;
                                    if (splits?.Any() is not true)
                                        continue;

                                    //compute the sats for each destination  based on splits percentage
                                    var msatsPerDestination =
                                        splits.ToDictionary(s => s.Destination, s => (long)(msats.MilliSatoshi * (s.Percentage / 100)));

                                    prismSettings.DestinationBalance ??= new Dictionary<string, long>();
                                    foreach (var (destination, splitMSats) in msatsPerDestination)
                                    {
                                        if (prismSettings.DestinationBalance.TryGetValue(destination, out var currentBalance))
                                        {
                                            prismSettings.DestinationBalance[destination] = currentBalance + splitMSats;
                                        }
                                        else if (splitMSats > 0)
                                        {
                                            prismSettings.DestinationBalance.Add(destination, splitMSats);
                                        }
                                    }
                                }

                                await UpdatePrismSettingsForStore(invoiceStoreId, prismSettings, true);
                                if (await CreatePayouts(invoiceStoreId, prismSettings, new()))
                                {
                                    await UpdatePrismSettingsForStore(invoiceStoreId, prismSettings, true);
                                }
                            }
                        }
                        finally
                        {
                            Unlock(invoiceStoreId);
                        }
                        break;
                    }
                    case CheckPayoutsEvt:
                        await CheckPayouts(cancellationToken);
                        break;
                    case PayoutEvent payoutEvent when !_prismSettings.TryGetValue(payoutEvent.Payout.StoreDataId, out _) || payoutEvent.Type != PayoutEvent.PayoutEventType.Approved:
                        return;
                    case PayoutEvent payoutEvent:
                        _checkPayoutTcs?.TrySetResult();
                        break;
                }
            }
            catch (Exception e)
            {
                Logs.PayServer.LogWarning(e, "Error while processing prism event");
            }
        }

        private async Task<(Split, LightMoney)[]> DetermineMatches(string storeId, PrismSettings prismSettings, DateTimeOffset utcNow, string forceSplitSource = null)
        {

            if (prismSettings.PendingPayouts.Any(pair => pair.Value.ScheduledTransferAmount > 0))
            {
                // we skip as there are payouts with scheduled transfer amount > 0 and this may conflict and end up oversending.
                return Array.Empty<(Split, LightMoney)>();
            }

            var splitsWithStoreTransfer = prismSettings.Splits.Select((split => (split, ParseSource(split.Source)))).Where(pair => pair.Item2 != null).ToArray();

            var splitsWithScheduleForToday = splitsWithStoreTransfer
                .Where(part => part.Item2.Value.schedule.IsToday(utcNow)).ToList();


            if (!splitsWithScheduleForToday.Any() && string.IsNullOrEmpty(forceSplitSource)) return Array.Empty<(Split, LightMoney)>();

            var result = new List<(Split, LightMoney)>();
            var lnClient = new Lazy<Task<ILightningClient>>(async () => await ConstructLightningClient(storeId)); 
            var onchainBalance = new Lazy<Task<LightMoney>>(async () =>
            {
                var store = await _storeRepository.FindStore(storeId);
                if (store is null) return null;
                var settings = store.GetDerivationSchemeSettings(_paymentMethodHandlerDictionary, "BTC", true);
                if (settings is null) return null;
                var wallet = _walletProvider.GetWallet("BTC");
                var res = await wallet.GetBalance(settings.AccountDerivation);
                return new LightMoney(Money.Coins(res.Available.GetValue(wallet.Network)));
            });

            var splitsToProcess = splitsWithScheduleForToday.ToList();
            if (!string.IsNullOrEmpty(forceSplitSource) && TryParseSource(forceSplitSource, out var forcedSplitSourceParsed)  && prismSettings.Splits.FirstOrDefault(s => s.Source.Equals(forceSplitSource, StringComparison.OrdinalIgnoreCase)) is { } forcedSplit)
            {
                splitsToProcess.Add((forcedSplit, forcedSplitSourceParsed));
            }
            
            

            foreach (var split in splitsToProcess)
            {
               
                var walletBalance = LightMoney.Zero;
                
                switch (split.Item2.Value.paymentMethod)
                {
                    case var pmi when pmi == PaymentTypes.LN.GetPaymentMethodId("BTC"):
                        var client = await lnClient.Value;
                        
                        if (client is null) continue;
                        var balance = await client.GetBalance();
                        walletBalance = balance.OffchainBalance.Local;
                       
                        
                        
                        break;
                    case var pmi when pmi == PaymentTypes.CHAIN.GetPaymentMethodId("BTC"):
                      walletBalance = await onchainBalance.Value;
                        break;
                    default:
                        continue;
                }

                if (walletBalance <= Money.Zero) continue;

                walletBalance = Math.Min(walletBalance, split.Item2.Value.amount ?? walletBalance);
                

                if (walletBalance > Money.Zero)
                {
                    result.Add((split.split, walletBalance));
                }
            }
            return result.ToArray();
        }

        private Dictionary<string, List<AppCartItem>> GetInvoiceAppIds(InvoiceEntity entity)
        {
            var appIds = AppService.GetAppInternalTags(entity);
            if (!appIds.Any()) return null;

            List<AppCartItem> cartItems = null;
            if ((!string.IsNullOrEmpty(entity.Metadata.ItemCode) || AppService.TryParsePosCartItems(entity.Metadata.PosData, out cartItems)))
            {
                cartItems ??= new List<AppCartItem>();
                if (!string.IsNullOrEmpty(entity.Metadata.ItemCode) && !cartItems.Exists(cartItem => cartItem.Id == entity.Metadata.ItemCode))
                {
                    cartItems.Add(new AppCartItem()
                    {
                        Id = entity.Metadata.ItemCode,
                        Count = 1,
                        Price = entity.Price
                    });
                }
            }
            return appIds.ToDictionary(id => id, _ => cartItems);
        }


        private async Task<bool> CreatePayouts(string storeId, PrismSettings prismSettings, Dictionary<string,LightMoney> destinationAmounts)
        {
            if (!prismSettings.Enabled)
            {
                return false;
            }
            var result = false;
            prismSettings.DestinationBalance ??= new Dictionary<string, long>();
            prismSettings.Destinations ??= new Dictionary<string, PrismDestination>();
            
            var copiedBalances = prismSettings.DestinationBalance.ToDictionary();
            foreach (var destinationAmount in destinationAmounts)
            {
                copiedBalances.TryAdd(destinationAmount.Key, 0);
            }
            
            foreach (var (destination, amtMsats) in copiedBalances)
            {
                prismSettings.Destinations.TryGetValue(destination, out var destinationSettings);
                
                var additionalAmount = destinationAmounts.TryGetValue(destination, out var additionalAmountMsats) ? additionalAmountMsats : LightMoney.Zero;

                var satThreshold = destinationSettings?.SatThreshold ?? prismSettings.SatThreshold;
                var reserve = destinationSettings?.Reserve ?? prismSettings.Reserve;

                var amt = (amtMsats + additionalAmount).MilliSatoshi / 1000;
                if (amt < satThreshold) continue;
                var percentage = reserve / 100;
                var reserveFee = (long) Math.Max(0, Math.Round(amt * percentage, 0, MidpointRounding.AwayFromZero));
                var payoutAmount = amt - reserveFee;
                if (payoutAmount <= 0)
                {
                    continue;
                }

                var pmi = string.IsNullOrEmpty(destinationSettings?.PayoutMethodId) ||
                          !PayoutMethodId.TryParse(destinationSettings?.PayoutMethodId, out var pmi2)
                    ? PayoutTypes.LN.GetPayoutMethodId("BTC")
                    : pmi2;

                // Skip on-chain payouts below dust limit (546 sats)
                const long DustLimit = 546;
                if (pmi == PayoutTypes.CHAIN.GetPayoutMethodId("BTC") && payoutAmount < DustLimit)
                {
                    continue;
                }

                var source = "Prism";
                if (destinationSettings is not null)
                {
                    source+= $" ({destination})";
                }
                var claimRequest = new ClaimRequest()
                {
                    Destination = new PrismPlaceholderClaimDestination(destinationSettings?.Destination ?? destination),
                    PreApprove = true,
                    StoreId = storeId,
                    PayoutMethodId = pmi,
                    ClaimedAmount = Money.Satoshis(payoutAmount).ToDecimal(MoneyUnit.BTC),
                    Metadata = JObject.FromObject(new
                    {
                        Source = source 
                    })
                };
                claimRequest =
                    (await _pluginHookService.ApplyFilter("prism-claim-create", claimRequest)) as ClaimRequest;

                if (claimRequest is null)
                {
                    continue;
                }

                var payout = await _pullPaymentHostedService.Claim(claimRequest);
                if (payout.Result != ClaimRequest.ClaimResult.Ok) continue;
                prismSettings.PendingPayouts ??= new Dictionary<string, PendingPayout>();
                long additionalSats = additionalAmount.MilliSatoshi / 1000;
                prismSettings.PendingPayouts.Add(payout.PayoutData.Id,
                    new PendingPayout(payoutAmount, reserveFee, destination, additionalSats));
                var newAmount = amtMsats - (payoutAmount + reserveFee) * 1000;
                if (newAmount <= 0)
                    prismSettings.DestinationBalance.Remove(destination);
                else
                {
                    prismSettings.DestinationBalance.AddOrReplace(destination, newAmount);
                }

                result = true;
            }

            return result;
        }

        public void TriggerPayoutCheck()
        {
            _checkPayoutTcs?.TrySetResult();
        }
    }

    public class PrismPaymentDetectedEventArgs
    {
        public string StoreId { get; set; }
        public PrismSettings Settings { get; set; }
    }
}
