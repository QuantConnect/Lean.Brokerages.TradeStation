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
using System.Linq;
using System.Threading;
using QuantConnect.Data;
using QuantConnect.Util;
using QuantConnect.Logging;
using QuantConnect.Packets;
using System.Threading.Tasks;
using QuantConnect.Interfaces;
using System.Collections.Generic;
using QuantConnect.Configuration;
using System.Collections.Concurrent;
using QuantConnect.Brokerages.LevelOneOrderBook;
using QuantConnect.Brokerages.TradeStation.Models;
using QuantConnect.Brokerages.TradeStation.Streaming;

namespace QuantConnect.Brokerages.TradeStation;

/// <summary>
/// Represents the TradeStation Brokerage's IDataQueueHandler implementation.
/// </summary>
public partial class TradeStationBrokerage : IDataQueueHandler
{
    /// <summary>
    /// Manages Level 1 market data subscriptions and routing of updates to the shared <see cref="IDataAggregator"/>.
    /// Responsible for tracking and updating individual <see cref="LevelOneMarketData"/> instances per symbol.
    /// </summary>
    private LevelOneServiceManager _levelOneServiceManager;

    /// <summary>
    /// Manages the list of active quote stream managers.
    /// </summary>
    private readonly List<StreamingTaskManager> _quoteStreamManagers = [];

    /// <summary>
    /// Indicates whether delayed streaming data is enabled for the application.
    /// </summary>
    private readonly bool _enableDelayedStreamingData = Config.GetBool("trade-station-enable-delayed-streaming-data");

    /// <summary>
    /// A thread-safe dictionary used to track whether delay checks have been performed for specific symbols.
    /// The key represents the symbol, and the value indicates whether the delay has been verified.
    /// </summary>
    private readonly ConcurrentDictionary<Symbol, bool> _symbolsDelayChecked = [];

    /// <summary>
    /// Tracks the brokerage symbols whose market data error has already been reported, so a single
    /// failing symbol does not raise the same message on every stream reconnection.
    /// </summary>
    private readonly ConcurrentDictionary<string, bool> _symbolsMarketDataErrorReported = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Aggregates ticks and bars based on given subscriptions.
    /// </summary>
    protected IDataAggregator _aggregator;

    /// <summary>
    /// The subscribed symbol each quote stream symbol belongs to: an order or history request formatted for another symbol of the
    /// same contract (an unmapped GOOG's option is the mapped one's) changes what the symbol mapper reads back, not this
    /// </summary>
    private readonly ConcurrentDictionary<string, Symbol> _subscribedSymbolByBrokerageSymbol = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Sets the job we're subscribing for
    /// </summary>
    /// <param name="job">Job we're subscribing for</param>
    public void SetJob(LiveNodePacket job)
    {
        Initialize(
            clientId: job.BrokerageData["trade-station-client-id"],
            clientSecret: job.BrokerageData.TryGetValue("trade-station-client-secret", out var clientSecret) ? clientSecret : null,
            restApiUrl: job.BrokerageData["trade-station-api-url"],
            redirectUrl: job.BrokerageData.TryGetValue("trade-station-redirect-url", out var redirectUrl) ? redirectUrl : string.Empty,
            authorizationCode: job.BrokerageData.TryGetValue("trade-station-authorization-code", out var authorizationCode) ? authorizationCode : string.Empty,
            refreshToken: job.BrokerageData.TryGetValue("trade-station-refresh-token", out var refreshToken) ? refreshToken : string.Empty,
            accountType: job.BrokerageData.TryGetValue("trade-station-account-type", out var accountType) ? accountType : string.Empty,
            orderProvider: null,
            securityProvider: null,
            accountId: job.BrokerageData.TryGetValue("trade-station-account-id", out var accountId) ? accountId : string.Empty
        );

        if (!IsConnected)
        {
            Connect();
        }
    }

    /// <summary>
    /// Subscribe to the specified configuration
    /// </summary>
    /// <param name="dataConfig">defines the parameters to subscribe to a data feed</param>
    /// <param name="newDataAvailableHandler">handler to be fired on new data available</param>
    /// <returns>The new enumerator for this subscription request</returns>
    public IEnumerator<BaseData> Subscribe(SubscriptionDataConfig dataConfig, EventHandler newDataAvailableHandler)
    {
        if (!CanSubscribe(dataConfig.Symbol))
        {
            return null;
        }

        var enumerator = _aggregator.Add(dataConfig, newDataAvailableHandler);
        _levelOneServiceManager.Subscribe(dataConfig);

        return enumerator;
    }

    /// <summary>
    /// Removes the specified configuration
    /// </summary>
    /// <param name="dataConfig">Subscription config to be removed</param>
    public void Unsubscribe(SubscriptionDataConfig dataConfig)
    {
        _levelOneServiceManager.Unsubscribe(dataConfig);
        _aggregator.Remove(dataConfig);
    }

