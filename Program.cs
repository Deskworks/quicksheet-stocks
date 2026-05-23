using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;

/// <summary>
/// QuickSheet Stocks Extension — live stock and crypto quotes via Yahoo Finance.
/// Prefix: "stocks". Usage: "stocks: AAPL" or "stocks: AAPL, MSFT, BTC-USD".
/// No API key required. Data refreshes every 60 seconds.
/// </summary>
class Program
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(12)
    };

    // Cache: symbol -> (quote, fetchedAt)
    private static readonly Dictionary<string, (Quote q, DateTime fetchedAt)> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(60);

    static void Main()
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0");

        string? line;
        while ((line = Console.ReadLine()) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            try
            {
                using var doc = JsonDocument.Parse(line);
                string? type = doc.RootElement.TryGetProperty("type", out var tp) ? tp.GetString() : null;

                switch (type)
                {
                    case "init":
                        HandleInit();
                        break;
                    case "activate":
                        HandleActivate(doc.RootElement);
                        break;
                    case "deactivate":
                        break;
                }
            }
            catch (Exception ex)
            {
                SendJson(new { type = "error", id = "", message = $"Parse error: {ex.Message}" });
            }
        }
    }

    static void HandleInit()
    {
        SendJson(new
        {
            type = "register",
            prefix = "stocks",
            name = "Stocks & Crypto Ticker",
            version = "1.0.0"
        });
        SendLog("Stocks & Crypto Ticker registered. Prefix: 'stocks'. Usage: stocks: AAPL or stocks: AAPL, MSFT, BTC-USD");
    }

    static void HandleActivate(JsonElement root)
    {
        string id = root.TryGetProperty("id", out var idProp) ? idProp.GetString() ?? "" : "";

        string[] symbols = [];
        if (root.TryGetProperty("params", out var paramsProp) && paramsProp.ValueKind == JsonValueKind.Array)
        {
            symbols = paramsProp.EnumerateArray()
                .Select(p => p.GetString()?.Trim().ToUpperInvariant() ?? "")
                .Where(p => p.Length > 0)
                .ToArray();
        }

        if (symbols.Length == 0)
        {
            SendCells(id, [
                (0, 0, "⚠️  Usage: stocks: TICKER [, TICKER2, ...]"),
                (1, 0, "Examples: stocks: AAPL"),
                (2, 0, "         stocks: AAPL, MSFT, GOOGL"),
                (3, 0, "         stocks: BTC-USD, ETH-USD"),
            ]);
            return;
        }

        var cells = new List<(int r, int c, string v)>();

        if (symbols.Length == 1)
        {
            // Detail view for a single ticker
            var q = FetchQuote(symbols[0]);
            if (q == null)
            {
                SendCells(id, [(0, 0, $"❌ Could not fetch: {symbols[0]}")]);
                return;
            }
            BuildDetailView(cells, q);
        }
        else
        {
            // Comparison table for multiple tickers
            BuildTableView(cells, symbols);
        }

        SendCells(id, cells);
    }

    static void BuildDetailView(List<(int r, int c, string v)> cells, Quote q)
    {
        double change = q.Price - q.PreviousClose;
        double changePct = q.PreviousClose != 0 ? change / q.PreviousClose * 100 : 0;
        string arrow = change >= 0 ? "▲" : "▼";
        string sign = change >= 0 ? "+" : "";

        // Row 0: Name and ticker
        cells.Add((0, 0, $"📈 {q.Name}"));
        cells.Add((0, 1, $"({q.Symbol})"));

        // Row 1: Price and change
        cells.Add((1, 0, $"{q.Currency} {q.Price:F2}"));
        cells.Add((1, 1, $"{arrow} {sign}{change:F2}  {sign}{changePct:F2}%"));

        // Row 2: Day range
        cells.Add((2, 0, $"Day:  {q.DayLow:F2} – {q.DayHigh:F2}"));

        // Row 3: 52W range
        cells.Add((3, 0, $"52W:  {q.Week52Low:F2} – {q.Week52High:F2}"));

        // Row 4: Volume
        cells.Add((4, 0, $"Vol:  {FormatVolume(q.Volume)}"));

        // Row 5: market cap (if available)
        if (q.MarketCap > 0)
            cells.Add((5, 0, $"MCap: {FormatVolume(q.MarketCap)}"));

        // Row 6: timestamp
        cells.Add((6, 0, $"via Yahoo Finance · {DateTime.UtcNow:HH:mm} UTC"));
    }

    static void BuildTableView(List<(int r, int c, string v)> cells, string[] symbols)
    {
        // Header row
        cells.Add((0, 0, "Ticker"));
        cells.Add((0, 1, "Price"));
        cells.Add((0, 2, "Change"));
        cells.Add((0, 3, "%Change"));

        int row = 1;
        foreach (var symbol in symbols)
        {
            var q = FetchQuote(symbol);
            if (q == null)
            {
                cells.Add((row, 0, symbol));
                cells.Add((row, 1, "—"));
                cells.Add((row, 2, "fetch error"));
                cells.Add((row, 3, "—"));
            }
            else
            {
                double change = q.Price - q.PreviousClose;
                double changePct = q.PreviousClose != 0 ? change / q.PreviousClose * 100 : 0;
                string arrow = change >= 0 ? "▲" : "▼";
                string sign = change >= 0 ? "+" : "";

                cells.Add((row, 0, q.Symbol));
                cells.Add((row, 1, $"{q.Currency} {q.Price:F2}"));
                cells.Add((row, 2, $"{arrow} {sign}{change:F2}"));
                cells.Add((row, 3, $"{sign}{changePct:F2}%"));
            }
            row++;
        }

        // Footer
        cells.Add((row, 0, $"Yahoo Finance · {DateTime.UtcNow:HH:mm} UTC"));
    }

    static Quote? FetchQuote(string symbol)
    {
        if (Cache.TryGetValue(symbol, out var cached) &&
            DateTime.UtcNow - cached.fetchedAt < CacheTtl)
        {
            return cached.q;
        }

        try
        {
            string url = $"https://query1.finance.yahoo.com/v8/finance/chart/{Uri.EscapeDataString(symbol)}?interval=1d&range=1d";
            var json = Http.GetStringAsync(url).GetAwaiter().GetResult();
            using var doc = JsonDocument.Parse(json);

            var result = doc.RootElement
                .GetProperty("chart")
                .GetProperty("result");

            if (result.ValueKind != JsonValueKind.Array || result.GetArrayLength() == 0)
                return null;

            var meta = result[0].GetProperty("meta");

            var q = new Quote
            {
                Symbol = symbol.ToUpperInvariant(),
                Name = meta.TryGetProperty("longName", out var ln) ? ln.GetString() ?? symbol :
                       meta.TryGetProperty("shortName", out var sn) ? sn.GetString() ?? symbol : symbol,
                Currency = meta.TryGetProperty("currency", out var cur) ? cur.GetString() ?? "USD" : "USD",
                Price = meta.TryGetProperty("regularMarketPrice", out var rmp) ? rmp.GetDouble() : 0,
                PreviousClose = meta.TryGetProperty("chartPreviousClose", out var cpc) ? cpc.GetDouble() :
                                meta.TryGetProperty("previousClose", out var pc) ? pc.GetDouble() : 0,
                DayHigh = meta.TryGetProperty("regularMarketDayHigh", out var dh) ? dh.GetDouble() : 0,
                DayLow = meta.TryGetProperty("regularMarketDayLow", out var dl) ? dl.GetDouble() : 0,
                Week52High = meta.TryGetProperty("fiftyTwoWeekHigh", out var w52h) ? w52h.GetDouble() : 0,
                Week52Low = meta.TryGetProperty("fiftyTwoWeekLow", out var w52l) ? w52l.GetDouble() : 0,
                Volume = meta.TryGetProperty("regularMarketVolume", out var vol) ? vol.GetInt64() : 0,
                MarketCap = meta.TryGetProperty("marketCap", out var mc) ? mc.GetInt64() : 0,
            };

            Cache[symbol] = (q, DateTime.UtcNow);
            return q;
        }
        catch (Exception ex)
        {
            SendLog($"Fetch failed for {symbol}: {ex.Message}");
            return null;
        }
    }

    static string FormatVolume(long n)
    {
        return n switch
        {
            >= 1_000_000_000_000 => $"{n / 1_000_000_000_000.0:F2}T",
            >= 1_000_000_000 => $"{n / 1_000_000_000.0:F2}B",
            >= 1_000_000 => $"{n / 1_000_000.0:F2}M",
            >= 1_000 => $"{n / 1_000.0:F1}K",
            _ => n.ToString()
        };
    }

    static void SendCells(string id, List<(int r, int c, string v)> cells)
    {
        var cellObjects = cells.Select(x => new { r = x.r, c = x.c, v = x.v }).ToArray();
        SendJson(new { type = "write", id, cells = cellObjects });
    }

    static void SendJson(object obj)
    {
        string json = JsonSerializer.Serialize(obj, JsonOpts);
        Console.WriteLine(json);
        Console.Out.Flush();
    }

    static void SendLog(string message)
    {
        SendJson(new { type = "log", message });
    }
}

record Quote
{
    public string Symbol { get; init; } = "";
    public string Name { get; init; } = "";
    public string Currency { get; init; } = "USD";
    public double Price { get; init; }
    public double PreviousClose { get; init; }
    public double DayHigh { get; init; }
    public double DayLow { get; init; }
    public double Week52High { get; init; }
    public double Week52Low { get; init; }
    public long Volume { get; init; }
    public long MarketCap { get; init; }
}
