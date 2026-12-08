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
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using Newtonsoft.Json;
using NUnit.Framework;
using Newtonsoft.Json.Linq;
using System.Threading;
using QuantConnect.Data;
using QuantConnect.Tests;
using QuantConnect.Orders;
using QuantConnect.Logging;
using System.Globalization;
using QuantConnect.Securities;
using System.Threading.Tasks;
using QuantConnect.Data.Market;
using System.Collections.Generic;
using QuantConnect.Configuration;
using QuantConnect.Tests.Brokerages;
using QuantConnect.Securities.Future;
using QuantConnect.Algorithm.CSharp;
using QuantConnect.Orders.TimeInForces;
using QuantConnect.Brokerages.TradeStation.Api;
using QuantConnect.Brokerages.TradeStation.Models;
using QuantConnect.Brokerages.TradeStation.Models.Enums;
using QuantConnect.Brokerages.TradeStation.Models.Interfaces;

namespace QuantConnect.Brokerages.TradeStation.Tests
{
    [TestFixture]
    public class TradeStationBrokerageAdditionalTests
    {
        [Test]
        public void DeserializeBalancesErrorResponse()
        {
            string jsonResponse = @"{
                ""Balances"": [ ],
                ""Errors"": [ 
                    { ""AccountID"": ""123456782C"",
                      ""Error"": ""Forbidden"",
                      ""Message"": ""Request not supported for account type.""
                    }
             ]}";

            var res = JsonConvert.DeserializeObject<TradeStationBalance>(jsonResponse);

            Assert.IsNotNull(res);
            Assert.Greater(res.Errors.Count(), 0);
            Assert.That(res.Errors.First().AccountID, Is.EqualTo("123456782C"));
            Assert.That(res.Errors.First().Error, Is.EqualTo("Forbidden"));
            Assert.That(res.Errors.First().Message, Is.EqualTo("Request not supported for account type."));
        }

        [Test]
        public void DeserializeBarsErrorResponse()
        {
            var jsonResponse = @"{
                ""Error"": ""Failed"",
                ""Message"": ""Not entitled to data for this symbol""
            }";

            var res = JsonConvert.DeserializeObject<TradeStationBars>(jsonResponse);