    /// <summary>
    /// Subscribes to updates for the specified collection of symbols.
    /// </summary>
    /// <param name="symbols">A collection of symbols to subscribe to.</param>
    /// <returns>Always, Returns <c>true</c> if the subscription was successful</returns>
    private bool Subscribe(IEnumerable<Symbol> symbols)
    {
        var subscribedBrokerageSymbolsQueue = new Queue<string>();
        foreach (var symbol in symbols)
        {
            var brokerageSymbol = _symbolMapper.GetBrokerageSymbol(symbol);
            // Another symbol of the same contract would take over its quotes, then end them on unsubscribe
            var subscribed = _subscribedSymbolByBrokerageSymbol.GetOrAdd(brokerageSymbol, symbol);
            if (subscribed != symbol)
            {
                OnMessage(new BrokerageMessageEvent(BrokerageMessageType.Warning, -1, $"{symbol} was not subscribed: {subscribed} already receives the data of '{brokerageSymbol}'."));
                continue;
            }
            subscribedBrokerageSymbolsQueue.Enqueue(brokerageSymbol);
        }

        foreach (var quoteStream in _quoteStreamManagers)
        {
            // Skip this quote stream as its subscription is full
            if (!quoteStream.IsSubscriptionFilled)
            {
                ProcessSubscriptions(quoteStream, subscribedBrokerageSymbolsQueue);
            }
        }

        while (subscribedBrokerageSymbolsQueue.Count > 0)
        {
            var streamQuoteTask = new StreamingTaskManager(StreamHandleQuoteEvents);
            _quoteStreamManagers.Add(streamQuoteTask);
            ProcessSubscriptions(streamQuoteTask, subscribedBrokerageSymbolsQueue);
        }

        return true;
    }

    /// <summary>
    /// Unsubscribes from updates for the specified collection of symbols.
    /// </summary>
    /// <param name="symbols">A collection of symbols to unsubscribe from.</param>
    /// <returns>Always, Returns <c>true</c> if the unSubscription was successful</returns>
    private bool Unsubscribe(IEnumerable<Symbol> symbols)
    {
        var streamsToRemove = new List<StreamingTaskManager>();

        foreach (var symbol in symbols)
        {
            var brokerageSymbol = _symbolMapper.GetBrokerageSymbol(symbol);
            if (!_subscribedSymbolByBrokerageSymbol.TryRemove(KeyValuePair.Create(brokerageSymbol, symbol)))
            {
                continue;
            }
            foreach (var streamQuoteTask in _quoteStreamManagers.Where(x => x.RemoveSubscriptionItem(brokerageSymbol)))
            {
                if (streamQuoteTask.IsSubscriptionBrokerageTickerEmpty)
                {
                    streamsToRemove.Add(streamQuoteTask);
                }
            }
        }

        // Remove the streams that have no remaining subscriptions
        foreach (var streamToRemove in streamsToRemove)
        {
            streamToRemove.DisposeSafely();
            _quoteStreamManagers.Remove(streamToRemove);
            Log.Debug($"{nameof(TradeStationBrokerage)}.{nameof(Unsubscribe)}: Stream removed. Remaining active streams: {_quoteStreamManagers.Count}");
        }

        return true;
    }

    /// <summary>
    /// Handles streaming quote events for the specified brokerage tickers.
    /// </summary>
    /// <param name="brokerageTickers">A read-only collection of brokerage tickers to subscribe to for streaming quotes.</param>
    /// <param name="cancellationToken">A cancellation token that can be used to cancel the streaming operation.</param>
    /// <returns>A task that represents the asynchronous operation, returning <c>false</c> upon completion.</returns>
    private async Task<bool> StreamHandleQuoteEvents(IReadOnlyCollection<string> brokerageTickers, CancellationToken cancellationToken)
    {
        await foreach (var quote in _tradeStationApiClient.StreamQuotes(brokerageTickers, cancellationToken))
        {
            HandleQuoteEvents(quote);
        }
        return false;
    }

