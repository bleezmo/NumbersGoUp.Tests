using System.Text.Json.Nodes;

namespace NumbersGoUp.Tests
{
    /// <summary>Option chain responses in the shape Schwab's /marketdata/v1/chains returns.</summary>
    internal static class OptionChainFixtures
    {
        /// <summary>One contract, with the fields Schwab returns (values from a real MSFT response).</summary>
        public static JsonObject Contract(string symbol, string putCall, DateTime expiration, double strike, double? bid, double? ask,
                                          bool nonStandard = false, bool mini = false, double volatility = 37.928, int daysToExpiration = 183) => new()
        {
            ["putCall"] = putCall,
            ["symbol"] = $"{symbol,-6}{expiration:yyMMdd}{putCall[0]}{(long)(strike * 1000):00000000}",
            ["description"] = $"{symbol} {expiration:MM/dd/yyyy} {strike:0.00} {putCall[0]}",
            ["exchangeName"] = "OPR",
            ["bid"] = bid,
            ["ask"] = ask,
            ["last"] = 74.5,
            ["mark"] = bid != null && ask != null ? Math.Round((bid.Value + ask.Value) / 2, 2) : null,
            ["bidSize"] = 19,
            ["askSize"] = 17,
            ["bidAskSize"] = "19X17",
            ["totalVolume"] = 3,
            ["quoteTimeInLong"] = 1797455700014,
            ["tradeTimeInLong"] = 1797361562091,
            ["volatility"] = volatility,
            ["delta"] = 0.698,
            ["openInterest"] = 42,
            ["strikePrice"] = strike,
            ["expirationDate"] = $"{expiration:yyyy-MM-dd}T20:00:00.000+00:00",
            ["daysToExpiration"] = daysToExpiration,
            ["expirationType"] = "S",
            ["multiplier"] = 100.0,
            ["settlementType"] = "P",
            ["nonStandard"] = nonStandard,
            ["mini"] = mini,
            ["inTheMoney"] = putCall == "CALL"
        };

        /// <summary>A SUCCESS response with the given contracts grouped as Schwab does: side, then "date:days", then strike.</summary>
        public static JsonObject Chain(string symbol, double underlyingPrice, params JsonObject[] contracts)
        {
            JsonObject Map(string putCall)
            {
                var map = new JsonObject();
                foreach (var byExpiration in contracts.Where(c => (string)c["putCall"]! == putCall).GroupBy(c => $"{((string)c["expirationDate"]!)[..10]}:{(int)c["daysToExpiration"]!}"))
                {
                    var strikes = new JsonObject();
                    foreach (var byStrike in byExpiration.GroupBy(c => ((double)c["strikePrice"]!).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)))
                    {
                        strikes[byStrike.Key] = new JsonArray(byStrike.Select(c => (JsonNode)JsonNode.Parse(c.ToJsonString())!).ToArray());
                    }
                    map[byExpiration.Key] = strikes;
                }
                return map;
            }
            return new JsonObject
            {
                ["symbol"] = symbol,
                ["status"] = "SUCCESS",
                ["underlying"] = null,
                ["strategy"] = "SINGLE",
                ["interestRate"] = 4.275,
                ["underlyingPrice"] = underlyingPrice,
                ["volatility"] = 29.0,
                ["numberOfContracts"] = contracts.Length,
                ["isChainTruncated"] = false,
                ["callExpDateMap"] = Map("CALL"),
                ["putExpDateMap"] = Map("PUT")
            };
        }

        /// <summary>Calls and puts at the given strikes for one expiration, bid = 1 + strike/100 and ask = bid + 0.2.</summary>
        public static JsonObject[] Strikes(string symbol, DateTime expiration, params double[] strikes) =>
            strikes.SelectMany(s => new[] { "CALL", "PUT" }.Select(pc => Contract(symbol, pc, expiration, s, 1 + s / 100, 1.2 + s / 100))).ToArray();
    }
}
