/*
 * QUANTCONNECT.COM - Democratizing Finance, Empowering Individuals.
 * Lean Algorithmic Trading Engine v2.0. Copyright 2014 QuantConnect Corporation.
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
*/

using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json;
using QuantConnect.Data;
using System.Reflection;
using QuantConnect.Data.Market;
using QuantConnect.Brokerages.TradeStation.Models;
using NUnit.Framework;
using QuantConnect.Orders;
using QuantConnect.Securities;
using QuantConnect.Tests.Brokerages;

namespace QuantConnect.Brokerages.TradeStation.Tests;

/// <summary>
/// Cancels the brokerage sends, recorded instead of reaching TradeStation. No TradeStation account
/// needed, but the QC subscription validation still requires valid api credentials in config.
/// </summary>
[TestFixture]
public class TradeStationBrokerageComboOrderTests
{
    private const string BrokerageOrderId = "123456789";

    /// <summary>
    /// Cancelling one leg's ticket - all Lean pushes - must cancel the whole combo.
    /// </summary>
    [Test]
    public void CancelsComboOrderWhenOnlyOneLegIsCancelled()
    {
        var orderProvider = new OrderProvider();
        var comboOrders = CreateComboLimitOrderGroup(orderProvider, limitPrice: 1.5m);

        using var brokerage = new RecordingBrokerage(orderProvider);

        Assert.IsTrue(brokerage.CancelOrder(comboOrders[0]));

        CollectionAssert.AreEqual(new[] { BrokerageOrderId }, brokerage.Cancels);
    }

    /// <summary>
    /// A replace with unchanged values gets no stream frame, so its pending update flag must not swallow a later cancel.
    /// </summary>
    [Test]
    public void CancelsAfterARepeatedUpdateWithoutStreamFrame()
    {
        var orderProvider = new OrderProvider();
        var limitOrder = new LimitOrder(Symbol.Create("AAPL", SecurityType.Equity, Market.USA), 1, 100m, DateTime.UtcNow)
        {
            Status = OrderStatus.Submitted
        };
        limitOrder.BrokerId.Add(BrokerageOrderId);
        orderProvider.Add(limitOrder);

        using var brokerage = new RecordingBrokerage(orderProvider);

        var orderEvents = new List<OrderEvent>();
        brokerage.OrdersStatusChanged += (_, events) => orderEvents.AddRange(events);
        brokerage.HandleTradeStationMessage(@"{ ""StreamStatus"": ""EndSnapshot"" }");

        // What UpdateOrder leaves behind after a PUT with unchanged values, which gets no stream frame to clear it
        brokerage.MarkUpdateSubmitted(BrokerageOrderId);
        Assert.IsTrue(brokerage.CancelOrder(limitOrder));

        brokerage.HandleTradeStationMessage($$"""
            {
                "AccountID": "SIM2784990M",
                "OrderID": "{{BrokerageOrderId}}",
                "OrderType": "Limit",
                "LimitPrice": "100",
                "Status": "OUT",
                "StatusDescription": "UROut",
                "ClosedDateTime": "2026-09-29T14:16:58Z",
                "Legs": [{ "BuyOrSell": "Buy", "QuantityOrdered": "1", "ExecQuantity": "0", "Symbol": "AAPL", "AssetType": "STOCK" }]
            }
            """);

        Assert.IsTrue(orderEvents.Any(orderEvent => orderEvent.OrderId == limitOrder.Id && orderEvent.Status == OrderStatus.Canceled));
    }

