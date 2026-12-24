using System.Globalization;
using Cosmos.Base.V1Beta1;
using EasyTrading.Abstractions;
using EasyTrading.Abstractions.Models;
using EasyTrading.Dydx.Infrastructure;
using ProtoOrder    = Dydxprotocol.Clob.Order;
using ProtoOrderId  = Dydxprotocol.Clob.OrderId;
using MsgPlaceOrder = Dydxprotocol.Clob.MsgPlaceOrder;
using MsgCancelOrder = Dydxprotocol.Clob.MsgCancelOrder;
using SubaccountId  = Dydxprotocol.Subaccounts.SubaccountId;

namespace EasyTrading.Dydx.Modules;

/// <summary>
/// dYdX implementation of <see cref="IOrders"/>. Reads come from the Indexer's <c>/orders</c>
/// endpoint; writes build + sign Cosmos transactions via <see cref="TransactionBuilder"/> and
/// broadcast through the validator REST gateway.
/// </summary>
internal sealed class Orders(
    RestClient rest,
    DydxClientOptions options,
    MarketsCache markets,
    TransactionBuilder? txBuilder,
    CosmosClient? cosmos) : IOrders
{
    // ─── Reads ───────────────────────────────────────────────────────────────

    /// <summary>Open orders, including untriggered conditional (stop / take-profit) orders.</summary>
    public async Task<IReadOnlyList<Order>> GetOpenAsync(string? symbol = null, CancellationToken ct = default)
    {
        var raw = await GetOpenRawAsync(symbol, ct).ConfigureAwait(false);
        return raw.Select(Mapper.MapOrder).ToList();
    }

    public async Task<Order?> GetAsync(long orderId, CancellationToken ct = default)
    {
        var open = await GetOpenAsync(ct: ct).ConfigureAwait(false);
        var hit = open.FirstOrDefault(o => o.OrderId == orderId);
        if (hit is not null) return hit;
        var hist = await GetHistoryAsync(ct: ct).ConfigureAwait(false);
        return hist.FirstOrDefault(o => o.OrderId == orderId);
    }

    public async Task<Order?> GetByClientIdAsync(string clientOrderId, CancellationToken ct = default)
    {
        var open = await GetOpenAsync(ct: ct).ConfigureAwait(false);
        var hit = open.FirstOrDefault(o => string.Equals(o.ClientOrderId, clientOrderId, StringComparison.Ordinal));
        if (hit is not null) return hit;
        var hist = await GetHistoryAsync(ct: ct).ConfigureAwait(false);
        return hist.FirstOrDefault(o => string.Equals(o.ClientOrderId, clientOrderId, StringComparison.Ordinal));
    }

    public async Task<IReadOnlyList<Order>> GetHistoryAsync(
        string? symbol = null, DateTimeOffset? from = null, DateTimeOffset? to = null, CancellationToken ct = default)
    {
        var creds = RequireCreds();
        var query = new Dictionary<string, string>
        {
            ["address"]          = creds.Address,
            ["subaccountNumber"] = creds.SubaccountNumber.ToString(CultureInfo.InvariantCulture),
            ["limit"]            = "1000",
        };
        if (symbol is not null) query["ticker"] = symbol;

        var raw = await rest.GetAsync<List<OrderRaw>>("orders", query, ct).ConfigureAwait(false);
        IEnumerable<Order> mapped = raw.Select(Mapper.MapOrder);
        if (from is not null) mapped = mapped.Where(o => o.UpdatedAt >= from.Value);
        if (to   is not null) mapped = mapped.Where(o => o.UpdatedAt < to.Value);
        return mapped.ToList();
    }

    public Task<IReadOnlyList<TwapSliceFill>> GetTwapFillsAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<TwapSliceFill>>(Array.Empty<TwapSliceFill>());

    // ─── Writes — Cosmos SDK signed transactions ────────────────────────────

    public Task<PlaceOrderResult> PlaceAsync(OrderRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.OrderType switch
        {
            OrderType.Limit  => PlaceLimitAsync(request.Symbol, request.Side, request.Price ?? 0m, request.Size, request.TimeInForce, request.ReduceOnly, request.ClientOrderId, ct),
            OrderType.Market => PlaceMarketAsync(request.Symbol, request.Side, request.Size, request.ReduceOnly, request.ClientOrderId, ct),
            OrderType.StopMarket => PlaceConditionalAsync(
                request.Symbol, request.Side, ConditionKind.StopLoss, RequireTrigger(request), request.Price,
                request.Size, isMarket: true, request.TimeInForce, request.ReduceOnly, request.ClientOrderId, ct),
            OrderType.StopLimit => PlaceConditionalAsync(
                request.Symbol, request.Side, ConditionKind.StopLoss, RequireTrigger(request),
                request.Price ?? throw new InvalidOrderException("dYdX stop-limit orders require Price (the limit price after the trigger)."),
                request.Size, isMarket: false, request.TimeInForce, request.ReduceOnly, request.ClientOrderId, ct),
            // TakeProfit without Price is the market form; with Price it rests as a limit after the trigger.
            OrderType.TakeProfit => PlaceConditionalAsync(
                request.Symbol, request.Side, ConditionKind.TakeProfit, RequireTrigger(request), request.Price,
                request.Size, isMarket: request.Price is null, request.TimeInForce, request.ReduceOnly, request.ClientOrderId, ct),
            _ => throw new InvalidOrderException(
                $"Order type '{request.OrderType}' is not supported on dYdX v4. Supported: Limit, Market, StopMarket, StopLimit, TakeProfit."),
        };
    }

    public async Task<PlaceOrderResult> PlaceLimitAsync(
        string symbol, OrderSide side, decimal price, decimal size,
        TimeInForce tif = TimeInForce.Gtc, bool reduceOnly = false,
        string? clientOrderId = null, CancellationToken ct = default)
    {
        if (tif == TimeInForce.Fok)
            throw new InvalidOrderException(
                "dYdX v4 does not expose strict fill-or-kill semantics; use IOC or GTC explicitly.");
        if (reduceOnly && tif != TimeInForce.Ioc)
            throw new InvalidOrderException(
                "dYdX v4 reduce-only orders must use IOC short-term execution.");
        if (price <= 0m)
            throw new InvalidOrderException("dYdX limit orders require a positive Price.");

        RequireWriteContext();
        var info = await markets.GetAsync(symbol, ct).ConfigureAwait(false);
        return tif == TimeInForce.Ioc
            ? await PlaceShortTermAsync(info, side, price, size, reduceOnly, clientOrderId, isMarket: false, ct).ConfigureAwait(false)
            : await PlaceStatefulAsync(BuildOrder(
                RequireCreds(), info, side, price, size, MapTif(tif), reduceOnly, clientOrderId, OrderFlagsLongTerm),
                ct).ConfigureAwait(false);
    }

    /// <summary>
    /// dYdX v4 has no MARKET order type: the order is a short-term IOC limit priced
    /// <see cref="MarketSlippage"/> through the live oracle price (buy above, sell below), the same
    /// convention the official clients use. Whatever does not fill immediately is cancelled.
    /// </summary>
    public async Task<PlaceOrderResult> PlaceMarketAsync(
        string symbol, OrderSide side, decimal size,
        bool reduceOnly = false, string? clientOrderId = null, CancellationToken ct = default)
    {
        RequireWriteContext();
        var info = await markets.GetAsync(symbol, ct).ConfigureAwait(false);
        var oracle = await markets.GetOraclePriceAsync(symbol, ct).ConfigureAwait(false);
        var price = WorstPrice(info, side, oracle);
        return await PlaceShortTermAsync(info, side, price, size, reduceOnly, clientOrderId, isMarket: true, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// A stop-loss conditional order. <paramref name="isMarket"/> places it as IOC at a price
    /// <see cref="MarketSlippage"/> beyond the trigger; otherwise it rests as a limit at the trigger price.
    /// </summary>
    public Task<PlaceOrderResult> PlaceStopAsync(
        string symbol, OrderSide side, decimal triggerPrice, decimal size,
        bool isMarket = true, bool reduceOnly = true, CancellationToken ct = default)
        => PlaceConditionalAsync(
            symbol, side, ConditionKind.StopLoss, triggerPrice, isMarket ? null : triggerPrice, size,
            isMarket, TimeInForce.Gtc, reduceOnly, clientOrderId: null, ct);

    public Task<BatchOrderResult> PlaceBatchAsync(IReadOnlyList<OrderRequest> requests, CancellationToken ct = default)
        => Task.FromException<BatchOrderResult>(new NotSupportedException(
            "dYdX v4 doesn't support multi-message order batches in a single transaction the way HL/Aster do — submit orders sequentially."));

    public Task<ModifyResult> ModifyAsync(ModifyRequest request, CancellationToken ct = default)
        => Task.FromException<ModifyResult>(new NotSupportedException(
            "dYdX v4 has no native modify — cancel and re-place. See Orders.CancelAsync + PlaceLimitAsync."));

    public async Task<BatchModifyResult> ModifyBatchAsync(IReadOnlyList<ModifyRequest> requests, CancellationToken ct = default)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        throw new NotSupportedException("dYdX v4 has no modify — cancel and re-place.");
    }

    /// <summary>
    /// Cancel by the numeric id <see cref="GetOpenAsync"/> reports. dYdX identifies an order by
    /// (subaccount, client_id, order_flags, clob_pair_id), so the open order is looked up first and
    /// cancelled with its own client id and lifetime.
    /// </summary>
    public async Task<CancelResult> CancelAsync(string symbol, long orderId, CancellationToken ct = default)
    {
        var raw = await GetOpenRawAsync(symbol, ct).ConfigureAwait(false);
        var hit = raw.FirstOrDefault(o => Mapper.StableLongFromString(o.Id) == orderId);
        if (hit is null || hit.ClientId is null)
            return new CancelResult(orderId, Success: false, ErrorMessage: $"No open dYdX order {orderId} on {symbol}.");
        var result = await CancelResolvedAsync(symbol, hit.ClientId, ParseFlags(hit.OrderFlags), ct).ConfigureAwait(false);
        return result with { OrderId = orderId };
    }

    public async Task<CancelResult> CancelByClientIdAsync(string symbol, string clientOrderId, CancellationToken ct = default)
    {
        RequireWriteContext();
        if (!uint.TryParse(clientOrderId, NumberStyles.None, CultureInfo.InvariantCulture, out var clientId))
            throw new InvalidOrderException(
                $"dYdX requires a numeric uint32 client_id for cancel; '{clientOrderId}' is not a valid uint.");

        uint flags;
        if (!_placedFlags.TryGetValue(clientId, out flags))
        {
            var raw = await GetOpenRawAsync(symbol, ct).ConfigureAwait(false);
            var hit = raw.FirstOrDefault(o => string.Equals(o.ClientId, clientOrderId, StringComparison.Ordinal));
            flags = hit is null ? OrderFlagsLongTerm : ParseFlags(hit.OrderFlags);
        }
        return await CancelResolvedAsync(symbol, clientOrderId, flags, ct).ConfigureAwait(false);
    }

    public Task<BatchCancelResult> CancelBatchAsync(IReadOnlyList<CancelRequest> requests, CancellationToken ct = default)
        => Task.FromException<BatchCancelResult>(new NotSupportedException(
            "dYdX v4 doesn't support batched cancels — submit one CancelByClientIdAsync per order."));

    /// <summary>
    /// dYdX has no atomic cancel-all: every open order of the subaccount (of <paramref name="symbol"/>
    /// when given) is cancelled one by one with its own lifetime. Returns the number of accepted cancels.
    /// </summary>
    public async Task<int> CancelAllAsync(string? symbol = null, CancellationToken ct = default)
    {
        var raw = await GetOpenRawAsync(symbol, ct).ConfigureAwait(false);
        var accepted = 0;
        foreach (var order in raw)
        {
            if (order.ClientId is null) continue;
            var result = await CancelResolvedAsync(order.Ticker, order.ClientId, ParseFlags(order.OrderFlags), ct).ConfigureAwait(false);
            if (result.Success) accepted++;
        }
        return accepted;
    }

    public Task ScheduleCancelAsync(DateTimeOffset? at, CancellationToken ct = default)
        => Task.FromException(new NotSupportedException("dYdX v4 has no dead-man switch / scheduled cancel."));

    public Task<TwapResult> PlaceTwapAsync(TwapRequest request, CancellationToken ct = default)
        => Task.FromException<TwapResult>(new NotSupportedException("dYdX v4 does not offer a native TWAP order type."));

    public Task<CancelResult> CancelTwapAsync(string symbol, long twapId, CancellationToken ct = default)
        => Task.FromException<CancelResult>(new NotSupportedException("dYdX v4 does not offer a native TWAP order type."));

    // ─── helpers ─────────────────────────────────────────────────────────────

    /// <summary>dYdX <c>order_flags</c>: block-based short-term, triggered conditional and time-based long-term orders.</summary>
    internal const uint OrderFlagsShortTerm = 0;
    internal const uint OrderFlagsConditional = 32;
    internal const uint OrderFlagsLongTerm = 64;
    private const uint ShortTermBlockWindow = 10;

    /// <summary>Lifetime of GTC long-term and conditional orders; the protocol caps stateful orders at 95 days.</summary>
    internal static readonly TimeSpan StatefulOrderLifetime = TimeSpan.FromDays(90);

    /// <summary>How far through the oracle (market) or trigger (stop-market) price an IOC order may fill.</summary>
    internal const decimal MarketSlippage = 0.05m;

    /// <summary>client_metadata the official clients set on market-style orders.</summary>
    private const uint MarketClientMetadata = 1;

    internal enum ConditionKind { StopLoss, TakeProfit }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<uint, uint> _placedFlags = new();

    private static decimal RequireTrigger(OrderRequest request) =>
        request.TriggerPrice is > 0m
            ? request.TriggerPrice.Value
            : throw new InvalidOrderException($"dYdX {request.OrderType} orders require a positive TriggerPrice.");

    private async Task<PlaceOrderResult> PlaceShortTermAsync(
        MarketInfo info, OrderSide side, decimal price, decimal size, bool reduceOnly,
        string? clientOrderId, bool isMarket, CancellationToken ct)
    {
        var (creds, _, cosmosClient) = RequireWriteContext();
        var latestBlock = await cosmosClient.GetLatestBlockHeightAsync(ct).ConfigureAwait(false);
        uint goodTilBlock;
        try
        {
            goodTilBlock = checked(latestBlock + ShortTermBlockWindow);
        }
        catch (OverflowException ex)
        {
            throw new ExchangeApiException(
                "dYdX validator block height cannot be represented by a short-term order.",
                innerException: ex);
        }

        var order = BuildOrder(creds, info, side, price, size, ProtoOrder.Types.TimeInForce.Ioc, reduceOnly, clientOrderId, OrderFlagsShortTerm);
        order.GoodTilBlock = goodTilBlock;
        if (isMarket) order.ClientMetadata = MarketClientMetadata;
        return await BroadcastPlaceAsync(order, ct).ConfigureAwait(false);
    }

    private Task<PlaceOrderResult> PlaceStatefulAsync(ProtoOrder order, CancellationToken ct)
    {
        order.GoodTilBlockTime = StatefulExpiry(DateTimeOffset.UtcNow);
        return BroadcastPlaceAsync(order, ct);
    }

    internal async Task<PlaceOrderResult> PlaceConditionalAsync(
        string symbol, OrderSide side, ConditionKind kind, decimal triggerPrice, decimal? limitPrice,
        decimal size, bool isMarket, TimeInForce tif, bool reduceOnly, string? clientOrderId, CancellationToken ct)
    {
        if (triggerPrice <= 0m)
            throw new InvalidOrderException("dYdX conditional orders require a positive trigger price.");
        if (tif == TimeInForce.Fok)
            throw new InvalidOrderException("dYdX v4 does not expose strict fill-or-kill semantics; use IOC or GTC explicitly.");

        var (creds, _, _) = RequireWriteContext();
        var info = await markets.GetAsync(symbol, ct).ConfigureAwait(false);
        var order = BuildConditionalOrder(creds, info, side, kind, triggerPrice, limitPrice, size, isMarket, tif, reduceOnly, clientOrderId);
        return await PlaceStatefulAsync(order, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Builds a conditional order. Market form: IOC <see cref="MarketSlippage"/> through the trigger, or at
    /// the given price when that price is itself beyond the trigger. Limit form: rests at the limit price after the trigger; reduce-only forces
    /// IOC because the chain accepts reduce-only on IOC orders only.
    /// </summary>
    internal static ProtoOrder BuildConditionalOrder(
        DydxCredentials creds, MarketInfo info, OrderSide side, ConditionKind kind, decimal triggerPrice,
        decimal? limitPrice, decimal size, bool isMarket, TimeInForce tif, bool reduceOnly, string? clientOrderId)
    {
        var price = isMarket ? MarketTriggerPrice(info, side, triggerPrice, limitPrice) : limitPrice!.Value;
        if (price <= 0m)
            throw new InvalidOrderException("dYdX conditional orders require a positive price.");
        var timeInForce = isMarket || reduceOnly ? ProtoOrder.Types.TimeInForce.Ioc : MapTif(tif);

        var order = BuildOrder(creds, info, side, price, size, timeInForce, reduceOnly, clientOrderId, OrderFlagsConditional);
        order.ConditionType = kind == ConditionKind.StopLoss
            ? ProtoOrder.Types.ConditionType.StopLoss
            : ProtoOrder.Types.ConditionType.TakeProfit;
        order.ConditionalOrderTriggerSubticks = info.ToSubticks(RoundToTick(info, triggerPrice, MidpointRounding.AwayFromZero));
        if (isMarket) order.ClientMetadata = MarketClientMetadata;
        return order;
    }

    /// <summary>
    /// Worst fill price of a triggered market order. Callers that carry one price for every order type pass the
    /// trigger itself as the price; an IOC capped there would miss in a moving market and leave the position
    /// open, so only a price beyond the trigger counts as a cap.
    /// </summary>
    private static decimal MarketTriggerPrice(MarketInfo info, OrderSide side, decimal triggerPrice, decimal? cap)
    {
        var beyondTrigger = cap is > 0m && (side == OrderSide.Buy ? cap > triggerPrice : cap < triggerPrice);
        return beyondTrigger ? cap!.Value : WorstPrice(info, side, triggerPrice);
    }

    /// <summary>Price <see cref="MarketSlippage"/> through <paramref name="reference"/>, rounded outward to the tick.</summary>
    internal static decimal WorstPrice(MarketInfo info, OrderSide side, decimal reference)
    {
        if (reference <= 0m)
            throw new InvalidOrderException($"dYdX has no usable reference price for '{info.Ticker}'.");
        return side == OrderSide.Buy
            ? RoundToTick(info, reference * (1m + MarketSlippage), MidpointRounding.ToPositiveInfinity)
            : Math.Max(info.TickSize, RoundToTick(info, reference * (1m - MarketSlippage), MidpointRounding.ToNegativeInfinity));
    }

    private static decimal RoundToTick(MarketInfo info, decimal price, MidpointRounding mode) =>
        info.TickSize > 0m ? Math.Round(price / info.TickSize, 0, mode) * info.TickSize : price;

    internal static uint StatefulExpiry(DateTimeOffset now) =>
        checked((uint)now.Add(StatefulOrderLifetime).ToUnixTimeSeconds());

    private async Task<PlaceOrderResult> BroadcastPlaceAsync(ProtoOrder order, CancellationToken ct)
    {
        var (creds, builder, cosmosClient) = RequireWriteContext();
        var msg = new MsgPlaceOrder { Order = order };
        var (accNum, sequence) = await cosmosClient.GetAccountAsync(creds.Address, ct).ConfigureAwait(false);
        var txBytes = builder.BuildAndSign(
            messages: new[] { TransactionBuilder.PackAny(msg) },
            accountNumber: accNum,
            sequence: sequence,
            fee: Array.Empty<Coin>(),    // dYdX waives the Cosmos fee for trading messages
            gasLimit: 1_000_000UL);

        var result = await cosmosClient.BroadcastAsync(txBytes, "BROADCAST_MODE_SYNC", ct).ConfigureAwait(false);
        if (result.Success)
            _placedFlags[order.OrderId.ClientId] = order.OrderId.OrderFlags;

        return new PlaceOrderResult(
            OrderId:          result.TxHash is null ? 0L : Mapper.StableLongFromString(result.TxHash),
            ClientOrderId:    order.OrderId.ClientId.ToString(CultureInfo.InvariantCulture),
            Status:           result.Success ? OrderStatus.Pending : OrderStatus.Rejected,
            FilledSize:       0m,
            AverageFillPrice: null,
            ErrorMessage:     result.ErrorMessage);
    }

    private async Task<CancelResult> CancelResolvedAsync(string symbol, string clientOrderId, uint flags, CancellationToken ct)
    {
        var (creds, builder, cosmosClient) = RequireWriteContext();
        var info = await markets.GetAsync(symbol, ct).ConfigureAwait(false);
        if (!uint.TryParse(clientOrderId, NumberStyles.None, CultureInfo.InvariantCulture, out var clientId))
            throw new InvalidOrderException(
                $"dYdX requires a numeric uint32 client_id for cancel; '{clientOrderId}' is not a valid uint.");

        var msg = new MsgCancelOrder
        {
            OrderId = new ProtoOrderId
            {
                SubaccountId = new SubaccountId { Owner = creds.Address, Number = (uint)creds.SubaccountNumber },
                ClientId     = clientId,
                OrderFlags   = flags,
                ClobPairId   = info.ClobPairId,
            },
        };
        if (flags == OrderFlagsShortTerm)
            msg.GoodTilBlock = checked(await cosmosClient.GetLatestBlockHeightAsync(ct).ConfigureAwait(false) + ShortTermBlockWindow);
        else
            msg.GoodTilBlockTime = (uint)DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeSeconds();

        var (accNum, sequence) = await cosmosClient.GetAccountAsync(creds.Address, ct).ConfigureAwait(false);
        var txBytes = builder.BuildAndSign(
            messages: new[] { TransactionBuilder.PackAny(msg) },
            accountNumber: accNum,
            sequence: sequence,
            fee: Array.Empty<Coin>(),
            gasLimit: 1_000_000UL);

        var result = await cosmosClient.BroadcastAsync(txBytes, "BROADCAST_MODE_SYNC", ct).ConfigureAwait(false);
        if (result.Success) _placedFlags.TryRemove(clientId, out _);
        return new CancelResult(
            OrderId:      0L,
            Success:      result.Success,
            ErrorMessage: result.ErrorMessage);
    }

    /// <summary>Indexer statuses of orders still alive on the book or waiting for their trigger.</summary>
    internal static readonly string[] LiveStatuses = ["OPEN", "UNTRIGGERED", "BEST_EFFORT_OPENED"];

    private async Task<IReadOnlyList<OrderRaw>> GetOpenRawAsync(string? symbol, CancellationToken ct)
    {
        var creds = RequireCreds();
        var all = new List<OrderRaw>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var status in LiveStatuses)
        {
            var query = new Dictionary<string, string>
            {
                ["address"]          = creds.Address,
                ["subaccountNumber"] = creds.SubaccountNumber.ToString(CultureInfo.InvariantCulture),
                ["status"]           = status,
                ["limit"]            = "1000",
            };
            if (symbol is not null) query["ticker"] = symbol;
            var raw = await rest.GetAsync<List<OrderRaw>>("orders", query, ct).ConfigureAwait(false);
            foreach (var order in raw)
                if (seen.Add(order.Id)) all.Add(order);
        }
        return all;
    }

    internal static uint ParseFlags(string? value) =>
        uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var flags) ? flags : OrderFlagsLongTerm;

    /// <summary>Build an order with a parsed or random uint32 client id; lifetime fields are set by the caller.</summary>
    internal static ProtoOrder BuildOrder(
        DydxCredentials creds, MarketInfo market, OrderSide side, decimal price, decimal size,
        ProtoOrder.Types.TimeInForce timeInForce, bool reduceOnly, string? clientOrderIdStr, uint orderFlags)
    {
        uint clientId;
        if (clientOrderIdStr is null)
        {
            clientId = (uint)Random.Shared.NextInt64(1, (long)uint.MaxValue + 1);
        }
        else if (!uint.TryParse(
            clientOrderIdStr,
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out clientId))
        {
            throw new InvalidOrderException(
                $"dYdX client_id must be a numeric uint32 value; '{clientOrderIdStr}' is invalid.");
        }

        return new ProtoOrder
        {
            OrderId = new ProtoOrderId
            {
                SubaccountId = new SubaccountId { Owner = creds.Address, Number = (uint)creds.SubaccountNumber },
                ClientId     = clientId,
                OrderFlags   = orderFlags,
                ClobPairId   = market.ClobPairId,
            },
            Side        = side == OrderSide.Buy ? ProtoOrder.Types.Side.Buy : ProtoOrder.Types.Side.Sell,
            Quantums    = market.ToQuantums(size),
            Subticks    = market.ToSubticks(price),
            TimeInForce = timeInForce,
            ReduceOnly  = reduceOnly,
        };
    }

    private static ProtoOrder.Types.TimeInForce MapTif(TimeInForce tif) => tif switch
    {
        TimeInForce.Ioc => ProtoOrder.Types.TimeInForce.Ioc,
        TimeInForce.Fok => throw new InvalidOrderException(
            "dYdX v4 does not expose strict fill-or-kill semantics."),
        TimeInForce.Alo => ProtoOrder.Types.TimeInForce.PostOnly,
        _               => ProtoOrder.Types.TimeInForce.Unspecified,  // GTC == default for LONG_TERM
    };

    private DydxCredentials RequireCreds() => options.Credentials
        ?? throw new AuthenticationException(
            "DydxClientOptions.Credentials.Address is required for order queries.");

    private (DydxCredentials Creds, TransactionBuilder Builder, CosmosClient Cosmos) RequireWriteContext()
    {
        var creds = RequireCreds();
        if (txBuilder is null || cosmos is null)
            throw new AuthenticationException(
                "DydxClientOptions.Credentials.Mnemonic is required for signed Cosmos transactions.");
        return (creds, txBuilder, cosmos);
    }
}
