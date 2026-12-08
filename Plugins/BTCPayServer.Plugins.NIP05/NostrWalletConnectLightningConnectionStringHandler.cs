#nullable enable
using System;
using System.Linq;
using System.Threading;
using BTCPayServer.Lightning;
using NBitcoin;
using NNostr.Client;
using NNostr.Client.Protocols;

namespace BTCPayServer.Plugins.NIP05;

public class NostrWalletConnectLightningConnectionStringHandler : ILightningConnectionStringHandler
{
    internal const string WrappedPrefix = "type=nwc;key=";
    private readonly NostrClientPool _nostrClientPool;
    private readonly Microsoft.Extensions.Logging.ILogger<NostrWalletConnectLightningClient> _logger;

    public NostrWalletConnectLightningConnectionStringHandler(NostrClientPool nostrClientPool,
        Microsoft.Extensions.Logging.ILogger<NostrWalletConnectLightningClient> logger)
    {
        _nostrClientPool = nostrClientPool;
        _logger = logger;
    }
    public ILightningClient? Create(string connectionString, Network network, out string? error)
    {
        var wrapped = connectionString.StartsWith(WrappedPrefix, StringComparison.Ordinal);
        if (wrapped)
            connectionString = connectionString[WrappedPrefix.Length..];

        if (!connectionString.StartsWith(NIP47.UriScheme, StringComparison.OrdinalIgnoreCase))
        {
            error = wrapped ? $"Invalid nostr wallet connect uri (must start with {NIP47.UriScheme})" : null;
            return null;
        }

        if (!Uri.TryCreate(connectionString, UriKind.Absolute, out var uri))
        {
            error = "Invalid nostr wallet connect uri";
            return null;
        }

        error = null;
		return new NostrWalletConnectLightningClient(_nostrClientPool, uri, network, _logger);
	}
}