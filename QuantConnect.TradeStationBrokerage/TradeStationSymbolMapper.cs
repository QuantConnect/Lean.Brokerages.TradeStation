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
using QuantConnect.Securities;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using QuantConnect.Securities.IndexOption;
using QuantConnect.Brokerages.TradeStation.Models.Enums;

namespace QuantConnect.Brokerages.TradeStation;

/// <summary>
/// Provides the mapping between Lean symbols and brokerage specific symbols.
/// </summary>
public class TradeStationSymbolMapper : ISymbolMapper
{
    /// <summary>
    /// Regular expression pattern for parsing a position option symbol.
    /// </summary>
    private readonly string _optionPatternRegex = @"^(?<symbol>[A-Z]+)\s(?<expiryDate>\d{6})(?<optionRight>[CP])(?<strikePrice>\d+(\.\d+)?)$";

    /// <summary>
    /// A concurrent dictionary that maps brokerage symbols to Lean symbols.
    /// </summary>
    /// <remarks>
    /// Uses a case-insensitive comparer because TradeStation's streaming API occasionally
    /// delivers quote events with lowercase tickers (e.g. "spy", "mesu26") even though the
    /// keys were stored in uppercase by <see cref="GetBrokerageSymbol"/>.
    /// </remarks>
    private readonly ConcurrentDictionary<string, Symbol> _leanSymbolByBrokerageSymbol = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Represents a set of supported security types.
    /// </summary>
    /// <remarks>
    /// This HashSet contains the supported security types that are allowed within the system.
    /// </remarks>
    public readonly HashSet<SecurityType> SupportedSecurityType = new() { SecurityType.Equity, SecurityType.Option, SecurityType.Future, SecurityType.Index, SecurityType.IndexOption };

    /// <summary>
    /// Maps Lean futures root tickers to TradeStation legacy pit-era root tickers.
    /// </summary>
    /// <remarks>
    /// Source: <see href="https://www.tradestation.com/learn/market-basics/futures-options/symbology/futures-plus-symbology/"/>
    /// <seealso href="https://www.tradestation.com/pricing/futures-margin-requirements/"/>
    /// TODO: The link keeps FOP Root mapping.
    /// </remarks>
    private static readonly Dictionary<string, string> LeanRootToBrokerageFutureRoot = new()
    {
        // Major Markets
        { "NKD", "NK" }, { "RX", "REI" },
        // Interest Rates
        { "TN", "TEN" }, { "ZB", "US" }, { "ZF", "FV" }, { "ZN", "TY" }, { "ZT", "TU" }, { "GE", "ED" },
        // Currencies
        { "6A", "AD" }, { "6B", "BP" }, { "6C", "CD" }, { "6E", "EC" }, { "6J", "JY" },
        { "6L", "BR" }, { "6M", "MP1" }, { "6N", "NE1" }, { "6R", "RU" }, { "6S", "SF" }, { "6Z", "RA" },
        // Grains
        { "KE", "KW" }, { "ZC", "C" }, { "ZL", "BO" }, { "ZM", "SM" }, { "ZO", "O" },
        { "ZS", "S" }, { "ZW", "W" },
        // Meats
        { "GF", "FC" }, { "HE", "LH" }, { "LE", "LC" },
        // Forestry
        { "LBS", "LB" },
        // Energies
        { "B", "BRN" }
    };

    /// <summary>
    /// Reverse of <see cref="LeanRootToBrokerageFutureRoot"/>: TradeStation root → Lean root.
    /// </summary>
    private static readonly Dictionary<string, string> BrokerageRootToLeanFutureRoot =
        LeanRootToBrokerageFutureRoot.ToDictionary(kvp => kvp.Value, kvp => kvp.Key);