    /// <summary>
    /// Handles incoming quote events and updates the order books accordingly.
    /// </summary>
    /// <param name="quote">The incoming quote containing bid, ask, and trade information.</param>
    internal void HandleQuoteEvents(Quote quote)
    {
        if (!string.IsNullOrEmpty(quote.Error))
        {
            // The stream reports a per symbol failure and then sends nothing else for that symbol
            if (_symbolsMarketDataErrorReported.TryAdd(quote.Symbol, true))
            {
                // Only the documented reasons are permanent, so only they stop the algorithm. Anything else, such
                // as the bare "FAILED" sent on a transient quote server failure, recovers on its own.
                // Separators are dropped: the stream sends "NOT ENTITLED" where the docs say "EX_NOT_ENTITLED".
                var reason = quote.Error.Replace("_", string.Empty).Replace(" ", string.Empty);
                var messageType = reason.Contains("NOTENTITLED", StringComparison.OrdinalIgnoreCase)
                    || reason.Contains("INVALIDSYMBOL", StringComparison.OrdinalIgnoreCase)
                    ? BrokerageMessageType.Error
                    : BrokerageMessageType.Warning;
                OnMessage(new BrokerageMessageEvent(messageType, "MarketDataError",
                    $"{quote.Error} for this symbol: {quote.Symbol}"));
            }
            return;
        }

        if (!_subscribedSymbolByBrokerageSymbol.TryGetValue(quote.Symbol, out var leanSymbol) && !_symbolMapper.TryGetLeanSymbol(quote.Symbol, default, default, out leanSymbol))
        {
            Log.Error($"{nameof(TradeStationBrokerage)}.{nameof(HandleQuoteEvents)}: Failed to map symbol '{quote.Symbol}' from received quote: {quote}.");
            return;
        }

        if (!_enableDelayedStreamingData && quote.MarketFlags.IsDelayed != null && quote.MarketFlags.IsDelayed.Value && _symbolsDelayChecked.TryAdd(leanSymbol, true))
        {
            var messageType = BrokerageMessageType.Error;
            var symbolName = leanSymbol.ToString();
            if (IsTradedOverTheCounter(quote.Symbol))
            {
                messageType = BrokerageMessageType.Warning;
                symbolName = $"OTC symbol {leanSymbol}";
            }
            OnMessage(new BrokerageMessageEvent(messageType, "DelayStreamingData",
                $"Detected delay streaming data for {symbolName}. Expected delayed streaming data to be '{_enableDelayedStreamingData}', but received '{quote.MarketFlags.IsDelayed}'."));
        }

        var utcNow = DateTime.UtcNow;
        _levelOneServiceManager.HandleQuote(leanSymbol, utcNow,
            _priceMapper.GetLeanPrice(leanSymbol, quote.Bid), quote.BidSize,
            _priceMapper.GetLeanPrice(leanSymbol, quote.Ask), quote.AskSize);
        if (quote.TradeTime.HasValue)
        {
            // we use utc now to avoid quotes and trades arriving out of sync
            _levelOneServiceManager.HandleLastTrade(leanSymbol, utcNow, quote.LastSize, _priceMapper.GetLeanPrice(leanSymbol, quote.Last));
        }
        _levelOneServiceManager.HandleOpenInterest(leanSymbol, utcNow, quote.DailyOpenInterest);
    }

    /// <summary>
    /// Whether the symbol trades over the counter (OTC), where TradeStation often streams delayed data.
    /// </summary>
    /// <param name="brokerageSymbol">The TradeStation symbol.</param>
    /// <returns><c>true</c> if the symbol trades over the counter; otherwise, <c>false</c>, also when its exchanges can not be retrieved.</returns>
    private bool IsTradedOverTheCounter(string brokerageSymbol)
    {
        try
        {
            foreach (var exchange in _tradeStationApiClient.GetSymbolExchanges(brokerageSymbol))
            {
                if (exchange.Equals("OTC", StringComparison.InvariantCultureIgnoreCase))
                {
                    return true;
                }
                Log.Trace($"{nameof(TradeStationBrokerage)}.{nameof(IsTradedOverTheCounter)}: '{brokerageSymbol}' exchange: {exchange}");
            }
            return false;
        }
        catch (Exception exception)
        {
            Log.Error(exception, $"{nameof(TradeStationBrokerage)}.{nameof(IsTradedOverTheCounter)}: failed to get the exchanges of '{brokerageSymbol}'");
            return false;
        }
    }

    /// <summary>
    /// Processes subscription items from the queue and adds them to the quote stream manager.
    /// </summary>
    /// <param name="quoteStream">The quote stream manager responsible for handling the subscription items.</param>
    /// <param name="symbolsQueue">
    /// A queue of symbols representing the brokerage symbols to be subscribed. 
    /// Items that cannot be added to the subscription are re-enqueued, and the process stops when the subscription limit is reached.
    /// </param>
    private static void ProcessSubscriptions(StreamingTaskManager quoteStream, Queue<string> symbolsQueue)
    {
        while (symbolsQueue.Count > 0)
        {
            var brokerageSymbol = symbolsQueue.Dequeue();

            if (!quoteStream.AddSubscriptionItem(brokerageSymbol))
            {
                // Re-enqueue the symbol since adding it to the subscription failed
                symbolsQueue.Enqueue(brokerageSymbol);
                // The subscription limit is reached and no more items can be added.
                break;
            }
        }
    }
}
