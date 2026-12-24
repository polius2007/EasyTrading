using System.Net;
using System.Text;
using System.Text.Json;
using Cosmos.Tx.V1Beta1;
using EasyTrading.Abstractions;
using EasyTrading.Abstractions.Models;
using EasyTrading.Dydx.Infrastructure;
using Google.Protobuf;
using MsgCancelOrder = Dydxprotocol.Clob.MsgCancelOrder;
using MsgPlaceOrder = Dydxprotocol.Clob.MsgPlaceOrder;
using MsgUpdateLeverage = Dydxprotocol.Clob.MsgUpdateLeverage;
using ProtoTif = Dydxprotocol.Clob.Order.Types.TimeInForce;
using ProtoCondition = Dydxprotocol.Clob.Order.Types.ConditionType;

namespace EasyTrading.Dydx.UnitTests;

/// <summary>Market, conditional, cancel, cancel-all, leverage and close paths, checked on the signed wire message.</summary>
public sealed class DydxOrderLifecycleTests
{
    private const string TestMnemonic =
        "abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon about";
    private const string TestAddress = "dydx19rl4cm2hmr8afy4kldpxz3fka4jguq0a4erelz";

    // BTC-USD: atomicResolution -10, quantumConversionExponent -9 → subticks = price × 10^5, quantums = size × 10^10.
    private static ulong Subticks(decimal price) => (ulong)(price * 100_000m);

    [Fact]
    public async Task Market_buy_is_a_short_term_ioc_five_percent_through_the_oracle()
    {
        using var handler = new Handler();
        await using var client = Create(handler);

        await client.Orders.PlaceMarketAsync("BTC-USD", OrderSide.Buy, 0.001m, clientOrderId: "7");

        var order = handler.Place(0).Order;
        Assert.Equal(0U, order.OrderId.OrderFlags);
        Assert.Equal(ProtoTif.Ioc, order.TimeInForce);
        Assert.Equal(Subticks(63_000m), order.Subticks);
        Assert.Equal(10_000_000UL, order.Quantums);
        Assert.Equal(1_010U, order.GoodTilBlock);
        Assert.Equal(1U, order.ClientMetadata);
        Assert.False(order.ReduceOnly);
    }

    [Fact]
    public async Task Market_sell_reduce_only_prices_below_the_oracle()
    {
        using var handler = new Handler();
        await using var client = Create(handler);

        await client.Orders.PlaceAsync(new OrderRequest("BTC-USD", OrderSide.Sell, OrderType.Market, 0.002m, ReduceOnly: true));

        var order = handler.Place(0).Order;
        Assert.Equal(Subticks(57_000m), order.Subticks);
        Assert.True(order.ReduceOnly);
        Assert.Equal(ProtoTif.Ioc, order.TimeInForce);
    }

    [Fact]
    public async Task Gtc_limit_lives_ninety_days_not_two_minutes()
    {
        using var handler = new Handler();
        await using var client = Create(handler);
        var before = DateTimeOffset.UtcNow;

        await client.Orders.PlaceLimitAsync("BTC-USD", OrderSide.Buy, 50_000m, 0.001m, clientOrderId: "8");

        var order = handler.Place(0).Order;
        Assert.Equal(64U, order.OrderId.OrderFlags);
        var expiry = DateTimeOffset.FromUnixTimeSeconds(order.GoodTilBlockTime);
        Assert.InRange(expiry, before.AddDays(89), before.AddDays(91));
    }

    [Fact]
    public async Task Stop_market_is_a_conditional_stop_loss_with_ioc_and_slippage_beyond_the_trigger()
    {
        using var handler = new Handler();
        await using var client = Create(handler);

        await client.Orders.PlaceAsync(new OrderRequest(
            "BTC-USD", OrderSide.Sell, OrderType.StopMarket, 0.001m, TriggerPrice: 55_000m, ReduceOnly: true, ClientOrderId: "9"));

        var order = handler.Place(0).Order;
        Assert.Equal(32U, order.OrderId.OrderFlags);
        Assert.Equal(ProtoCondition.StopLoss, order.ConditionType);
        Assert.Equal(Subticks(55_000m), order.ConditionalOrderTriggerSubticks);
        Assert.Equal(Subticks(52_250m), order.Subticks);
        Assert.Equal(ProtoTif.Ioc, order.TimeInForce);
        Assert.True(order.ReduceOnly);
        Assert.Equal(1U, order.ClientMetadata);
        Assert.True(order.GoodTilBlockTime > 0U);
        Assert.Equal(0U, order.GoodTilBlock);
    }

