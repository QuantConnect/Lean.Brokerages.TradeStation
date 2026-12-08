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
        var blockingOptionCollection = new BlockingCollection<Symbol>();

        Task.Run(async () =>
        {
            var underlying = symbol.Underlying;
            string brokerageSymbol, underlyingTicker, optionTicker;
            if (symbol.SecurityType == SecurityType.Option && symbol.ID.Symbol == underlying.ID.Symbol)
            {
                // A default equity option root trades under the underlying's current ticker (GOOGL), not its SID's first one (GOOG).
                // The mapper isn't asked: it would cache a stale Value (GOOG) as this underlying.
                brokerageSymbol = underlyingTicker = optionTicker = TradeStationSymbolMapper.GetEquityTicker(underlying, DateTime.UtcNow);
            }
            else
            {
                brokerageSymbol = _symbolMapper.GetBrokerageSymbol(underlying);
                underlyingTicker = underlying.Value;
                optionTicker = symbol.ID.Symbol;
            }
            await foreach (var optionParameters in _tradeStationApiClient.GetOptionExpirationsAndStrikes(brokerageSymbol))
            {
                var ticker = TakeCorrectSymbolByExpirationType(optionParameters.expirationType, underlyingTicker, optionTicker);

                if (ticker != optionTicker)
                {
                    // Skip this iteration if the ticker does not match the main symbol (e.g., NDXP 3JLXPT2SU). 
                    // This ensures we only process options data relevant to the current symbol.
                    continue;
                }

                foreach (var optionStrike in optionParameters.strikes)
                {
                    foreach (var right in _optionRights)
                    {
                        blockingOptionCollection.Add(_symbolMapper.GetLeanSymbol(ticker, symbol.SecurityType, Market.USA,
                            optionParameters.expirationDate, optionStrike, right));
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