    /// <summary>
    /// Converts a Lean symbol instance to a brokerage symbol
    /// </summary>
    /// <param name="symbol">A Lean symbol instance</param>
    /// <returns> The brokerage symbol</returns>
    /// <exception cref="NotImplementedException">The lean security type is not implemented.</exception>
    public string GetBrokerageSymbol(Symbol symbol)
    {
        var brokerageSymbol = string.Empty;
        switch (symbol.SecurityType)
        {
            case SecurityType.Equity:
                brokerageSymbol = symbol.Value;
                break;
            case SecurityType.Index:
                brokerageSymbol = "$" + symbol.Value + ".X";
                break;
            case SecurityType.Option:
            case SecurityType.IndexOption:
                brokerageSymbol = GenerateBrokerageOption(symbol);
                break;
            case SecurityType.Future:
                brokerageSymbol = GenerateBrokerageFuture(symbol);
                break;
            default:
                throw new NotImplementedException($"{nameof(TradeStationSymbolMapper)}.{nameof(GetBrokerageSymbol)}: " +
                    $"The security type '{symbol.SecurityType}' is not supported.");
        }
        _leanSymbolByBrokerageSymbol[brokerageSymbol] = symbol;
        return brokerageSymbol;
    }

    /// <summary>
    /// Generates a brokerage future string based on the provided symbol.
    /// </summary>
    /// <param name="symbol">The symbol object containing information about the future.</param>
    /// <returns>A string representing the brokerage future.</returns>
    /// <example>{ESZ24}</example>
    private string GenerateBrokerageFuture(Symbol symbol)
    {
        var leanRoot = symbol.ID.Symbol;
        var ticker = SymbolRepresentation.GenerateFutureTicker(leanRoot, symbol.ID.Date, includeExpirationDate: false);
        if (LeanRootToBrokerageFutureRoot.TryGetValue(leanRoot, out var brokerageRoot))
        {
            return brokerageRoot + ticker.Substring(leanRoot.Length);
        }
        return ticker;
    }

    /// <summary>
    /// Generates a brokerage option string based on the Lean symbol.
    /// </summary>
    /// <param name="symbol">The symbol object containing information about the option.</param>
    /// <returns>A string representing the brokerage option.</returns>
    /// <example>{AAPL 240510C167.5}</example>
    private string GenerateBrokerageOption(Symbol symbol)
    {
        var ticker = symbol.ID.SecurityType == SecurityType.IndexOption
            ? symbol.Canonical.Value.Replace("?", string.Empty)
            : GetEquityTicker(symbol.Underlying, DateTime.UtcNow);
        // TradeStation rejects strikes with trailing zeros (327.500 -> 327.5); keep the separator culture-invariant
        return $"{ticker} {symbol.ID.Date:yyMMdd}{symbol.ID.OptionRight.ToString()[0]}{symbol.ID.StrikePrice.NormalizeToStr()}";
    }

    /// <summary>
    /// Gets the ticker an equity trades under on its exchange's date at <paramref name="utcTime"/>, resolved by its SID.
    /// </summary>
    /// <param name="equity">The equity symbol.</param>
    /// <param name="utcTime">The time, in UTC.</param>
    /// <returns>The equity's ticker on that date, or its own ticker when it was created without Lean's mapping.</returns>
    internal static string GetEquityTicker(Symbol equity, DateTime utcTime)
    {
        if (equity.ID.Date == SecurityIdentifier.DefaultDate)
        {
            // An unmapped SID doesn't tell which company its ticker belongs to, so the ticker itself is the request
            return equity.Value;
        }
        return SecurityIdentifier.Ticker(equity, GetEquityExchangeDate(utcTime));
    }

    /// <summary>
    /// Gets the date on the exchanges of TradeStation's equities, all in New York, at <paramref name="utcTime"/>.
    /// </summary>
    /// <param name="utcTime">The time, in UTC.</param>
    /// <returns>The exchange date, read without the market hours database, which a deployment can lack.</returns>
    internal static DateTime GetEquityExchangeDate(DateTime utcTime)
    {
        return utcTime.ConvertFromUtc(TimeZones.NewYork).Date;
    }