            Assert.IsNull(res.Bars);
            Assert.That(res.Error, Is.EqualTo("Failed"));
            Assert.That(res.Message, Is.EqualTo("Not entitled to data for this symbol"));
        }

        [Test]
        public void DeserializeStreamQuoteErrorFrame()
        {
            // The streaming quotes endpoint reports a per symbol failure as a regular frame carrying
            // only the symbol and the error, and then stops sending data for that symbol.
            var jsonResponse = @"{
                ""Symbol"": ""VXMQ26"",
                ""Error"": ""FAILED, NOT ENTITLED""
            }";

            var res = JsonConvert.DeserializeObject<Quote>(jsonResponse);

            Assert.That(res.Symbol, Is.EqualTo("VXMQ26"));
            Assert.That(res.Error, Is.EqualTo("FAILED, NOT ENTITLED"));
            Assert.IsNull(res.Bid);
            Assert.IsNull(res.Ask);
            Assert.IsNull(res.Last);
        }

        // no entitlement and unknown symbol are permanent: the data will never arrive, so they are fatal
        [TestCase("VXMQ26", "FAILED, NOT ENTITLED", BrokerageMessageType.Error)]
        [TestCase("VXMQ26", "FAILED, EX_NOT_ENTITLED", BrokerageMessageType.Error)]
        [TestCase("BADSYMBOL", "FAILED, EX_INVALID_SYMBOL", BrokerageMessageType.Error)]
        // anything else, such as the bare FAILED sent on a transient quote server failure, must not stop the algorithm
        [TestCase("UGL", "FAILED", BrokerageMessageType.Warning)]
        [TestCase("VXX", "Some undocumented error", BrokerageMessageType.Warning)]
        public void StreamQuoteErrorFrameRaisesBrokerageMessageOncePerSymbol(string symbol, string error, BrokerageMessageType expectedMessageType)
        {
            using var brokerage = TestSetup.CreateBrokerage(null, null);

            var messages = new List<BrokerageMessageEvent>();
            brokerage.Message += (_, message) => messages.Add(message);

            var errorQuote = new Quote { Symbol = symbol, Error = error };

            brokerage.HandleQuoteEvents(errorQuote);
            // the stream is re-established on reconnection: the same failing symbol must not spam the user
            brokerage.HandleQuoteEvents(errorQuote);

            Assert.That(messages.Count, Is.EqualTo(1));
            Assert.That(messages[0].Type, Is.EqualTo(expectedMessageType));
            Assert.That(messages[0].Message, Is.EqualTo($"{error} for this symbol: {symbol}"));
        }

        // VENG is a delisted OTC stock: logs the raw quote frames TradeStation streams for it
        [TestCase("VENG")]
        public async Task StreamQuotesRawJson(string ticker)
        {
            using var httpClient = new HttpClientRetryWrapper(Config.Get("trade-station-api-url"), Config.Get("trade-station-client-id"),
                Config.Get("trade-station-client-secret"), Config.Get("trade-station-authorization-code"), Config.Get("trade-station-redirect-url"),
                Config.Get("trade-station-refresh-token"));
            using var cancellationTokenSource = new CancellationTokenSource(TimeSpan.FromSeconds(10));

            var frames = new List<string>();
            try
            {
                using var response = await httpClient.GetStreamAsync($"/v3/marketdata/stream/quotes/{ticker}", cancellationTokenSource.Token);
                using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(cancellationTokenSource.Token));
                string frame;
                while ((frame = await reader.ReadLineAsync(cancellationTokenSource.Token)) != null)
                {
                    Log.Trace($"{nameof(StreamQuotesRawJson)}: {frame}");
                    frames.Add(frame);
                }
            }
            catch (OperationCanceledException)
            {
                // the quote stream stays open until it is canceled
            }

            Assert.IsNotEmpty(frames);
        }

        [TestCase("FORA")]
        public void GetSymbolExchangesThrowsOnUnknownSymbol(string symbol)
        {
            var exception = Assert.Throws<Exception>(() => CreateTradeStationApiClient().GetSymbolExchanges(symbol));
            Log.Trace($"{nameof(GetSymbolExchangesThrowsOnUnknownSymbol)}: {exception.Message}");
        }

        // The SIM account streams every symbol delayed: VENG is a delisted OTC stock, AAPL is listed on NASDAQ
        [TestCase("VENG", BrokerageMessageType.Warning)]
        [TestCase("AAPL", BrokerageMessageType.Error)]
        public void DelayedStreamingDataRaisesWarningOnlyForOtcSymbol(string ticker, BrokerageMessageType expectedMessageType)
        {
            using var brokerage = TestSetup.CreateBrokerage(null, null);

            using var delayDetected = new ManualResetEventSlim();
            var messages = new List<BrokerageMessageEvent>();
            brokerage.Message += (_, message) =>
            {
                Log.Trace($"{nameof(DelayedStreamingDataRaisesWarningOnlyForOtcSymbol)}: {message}");
                messages.Add(message);
                if (message.Code == "DelayStreamingData")
                {
                    delayDetected.Set();
                }
            };

            var symbol = Symbol.Create(ticker, SecurityType.Equity, Market.USA);
            var config = new SubscriptionDataConfig(typeof(Tick), symbol, Resolution.Tick, TimeZones.NewYork, TimeZones.NewYork,
                fillForward: false, extendedHours: true, isInternalFeed: false, tickType: TickType.Quote);

            brokerage.Subscribe(config, (_, _) => { });
            // the stream opens after a short batching delay, its first quote carries the delayed flag
            Assert.IsTrue(delayDetected.Wait(TimeSpan.FromSeconds(30)));
            brokerage.Unsubscribe(config);

            Assert.That(messages.Single(message => message.Code == "DelayStreamingData").Type, Is.EqualTo(expectedMessageType));
        }

        [TestCase(@"{ ""Orders"":[ { ""Legs"": [ { ""BuyOrSell"": ""BUY"" } ] } ],""Errors"":[] }", TradeStationTradeActionType.Buy)]
        [TestCase(@"{ ""Orders"":[ { ""Legs"": [ { ""BuyOrSell"": ""Buy"" } ] } ],""Errors"":[] }", TradeStationTradeActionType.Buy)]
        [TestCase(@"{ ""Orders"":[ { ""Legs"": [ { ""BuyOrSell"": ""SELL"" } ] } ],""Errors"":[] }", TradeStationTradeActionType.Sell)]
        [TestCase(@"{ ""Orders"":[ { ""Legs"": [ { ""BuyOrSell"": ""Sell"" } ] } ],""Errors"":[] }", TradeStationTradeActionType.Sell)]
        [TestCase(@"{ ""Orders"":[ { ""Legs"": [ { ""BuyOrSell"": ""BUYTOCOVER"" } ] } ],""Errors"":[] }", TradeStationTradeActionType.BuyToCover)]
        [TestCase(@"{ ""Orders"":[ { ""Legs"": [ { ""BuyOrSell"": ""BuyToCover"" } ] } ],""Errors"":[] }", TradeStationTradeActionType.BuyToCover)]
        public void DeserializeTradeStationTradeActionType(string json, TradeStationTradeActionType expectedActionType)
        {
            var result = JsonConvert.DeserializeObject<TradeStationOrderResponse>(json);
            var actualActionType = result.Orders.First().Legs.First().BuyOrSell;
            Assert.That(actualActionType, Is.EqualTo(expectedActionType));
        }

        [TestCase("de-DE", 1.25, false, @"{""Amount"":""1.25"",""Percent"":null}")]
        [TestCase("de-DE", 0.0125, true, @"{""Amount"":null,""Percent"":""1.2500""}")]
        [TestCase("uk-UA", 1.25, false, @"{""Amount"":""1.25"",""Percent"":null}")]
        [TestCase("uk-UA", 0.0125, true, @"{""Amount"":null,""Percent"":""1.2500""}")]
        public void SerializeTrailingStopUsesInvariantCulture(string cultureName, decimal amount, bool asPercentage, string expectedJson)
        {
            var previousCulture = Thread.CurrentThread.CurrentCulture;
            Thread.CurrentThread.CurrentCulture = new CultureInfo(cultureName);
            try
            {
                var json = JsonConvert.SerializeObject(new TrailingStop(amount, asPercentage));

                Assert.That(json, Is.EqualTo(expectedJson));
            }
            finally
            {
                Thread.CurrentThread.CurrentCulture = previousCulture;
            }
        }

        [TestCase("de-DE", @"{""Amount"":""1.25"",""Percent"":null}", 1.25, false)]
        [TestCase("de-DE", @"{""Amount"":null,""Percent"":""1.25""}", 0.0125, true)]
        [TestCase("uk-UA", @"{""Amount"":""1.25"",""Percent"":null}", 1.25, false)]
        [TestCase("uk-UA", @"{""Amount"":null,""Percent"":""1.25""}", 0.0125, true)]
        public void DeserializeTrailingStopUsesInvariantCulture(string cultureName, string json, decimal expectedAmount, bool expectedAsPercentage)
        {
            var previousCulture = Thread.CurrentThread.CurrentCulture;
            Thread.CurrentThread.CurrentCulture = new CultureInfo(cultureName);
            try
            {
                var trailingStop = JsonConvert.DeserializeObject<TrailingStop>(json);

                Assert.That(trailingStop.TryGetValue(out var amount, out var asPercentage), Is.True);
                Assert.That(amount, Is.EqualTo(expectedAmount));
                Assert.That(asPercentage, Is.EqualTo(expectedAsPercentage));
            }
            finally
            {
                Thread.CurrentThread.CurrentCulture = previousCulture;
            }
        }

        private static IEnumerable<TestCaseData> GetBrokeragePriceTestCases()
        {
            // Equity: pass-through (magnifier = 1, no API call)
            yield return new TestCaseData(Symbols.AAPL, 195.50m, 195.50m);

            // Futures with CSV PriceMagnifier = 100 (no API call needed)
            var zcExpiry = new DateTime(2026, 07, 14);
            var zc = Symbol.CreateFuture(Futures.Grains.Corn, Market.CBOT, zcExpiry);
            yield return new TestCaseData(zc, 4.6300m, 463.00m);

            var zwExpiry = new DateTime(2026, 07, 14);
            var zw = Symbol.CreateFuture(Futures.Grains.Wheat, Market.CBOT, zwExpiry);
            yield return new TestCaseData(zw, 5.5500m, 555.00m);

            var mirExpiry = new DateTime(2026, 03, 16);
            var mir = Symbol.CreateFuture(Futures.Currencies.MicroINRUSD, Market.CME, mirExpiry);
            yield return new TestCaseData(mir, 0.011800m, 1.1800m);

            // Futures where magnifier is discovered via live TS API
            var jpyExpiry = new DateTime(2026, 06, 15);
            var jpy = Symbol.CreateFuture(Futures.Currencies.JPY, Market.CME, jpyExpiry);
            yield return new TestCaseData(jpy, 0.006300m, 0.6300m);

            var j7Expiry = new DateTime(2026, 06, 15);
            var j7 = Symbol.CreateFuture(Futures.Currencies.JapaneseYenEmini, Market.CME, j7Expiry);
            yield return new TestCaseData(j7, 0.006300m, 0.6300m);

            var mjyExpiry = new DateTime(2026, 06, 15);
            var mjy = Symbol.CreateFuture(Futures.Currencies.MicroJPY, Market.CME, mjyExpiry);
            yield return new TestCaseData(mjy, 0.006300m, 0.6300m);

            var enyExpiry = new DateTime(2026, 06, 15);
            var eny = Symbol.CreateFuture(Futures.Indices.Nikkei225YenEMini, Market.CME, enyExpiry);
            yield return new TestCaseData(eny, 385.00m, 38500.00m);

            var e7Expiry = new DateTime(2026, 06, 15);
            var e7 = Symbol.CreateFuture(Futures.Currencies.EuroFXEmini, Market.CME, e7Expiry);
            yield return new TestCaseData(e7, 1.0800m, 1.0800m);

            var niyExpiry = new DateTime(2026, 06, 15);
            var niy = Symbol.CreateFuture(Futures.Indices.Nikkei225YenCME, Market.CME, niyExpiry);
            yield return new TestCaseData(niy, 38500.00m, 38500.00m);
        }

        [TestCaseSource(nameof(GetBrokeragePriceTestCases))]
        public void GetBrokeragePrice(Symbol symbol, decimal leanPrice, decimal expectedBrokeragePrice)
        {
            var apiClient = CreateTradeStationApiClient();
            var priceMapper = new PriceMapper();

            var actual = priceMapper.GetBrokeragePrice(symbol, leanPrice);

            Assert.AreEqual(expectedBrokeragePrice, actual);
        }

        private static IEnumerable<TestCaseData> GetLeanPriceTestCases()
        {
            // Equity: pass-through (magnifier = 1, no API call)
            yield return new TestCaseData(Symbols.AAPL, 195.50m, 195.50m);

            // Futures with CSV PriceMagnifier = 100 (no API call needed)
            var zcExpiry = new DateTime(2026, 07, 14);
            var zc = Symbol.CreateFuture(Futures.Grains.Corn, Market.CBOT, zcExpiry);
            yield return new TestCaseData(zc, 463.00m, 4.6300m);

            var zwExpiry = new DateTime(2026, 07, 14);
            var zw = Symbol.CreateFuture(Futures.Grains.Wheat, Market.CBOT, zwExpiry);
            yield return new TestCaseData(zw, 555.00m, 5.5500m);

            var mirExpiry = new DateTime(2026, 03, 16);
            var mir = Symbol.CreateFuture(Futures.Currencies.MicroINRUSD, Market.CME, mirExpiry);
            yield return new TestCaseData(mir, 1.1800m, 0.011800m);

            // Futures where magnifier is discovered via live TS API
            var jpyExpiry = new DateTime(2026, 06, 15);
            var jpy = Symbol.CreateFuture(Futures.Currencies.JPY, Market.CME, jpyExpiry);
            yield return new TestCaseData(jpy, 0.6300m, 0.006300m);

            var j7Expiry = new DateTime(2026, 06, 15);
            var j7 = Symbol.CreateFuture(Futures.Currencies.JapaneseYenEmini, Market.CME, j7Expiry);
            yield return new TestCaseData(j7, 0.6300m, 0.006300m);

            var mjyExpiry = new DateTime(2026, 06, 15);
            var mjy = Symbol.CreateFuture(Futures.Currencies.MicroJPY, Market.CME, mjyExpiry);
            yield return new TestCaseData(mjy, 0.6300m, 0.006300m);

            var enyExpiry = new DateTime(2026, 06, 15);
            var eny = Symbol.CreateFuture(Futures.Indices.Nikkei225YenEMini, Market.CME, enyExpiry);
            yield return new TestCaseData(eny, 38500.00m, 385.00m);

            var e7Expiry = new DateTime(2026, 06, 15);
            var e7 = Symbol.CreateFuture(Futures.Currencies.EuroFXEmini, Market.CME, e7Expiry);
            yield return new TestCaseData(e7, 1.0800m, 1.0800m);

            var niyExpiry = new DateTime(2026, 06, 15);
            var niy = Symbol.CreateFuture(Futures.Indices.Nikkei225YenCME, Market.CME, niyExpiry);
            yield return new TestCaseData(niy, 38500.00m, 38500.00m);
        }

        [TestCaseSource(nameof(GetLeanPriceTestCases))]
        public void GetLeanPrice(Symbol symbol, decimal brokeragePrice, decimal expectedLeanPrice)
        {
            var apiClient = CreateTradeStationApiClient();
            var priceMapper = new PriceMapper();

            var actual = priceMapper.GetLeanPrice(symbol, brokeragePrice);

            Assert.AreEqual(expectedLeanPrice, actual);
        }

        [Test]
        public void GetTradeStationAccountsBalance()
        {
            var tradeStationApiClient = CreateTradeStationApiClient();

            var accountBalances = tradeStationApiClient.GetAccountBalance().SynchronouslyAwaitTaskResult();

            Assert.Greater(accountBalances.Balances.Count(), 0);
            Assert.That(accountBalances.Errors.Count(), Is.EqualTo(0));
        }

        [Test]
        public void GetTradeStationPositions()
        {
            var tradeStationApiClient = CreateTradeStationApiClient();
            var accountBalances = tradeStationApiClient.GetAccountPositions().SynchronouslyAwaitTaskResult();

            Assert.IsNotNull(accountBalances);
            Assert.GreaterOrEqual(accountBalances.Positions.Count(), 0);
        }

        [Test]
        public async Task GetOrders()
        {
            var ticker = "INTL";
            var orderDirection = TradeStationTradeActionType.Buy.ToString().ToUpper();
            var orderQuantity = 1m;
            var tradeStationApiClient = CreateTradeStationApiClient();

            var quoteLastPrice = (await tradeStationApiClient.GetQuoteSnapshot(ticker)).Quotes.Single().Last.Value;

            var orderResponse = await tradeStationApiClient.PlaceOrder(
                Orders.OrderType.Limit,
                Orders.TimeInForce.GoodTilCanceled,
                orderQuantity,
                orderDirection,
                ticker,
                limitPrice: Math.Round(quoteLastPrice - 0.5m, 2));

            Assert.IsNotNull(orderResponse);
            Assert.IsNull(orderResponse.Errors);
            Assert.IsNotEmpty(orderResponse.Orders.First().OrderID);

            var orders = await tradeStationApiClient.GetOrders();

            Assert.IsNotNull(orders);
            var order = orders.Orders.First();
            Assert.IsInstanceOf<TradeStationOrderStatusType>(order.Status);
            Assert.IsInstanceOf<TradeStationOrderType>(order.OrderType);
            Assert.IsInstanceOf<TradeStationAssetType>(order.Legs.First().AssetType);
            Assert.IsInstanceOf<TradeStationOptionType>(order.Legs.First().OptionType);
            Assert.That(order.OpenedDateTime, Is.Not.EqualTo(default(DateTime)));

            var cancelResponse = await tradeStationApiClient.CancelOrder(orderResponse.Orders.First().OrderID);
            Assert.IsTrue(cancelResponse);
        }

        [Test]
        public async Task CancelOrder()
        {
            var tradeStationApiClient = CreateTradeStationApiClient();

            var result = await tradeStationApiClient.CancelOrder("833286672");

            Assert.IsNotNull(result);
        }

        [Test]
        public void GetSignInUrl()
        {
            var clientId = Config.Get("trade-station-client-id");
            var clientSecret = Config.Get("trade-station-client-secret");
            var apiUrl = Config.Get("trade-station-api-url");
            var redirectUrl = Config.Get("trade-station-redirect-url");

            var tradeStationApiClient = new TradeStationApiClient(clientId, clientSecret, apiUrl, TradeStationAccountType.Margin,
                string.Empty, redirectUrl, string.Empty, messageReceived: null);

            var signInUrl = tradeStationApiClient.GetSignInUrl();
            Assert.IsNotNull(signInUrl);
            Assert.IsNotEmpty(signInUrl);
            Log.Trace($"{nameof(TradeStationBrokerageAdditionalTests)}.{nameof(GetSignInUrl)}: SignInUrl: {signInUrl}");
        }

        [TestCase("AAPL")]
        public async Task GetQuoteSnapshot(string ticker)
        {
            var tradeStationApiClient = CreateTradeStationApiClient();

            var quoteSnapshot = await tradeStationApiClient.GetQuoteSnapshot(ticker);

            Assert.IsNotNull(quoteSnapshot);
            Assert.Greater(quoteSnapshot.Quotes.Count(), 0);
            Assert.Greater(quoteSnapshot.Quotes.First().Ask, 0);
            Assert.Greater(quoteSnapshot.Quotes.First().AskSize, 0);
            Assert.Greater(quoteSnapshot.Quotes.First().Bid, 0);
            Assert.Greater(quoteSnapshot.Quotes.First().BidSize, 0);
        }

        /// <summary>
        /// Walks every Lean futures root in <see cref="SymbolPropertiesDatabase"/> for the configured markets,
        /// builds the front-month brokerage symbol via <see cref="TradeStationSymbolMapper"/>, fetches the TS
        /// last price, and prints a markdown audit row. Lean Universe Price is read from the latest universe file
        /// when one exists; otherwise it's left blank. Output goes to the test log — copy into
        /// lean-vs-tradestation-price-comparison.md.
        /// </summary>
        [Test, Explicit("Hits the live TradeStation API; run on demand to refresh the price-scale audit table.")]
        public async Task GenerateLeanVsTradeStationPriceTable()
        {
            var spdb = SymbolPropertiesDatabase.FromDataFolder();
            var symbolMapper = new TradeStationSymbolMapper();
            var apiClient = CreateTradeStationApiClient();
            var dataFolder = Globals.DataFolder;

            // Markets we expect TradeStation to support. Add/remove as needed.
            var markets = new[] { Market.CFE, Market.CBOT, Market.CME, Market.COMEX, Market.ICE, Market.NYMEX };

            Log.Trace("Match column legend:");
            Log.Trace("- ✅ Lean × magnifier matches TS last price within 5%");
            Log.Trace("- ❌ prices disagree by more than 5% — magnifier or root mapping likely wrong");
            Log.Trace("- ⚠️ TS rejected the brokerage symbol (FAILED, INVALID SYMBOL)");
            Log.Trace("- 🔒 TS account is not entitled for this product (FAILED, NOT ENTITLED)");
            Log.Trace("- ⚙️ Lean universe price missing for this root — nothing to compare against");
            Log.Trace("");
            Log.Trace("| Market | Lean | Magnifier | Lean Universe Price | TS | TS Last | Match |");
            Log.Trace("| ------ | ---- | --------- | ------------------- | -- | ------- | ----- |");

            foreach (var market in markets)
            {
                foreach (var leanRoot in spdb.GetSymbolPropertiesList(market, SecurityType.Future).Select(x => x.Key.Symbol))
                {
                    var (magnifierLabel, leanOpenLabel, brokerageSymbolLabel, tsLastLabel, matchLabel) = ("-", "", leanRoot, "", "");
                    decimal? leanOpen = null;
                    int? universeYear = null;
                    int? universeMonth = null;

                    try
                    {
                        // Optional: pull the front-month open from the latest universe file when present.
                        var rootDir = Path.Combine(dataFolder, "future", market, "universes", leanRoot.ToLowerInvariant());
                        if (Directory.Exists(rootDir))
                        {
                            var latestFile = Directory.EnumerateFiles(rootDir, "*.csv").OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
                            var firstDataLine = latestFile != null
                                ? File.ReadAllLines(latestFile).Skip(1).FirstOrDefault(l => !string.IsNullOrWhiteSpace(l))
                                : null;

                            if (firstDataLine != null)
                            {
                                var parts = firstDataLine.Split(',');
                                var yyyymm = parts[0];
                                if (yyyymm.Length == 6 && int.TryParse(yyyymm.Substring(0, 4), out var y) && int.TryParse(yyyymm.Substring(4, 2), out var m))
                                {
                                    universeYear = y;
                                    universeMonth = m;
                                }
                                if (decimal.TryParse(parts[1], NumberStyles.Any, CultureInfo.InvariantCulture, out var open))
                                {
                                    leanOpen = open;
                                    leanOpenLabel = open.ToString(CultureInfo.InvariantCulture);
                                }
                            }
                        }

                        // Resolve front-month expiry: prefer the universe YYYYMM; fall back to the next expiry from today.
                        var canonical = Symbol.Create(leanRoot, SecurityType.Future, market);
                        var expirySeed = universeYear.HasValue
                            ? new DateTime(universeYear.Value, universeMonth.Value, 1)
                            : DateTime.UtcNow.Date;
                        DateTime expiry;
                        try
                        {
                            expiry = FuturesExpiryFunctions.FuturesExpiryFunction(canonical)(expirySeed);
                        }
                        catch
                        {
                            // No expiry function registered — last-day-of-month fallback so GenerateFutureTicker still works.
                            expiry = new DateTime(expirySeed.Year, expirySeed.Month, DateTime.DaysInMonth(expirySeed.Year, expirySeed.Month));
                        }

                        var symbol = Symbol.CreateFuture(leanRoot, market, expiry);
                        brokerageSymbolLabel = symbolMapper.GetBrokerageSymbol(symbol);

                        var props = spdb.GetSymbolProperties(market, symbol, SecurityType.Future, Currencies.USD);
                        var spdbMagnifier = props.PriceMagnifier > 1 ? props.PriceMagnifier : 1m;
                        magnifierLabel = props.PriceMagnifier > 1 ? props.PriceMagnifier.ToString(CultureInfo.InvariantCulture) : "-";

                        try
                        {
                            var snapshot = await apiClient.GetQuoteSnapshot(brokerageSymbolLabel);
                            var quote = snapshot.Quotes?.FirstOrDefault();
                            if (quote?.Last is decimal tsLast)
                            {
                                tsLastLabel = tsLast.ToString(CultureInfo.InvariantCulture);
                                if (leanOpen.HasValue)
                                {
                                    var expectedTs = leanOpen.Value * spdbMagnifier;
                                    var diffPct = tsLast == 0 ? 1m : Math.Abs(expectedTs - tsLast) / tsLast;
                                    matchLabel = diffPct < 0.05m ? "✅" : "❌";
                                }
                                else
                                {
                                    // TS quote ok but Lean has no universe price to compare against.
                                    matchLabel = "⚙️";
                                }
                            }
                            else if (snapshot.Errors?.FirstOrDefault().Error is { } err)
                            {
                                if (err.IndexOf("INVALID SYMBOL", StringComparison.OrdinalIgnoreCase) >= 0)
                                {
                                    matchLabel = "⚠️";
                                }
                                else if (err.IndexOf("NOT ENTITLED", StringComparison.OrdinalIgnoreCase) >= 0)
                                {
                                    matchLabel = "🔒";
                                }
                                else
                                {
                                    tsLastLabel = $"err: {err}";
                                }
                            }
                            else if (!leanOpen.HasValue)
                            {
                                // No quote, no Lean price — nothing to compare.
                                matchLabel = "⚙️";
                            }
                        }
                        catch (Exception ex)
                        {
                            tsLastLabel = $"ex: {ex.Message}";
                        }
                    }
                    catch (Exception ex)
                    {
                        tsLastLabel = $"ex: {ex.Message}";
                    }

                    Log.Trace($"| {market} | {leanRoot} | {magnifierLabel} | {leanOpenLabel} | {brokerageSymbolLabel} | {tsLastLabel} | {matchLabel} |");
                }
            }
        }

        [TestCase("AAPL,INTL,TSLA,NVDA", Description = "Equtities")]
        [TestCase("AAPL,ESZ24", Description = "Equity|Future")]
        [TestCase("AAPL 240719C215,AAPL 240719C220,AAPL 240719C225,SPY 240719C250,SPY 240719C255,SPY 240719C260", Description = "Option")]
        public async Task GetStreamMarketData(string entranceSymbol)
        {
            Log.Debug($"{nameof(GetStreamMarketData)}: Starting...");

            var cancellationTokenSource = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var locker = new object();
            var tradeStationApiClient = CreateTradeStationApiClient();

            var symbols = entranceSymbol.Split(',').ToDictionary(symbol => symbol, _ => 0);

            await foreach (var quote in tradeStationApiClient.StreamQuotes(symbols.Keys, cancellationTokenSource.Token))
            {
                Assert.IsNotNull(quote);

                Log.Debug($"{nameof(GetStreamMarketData)}.json: {quote}");

                lock (locker)
                {
                    symbols[quote.Symbol] += 1;
                }
            }
            Log.Debug($"{nameof(GetStreamMarketData)}.IsCancellationRequested: {cancellationTokenSource.IsCancellationRequested}");

            Assert.IsTrue(symbols.All((symbol) => symbol.Value > 0));
        }

        [TestCase(5, 1)]
        [TestCase(5, 100)]
        [TestCase(5, 200)]
        public async Task GetStreamQuotesRichRateLimit(int subscriptionTryCounter, int takeSymbolBeforeSubscriptionAmount)
        {
            Log.Debug($"{nameof(GetStreamQuotesRichRateLimit)}: Starting...");

            var locker = new object();
            var tradeStationApiClient = CreateTradeStationApiClient();

            var takeAmount = takeSymbolBeforeSubscriptionAmount;
            do
            {
                var symbols = StressSymbols.StockSymbols.Take(takeAmount).ToDictionary(symbol => symbol, _ => 0);
                takeAmount++;
                Log.Debug($"{nameof(GetStreamQuotesRichRateLimit)}: increase takeAmount = {takeAmount}");

                var cancellationTokenSource = new CancellationTokenSource(TimeSpan.FromSeconds(5));

                await foreach (var quote in tradeStationApiClient.StreamQuotes(symbols.Keys, cancellationTokenSource.Token))
                {
                    Assert.IsNotNull(quote);
                    Log.Debug($"{nameof(GetStreamQuotesRichRateLimit)}.json: {quote}");
                }
                Log.Debug($"{nameof(GetStreamQuotesRichRateLimit)}.IsCancellationRequested: {cancellationTokenSource.IsCancellationRequested}");
            } while (subscriptionTryCounter-- > 0);
        }

        [TestCase("AAPL")]
        public async Task GetOptionExpirations(string ticker)
        {
            var tradeStationApiClient = CreateTradeStationApiClient();

            await foreach (var optionContract in tradeStationApiClient.GetOptionExpirationsAndStrikes(ticker))
            {
                Assert.That(optionContract.expirationDate, Is.Not.EqualTo(default(DateTime)));
                Assert.Greater(optionContract.strikes.Count(), 0);
            }
        }

        [TestCase("AAPL", TradeStationUnitTimeIntervalType.Minute, "2024/06/18", "2024/07/18")]
        [TestCase("AAPL", TradeStationUnitTimeIntervalType.Hour, "2024/06/18", "2024/07/18")]
        [TestCase("AAPL", TradeStationUnitTimeIntervalType.Daily, "2024/06/18", "2024/07/18")]
        [TestCase("AAPL", TradeStationUnitTimeIntervalType.Minute, "2023/06/18", "2024/07/18")]
        [TestCase("AAPL", TradeStationUnitTimeIntervalType.Minute, "2024/02/12", "2024/03/23")]
        public async Task GetBars(string ticker, TradeStationUnitTimeIntervalType unitTime, DateTime startDate, DateTime endDate)
        {
            var tradeStationApiClient = CreateTradeStationApiClient();

            var bars = new List<TradeStationBar>();
            await foreach (var bar in tradeStationApiClient.GetBars(ticker, unitTime, startDate, endDate))
            {
                bars.Add(bar);
            }

            Assert.IsNotNull(bars);
            Assert.Greater(bars.Count, 0);

            AssertTimeIntervalBetweenDates(unitTime, bars[1].TimeStamp - bars[0].TimeStamp);
        }

        private static void AssertTimeIntervalBetweenDates(TradeStationUnitTimeIntervalType unitTime, TimeSpan differenceBetweenDates)
        {
            switch (unitTime)
            {
                case TradeStationUnitTimeIntervalType.Minute:
                    Assert.That(differenceBetweenDates, Is.EqualTo(Time.OneMinute));
                    break;
                case TradeStationUnitTimeIntervalType.Hour:
                    Assert.That(differenceBetweenDates, Is.EqualTo(Time.OneHour));
                    break;
                case TradeStationUnitTimeIntervalType.Daily:
                    Assert.That(differenceBetweenDates, Is.EqualTo(Time.OneDay));
                    break;
            }
        }

        [Test, Explicit("Pass the trade station account ID in the configuration explicitly.")]
        public void GetBrokerageCashBalanceByAccountId()
        {
            var clientId = Config.Get("trade-station-client-id");
            var clientSecret = Config.Get("trade-station-client-secret");
            var restApiUrl = Config.Get("trade-station-api-url");
            var accountType = Config.Get("trade-station-account-type");
            var refreshToken = Config.Get("trade-station-refresh-token");

            var accountId = Config.Get("trade-station-account-id");

            var brokerage = new TradeStationBrokerage(clientId, clientSecret, restApiUrl, string.Empty, string.Empty, refreshToken, accountType, null, null, accountId);

            var cashBalance = brokerage.GetCashBalance();

            Assert.IsNotEmpty(cashBalance);
            Assert.Greater(cashBalance[0].Amount, 0);
        }

        [TestCase(OrderType.Limit, "GoodTilCanceled", null, PlaceOrderDuration.GoodTillCanceled)]
        [TestCase(OrderType.Limit, "GoodTilCanceled", true, PlaceOrderDuration.GoodTillCanceledPlus)]
        [TestCase(OrderType.Limit, "GoodTilCanceled", false, PlaceOrderDuration.GoodTillCanceled)]
        [TestCase(OrderType.Limit, "Day", null, PlaceOrderDuration.Day)]
        [TestCase(OrderType.Limit, "Day", true, PlaceOrderDuration.DayPlus)]
        [TestCase(OrderType.Limit, "Day", false, PlaceOrderDuration.Day)]
        [TestCase(OrderType.Limit, "GoodTilDate", null, PlaceOrderDuration.GoodThroughDate)]
        [TestCase(OrderType.Limit, "GoodTilDate", true, PlaceOrderDuration.GoodThroughDatePlus)]
        [TestCase(OrderType.Limit, "GoodTilDate", false, PlaceOrderDuration.GoodThroughDate)]
        public void GetBrokerageTimeInForceByLeanTimeInForce(OrderType orderType, string timeInForceName, bool? outsideRegularTradingHours, PlaceOrderDuration expectedDuration)
        {
            var leanTimeInForce = default(Orders.TimeInForce);
            var orderExpiryTime = default(DateTime);
            switch (timeInForceName)
            {
                case "GoodTilCanceled":
                    leanTimeInForce = Orders.TimeInForce.GoodTilCanceled;
                    break;
                case "Day":
                    leanTimeInForce = Orders.TimeInForce.Day;
                    break;
                case "GoodTilDate":
                    orderExpiryTime = new DateTime(2025, 04, 29);
                    leanTimeInForce = Orders.TimeInForce.GoodTilDate(orderExpiryTime);
                    break;
                default:
                    throw new NotSupportedException($"{nameof(TradeStationBrokerageAdditionalTests)}.{nameof(GetBrokerageTimeInForceByLeanTimeInForce)}: The specified TimeInForce '{timeInForceName}' is not supported.");
            }

            var orderProperties = new OrderProperties() { TimeInForce = leanTimeInForce };
            if (outsideRegularTradingHours != null)
            {
                orderProperties = new TradeStationOrderProperties() { TimeInForce = orderProperties.TimeInForce, OutsideRegularTradingHours = outsideRegularTradingHours.Value };
            }

            var (actualDuration, actualExpiryDateTime) = TradeStationExtensions.GetBrokerageTimeInForce(leanTimeInForce, orderType, (orderProperties as TradeStationOrderProperties)?.OutsideRegularTradingHours ?? false);

            Assert.AreEqual(expectedDuration, actualDuration);

            if (timeInForceName.Equals("GoodTilDate", StringComparison.InvariantCultureIgnoreCase))
            {
                Assert.AreEqual(orderExpiryTime.ToIso8601Invariant(), actualExpiryDateTime);
            }
        }

        [TestCase(TradeStationDuration.DayPlus, true)]
        [TestCase(TradeStationDuration.Day, false)]
        [TestCase(TradeStationDuration.GoodTillCanceledPlus, true)]
        [TestCase(TradeStationDuration.GoodTillCanceled, false)]
        [TestCase(TradeStationDuration.GoodThroughDatePlus, true)]
        [TestCase(TradeStationDuration.GoodThroughDate, false)]
        public void GetLeanTimeInForceByBrokerageTimeInForce(TradeStationDuration brokerageDuration, bool expectedOutsideRegularTradingHours)
        {
            var goodTillDate = new DateTime(2025, 04, 29);
            var orderProperties = new TradeStationOrderProperties();
            Assert.True(orderProperties.GetLeanTimeInForce(brokerageDuration, goodTillDate));

            Assert.AreEqual(expectedOutsideRegularTradingHours, orderProperties.OutsideRegularTradingHours);

            switch (brokerageDuration)
            {
                case TradeStationDuration.Day:
                case TradeStationDuration.DayPlus:
                    Assert.That(orderProperties.TimeInForce, Is.TypeOf<DayTimeInForce>());
                    break;
                case TradeStationDuration.GoodTillCanceled:
                case TradeStationDuration.GoodTillCanceledPlus:
                    Assert.That(orderProperties.TimeInForce, Is.TypeOf<GoodTilCanceledTimeInForce>());
                    break;
                case TradeStationDuration.GoodThroughDate:
                case TradeStationDuration.GoodThroughDatePlus:
                    Assert.That(orderProperties.TimeInForce, Is.TypeOf<GoodTilDateTimeInForce>());
                    Assert.AreEqual(goodTillDate, (orderProperties.TimeInForce as GoodTilDateTimeInForce).Expiry);
                    break;
            }
        }

        [Test]
        public void CancelsOrderWhenStatusIsExpiredFromTradeStation()
        {
            var resetEvent = new AutoResetEvent(false);
            var orderProvider = new OrderProvider();
            var ts = TestSetup.CreateBrokerage(orderProvider, default);

            ts.OrdersStatusChanged += (_, orderEvents) =>
            {
                if (orderEvents[0].Status == OrderStatus.Canceled)
                {
                    resetEvent.Set();
                }
            };

            ts.Connect();

            var moo = new MarketOnCloseOrder(Symbols.AAPL, -75, DateTime.UtcNow)
            {
                Status = OrderStatus.Submitted
            };
            moo.BrokerId.Add("906146665");

            orderProvider.Add(moo);

            var json = @"{
                ""AccountID"": ""SIM2784990M"",
                ""ClosedDateTime"": ""2025-08-05T20:00:05Z"",
                ""CommissionFee"": ""0"",
                ""Currency"": ""USD"",
                ""Duration"": ""CLO"",
                ""FilledPrice"": ""0"",
                ""Legs"": [
                    {
                        ""AssetType"": ""STOCK"",
                        ""BuyOrSell"": ""SellShort"",
                        ""ExecQuantity"": ""0"",
                        ""OpenOrClose"": ""Open"",
                        ""QuantityOrdered"": ""75"",
                        ""QuantityRemaining"": ""0"",
                        ""Symbol"": ""AAPL""
                    }
                ],
                ""OpenedDateTime"": ""2025-08-05T14:34:00Z"",
                ""OrderID"": ""906146665"",
                ""OrderType"": ""Market"",
                ""PriceUsedForBuyingPower"": ""204.51"",
                ""Routing"": ""Intelligent"",
                ""Status"": ""EXP"",
                ""StatusDescription"": ""Expired"",
                ""UnbundledRouteFee"": ""0""
            }";

            ts.HandleTradeStationMessage(json);

            Assert.IsTrue(resetEvent.WaitOne(TimeSpan.FromSeconds(1)));
        }

        [TestCase(1d, 200d, 200d)]
        [TestCase(-1d, 200d, -200d)]
        [TestCase(-1d, -200d, 200d)]
        [TestCase(1d, -200d, -200d)]
        public void GetLimitPriceShouldGetExpected(decimal quantity, decimal limitPrice, decimal expectedLimitPrice)
        {
            var groupOrderManager = new GroupOrderManager(2, quantity, limitPrice);

            var comboLimitOrder = new ComboLimitOrder(Symbols.AAPL, default, groupOrderManager.LimitPrice, default, groupOrderManager);

            var priceMapper = new PriceMapper();

            var actualLimitPrice = TradeStationExtensions.GetLimitPrice(comboLimitOrder, priceMapper);

            Assert.AreEqual(expectedLimitPrice, actualLimitPrice);
        }

        private static IEnumerable<TestCaseData> GetTrailingStopInfoTestCases()
        {
            var zc = Symbol.CreateFuture(Futures.Grains.Corn, Market.CBOT, new DateTime(2026, 07, 14));
            var e7 = Symbol.CreateFuture(Futures.Currencies.EuroFXEmini, Market.CME, new DateTime(2026, 06, 15));

            // Future with PriceMagnifier = 100: absolute amount is scaled, percentage is not
            yield return new TestCaseData(zc, 0.05m, false, 5.00m);
            yield return new TestCaseData(zc, 0.5m, true, 0.5m);
            // Future with PriceMagnifier = 1
            yield return new TestCaseData(e7, 0.0010m, false, 0.0010m);
            yield return new TestCaseData(e7, 0.5m, true, 0.5m);
            // Equity
            yield return new TestCaseData(Symbols.AAPL, 1.25m, false, 1.25m);
            yield return new TestCaseData(Symbols.AAPL, 0.5m, true, 0.5m);
        }

        [TestCaseSource(nameof(GetTrailingStopInfoTestCases))]
        public void GetTrailingStopInfoRoundTripsTrailingAmount(Symbol symbol, decimal trailingAmount, bool trailingAsPercentage, decimal expectedBrokerageAmount)
        {
            var priceMapper = new PriceMapper();
            var order = new TrailingStopOrder(symbol, -1, 100m, trailingAmount, trailingAsPercentage, DateTime.UtcNow);

            var (brokerageAmount, brokerageAsPercentage) = order.GetTrailingStopInfo(priceMapper);

            Assert.AreEqual(expectedBrokerageAmount, brokerageAmount);
            Assert.AreEqual(trailingAsPercentage, brokerageAsPercentage);

            // Same conversion applied when an existing brokerage order is turned into a Lean order
            var leanAmount = brokerageAsPercentage.Value ? brokerageAmount.Value : priceMapper.GetLeanPrice(symbol, brokerageAmount.Value);
            Assert.AreEqual(trailingAmount, leanAmount);
        }

        private static IEnumerable<TestCaseData> GetOpenOrdersKeepsTrailingStopPriceTestCases()
        {
            // Each order is the text the TradeStation sim account answered in GetOpenOrdersTrailingStopRawJson for a sell trailing stop, with line breaks added and the account id masked

            // Live Cattle has a price magnifier of 100: brokerage prices and absolute amounts are divided by it, percentages are not
            yield return new TestCaseData("""
                {"AccountID":"SIM*******","CommissionFee":"0","Currency":"USD","Duration":"GTC","FilledPrice":"0","GoodTillDate":"2027-02-23T00:00:00Z",
                "Legs":[{"ExpirationDate":"2027-02-26T00:00:00Z","QuantityOrdered":"1","ExecQuantity":"0","QuantityRemaining":"1","BuyOrSell":"Sell","Symbol":"LCG27","Underlying":"LC","AssetType":"FUTURE"}],
                "OrderID":"981086839","OpenedDateTime":"2026-11-25T14:27:56Z","OrderType":"StopMarket","PriceUsedForBuyingPower":"229.925","Status":"ACK","StatusDescription":"Received",
                "StopPrice":"218.825","AdvancedOptions":"STPTRG=STT;TRL=D11;","ConversionRate":"1","TrailingStop":{"Amount":"11"},"UnbundledRouteFee":"0"}
                """, 2.18825m, 0.11m, false).SetArgDisplayNames("LCG27", "Amount");
            yield return new TestCaseData("""
                {"AccountID":"SIM*******","CommissionFee":"0","Currency":"USD","Duration":"GTC","FilledPrice":"0","GoodTillDate":"2027-02-23T00:00:00Z",
                "Legs":[{"ExpirationDate":"2027-02-26T00:00:00Z","QuantityOrdered":"1","ExecQuantity":"0","QuantityRemaining":"1","BuyOrSell":"Sell","Symbol":"LCG27","Underlying":"LC","AssetType":"FUTURE"}],
                "OrderID":"981086868","OpenedDateTime":"2026-11-25T14:28:00Z","OrderType":"StopMarket","PriceUsedForBuyingPower":"229.925","Status":"ACK","StatusDescription":"Received",
                "StopPrice":"218.325","AdvancedOptions":"STPTRG=STT;TRL=5%;","ConversionRate":"1","TrailingStop":{"Percent":"5"},"UnbundledRouteFee":"0"}
                """, 2.18325m, 0.05m, true).SetArgDisplayNames("LCG27", "Percent");

            // E-mini Euro FX has a price magnifier of 1
            yield return new TestCaseData("""
                {"AccountID":"SIM*******","CommissionFee":"0","Currency":"USD","Duration":"GTC","FilledPrice":"0","GoodTillDate":"2027-02-23T00:00:00Z",
                "Legs":[{"ExpirationDate":"2027-03-15T00:00:00Z","QuantityOrdered":"1","ExecQuantity":"0","QuantityRemaining":"1","BuyOrSell":"Sell","Symbol":"E7H27","Underlying":"E7","AssetType":"FUTURE"}],
                "OrderID":"981086495","OpenedDateTime":"2026-11-25T14:25:41Z","OrderType":"StopMarket","PriceUsedForBuyingPower":"1.1001","Status":"ACK","StatusDescription":"Received",
                "StopPrice":"1.0501","AdvancedOptions":"STPTRG=STT;TRL=D0.05;","ConversionRate":"1","TrailingStop":{"Amount":"0.05"},"UnbundledRouteFee":"0"}
                """, 1.0501m, 0.05m, false).SetArgDisplayNames("E7H27", "Amount");
            yield return new TestCaseData("""
                {"AccountID":"SIM*******","CommissionFee":"0","Currency":"USD","Duration":"GTC","FilledPrice":"0","GoodTillDate":"2027-02-23T00:00:00Z",
                "Legs":[{"ExpirationDate":"2027-03-15T00:00:00Z","QuantityOrdered":"1","ExecQuantity":"0","QuantityRemaining":"1","BuyOrSell":"Sell","Symbol":"E7H27","Underlying":"E7","AssetType":"FUTURE"}],
                "OrderID":"981086504","OpenedDateTime":"2026-11-25T14:25:45Z","OrderType":"StopMarket","PriceUsedForBuyingPower":"1.1001","Status":"ACK","StatusDescription":"Received",
                "StopPrice":"1.0451","AdvancedOptions":"STPTRG=STT;TRL=5%;","ConversionRate":"1","TrailingStop":{"Percent":"5"},"UnbundledRouteFee":"0"}
                """, 1.0451m, 0.05m, true).SetArgDisplayNames("E7H27", "Percent");

            yield return new TestCaseData("""
                {"AccountID":"SIM*******","CommissionFee":"0","Currency":"USD","Duration":"GTC","FilledPrice":"0","GoodTillDate":"2027-02-23T00:00:00Z",
                "Legs":[{"OpenOrClose":"Open","QuantityOrdered":"1","ExecQuantity":"0","QuantityRemaining":"1","BuyOrSell":"SellShort","Symbol":"AAPL","AssetType":"STOCK"}],
                "OrderID":"981085551","OpenedDateTime":"2026-11-25T14:16:53Z","OrderType":"StopMarket","PriceUsedForBuyingPower":"351.48","Routing":"Intelligent","Status":"ACK","StatusDescription":"Received",
                "StopPrice":"336.47","AdvancedOptions":"STPTRG=STT;TRL=D17.6;","TrailingStop":{"Amount":"17.6"},"UnbundledRouteFee":"0"}
                """, 336.47m, 17.6m, false).SetArgDisplayNames("AAPL", "Amount");
            yield return new TestCaseData("""
                {"AccountID":"SIM*******","CommissionFee":"0","Currency":"USD","Duration":"GTC","FilledPrice":"0","GoodTillDate":"2027-02-23T00:00:00Z",
                "Legs":[{"OpenOrClose":"Open","QuantityOrdered":"1","ExecQuantity":"0","QuantityRemaining":"1","BuyOrSell":"SellShort","Symbol":"AAPL","AssetType":"STOCK"}],
                "OrderID":"981085554","OpenedDateTime":"2026-11-25T14:16:57Z","OrderType":"StopMarket","PriceUsedForBuyingPower":"351.48","Routing":"Intelligent","Status":"ACK","StatusDescription":"Received",
                "StopPrice":"336.37","AdvancedOptions":"STPTRG=STT;TRL=5%;","TrailingStop":{"Percent":"5"},"UnbundledRouteFee":"0"}
                """, 336.37m, 0.05m, true).SetArgDisplayNames("AAPL", "Percent");
        }

        [TestCaseSource(nameof(GetOpenOrdersKeepsTrailingStopPriceTestCases))]
        public void GetOpenOrdersKeepsTrailingStopPrice(string orderJson, decimal expectedStopPrice, decimal expectedTrailingAmount, bool expectedTrailingAsPercentage)
        {
            var ordersJson = $@"{{""Orders"":[{orderJson}]}}";
            var handler = new TestHttpMessageHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ordersJson) }));
            using var httpClient = new HttpClientRetryWrapper("https://api.test/", handler, maxRetries: 1, ctsAttemptTimeout: TimeSpan.FromSeconds(10), backOffDelay: TimeSpan.Zero);
            // The parameterless constructor skips the subscription validation; set only what reading the open orders needs
            var brokerage = new TradeStationBrokerage();
            void SetField(string name, object value) =>
                typeof(TradeStationBrokerage).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).SetValue(brokerage, value);
            SetField("_tradeStationApiClient", new TradeStationApiClient(httpClient, "123", messageReceived: null));
            SetField("_symbolMapper", new TradeStationSymbolMapper());
            SetField("_priceMapper", new PriceMapper());

            var order = (TrailingStopOrder)brokerage.GetOpenOrders().Single();

            Assert.AreEqual(expectedStopPrice, order.StopPrice);
            Assert.AreEqual(expectedTrailingAmount, order.TrailingAmount);
            Assert.AreEqual(expectedTrailingAsPercentage, order.TrailingAsPercentage);
            Assert.AreEqual(-1, order.Quantity);
        }

        private static IEnumerable<TestCaseData> LookupSymbolsQueriesTheEquityCurrentTickerTestCases()
        {
            var googl = Symbol.Create("GOOGL", SecurityType.Equity, Market.USA);
            // Class A's SID under the ticker it first traded as, which is Class C's ticker today
            yield return new TestCaseData(new Symbol(googl.ID, "GOOG"), "GOOGL").SetArgDisplayNames("GOOGL");
            // A dated SID without map data: its owner is unknown, so its own ticker is looked up
            yield return new TestCaseData(new Symbol(SecurityIdentifier.GenerateEquity(new DateTime(2015, 01, 02), "ZZZQ", Market.USA), "ZZZQ"), "ZZZQ")
                .SetArgDisplayNames("NoMapData");
        }

        [TestCaseSource(nameof(LookupSymbolsQueriesTheEquityCurrentTickerTestCases))]
        public void LookupSymbolsQueriesTheEquityCurrentTicker(Symbol underlying, string expectedTicker)
        {
            var requests = new List<string>();
            var brokerage = CreateBrokerageWithOptionChain(requests, """
                {"Expirations":[{"Date":"2027-01-08T00:00:00Z","Type":"Weekly"},{"Date":"2027-01-11T00:00:00Z","Type":"Other"},{"Date":"2027-01-15T00:00:00Z","Type":"Monthly"}]}
                """);
            var option = Symbol.CreateCanonicalOption(underlying);

            var options = brokerage.LookupSymbols(option, false).ToList();

            Assert.AreEqual($"/v3/marketdata/options/expirations/{expectedTicker}", requests.First());
            Assert.IsTrue(requests.All(x => x.StartsWith($"/v3/marketdata/options/expirations/{expectedTicker}")
                || x.StartsWith($"/v3/marketdata/options/strikes/{expectedTicker}?")), string.Join(", ", requests));
            // The Other expiration can belong to another root of the equity, so it isn't in this chain
            CollectionAssert.AreEquivalent(new[] { new DateTime(2027, 01, 08), new DateTime(2027, 01, 15) }, options.Select(x => x.ID.Date).Distinct());
            Assert.AreEqual(2 * 2 * 2, options.Count);
            Assert.IsTrue(options.All(x => x.ID.Symbol == option.ID.Symbol && x.Underlying == underlying && x.Underlying.Value == expectedTicker));
        }

        [Test]
        public void LookupSymbolsReturnsAnEmptyChainForATickerAnotherEquityOwnsNow()
        {
            // The first VXX was delisted in 2019, and the VXX traded today is another equity
            var delistedVxx = new Symbol(SecurityIdentifier.GenerateEquity("VXX", Market.USA, mappingResolveDate: new DateTime(2015, 01, 02)), "VXX");
            Assert.AreNotEqual(Symbol.Create("VXX", SecurityType.Equity, Market.USA), delistedVxx);
            var requests = new List<string>();
            var brokerage = CreateBrokerageWithOptionChain(requests, """{"Expirations":[{"Date":"2027-01-15T00:00:00Z","Type":"Monthly"}]}""");

            var options = brokerage.LookupSymbols(Symbol.CreateCanonicalOption(delistedVxx), false);

            Assert.IsNotNull(options);
            Assert.IsEmpty(options);
            Assert.IsEmpty(requests);
        }

        /// <summary>
        /// Creates a brokerage whose API serves the given expirations, each with the strikes 300 and 310, and records the requested paths
        /// </summary>
        private static TradeStationBrokerage CreateBrokerageWithOptionChain(List<string> requests, string expirationsJson)
        {
            var handler = new TestHttpMessageHandler((request, _) =>
            {
                var path = request.RequestUri.PathAndQuery;
                lock (requests)
                {
                    requests.Add(path);
                }
                var json = path.Contains("/options/expirations/") ? expirationsJson : """{"SpreadType":"Single","Strikes":[["300"],["310"]]}""";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
            });
            var httpClient = new HttpClientRetryWrapper("https://api.test/", handler, maxRetries: 1, ctsAttemptTimeout: TimeSpan.FromSeconds(10), backOffDelay: TimeSpan.Zero);
            // The parameterless constructor skips the subscription validation; set only what the lookup needs
            var brokerage = new TradeStationBrokerage();
            void SetField(string name, object value) =>
                typeof(TradeStationBrokerage).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).SetValue(brokerage, value);
            SetField("_tradeStationApiClient", new TradeStationApiClient(httpClient, "123", messageReceived: null));
            SetField("_symbolMapper", new TradeStationSymbolMapper());
            return brokerage;
        }

        private static IEnumerable<TestCaseData> GetOpenOrdersTrailingStopRawJsonTestCases()
        {
            var le = Symbol.CreateFuture(Futures.Meats.LiveCattle, Market.CME, new DateTime(2027, 02, 26));
            var e7 = Symbol.CreateFuture(Futures.Currencies.EuroFXEmini, Market.CME, new DateTime(2027, 03, 15));

            yield return new TestCaseData(Symbols.AAPL, OrderDirection.Buy, false);
            yield return new TestCaseData(Symbols.AAPL, OrderDirection.Buy, true);
            yield return new TestCaseData(Symbols.AAPL, OrderDirection.Sell, false);
            yield return new TestCaseData(Symbols.AAPL, OrderDirection.Sell, true);
            yield return new TestCaseData(le, OrderDirection.Sell, false);
            yield return new TestCaseData(le, OrderDirection.Sell, true);
            yield return new TestCaseData(e7, OrderDirection.Sell, false);
            yield return new TestCaseData(e7, OrderDirection.Sell, true);
        }

        [Explicit("Places a trailing stop order for 1 share or contract on the TradeStation sim account, then cancels it")]
        [TestCaseSource(nameof(GetOpenOrdersTrailingStopRawJsonTestCases))]
        public async Task GetOpenOrdersTrailingStopRawJson(Symbol symbol, OrderDirection orderDirection, bool trailingAsPercentage)
        {
            // Futures orders go to the futures account, the others to the configured one
            var configuredAccountType = Config.Get("trade-station-account-type");
            var accountType = symbol.SecurityType == SecurityType.Future ? TradeStationAccountType.Futures.ToString() : configuredAccountType;
            Config.Set("trade-station-account-type", accountType);

            try
            {
                var orderProvider = new OrderProvider();
                using var brokerage = TestSetup.CreateBrokerage(orderProvider, new SecurityProvider());
                // Reuse the brokerage's authenticated client and account: an authorization code can be redeemed only once
                var apiClient = typeof(TradeStationBrokerage).GetField("_tradeStationApiClient", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(brokerage);
                var httpClient = (HttpClientRetryWrapper)typeof(TradeStationApiClient).GetField("_httpClient", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(apiClient);
                var accountId = ((Lazy<string>)typeof(TradeStationApiClient).GetField("_accountID", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(apiClient)).Value;

                // The stop starts 5% away from the last price, so the order stays open. The distance has two decimals to keep the stop on the price grid of the futures
                var lastPrice = new PriceMapper().GetLeanPrice(symbol, brokerage.GetPrice(symbol).Last);
                var stopDistance = Math.Round(lastPrice * 0.05m, 2);
                var trailingAmount = trailingAsPercentage ? 0.05m : stopDistance;
                var stopPrice = TrailingStopOrder.CalculateStopPrice(lastPrice, stopDistance, trailingAsPercentage: false, orderDirection);
                var order = new TrailingStopOrder(symbol, orderDirection == OrderDirection.Buy ? 1 : -1, stopPrice, trailingAmount, trailingAsPercentage, DateTime.UtcNow);
                orderProvider.Add(order);
                Assert.IsTrue(brokerage.PlaceOrder(order));

                try
                {
                    var brokerageOrderId = order.BrokerId.Single();

                    // The same request GetOpenOrders sends, kept as the text TradeStation answered
                    using var ordersResponse = await httpClient.SendAsync($"/v3/brokerage/accounts/{accountId}/orders", HttpMethod.Get, jsonBody: null, retryOnTimeout: true);
                    var ordersJson = await ordersResponse.Content.ReadAsStringAsync();
                    Log.Trace($"{nameof(GetOpenOrdersTrailingStopRawJson)}: last price = {lastPrice}, placed stop price = {stopPrice}, brokerage order id = {brokerageOrderId}, orders response: {ordersJson}");

                    var openOrder = brokerage.GetOpenOrders().OfType<TrailingStopOrder>().Single(o => o.BrokerId.Contains(brokerageOrderId));
                    Log.Trace($"{nameof(GetOpenOrdersTrailingStopRawJson)}: Lean open order: StopPrice = {openOrder.StopPrice}, TrailingAmount = {openOrder.TrailingAmount}, TrailingAsPercentage = {openOrder.TrailingAsPercentage}");

                    Assert.Greater(openOrder.StopPrice, 0m);
                    Assert.AreEqual(trailingAmount, openOrder.TrailingAmount);
                    Assert.AreEqual(trailingAsPercentage, openOrder.TrailingAsPercentage);
                }
                finally
                {
                    Assert.IsTrue(brokerage.CancelOrder(order));
                }
            }
            finally
            {
                Config.Set("trade-station-account-type", configuredAccountType);
            }
        }

        [Test]
        public void GetTrailingStopInfoReturnsNullForNonTrailingStopOrder()
        {
            var order = new StopMarketOrder(Symbols.AAPL, 1, 100m, DateTime.UtcNow);

            var (trailingAmount, trailingAsPercentage) = order.GetTrailingStopInfo(new PriceMapper());

            Assert.IsNull(trailingAmount);
            Assert.IsNull(trailingAsPercentage);
        }

        [Test]
        public void DeserializePositionWithError()
        {
            var jsonPositionsResponse = "{\"Positions\":[],\"Errors\":[{\"AccountID\":\"123\",\"Error\":\"Forbidden\",\"Message\":\"Invalid Account ID.\"}]}";

            var positions = JsonConvert.DeserializeObject<TradeStationPosition>(jsonPositionsResponse);

            Assert.IsInstanceOf<ITradeStationError>(positions);
            Assert.IsNotEmpty(positions.Errors);
        }

        [Test]
        public void DeserializeTradeStationAccessToken()
        {
            var beforeDeserialization = DateTime.UtcNow;

            var json = @"{
        ""access_token"": ""test_access_token"",
        ""id_token"": ""test_id_token"",
        ""scope"": ""openid profile MarketData ReadAccount Trade Matrix OptionSpreads offline_access"",
        ""expires_in"": 1200,
        ""token_type"": ""Bearer""
    }";

            var res = JsonConvert.DeserializeObject<TradeStationAccessToken>(json);

            Assert.IsNotNull(res);

            Assert.AreEqual("test_access_token", res.AccessToken);
            Assert.AreEqual("test_id_token", res.IdToken);
            Assert.AreEqual("openid profile MarketData ReadAccount Trade Matrix OptionSpreads offline_access", res.Scope);
            Assert.AreEqual("Bearer", res.TokenType);

            var expectedExpiryMin = beforeDeserialization.AddSeconds(1200);
            var expectedExpiryMax = DateTime.UtcNow.AddSeconds(1200);
            Assert.That(res.ExpiresIn, Is.InRange(expectedExpiryMin, expectedExpiryMax));

            Assert.IsFalse(res.IsExpired);
        }

        [Test, Explicit("Buys 1 AAPL share on the TradeStation sim account, then sells it back")]
        public async Task CancelOfFilledOrderRecoversFillFromReconnectSnapshot()
        {
            var orderProvider = new OrderProvider();
            var securityProvider = new SecurityProvider();
            // The brokerage doesn't open the order stream, so it misses the fill, as while the stream is down
            using var brokerage = TestSetup.CreateBrokerage(orderProvider, securityProvider);
            var apiClient = CreateTradeStationApiClient();

            var orderEvents = new List<OrderEvent>();
            brokerage.OrdersStatusChanged += (_, events) =>
            {
                orderEvents.AddRange(events);
                events.ForEach(orderProvider.HandleOrderEvent);
            };
            var messages = new List<BrokerageMessageEvent>();
            brokerage.Message += (_, message) => messages.Add(message);

            // The first snapshot is done and the stream reconnects: the frames fed later are reconnect snapshot frames
            brokerage.HandleTradeStationMessage(@"{""StreamStatus"": ""EndSnapshot""}");
            TradeStationBrokerageStreamEventsTests.EnterReconnectSnapshotWindow(brokerage);

            // A buy limit above the ask fills at once, also outside regular trading hours
            var price = brokerage.GetPrice(Symbols.AAPL);
            var order = new LimitOrder(Symbols.AAPL, 1, Math.Round(price.Ask * 1.005m, 2), DateTime.UtcNow,
                properties: new TradeStationOrderProperties { OutsideRegularTradingHours = true });
            orderProvider.Add(order);
            Assert.IsTrue(brokerage.PlaceOrder(order));
            var brokerageOrderId = order.BrokerId.Single();

            if (await ReadFilledOrderFrame(apiClient, brokerageOrderId) == null)
            {
                brokerage.CancelOrder(order);
                Assert.Fail("TradeStation did not fill the order");
            }

            try
            {
                Assert.AreEqual(0m, orderEvents.Sum(e => e.FillQuantity));

                order.Status = OrderStatus.CancelPending;
                Assert.IsTrue(brokerage.CancelOrder(order));
                Assert.That(messages.Select(m => m.Code), Does.Contain("CancelNotOpenOrder"));
                Assert.AreEqual(OrderStatus.Canceled, order.Status);

                // The order stream after the reconnect sends the filled order again
                var snapshotFrame = await ReadFilledOrderFrame(apiClient, brokerageOrderId);
                Assert.IsNotNull(snapshotFrame, "The order stream did not send the filled order");
                Log.Trace($"{nameof(CancelOfFilledOrderRecoversFillFromReconnectSnapshot)}: {snapshotFrame}");
                brokerage.HandleTradeStationMessage(snapshotFrame);

                Assert.AreEqual(1m, orderEvents.Sum(e => e.FillQuantity));
                Assert.AreEqual(OrderStatus.Filled, order.Status);

                // A later reconnect doesn't report the fill again
                TradeStationBrokerageStreamEventsTests.EnterReconnectSnapshotWindow(brokerage);
                brokerage.HandleTradeStationMessage(snapshotFrame);
                Assert.AreEqual(1m, orderEvents.Sum(e => e.FillQuantity));
            }
            finally
            {
                // Sell the share back: with a holding of 1 the sell closes the position instead of opening a short one
                securityProvider.GetSecurity(Symbols.AAPL).Holdings.SetHoldings(price.Bid, 1);
                var sellOrder = new LimitOrder(Symbols.AAPL, -1, Math.Round(price.Bid * 0.995m, 2), DateTime.UtcNow,
                    properties: new TradeStationOrderProperties { OutsideRegularTradingHours = true });
                orderProvider.Add(sellOrder);
                Assert.IsTrue(brokerage.PlaceOrder(sellOrder));
                Assert.IsNotNull(await ReadFilledOrderFrame(apiClient, sellOrder.BrokerId.Single()), "TradeStation did not fill the sell back");
            }
        }

        /// <summary>
        /// Reads the order stream until TradeStation reports the order as filled
        /// </summary>
        /// <returns>The frame of the filled order, or null if none came within a minute</returns>
        private static async Task<string> ReadFilledOrderFrame(TradeStationApiClient apiClient, string brokerageOrderId)
        {
            using var cancellationTokenSource = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            try
            {
                await foreach (var json in apiClient.StreamOrders(cancellationTokenSource.Token))
                {
                    var frame = JObject.Parse(json);
                    if (frame["OrderID"]?.ToString() == brokerageOrderId && frame["Status"]?.ToString() == "FLL")
                    {
                        return json;
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
            return null;
        }

        public static TradeStationApiClient CreateTradeStationApiClient()
        {
            var clientId = Config.Get("trade-station-client-id");
            var clientSecret = Config.Get("trade-station-client-secret");
            var apiUrl = Config.Get("trade-station-api-url");
            var accountType = Config.Get("trade-station-account-type");

            // the secret is optional: an API key using the Auth Code Flow with PKCE has none, see TokenRefreshHandler
            if (new string[] { clientId, apiUrl, accountType }.Any(string.IsNullOrEmpty))
            {
                throw new ArgumentException("API key, URL, and account type cannot be empty or null. Please ensure these values are correctly set in the configuration file.");
            }

            var refreshToken = Config.Get("trade-station-refresh-token");

            if (string.IsNullOrEmpty(refreshToken))
            {
                var authorizationCode = Config.Get("trade-station-authorization-code");
                var redirectUrl = Config.Get("trade-station-redirect-url");

                if (new string[] { authorizationCode, redirectUrl }.Any(string.IsNullOrEmpty))
                {
                    throw new ArgumentException("API key, secret, and URL cannot be empty or null. Please ensure these values are correctly set in the configuration file.");
                }

                return new TradeStationApiClient(clientId, clientSecret, apiUrl, TradeStationExtensions.ParseAccountType(accountType), string.Empty,
                    redirectUrl, authorizationCode, messageReceived: null);
            }

            return new TradeStationApiClient(clientId, clientSecret, apiUrl, TradeStationExtensions.ParseAccountType(accountType), refreshToken, string.Empty, string.Empty,
                messageReceived: null);
        }
    }
}