    /// <summary>
    /// An unmapped GOOG's option is sent as the mapped one's contract: each leg's fill goes to the order submitted as its contract,
    /// after an order or history request formats the unmapped symbol, and for a leg on the unmapped symbol.
    /// </summary>
    [TestCase(false)]
    [TestCase(true)]
    public void BooksEachComboLegFillOnTheOrderSubmittedAsItsContract(bool unmappedLeg)
    {
        var orderProvider = new OrderProvider();
        var legs = new[] { CreateGoogCall(290m, mapped: !unmappedLeg), CreateGoogCall(300m, mapped: true) };
        var groupOrderManager = new GroupOrderManager(1, legCount: 2, quantity: 2, limitPrice: 1.5m);
        var comboOrders = legs.Select((symbol, i) =>
        {
            var comboOrder = new ComboLimitOrder(symbol, (i == 0 ? 1m : -1m).GetOrderLegGroupQuantity(groupOrderManager), 1.5m, DateTime.UtcNow, groupOrderManager)
            {
                Status = OrderStatus.Submitted
            };
            comboOrder.BrokerId.Add(BrokerageOrderId);
            orderProvider.Add(comboOrder);
            groupOrderManager.OrderIds.Add(comboOrder.Id);
            return comboOrder;
        }).ToList();

        using var brokerage = new RecordingBrokerage(orderProvider);
        if (!unmappedLeg)
        {
            Assert.AreEqual("GOOG 270319C290", brokerage.GetBrokerageSymbol(CreateGoogCall(290m, mapped: false)));
        }

        var orderEvents = new List<OrderEvent>();
        brokerage.OrdersStatusChanged += (_, events) => orderEvents.AddRange(events);
        brokerage.HandleTradeStationMessage(@"{ ""StreamStatus"": ""EndSnapshot"" }");
        brokerage.HandleTradeStationMessage($$"""
            {
                "AccountID": "SIM2784990M",
                "OrderID": "{{BrokerageOrderId}}",
                "OrderType": "Limit",
                "LimitPrice": "1.5",
                "Status": "FPR",
                "StatusDescription": "Partial Fill (Alive)",
                "Legs": [
                    { "BuyOrSell": "Buy", "QuantityOrdered": "2", "ExecQuantity": "1", "ExecutionPrice": "10", "QuantityRemaining": "1", "Symbol": "GOOG 270319C290", "AssetType": "STOCKOPTION", "ExpirationDate": "2027-03-19T00:00:00Z" },
                    { "BuyOrSell": "Sell", "QuantityOrdered": "2", "ExecQuantity": "1", "ExecutionPrice": "8.5", "QuantityRemaining": "1", "Symbol": "GOOG 270319C300", "AssetType": "STOCKOPTION", "ExpirationDate": "2027-03-19T00:00:00Z" }
                ]
            }
            """);

        var fills = orderEvents.Where(orderEvent => orderEvent.Status == OrderStatus.PartiallyFilled).ToList();
        Assert.AreEqual(2, fills.Count);
        Assert.AreEqual(1, fills.Single(fill => fill.OrderId == comboOrders[0].Id).FillQuantity);
        Assert.AreEqual(-1, fills.Single(fill => fill.OrderId == comboOrders[1].Id).FillQuantity);
    }

    /// <summary>
    /// A subscription keeps its quotes when an order or history request formats an unmapped GOOG's option of the same terms,
    /// and when that symbol is subscribed and unsubscribed too.
    /// </summary>
    [Test]
    public void SubscribedQuotesKeepTheirSymbolWhenAnotherSymbolOfTheContractIsUsed()
    {
        var mapped = CreateGoogCall(290m, mapped: true);
        var unmapped = CreateGoogCall(290m, mapped: false);
        using var brokerage = new RecordingBrokerage(new OrderProvider());
        var mappedConfig = CreateQuoteTickConfig(mapped);
        var unmappedConfig = CreateQuoteTickConfig(unmapped);

        var mappedQuotes = brokerage.Subscribe(mappedConfig, (_, _) => { });
        try
        {
            brokerage.GetBrokerageSymbol(unmapped);
            brokerage.Subscribe(unmappedConfig, (_, _) => { });
            brokerage.Unsubscribe(unmappedConfig);
            brokerage.HandleQuoteEvents(JsonConvert.DeserializeObject<Quote>(
                @"{ ""Symbol"": ""GOOG 270319C290"", ""Bid"": ""10"", ""BidSize"": ""1"", ""Ask"": ""10.5"", ""AskSize"": ""2"", ""MarketFlags"": { ""IsDelayed"": false } }"));

            Assert.IsTrue(mappedQuotes.MoveNext());
            Assert.IsNotNull(mappedQuotes.Current, "the subscribed symbol lost its quotes");
            Assert.AreEqual(mapped, mappedQuotes.Current.Symbol);
        }
        finally
        {
            brokerage.Unsubscribe(mappedConfig);
        }
    }