    /// <summary>
    /// Attempts to map a TradeStation brokerage symbol to a Lean symbol.
    /// </summary>
    /// <param name="brokerageSymbol">The brokerage symbol to be mapped to a Lean symbol.</param>
    /// <param name="tradeStationAssetType">The asset type of the TradeStation symbol, used to determine the corresponding Lean security type.</param>
    /// <param name="expirationDateTime">The expiration date and time for the symbol, relevant for options or futures.</param>
    /// <param name="leanSymbol">When this method returns, contains the Lean symbol if mapping was successful; otherwise, contains the default value of <see cref="Symbol"/>.</param>
    /// <returns>
    /// <c>true</c> if the Lean symbol was successfully mapped; otherwise, <c>false</c>.
    /// </returns>
    public bool TryGetLeanSymbol(string brokerageSymbol, TradeStationAssetType tradeStationAssetType, DateTime expirationDateTime, out Symbol leanSymbol)
    {
        if (_leanSymbolByBrokerageSymbol.TryGetValue(brokerageSymbol, out leanSymbol))
        {
            return true;
        }

        try
        {
            var ticker = brokerageSymbol;
            var optionRight = default(OptionRight);
            var strikePrice = default(decimal);
            switch (tradeStationAssetType)
            {
                case TradeStationAssetType.StockOption:
                    (ticker, optionRight, strikePrice) = ParsePositionOptionSymbol(brokerageSymbol);
                    break;
                case TradeStationAssetType.IndexOption:
                    (ticker, optionRight, strikePrice) = ParsePositionOptionSymbol(brokerageSymbol);
                    ticker = ConvertIndexBrokerageTickerInLeanTicker(ticker);
                    break;
                case TradeStationAssetType.Future:
                    // ParseFutureTicker just splits the raw brokerage ticker (root + month + year) — no Lean mapping applied.
                    var brokerageRoot = SymbolRepresentation.ParseFutureTicker(brokerageSymbol).Underlying;
                    if (!BrokerageRootToLeanFutureRoot.TryGetValue(brokerageRoot, out ticker))
                    {
                        ticker = brokerageRoot;
                    }
                    break;
                case TradeStationAssetType.Index:
                    ticker = ConvertIndexBrokerageTickerInLeanTicker(ticker);
                    break;
            }

            leanSymbol = GetLeanSymbol(ticker, tradeStationAssetType.ConvertAssetTypeToSecurityType(), expirationDate: expirationDateTime, strike: strikePrice, optionRight: optionRight);

            _leanSymbolByBrokerageSymbol[brokerageSymbol] = leanSymbol;

            return true;
        }
        catch
        {
            leanSymbol = default;
            return false;
        }
    }

    /// <summary>
    /// Converts a brokerage symbol to a Lean symbol instance
    /// </summary>
    /// <param name="ticker">The brokerage symbol</param>
    /// <param name="securityType">The security type</param>
    /// <param name="market">The market</param>
    /// <param name="expirationDate">Expiration date of the security(if applicable)</param>
    /// <param name="strike">The strike of the security (if applicable)</param>
    /// <param name="optionRight">The option right of the security (if applicable)</param>
    /// <returns>A new Lean Symbol instance</returns>
    /// <exception cref="NotImplementedException">The security type is not implemented or not supported.</exception>
    public Symbol GetLeanSymbol(string ticker, SecurityType securityType, string market = Market.USA, DateTime expirationDate = default, decimal strike = 0, OptionRight optionRight = OptionRight.Call)
    {
        switch (securityType)
        {
            case SecurityType.Index:
            case SecurityType.Equity:
                return Symbol.Create(ticker, securityType, market);
            case SecurityType.Option:
                var underlying = Symbol.Create(ticker, SecurityType.Equity, market);
                return Symbol.CreateOption(underlying, underlying.ID.Market, SecurityType.Option.DefaultOptionStyle(), optionRight, strike, expirationDate);
            case SecurityType.IndexOption:
                return GetIndexOptionByBrokerageSymbol(ticker, securityType, market, expirationDate, strike, optionRight);
            case SecurityType.Future:
                if (!SymbolPropertiesDatabase.FromDataFolder().TryGetMarket(ticker, SecurityType.Future, out market))
                {
                    market = DefaultBrokerageModel.DefaultMarketMap[SecurityType.Future];
                }
                return Symbol.CreateFuture(ticker, market, expirationDate);
            default:
                throw new NotImplementedException($"{nameof(TradeStationSymbolMapper)}.{nameof(GetLeanSymbol)}: " +
                    $"The security type '{securityType}' with brokerage symbol '{ticker}' is not supported.");
        }
    }