    [Theory]
    [InlineData(OrderSide.Sell, 55_000, 55_000, 52_250)] // the trigger passed as Price is not a cap
    [InlineData(OrderSide.Buy, 55_000, 55_000, 57_750)]
    [InlineData(OrderSide.Sell, 55_000, 56_000, 52_250)] // neither is a price on the wrong side of it
    [InlineData(OrderSide.Sell, 55_000, 54_000, 54_000)] // a price beyond the trigger is
    [InlineData(OrderSide.Buy, 55_000, 56_000, 56_000)]
    public async Task Stop_market_price_caps_the_fill_only_beyond_the_trigger(
        OrderSide side, int trigger, int price, int expected)
    {
        using var handler = new Handler();
        await using var client = Create(handler);

        await client.Orders.PlaceAsync(new OrderRequest(
            "BTC-USD", side, OrderType.StopMarket, 0.001m, Price: price, TriggerPrice: trigger, ReduceOnly: true));

        var order = handler.Place(0).Order;
        Assert.Equal(Subticks(expected), order.Subticks);
        Assert.Equal(Subticks(trigger), order.ConditionalOrderTriggerSubticks);
        Assert.Equal(ProtoTif.Ioc, order.TimeInForce);
    }

    [Fact]
    public async Task Stop_limit_rests_at_its_limit_price_unless_reduce_only()
    {
        using var handler = new Handler();
        await using var client = Create(handler);

        await client.Orders.PlaceAsync(new OrderRequest(
            "BTC-USD", OrderSide.Buy, OrderType.StopLimit, 0.001m, Price: 66_100m, TriggerPrice: 66_000m));
        await client.Orders.PlaceAsync(new OrderRequest(
            "BTC-USD", OrderSide.Buy, OrderType.StopLimit, 0.001m, Price: 66_100m, TriggerPrice: 66_000m, ReduceOnly: true));

        var resting = handler.Place(0).Order;
        Assert.Equal(ProtoTif.Unspecified, resting.TimeInForce);
        Assert.Equal(Subticks(66_100m), resting.Subticks);
        Assert.Equal(Subticks(66_000m), resting.ConditionalOrderTriggerSubticks);
        Assert.Equal(0U, resting.ClientMetadata);
        Assert.Equal(ProtoTif.Ioc, handler.Place(1).Order.TimeInForce);
    }

    [Fact]
    public async Task Take_profit_without_price_is_the_market_form()
    {
        using var handler = new Handler();
        await using var client = Create(handler);

        await client.Orders.PlaceAsync(new OrderRequest(
            "BTC-USD", OrderSide.Sell, OrderType.TakeProfit, 0.001m, TriggerPrice: 70_000m, ReduceOnly: true));
        await client.Orders.PlaceAsync(new OrderRequest(
            "BTC-USD", OrderSide.Sell, OrderType.TakeProfit, 0.001m, Price: 70_000m, TriggerPrice: 70_000m));

        var market = handler.Place(0).Order;
        Assert.Equal(ProtoCondition.TakeProfit, market.ConditionType);
        Assert.Equal(ProtoTif.Ioc, market.TimeInForce);
        Assert.Equal(Subticks(66_500m), market.Subticks);
        var limit = handler.Place(1).Order;
        Assert.Equal(ProtoTif.Unspecified, limit.TimeInForce);
        Assert.Equal(Subticks(70_000m), limit.Subticks);
    }

    [Fact]
    public async Task Conditional_orders_require_a_trigger()
    {
        using var handler = new Handler();
        await using var client = Create(handler);

        await Assert.ThrowsAsync<InvalidOrderException>(() => client.Orders.PlaceAsync(
            new OrderRequest("BTC-USD", OrderSide.Sell, OrderType.StopMarket, 0.001m)));
        await Assert.ThrowsAsync<InvalidOrderException>(() => client.Orders.PlaceAsync(
            new OrderRequest("BTC-USD", OrderSide.Sell, OrderType.StopLimit, 0.001m, TriggerPrice: 50_000m)));
        Assert.Empty(handler.Broadcasts);
    }

    [Fact]
    public async Task PlaceStopAsync_defaults_to_a_reduce_only_stop_market()
    {
        using var handler = new Handler();
        await using var client = Create(handler);

        await client.Orders.PlaceStopAsync("BTC-USD", OrderSide.Sell, 50_000m, 0.001m);

        var order = handler.Place(0).Order;
        Assert.Equal(32U, order.OrderId.OrderFlags);
        Assert.Equal(ProtoCondition.StopLoss, order.ConditionType);
        Assert.True(order.ReduceOnly);
        Assert.Equal(Subticks(47_500m), order.Subticks);
    }