    private static Symbol CreateGoogCall(decimal strike, bool mapped)
    {
        var underlying = mapped
            ? Symbol.Create("GOOG", SecurityType.Equity, Market.USA)
            : new Symbol(SecurityIdentifier.GenerateEquity("GOOG", Market.USA, mapSymbol: false), "GOOG");
        return Symbol.CreateOption(underlying, Market.USA, OptionStyle.American, OptionRight.Call, strike, new DateTime(2027, 3, 19));
    }

    private static SubscriptionDataConfig CreateQuoteTickConfig(Symbol symbol)
    {
        return new SubscriptionDataConfig(typeof(Tick), symbol, Resolution.Tick, TimeZones.NewYork, TimeZones.NewYork, false, false, false, tickType: TickType.Quote);
    }

    /// <summary>
    /// Builds a two leg combo limit order group, registering every leg with the order provider the way Lean does.
    /// </summary>
    /// <param name="orderProvider">The order provider the legs are registered with.</param>
    /// <param name="limitPrice">The initial limit price of the group.</param>
    /// <returns>The legs of the group.</returns>
    private static List<ComboLimitOrder> CreateComboLimitOrderGroup(OrderProvider orderProvider, decimal limitPrice)
    {
        var underlying = Symbol.Create("AAPL", SecurityType.Equity, Market.USA);
        var expiry = new DateTime(2026, 9, 18);
        (Symbol Symbol, decimal Ratio)[] legs =
        [
            (Symbol.CreateOption(underlying, Market.USA, SecurityType.Option.DefaultOptionStyle(), OptionRight.Call, 220m, expiry), -1m),
            (Symbol.CreateOption(underlying, Market.USA, SecurityType.Option.DefaultOptionStyle(), OptionRight.Call, 230m, expiry), 1m)
        ];

        var groupOrderManager = new GroupOrderManager(1, legCount: legs.Length, quantity: 8, limitPrice: limitPrice);

        List<ComboLimitOrder> comboOrders = [];
        foreach (var (symbol, ratio) in legs)
        {
            var comboOrder = new ComboLimitOrder(symbol, ratio.GetOrderLegGroupQuantity(groupOrderManager), limitPrice, DateTime.UtcNow, groupOrderManager)
            {
                Status = OrderStatus.Submitted
            };
            comboOrder.BrokerId.Add(BrokerageOrderId);
            orderProvider.Add(comboOrder);
            groupOrderManager.OrderIds.Add(comboOrder.Id);
            comboOrders.Add(comboOrder);
        }

        return comboOrders;
    }

    /// <summary>
    /// Records the cancel requests instead of sending them to TradeStation.
    /// </summary>
    private class RecordingBrokerage(IOrderProvider orderProvider)
        : TradeStationBrokerageTest("client-id", "client-secret", "https://api.test", "http://localhost", string.Empty, "refresh-token", "Margin",
            orderProvider, securityProvider: null)
    {
        public List<string> Cancels { get; } = [];

        public void MarkUpdateSubmitted(string brokerageOrderId) => _updateSubmittedResponseResultByBrokerageID[brokerageOrderId] = true;

        /// <summary>
        /// Formats the symbol as an order or a history request does
        /// </summary>
        public string GetBrokerageSymbol(Symbol symbol)
        {
            var symbolMapper = (TradeStationSymbolMapper)typeof(TradeStationBrokerage).GetField("_symbolMapper", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(this);
            return symbolMapper.GetBrokerageSymbol(symbol);
        }

        protected override bool CancelBrokerageOrder(string brokerageOrderId)
        {
            Cancels.Add(brokerageOrderId);
            return true;
        }
    }
}
