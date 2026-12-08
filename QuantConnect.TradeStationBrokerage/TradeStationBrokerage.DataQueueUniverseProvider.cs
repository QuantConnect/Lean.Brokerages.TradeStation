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
using QuantConnect.Logging;
using System.Threading.Tasks;
using QuantConnect.Interfaces;
using System.Collections.Generic;
using System.Collections.Concurrent;
using QuantConnect.Brokerages.TradeStation.Models.Enums;

namespace QuantConnect.Brokerages.TradeStation;

/// <summary>
/// Represents the TradeStation Brokerage's IDataQueueUniverseProvider implementation.
/// </summary>
public partial class TradeStationBrokerage : IDataQueueUniverseProvider
{
    /// <summary>
    /// Collection of pre-defined option rights.
    /// Initialized for performance optimization as the API only returns strike price without indicating the right.
    /// </summary>
    private readonly IEnumerable<OptionRight> _optionRights = new[] { OptionRight.Call, OptionRight.Put };

    /// <summary>
    /// Method returns a collection of Symbols that are available at the data source.
    /// </summary>
    /// <param name="symbol">Symbol to lookup</param>
    /// <param name="includeExpired">Include expired contracts</param>
    /// <param name="securityCurrency">Expected security currency(if any)</param>
    /// <returns>Enumerable of Symbols, that are associated with the provided Symbol</returns>
    public IEnumerable<Symbol> LookupSymbols(Symbol symbol, bool includeExpired, string securityCurrency = null)
    {
        if (!symbol.SecurityType.IsOption())
        {
            Log.Error($"{nameof(TradeStationBrokerage)}.{nameof(LookupSymbols)}: The provided symbol is not an option. SecurityType: " + symbol.SecurityType);
            return Enumerable.Empty<Symbol>();
        }
        var underlying = symbol.Underlying;
        // A mapped equity's own option root trades under the equity's current ticker (GOOGL), not its SID's first one (GOOG)
        var equityRoot = symbol.SecurityType == SecurityType.Option && symbol.ID.Symbol == underlying.ID.Symbol
            && underlying.ID.Date != SecurityIdentifier.DefaultDate;
        var brokerageSymbol = default(string);
        if (equityRoot)
        {
            var exchangeDate = TradeStationSymbolMapper.GetEquityExchangeDate(DateTime.UtcNow);
            brokerageSymbol = SecurityIdentifier.Ticker(underlying, exchangeDate);
            var tickerOwner = SecurityIdentifier.GenerateEquity(brokerageSymbol, Market.USA, mappingResolveDate: exchangeDate);
            if (tickerOwner.Date != SecurityIdentifier.DefaultDate && tickerOwner != underlying.ID)
            {
                // The ticker belongs to another equity now, such as a delisted equity's reused ticker: its chain isn't this one.
                // Without map data the owner is unknown (default date), so the ticker is looked up as before.
                return Enumerable.Empty<Symbol>();
            }
            // The contracts keep the requested SID: the mapper would resolve the ticker on the host's date, which can be another day.
            // It isn't asked for the brokerage symbol either: it would cache a stale Value (GOOG) as this underlying.
            underlying = new Symbol(underlying.ID, brokerageSymbol);
        }

        var blockingOptionCollection = new BlockingCollection<Symbol>();

        Task.Run(async () =>
        {
            brokerageSymbol ??= _symbolMapper.GetBrokerageSymbol(underlying);
            await foreach (var optionParameters in _tradeStationApiClient.GetOptionExpirationsAndStrikes(brokerageSymbol))
            {
                // An equity's own root lists every standard expiration under its ticker, while an index's can belong to another root.
                // An Other expiration can belong to another root of the equity (AAPL1), and its strikes don't say which.
                if (equityRoot ? optionParameters.expirationType == ExpirationType.Other
                    : TakeCorrectSymbolByExpirationType(optionParameters.expirationType, underlying.Value, symbol.ID.Symbol) != symbol.ID.Symbol)
                {
                    // Skip this iteration if the ticker does not match the main symbol (e.g., NDXP 3JLXPT2SU). 
                    // This ensures we only process options data relevant to the current symbol.
                    continue;
                }

                foreach (var optionStrike in optionParameters.strikes)
                {
                    foreach (var right in _optionRights)
                    {
                        blockingOptionCollection.Add(equityRoot
                            ? Symbol.CreateOption(underlying, Market.USA, SecurityType.Option.DefaultOptionStyle(), right, optionStrike, optionParameters.expirationDate)
                            : _symbolMapper.GetLeanSymbol(symbol.ID.Symbol, symbol.SecurityType, Market.USA, optionParameters.expirationDate, optionStrike, right));
                    }
                }
            }
        }).ContinueWith(_ => blockingOptionCollection.CompleteAdding());

        // Null when no option contract was found, otherwise every contract, the first one included.
        return blockingOptionCollection.GetConsumingEnumerableOrNull();
    }

    /// <summary>
    /// Determines the correct symbol to use based on the specified expiration type.
    /// </summary>
    /// <param name="expirationType">The type of expiration cycle (e.g., Monthly, Weekly).</param>
    /// <param name="underlyingValue">The underlying value symbol for the expiration type.</param>
    /// <param name="mainSymbol">The main symbol used for the expiration type.</param>
    /// <returns>
    /// The appropriate symbol based on the expiration type. 
    /// For Monthly and EOM, it returns the <paramref name="underlyingValue"/>. 
    /// For Weekly and Quarterly, it returns the <paramref name="mainSymbol"/>.
    /// </returns>
    private string TakeCorrectSymbolByExpirationType(ExpirationType expirationType, string underlyingValue, string mainSymbol)
    {
        switch (expirationType)
        {
            case ExpirationType.Monthly:
            case ExpirationType.EOM:
                return underlyingValue;
            case ExpirationType.Weekly:
            case ExpirationType.Quarterly:
                return mainSymbol;
            default:
                throw new NotSupportedException($"{nameof(TradeStationBrokerage)}.{nameof(TakeCorrectSymbolByExpirationType)}: Not Supported ExpirationType = {expirationType} for Underlying = {underlyingValue} or Main = {mainSymbol}");
        };
    }

    /// <summary>
    /// Returns whether selection can take place or not.
    /// </summary>
    /// <remarks>This is useful to avoid a selection taking place during invalid times, for example IB reset times or when not connected,
    /// because if allowed selection would fail since IB isn't running and would kill the algorithm</remarks>
    /// <returns>True if selection can take place</returns>
    public bool CanPerformSelection()
    {
        return IsConnected;
    }
}
