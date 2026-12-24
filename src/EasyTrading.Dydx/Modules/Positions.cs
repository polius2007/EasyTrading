using System.Globalization;
using EasyTrading.Abstractions;
using EasyTrading.Abstractions.Models;
using Cosmos.Base.V1Beta1;
using Dydxprotocol.Clob;
using EasyTrading.Dydx.Infrastructure;
using SubaccountId = Dydxprotocol.Subaccounts.SubaccountId;

namespace EasyTrading.Dydx.Modules;

/// <summary>dYdX implementation of <see cref="IPositions"/>. Reads come from
/// <c>/perpetualPositions?address=…&amp;subaccountNumber=N</c>. Leverage is a per-market cap on the
/// subaccount (<c>MsgUpdateLeverage</c>); margin is cross only, and isolated margin add / remove is
/// not offered by this client.</summary>
internal sealed class Positions(
    RestClient rest,
    DydxClientOptions options,
    MarketsCache markets,
    Orders orders,
    TransactionBuilder? txBuilder,
    CosmosClient? cosmos) : IPositions
{
    public async Task<IReadOnlyList<Position>> GetAllAsync(CancellationToken ct = default)
    {
        var creds = RequireCreds();
        var query = new Dictionary<string, string>
        {
            ["address"]          = creds.Address,
            ["subaccountNumber"] = creds.SubaccountNumber.ToString(CultureInfo.InvariantCulture),
            ["status"]           = "OPEN",
        };
        var raw = await rest.GetAsync<PerpetualPositionsRaw>("perpetualPositions", query, ct).ConfigureAwait(false);
        return raw.Positions.Select(Mapper.MapPosition).ToList();
    }

    public async Task<Position?> GetAsync(string symbol, CancellationToken ct = default)
    {
        var all = await GetAllAsync(ct).ConfigureAwait(false);
        return all.FirstOrDefault(p => string.Equals(p.Symbol, symbol, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Sets the subaccount's leverage cap for one market with <c>MsgUpdateLeverage</c>
    /// (<c>custom_imf_ppm = 1,000,000 / leverage</c>). dYdX margin is cross only, so
    /// <see cref="MarginMode.Isolated"/> is refused. The chain still applies the market's own
    /// initial-margin floor: a leverage above the market maximum is rejected by the validator.
    /// </summary>
    public async Task SetLeverageAsync(string symbol, int leverage, MarginMode marginMode, CancellationToken ct = default)
    {
        if (leverage < 1)
            throw new InvalidOrderException("dYdX leverage must be at least 1.");
        if (marginMode == MarginMode.Isolated)
            throw new NotSupportedException("dYdX v4 subaccounts are cross-margin; isolated margin is not available through this client.");

        var (creds, builder, cosmosClient) = RequireWriteContext();
        var info = await markets.GetAsync(symbol, ct).ConfigureAwait(false);
        var msg = BuildUpdateLeverage(creds, info, leverage);

        var (accNum, sequence) = await cosmosClient.GetAccountAsync(creds.Address, ct).ConfigureAwait(false);
        var txBytes = builder.BuildAndSign(
            messages: new[] { TransactionBuilder.PackAny(msg) },
            accountNumber: accNum,
            sequence: sequence,
            fee: Array.Empty<Coin>(),
            gasLimit: 1_000_000UL);
        var result = await cosmosClient.BroadcastAsync(txBytes, "BROADCAST_MODE_SYNC", ct).ConfigureAwait(false);
        if (!result.Success)
            throw new ExchangeApiException($"dYdX rejected leverage {leverage} for {symbol}: {result.ErrorMessage}");
    }

    /// <summary>The leverage in force for one market: the subaccount's own cap, otherwise the market maximum.</summary>
    internal async Task<int> GetLeverageAsync(string symbol, CancellationToken ct)
    {
        var (creds, _, cosmosClient) = RequireWriteContext();
        var info = await markets.GetAsync(symbol, ct).ConfigureAwait(false);
        var imfPpm = await cosmosClient.GetCustomImfPpmAsync(creds.Address, creds.SubaccountNumber, info.ClobPairId, ct).ConfigureAwait(false);
        if (imfPpm is { } custom)
            return Math.Max(1, (int)(1_000_000U / custom));
        return info.MaxLeverage
            ?? throw new ExchangeApiException($"dYdX Indexer returned no maximum leverage for '{symbol}'.");
    }

    internal static MsgUpdateLeverage BuildUpdateLeverage(DydxCredentials creds, MarketInfo info, int leverage)
    {
        var msg = new MsgUpdateLeverage
        {
            SubaccountId = new SubaccountId { Owner = creds.Address, Number = (uint)creds.SubaccountNumber },
        };
        msg.ClobPairLeverage.Add(new LeverageEntry
        {
            ClobPairId   = info.ClobPairId,
            CustomImfPpm = checked((uint)(1_000_000 / leverage)),
        });
        return msg;
    }

    public Task AddMarginAsync(string symbol, decimal amount, CancellationToken ct = default)
        => Task.FromException(new NotSupportedException("dYdX v4 cross-margin positions have no per-position margin to add."));

    public Task ReduceMarginAsync(string symbol, decimal amount, CancellationToken ct = default)
        => Task.FromException(new NotSupportedException("dYdX v4 cross-margin positions have no per-position margin to remove."));

    /// <summary>Closes the whole open position with a reduce-only market (IOC) order.</summary>
    public async Task<PlaceOrderResult> CloseAsync(string symbol, CancellationToken ct = default)
    {
        var position = await GetAsync(symbol, ct).ConfigureAwait(false);
        if (position is null || position.Size == 0m)
            throw new InvalidOrderException($"No open dYdX position on {symbol} to close.");
        var side = position.Size > 0m ? OrderSide.Sell : OrderSide.Buy;
        return await orders.PlaceMarketAsync(symbol, side, Math.Abs(position.Size), reduceOnly: true, ct: ct).ConfigureAwait(false);
    }

    private (DydxCredentials Creds, TransactionBuilder Builder, CosmosClient Cosmos) RequireWriteContext()
    {
        var creds = RequireCreds();
        if (txBuilder is null || cosmos is null)
            throw new AuthenticationException(
                "DydxClientOptions.Credentials.Mnemonic is required for signed Cosmos transactions.");
        return (creds, txBuilder, cosmos);
    }

    private DydxCredentials RequireCreds() => options.Credentials
        ?? throw new AuthenticationException(
            "DydxClientOptions.Credentials.Address is required for position queries.");
}