    [Fact]
    public async Task Cancel_of_a_placed_short_term_order_uses_its_flags_and_a_block()
    {
        using var handler = new Handler();
        await using var client = Create(handler);

        await client.Orders.PlaceLimitAsync("BTC-USD", OrderSide.Buy, 60_000m, 0.001m, TimeInForce.Ioc, clientOrderId: "11");
        var result = await client.Orders.CancelByClientIdAsync("BTC-USD", "11");

        Assert.True(result.Success);
        var cancel = handler.Cancel(1);
        Assert.Equal(0U, cancel.OrderId.OrderFlags);
        Assert.Equal(11U, cancel.OrderId.ClientId);
        Assert.Equal(1_010U, cancel.GoodTilBlock);
        Assert.Equal(0U, cancel.GoodTilBlockTime);
    }

    [Fact]
    public async Task Cancel_of_an_unknown_client_id_takes_the_flags_from_the_indexer()
    {
        using var handler = new Handler();
        handler.Orders["UNTRIGGERED"] = [Raw("id-stop", "12", "32", "UNTRIGGERED")];
        await using var client = Create(handler);

        await client.Orders.CancelByClientIdAsync("BTC-USD", "12");

        var cancel = handler.Cancel(0);
        Assert.Equal(32U, cancel.OrderId.OrderFlags);
        Assert.Equal(0U, cancel.GoodTilBlock);
        Assert.True(cancel.GoodTilBlockTime > 0U);
    }

    [Fact]
    public async Task Open_orders_include_untriggered_conditionals_and_cancel_all_cancels_each()
    {
        using var handler = new Handler();
        handler.Orders["OPEN"] = [Raw("id-limit", "21", "64", "OPEN")];
        handler.Orders["UNTRIGGERED"] = [Raw("id-stop", "22", "32", "UNTRIGGERED")];
        await using var client = Create(handler);

        var open = await client.Orders.GetOpenAsync("BTC-USD");
        var cancelled = await client.Orders.CancelAllAsync("BTC-USD");

        Assert.Equal(2, open.Count);
        Assert.Equal(2, cancelled);
        Assert.Equal(ExpectedCancelFlags, handler.Broadcasts.Select((_, i) => handler.Cancel(i).OrderId.OrderFlags));
    }

    [Fact]
    public async Task Cancel_by_numeric_id_resolves_the_indexer_order()
    {
        using var handler = new Handler();
        handler.Orders["OPEN"] = [Raw("id-limit", "31", "64", "OPEN")];
        await using var client = Create(handler);
        var id = (await client.Orders.GetOpenAsync("BTC-USD")).Single().OrderId;

        var result = await client.Orders.CancelAsync("BTC-USD", id);

        Assert.True(result.Success);
        Assert.Equal(id, result.OrderId);
        Assert.Equal(31U, handler.Cancel(0).OrderId.ClientId);
        Assert.False((await client.Orders.CancelAsync("BTC-USD", id + 1)).Success);
    }

    [Fact]
    public async Task SetLeverage_sends_the_initial_margin_fraction_for_the_market()
    {
        using var handler = new Handler();
        await using var client = Create(handler);

        await client.Positions.SetLeverageAsync("BTC-USD", 5, MarginMode.Cross);
        await Assert.ThrowsAsync<NotSupportedException>(() => client.Positions.SetLeverageAsync("BTC-USD", 5, MarginMode.Isolated));
        await Assert.ThrowsAsync<InvalidOrderException>(() => client.Positions.SetLeverageAsync("BTC-USD", 0, MarginMode.Cross));

        var message = Assert.Single(handler.Broadcasts);
        Assert.Equal("/dydxprotocol.clob.MsgUpdateLeverage", message.TypeUrl);
        var leverage = MsgUpdateLeverage.Parser.ParseFrom(message.Value);
        var entry = Assert.Single(leverage.ClobPairLeverage);
        Assert.Equal(0U, entry.ClobPairId);
        Assert.Equal(200_000U, entry.CustomImfPpm);
        Assert.Equal(TestAddress, leverage.SubaccountId.Owner);
    }

    [Theory]
    [InlineData("""{"clob_pair_leverage":[{"clob_pair_id":1,"custom_imf_ppm":500000},{"clob_pair_id":0,"custom_imf_ppm":142857}]}""", 7)]
    [InlineData("""{"clob_pair_leverage":[{"clob_pair_id":1,"custom_imf_ppm":500000}]}""", 20)] // unset: the market maximum
    [InlineData("""{"clob_pair_leverage":[]}""", 20)]
    public async Task GetLeverage_reads_the_subaccount_cap_or_the_market_maximum(string body, int expected)
    {
        using var handler = new Handler { LeverageBody = body };
        await using var client = Create(handler);

        Assert.Equal(expected, await client.GetLeverageAsync("BTC-USD"));
    }