    /// <summary>
    /// Parses a position option symbol into its components.
    /// </summary>
    /// <param name="optionSymbol">The option symbol to parse.</param>
    /// <returns>
    /// A tuple containing the parsed components of the option symbol:
    /// - symbol: The stock symbol.
    /// - expiryDate: The expiry date of the option.
    /// - optionRight: The option right (Call or Put).
    /// - strikePrice: The strike price of the option.
    /// </returns>
    /// <exception cref="FormatException">Thrown when the option symbol has an invalid format.</exception>
    protected (string symbol, OptionRight optionRight, decimal strikePrice) ParsePositionOptionSymbol(string optionSymbol)
    {
        // Match the pattern against the option symbol
        var match = Regex.Match(optionSymbol, _optionPatternRegex);

        if (!match.Success)
        {
            throw new FormatException($"{nameof(TradeStationSymbolMapper)}.{nameof(ParsePositionOptionSymbol)}: Invalid option symbol format: {optionSymbol}");
        }

        // Extract matched groups
        var symbol = match.Groups["symbol"].Value;
        var expiryDate = DateTime.ParseExact(match.Groups["expiryDate"].Value, "yyMMdd", null);
        var optionRight = match.Groups["optionRight"].Value[0] switch
        {
            'C' => OptionRight.Call,
            'P' => OptionRight.Put,
            _ => throw new ArgumentException($"{nameof(TradeStationSymbolMapper)}.{nameof(ParsePositionOptionSymbol)}: Invalid option right '{match.Groups["optionRight"].Value[0]}'. Expected 'C' or 'P'.")
        };

        var strikePrice = decimal.Parse(match.Groups["strikePrice"].Value);

        return (symbol, optionRight, strikePrice);
    }

    /// <summary>
    /// Maps a brokerage index option symbol to a Lean <see cref="Symbol"/> object.
    /// </summary>
    /// <param name="brokerageSymbol">The brokerage-specific symbol for the index option, expected to start with '$'.</param>
    /// <param name="securityType">The type of security. Must be <see cref="SecurityType.IndexOption"/>.</param>
    /// <param name="market">The market in which the security is traded.</param>
    /// <param name="expirationDate">The expiration date of the option.</param>
    /// <param name="strike">The strike price of the option.</param>
    /// <param name="optionRight">The option type: <see cref="OptionRight.Call"/> or <see cref="OptionRight.Put"/>.</param>
    /// <returns>A Lean <see cref="Symbol"/> representing the index option.</returns>
    /// <exception cref="ArgumentException">Thrown if <paramref name="securityType"/> is not <see cref="SecurityType.IndexOption"/>.</exception>
    private Symbol GetIndexOptionByBrokerageSymbol(string ticker, SecurityType securityType, string market, DateTime expirationDate, decimal strike, OptionRight optionRight)
    {
        if (securityType != SecurityType.IndexOption)
        {
            throw new ArgumentException($"{nameof(TradeStationSymbolMapper)}.{nameof(GetIndexOptionByBrokerageSymbol)}: Expected {SecurityType.IndexOption}, but received {securityType}.");
        }

        var underlyingIndex = Symbol.Create(IndexOptionSymbol.MapToUnderlying(ticker), SecurityType.Index, market);
        return Symbol.CreateOption(underlyingIndex, ticker, underlyingIndex.ID.Market, SecurityType.IndexOption.DefaultOptionStyle(), optionRight, strike, expirationDate);
    }

    /// <summary>
    /// Converts an index brokerage ticker to a Lean-compatible ticker by removing specific characters.
    /// </summary>
    /// <param name="indexBrokerageTicker">The brokerage-specific ticker for an index, typically containing special characters like '$' and '.X'.</param>
    /// <returns>
    /// A Lean-compatible ticker string with the '$' and '.X' characters removed.
    /// </returns>
    /// <example>
    /// Input: "$RUTW.X"  
    /// Output: "RUTW"
    /// </example>
    private static string ConvertIndexBrokerageTickerInLeanTicker(string indexBrokerageTicker)
    {
        return indexBrokerageTicker.Replace("$", string.Empty).Replace(".X", string.Empty);
    }
}