    [Fact]
    public async Task GetLeverage_does_not_guess_from_an_unexpected_response()
    {
        using var handler = new Handler { LeverageBody = """{"code":5}""" };
        await using var client = Create(handler);

        await Assert.ThrowsAsync<ExchangeApiException>(() => client.GetLeverageAsync("BTC-USD"));
    }

    [Fact]
    public async Task Close_buys_back_a_short_with_a_reduce_only_market_order()
    {
        using var handler = new Handler { PositionsBody = """{"positions":[{"market":"BTC-USD","status":"OPEN","side":"SHORT","size":"-0.5","entryPrice":"60000"}]}""" };
        await using var client = Create(handler);

        var position = await client.Positions.GetAsync("BTC-USD");
        await client.Positions.CloseAsync("BTC-USD");

        Assert.Equal(-0.5m, position!.Size);
        var order = handler.Place(0).Order;
        Assert.Equal(Dydxprotocol.Clob.Order.Types.Side.Buy, order.Side);
        Assert.True(order.ReduceOnly);
        Assert.Equal(5_000_000_000UL, order.Quantums);
    }

    private static readonly uint[] ExpectedCancelFlags = [64U, 32U];

    private static string Raw(string id, string clientId, string flags, string status) =>
        $$"""{"id":"{{id}}","subaccountId":"s","clientId":"{{clientId}}","clobPairId":"0","side":"BUY","size":"0.001","totalFilled":"0","price":"50000","type":"LIMIT","reduceOnly":false,"orderFlags":"{{flags}}","status":"{{status}}","ticker":"BTC-USD"}""";

    private static DydxClient Create(Handler handler) => new(new HttpClient(handler), new DydxClientOptions
    {
        Network = DydxNetwork.Testnet,
        IndexerRestUrl = new Uri("https://indexer.test/v4/"),
        ValidatorRestUrl = new Uri("https://validator.test/"),
        RetryPolicy = new DydxRetryOptions { MaxAttempts = 1 },
        Credentials = new DydxCredentials(TestAddress, TestMnemonic),
    });

    private sealed class Handler : HttpMessageHandler
    {
        public Dictionary<string, List<string>> Orders { get; } = new(StringComparer.Ordinal);
        public string PositionsBody { get; init; } = """{"positions":[]}""";
        public string LeverageBody { get; init; } = """{"clob_pair_leverage":[]}""";
        public List<Google.Protobuf.WellKnownTypes.Any> Broadcasts { get; } = [];

        public MsgPlaceOrder Place(int index)
        {
            Assert.Equal("/dydxprotocol.clob.MsgPlaceOrder", Broadcasts[index].TypeUrl);
            return MsgPlaceOrder.Parser.ParseFrom(Broadcasts[index].Value);
        }

        public MsgCancelOrder Cancel(int index)
        {
            Assert.Equal("/dydxprotocol.clob.MsgCancelOrder", Broadcasts[index].TypeUrl);
            return MsgCancelOrder.Parser.ParseFrom(Broadcasts[index].Value);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri?.Query ?? string.Empty);
            switch (path)
            {
                case "/v4/perpetualMarkets":
                    return Json("""
                        {"markets":{"BTC-USD":{"clobPairId":"0","ticker":"BTC-USD","status":"ACTIVE","oraclePrice":"60000","atomicResolution":-10,"quantumConversionExponent":-9,"tickSize":"1","stepSize":"0.0001","initialMarginFraction":"0.05"}}}
                        """);
                case "/v4/orders":
                    var status = query["status"] ?? string.Empty;
                    return Json("[" + string.Join(",", Orders.TryGetValue(status, out var list) ? list : []) + "]");
                case "/v4/perpetualPositions":
                    return Json(PositionsBody);
                case "/dydxprotocol/clob/leverage/" + TestAddress + "/0":
                    return Json(LeverageBody);
                case "/cosmos/base/tendermint/v1beta1/blocks/latest":
                    return Json("""{"block":{"header":{"height":"1000"}}}""");
            }
            if (path.StartsWith("/cosmos/auth/v1beta1/accounts/", StringComparison.Ordinal))
                return Json("""{"account":{"@type":"/cosmos.auth.v1beta1.BaseAccount","address":"x","account_number":"1","sequence":"0"}}""");
            if (path == "/cosmos/tx/v1beta1/txs" && request.Method == HttpMethod.Post)
            {
                using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                var tx = TxRaw.Parser.ParseFrom(Convert.FromBase64String(json.RootElement.GetProperty("tx_bytes").GetString()!));
                Broadcasts.Add(Assert.Single(TxBody.Parser.ParseFrom(tx.BodyBytes).Messages));
                return Json("""{"tx_response":{"code":0,"txhash":"ABC123","raw_log":"","height":"1001"}}""");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
        }

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
    }
}
