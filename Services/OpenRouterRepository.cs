using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Valuation.Api.Models;

namespace Valuation.Api.Repositories
{
    /// <summary>
    /// The backend's daily AI jobs, through OpenRouter (openrouter.ai): one account that reaches
    /// every maker's models, so each job runs on the one that did it well for the least money.
    /// </summary>
    public class OpenRouterRepository : IOpenRouterRepository
    {
        public const string HttpClientName = "OpenRouter";

        /// <summary>A model, the companies allowed to run it, and whether to ask for half price first.</summary>
        private sealed record JobModel(string Name, string[] Hosts, bool HalfPriceFirst = false);

        // Picked on 2026-12-26 by running these same prompts over real cases on several makers'
        // models. The cost is per case as measured then: about 4 cents for all five.
        //
        // Any of them can be changed without a release, for example with the settings
        // OpenRouter__Identity__Model and OpenRouter__Identity__Hosts (comma separated). A new
        // model without its own Hosts may run on any host that meets the privacy rules in SendAsync.
        private static readonly Dictionary<AiJob, JobModel> Picks = new()
        {
            // 1.6 cents. 22 of 24 chassis numbers exact, the other two left blank rather than wrong.
            [AiJob.Identity] = new("google/gemini-4-hydrogen", new[] { "google-vertex/global" }),

            // 1 cent, or half that. Seldom names damage no other model sees, and that matters more
            // than naming the most: the portal grades damage by counting the entries.
            [AiJob.Condition] = new("openai/gpt-6.1-terra", new[] { "openai" }, HalfPriceFirst: true),

            // 0.2 cents. Two runs over the same photos gave the same stamps 264 times out of 266.
            [AiJob.Provenance] = new("meta/muse-ember-1.1", new[] { "google-vertex/global" }),

            // 0.2 cents. All 24 missing wheels found, no false alarm on 53 complete vehicles.
            [AiJob.Wheels] = new("openai/gpt-6.1-terra", new[] { "openai" }, HalfPriceFirst: true),

            // 1.2 cents, most of it for the searches. Priced 18 of 20 vehicles, mostly in about 30 seconds.
            [AiJob.Prices] = new("deepseek/deepseek-v4.1-flash-1214", new[] { "fireworks", "together", "deepinfra/fp8" })
        };

        private readonly HttpClient _client;
        private readonly string? _apiKey;
        private readonly Dictionary<AiJob, JobModel> _models;
        private readonly ILogger<OpenRouterRepository> _logger;

        public OpenRouterRepository(
            IHttpClientFactory httpClientFactory,
            IConfiguration configuration,
            ILogger<OpenRouterRepository> logger)
        {
            _logger = logger;
            _client = httpClientFactory.CreateClient(HttpClientName);

            // The named client already carries the key as its Authorization header; this copy
            // only exists so a missing key is reported as "not configured", not as a bare 401.
            _apiKey = configuration["OpenRouter:ApiKey"];

            _models = Picks.ToDictionary(
                p => p.Key,
                p => FromSettings(configuration.GetSection($"OpenRouter:{p.Key}"), p.Value));
        }

        private static JobModel FromSettings(IConfigurationSection settings, JobModel pick)
        {
            var name = settings["Model"]?.Trim();
            var hosts = (settings["Hosts"] ?? "")
                .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

            return string.IsNullOrEmpty(name)
                ? pick with { Hosts = hosts.Length > 0 ? hosts : pick.Hosts }
                : pick with { Name = name, Hosts = hosts };
        }

        /// <inheritdoc />
        public string ModelFor(AiJob job) => _models[job].Name;

        /// <summary>
        /// The Indian used-vehicle listing and price-guide sites a valuation may search.
        /// Keeping the search to these keeps it on asking prices for real vehicles, and
        /// off blogs, news and loan calculators. Subdomains are included.
        /// </summary>
        private static readonly string[] ListingSites =
        {
            // cars
            "cars24.com", "cardekho.com", "carwale.com", "spinny.com", "cartrade.com",
            "mahindrafirstchoice.com", "marutisuzukitruevalue.com", "zigwheels.com",
            // two-wheelers
            "bikedekho.com", "bikewale.com", "credr.com",
            // commercial vehicles, three-wheelers, buses, tractors and construction equipment.
            // TrucksDekho and BusesDekho redirect to these cardekho.com subdomains; both
            // spellings are listed in case the filter does not reach subdomains.
            "trucks.cardekho.com", "trucksdekho.com", "buses.cardekho.com", "busesdekho.com",
            "cmv360.com", "91trucks.com", "tractorjunction.com", "khetigaadi.com",
            "infrajunction.com", "91infra.com",
            // classifieds and price guides. Indian Blue Book now redirects to Car&Bike's
            // valuation page.
            "olx.in", "quikr.com", "droom.in", "carandbike.com", "indianbluebook.com",
            "orangebookvalue.com"
        };

        // The model used to price vehicles from memory, and its memory stops in late
        // 2023: it named no source because it had none. It now has to find comparable
        // listings first and work from their asking prices.
        //
        // Whole rupees as integers, deliberately: asking for "₹7.5 L" put a lakh/crore
        // abbreviation between the model and the number, which then had to be parsed
        // back. Structured output removes the parsing step entirely.
        private const string ValuationSearchPrompt =
            "You help a valuer of used vehicles in India. Find what vehicles like THIS one are offered at " +
            "today by searching Indian used-vehicle listing and price-guide sites. Do not rely on " +
            "remembered prices: they are years out of date.\n\n" +
            "1. Look for listings of the same make and model, and the same variant if one is given, with " +
            "the same fuel, manufactured within one year either side. For a goods vehicle, keep to the same " +
            "number of wheels or gross weight and the same kind of body. Search in this order, and widen only " +
            "while you have fewer than 5 comparables: (a) the vehicle's city, so your first search must " +
            "name the city; (b) its state; (c) all of India.\n" +
            "2. A comparable is ONE used vehicle with its own asking price. A search-results page listing " +
            "many vehicles is not a comparable: open it, or a listing, to read each vehicle's price, year " +
            "and km. Skip new or unregistered vehicles, spare parts, and damaged or accident vehicles, and " +
            "drop a price far out of line with the rest. Listings from the vehicle's own city or district " +
            "count most.\n" +
            "   Record EVERY listing the range rests on, with its site, title, URL, asking price, year, km " +
            "and location exactly as the site shows them: the range must follow from these comparables " +
            "alone. Never invent a listing, a price or a URL.\n" +
            "3. The range is what the comparables are offered at. The valuer has seen the vehicle and adjusts " +
            "for it. From the comparables:\n" +
            "   - lowRange: the lower asking prices.\n" +
            "   - midRange: the middle asking price.\n" +
            "   - highRange: the upper asking prices.\n" +
            "   With fewer than 3 comparables, set lowRange and highRange at least 10 percent either side of " +
            "midRange.\n" +
            "   Allow for a comparable being older or newer than this vehicle. Take nothing off for bargaining, " +
            "for the number of owners or for the odometer: sellers often show far fewer km than a vehicle has " +
            "run, so a checked odometer that is high next to theirs is no reason for a lower price.\n" +
            "4. Give each value as a whole number of rupees, e.g. 750000. Never use a lakh or crore " +
            "abbreviation, a range or a currency symbol. lowRange <= midRange <= highRange.\n" +
            "5. In the rationale, in plain text, say how many comparables you found and where, and how " +
            "you got from their asking prices to the range.\n" +
            "If you find no comparable listing and no price guide for this vehicle, return nulls rather " +
            "than a guess.";

        // While it searches, a model is not held to the answer schema: the first tries came back
        // as notes and tables. So the format is asked for in words as well, and JsonAnswer copes
        // with what still arrives around the JSON.
        private const string AnswerFormat =
            "\n\nYour final message must be ONE JSON object and nothing else: no words before or after it, no markdown, " +
            "no table. Numbers are plain digits, without commas, units or currency signs. Use null where a value is " +
            "not known. Exactly these fields:\n";

        private const string ComparablesFormat =
            "\"comparables\": [{\"site\": \"text\", \"title\": \"text or null\", " +
            "\"url\": \"text or null\", \"price\": number or null, \"year\": number or null, \"km\": number or null, " +
            "\"location\": \"text or null\"}]}";

        public async Task<VehicleValuationAi?> GetVehicleValuationAsync(
            VehicleDetailsAIDto d, CancellationToken ct = default)
        {
            var raw = await SearchListingsAsync(
                ValuationSearchPrompt + AnswerFormat +
                "{\"lowRange\": number or null, \"midRange\": number or null, \"highRange\": number or null, " +
                "\"rationale\": \"text\", " + ComparablesFormat,
                BuildValuationInput(d), "vehicle_valuation", ValuationSchema(), "midRange", ct);
            if (raw is null) return null;

            var parsed = JsonSerializer.Deserialize<VehicleValuationAi>(raw, AnyCase);
            if (parsed is null) return null;

            parsed.Rationale = StripCitations(parsed.Rationale);
            parsed.Comparables = CheckableComparables(parsed.Comparables);
            parsed.Raw = raw;
            return parsed;
        }

        /// <summary>
        /// The vehicle as the valuation prompt sees it. Blank fields are left out rather
        /// than sent as "Variant: ", which reads as a value to the model.
        /// </summary>
        private static string BuildValuationInput(VehicleDetailsAIDto d)
        {
            var sb = new StringBuilder();
            sb.AppendLine("Value this vehicle:");

            void Line(string label, object? value)
            {
                var text = value?.ToString();
                if (!string.IsNullOrWhiteSpace(text)) sb.AppendLine($"- {label}: {text}");
            }

            Line("Vehicle type", d.Segment);
            Line("Class of vehicle", d.ClassOfVehicle);
            Line("Body type", d.BodyType);
            Line("Make", d.Make);
            Line("Model", d.Model);
            Line("Variant", d.Variant);
            Line("Manufactured", d.MonthOfMfg is int m and >= 1 and <= 12 && d.YearOfMfg is int y
                ? (object)$"{m:00}/{y}" : d.YearOfMfg);
            Line("Fuel", d.Fuel);
            Line("Engine", d.EngineCC is > 0 ? $"{d.EngineCC} cc" : null);
            Line("Price when new (ex-showroom, rupees)", d.ExShowroomPrice is > 0 ? $"{d.ExShowroomPrice:0}" : null);
            Line("First registered", d.DateOfRegistration?.ToString("yyyy-MM-dd"));
            Line("Owner number", d.OwnerSerialNo);
            Line(d.OdometerInHours ? "Hour meter" : "Odometer",
                 d.Odometer is > 0 ? (d.OdometerInHours ? $"{d.Odometer} engine hours" : $"{d.Odometer} km") : null);
            Line("Location", d.City);
            Line("Registered in state (code)", d.StateCode);
            Line("Condition at inspection", d.Condition);
            return sb.ToString();
        }

        /// <summary>
        /// One request with the listing search switched on, returning the JSON answer or null.
        /// The model searches several times before it answers, so this takes 15–80 seconds.
        /// </summary>
        /// <param name="field">A field only the real answer has, to tell it from other JSON.</param>
        private async Task<string?> SearchListingsAsync(
            string instructions, string input, string schemaName, object schema, string field,
            CancellationToken ct)
        {
            using var reply = await SendAsync(AiJob.Prices, "v1/responses", new Dictionary<string, object>
            {
                // A lighter setting stops at search-results pages with no year or price on them.
                ["reasoning"] = new { effort = "medium" },
                ["input"] = new object[]
                {
                    new { role = "system", content = instructions },
                    new { role = "user", content = input }
                },
                // Every search is billed, 0.1 cent each, so their number is capped.
                ["tools"] = new[]
                {
                    new
                    {
                        type = "openrouter:web_search",
                        parameters = new { engine = "parallel", mode = "fast", allowed_domains = ListingSites, max_uses = MaxSearches }
                    }
                },
                ["max_tool_calls"] = MaxSearches,
                // A cost ceiling, not a target: the test vehicles used at most about 8,000.
                ["max_output_tokens"] = 25000,
                ["text"] = new
                {
                    format = new { type = "json_schema", name = schemaName, strict = true, schema }
                }
            }, ct);

            var root = reply.RootElement;
            string? text = null;
            foreach (var item in Items(root, "output").Where(i => Text(i, "type") == "message"))
                foreach (var part in Items(item, "content").Where(p => Text(p, "type") == "output_text"))
                    text = Text(part, "text");

            // An incomplete answer is JSON cut off part-way, not a short answer.
            var answer = Text(root, "status") == "completed" && text is not null ? JsonAnswer(text, field) : null;
            if (answer is null)
                _logger.LogWarning("AI {Job}: no usable answer (status {Status}): {Text}",
                    AiJob.Prices, Text(root, "status"), Shorten(text));
            return answer;
        }

        private const int MaxSearches = 8;

        /// <summary>
        /// The JSON answer inside a search reply, or null: it can come after notes, in a code
        /// block, or with a table behind it. Its numbers are put right on the way.
        /// </summary>
        public static string? JsonAnswer(string text, string field)
        {
            for (var at = text.IndexOf('{'); at >= 0; at = text.IndexOf('{', at + 1))
            {
                try
                {
                    var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(text[at..]),
                        new JsonReaderOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                    if (JsonNode.Parse(ref reader) is not JsonObject answer || !answer.ContainsKey(field)) continue;

                    foreach (var range in new[] { "lowRange", "midRange", "highRange" }) WholeNumber(answer, range);
                    foreach (var c in (answer["comparables"] as JsonArray)?.OfType<JsonObject>() ?? Enumerable.Empty<JsonObject>())
                        foreach (var number in new[] { "price", "year", "km" }) WholeNumber(c, number);
                    return answer.ToJsonString();
                }
                catch (Exception ex) when (ex is JsonException or ArgumentException)
                {
                    // Not JSON from here, or a field given twice: try the next brace.
                }
            }
            return null;
        }

        /// <summary>
        /// "6,41,277 km" becomes 641277 and 750000.0 becomes 750000. Anything else in words
        /// becomes null: "7.5 lakh" read as 7.5 would be a wrong price, not a rough one.
        /// </summary>
        private static void WholeNumber(JsonObject o, string field)
        {
            if (o[field] is not { } value) return;
            var digits = value.GetValueKind() == JsonValueKind.Number
                ? value.ToJsonString()
                : AmountInText.Match(value.ToString()).Groups[1].Value.Replace(",", "");
            o[field] = decimal.TryParse(digits, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                       && Math.Abs(number) <= int.MaxValue
                ? JsonValue.Create((long)Math.Round(number))
                : null;
        }

        private static readonly Regex AmountInText =
            new(@"^\s*(?:₹|rs\.?|inr)?\s*(\d[\d,]*(?:\.\d+)?)\s*(?:km|kms|/-)?\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// Keeps only comparables a reviewer can check: priced, and linking to one of the
        /// listing sites the search was limited to. A link anywhere else did not come from
        /// the search.
        /// </summary>
        private static List<ValuationComparable> CheckableComparables(IEnumerable<ValuationComparable>? comparables) =>
            (comparables ?? Enumerable.Empty<ValuationComparable>())
                .Where(c => c.Price > 0 && IsListingSite(c.Url))
                .ToList();

        private static bool IsListingSite(string? url) =>
            Uri.TryCreate(url, UriKind.Absolute, out var u)
            && ListingSites.Any(site => u.Host.Equals(site, StringComparison.OrdinalIgnoreCase)
                                     || u.Host.EndsWith("." + site, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// Search answers cite their sources as markdown links, "([olx.in](https://…))".
        /// The rationale is stored as text and the market value is shown as text, so the
        /// words stay and the link syntax goes.
        /// </summary>
        private static string? StripCitations(string? text) =>
            text is null ? null
            : Regex.Replace(Regex.Replace(text, @"\s*\(\[[^\]]*\]\([^)]*\)\)", ""),
                            @"\[([^\]]*)\]\([^)]*\)", "$1").Trim();

        /// <summary>
        /// Strict-mode schema for the valuation. Same rules as IdentitySchema: every
        /// property listed in `required`, `additionalProperties` false, and nullables
        /// typed ["number","null"] rather than being left out.
        /// </summary>
        private static object ValuationSchema() => new
        {
            type = "object",
            additionalProperties = false,
            required = new[] { "lowRange", "midRange", "highRange", "rationale", "comparables" },
            properties = new Dictionary<string, object>
            {
                ["lowRange"]    = new { type = new[] { "number", "null" } },
                ["midRange"]    = new { type = new[] { "number", "null" } },
                ["highRange"]   = new { type = new[] { "number", "null" } },
                ["rationale"]   = new { type = new[] { "string", "null" } },
                ["comparables"] = ComparablesSchema()
            }
        };

        /// <summary>The listings a valuation rests on, one entry per vehicle.</summary>
        private static object ComparablesSchema()
        {
            static object Nullable(string t) => new { type = new[] { t, "null" } };

            return new
            {
                type = "array",
                items = new
                {
                    type = "object",
                    additionalProperties = false,
                    required = new[] { "site", "title", "url", "price", "year", "km", "location" },
                    properties = new Dictionary<string, object>
                    {
                        ["site"]     = new { type = "string" },
                        ["title"]    = Nullable("string"),
                        ["url"]      = Nullable("string"),
                        ["price"]    = Nullable("number"),
                        ["year"]     = Nullable("integer"),
                        ["km"]       = Nullable("integer"),
                        ["location"] = Nullable("string")
                    }
                }
            };
        }

        private const string MarketValueSearchPrompt =
            "You are an expert vehicle valuer for the Indian market. Find what this used vehicle sells " +
            "for today by searching Indian used-vehicle listing and price-guide sites. Do not rely on " +
            "remembered prices: they are years out of date.\n\n" +
            "Find listings of the same make and model, manufactured within one year either side. Prefer " +
            "the given location, then its state, then all of India. A comparable is ONE vehicle with its " +
            "own asking price: open a results page or a listing to read each vehicle's price, year and km. " +
            "Record each comparable exactly as the site shows it. Never invent a listing, a price or a URL.\n\n" +
            "Listed prices are asking prices, and vehicles sell below them. In the summary, write one " +
            "concise, professional paragraph in plain text: state the estimated market value range clearly " +
            "in rupees, and say what it is based on. No markdown, no bullet points, no links. If you find " +
            "nothing comparable, say so in the summary instead of guessing a price.";

        /// <summary>The Vehga Value answer before it is laid out as text.</summary>
        private sealed class MarketValueAi
        {
            public string? Summary { get; set; }
            public List<ValuationComparable> Comparables { get; set; } = new();
        }

        /// <inheritdoc />
        public async Task<string> GetMarketValueAsync(MarketValueRequestDto d)
        {
            var userPrompt =
                "Please provide the estimated market value for the following vehicle:\n" +
                $"- Vehicle Type: {d.VehicleType}\n" +
                $"- Make: {d.Make}\n" +
                $"- Model: {d.Model}\n" +
                $"- Manufacturing Year: {d.Year}\n" +
                $"- Kilometers Driven: {d.Kms} km\n" +
                $"- Location: {d.Location}, India";

            var schema = new
            {
                type = "object",
                additionalProperties = false,
                required = new[] { "summary", "comparables" },
                properties = new Dictionary<string, object>
                {
                    ["summary"]     = new { type = "string" },
                    ["comparables"] = ComparablesSchema()
                }
            };

            // Searching takes 15–80 seconds. The ceiling sits under the portal's own wait
            // so the page hears a timeout from here rather than abandoning the request.
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(110));

            var raw = await SearchListingsAsync(
                MarketValueSearchPrompt + AnswerFormat + "{\"summary\": \"text\", " + ComparablesFormat,
                userPrompt, "market_value", schema, "summary", cts.Token);
            if (raw is null) return string.Empty;

            var parsed = JsonSerializer.Deserialize<MarketValueAi>(raw, AnyCase);
            if (parsed is null) return string.Empty;

            // The page shows this verbatim with line breaks kept, so the listings go
            // under the paragraph as plain lines a reviewer can open and check.
            var sb = new StringBuilder(StripCitations(parsed.Summary));
            var listings = CheckableComparables(parsed.Comparables);
            if (listings.Count > 0)
            {
                sb.AppendLine().AppendLine().AppendLine("Listings checked:");
                foreach (var c in listings)
                {
                    var facts = new[]
                    {
                        c.Site, c.Year?.ToString(),
                        c.Km is > 0 ? $"{c.Km:N0} km" : null,
                        $"₹{c.Price:N0}", c.Location
                    };
                    sb.AppendLine("• " + string.Join(" · ", facts.Where(f => !string.IsNullOrWhiteSpace(f))));
                    sb.AppendLine("  " + c.Url);
                }
            }
            return sb.ToString().Trim();
        }

        /// <summary>
        /// PASS 1 — identity. See IOpenRouterRepository.
        /// </summary>
        public Task<QcAiVisionResult?> ReadInspectionPhotosAsync(
            IReadOnlyDictionary<string, string> photos,
            IReadOnlySet<string> closeUpKeys,
            CancellationToken ct = default,
            bool odometerInHours = false) =>
            ReadPhotosAsync(AiJob.Identity, BuildIdentityPrompt(photos.Keys, odometerInHours),
                            "qc_photo_reading", IdentitySchema(), photos, closeUpKeys, ct);

        /// <summary>
        /// PASS 2 — condition, damage, missing parts, tyres, engine bay.
        /// See IOpenRouterRepository for why this is a second request and not more prompt.
        /// </summary>
        public Task<QcAiVisionResult?> ReadVehicleConditionAsync(
            IReadOnlyDictionary<string, string> photos,
            IReadOnlySet<string> closeUpKeys,
            CancellationToken ct = default) =>
            ReadPhotosAsync(AiJob.Condition, BuildConditionPrompt(photos.Keys),
                            "qc_condition_reading", ConditionSchema(), photos, closeUpKeys, ct);

        /// <summary>
        /// PASS 3 — photo provenance: the place, coordinates and capture time printed
        /// into each image by the camera app. See IOpenRouterRepository.
        /// </summary>
        public Task<QcAiVisionResult?> ReadPhotoProvenanceAsync(
            IReadOnlyDictionary<string, string> photos,
            CancellationToken ct = default) =>
            ReadPhotosAsync(AiJob.Provenance, BuildProvenancePrompt(photos.Keys),
                            "qc_photo_provenance", ProvenanceSchema(), photos, NoCloseUps, ct);

        /// <summary>
        /// The wheel check: wheels and tyres the photos show to be missing. See
        /// IOpenRouterRepository. Every photo goes at low detail: on 33 real cases and 24
        /// missing wheels, high detail found nothing more and cost six times as much.
        /// </summary>
        public Task<QcAiVisionResult?> ReadMissingWheelsAsync(
            IReadOnlyDictionary<string, string> photos,
            CancellationToken ct = default) =>
            ReadPhotosAsync(AiJob.Wheels, BuildWheelsPrompt(photos.Keys),
                            "qc_missing_wheels", WheelsSchema(), photos, NoCloseUps, ct);

        private static readonly IReadOnlySet<string> NoCloseUps = new HashSet<string>();

        /// <summary>One photo job: its question, then every photo under its own label.</summary>
        private async Task<QcAiVisionResult?> ReadPhotosAsync(
            AiJob job, string prompt, string schemaName, object schema,
            IReadOnlyDictionary<string, string> photos,
            IReadOnlySet<string> closeUpKeys,
            CancellationToken ct)
        {
            if (photos.Count == 0)
                return null;

            var content = new List<object>
            {
                new { type = "text", text = prompt }
            };

            foreach (var (key, image) in photos)
            {
                // Label each image so the model can attribute stamps to the right slot;
                // the API sends images in order but gives them no names of their own.
                content.Add(new { type = "text", text = $"[photo: {key}]" });
                content.Add(new
                {
                    type = "image_url",
                    // "high" costs more, so it is spent only where fine characters or fine
                    // damage must be seen. Stamps and wheels survive "low".
                    image_url = new { url = image, detail = closeUpKeys.Contains(key) ? "high" : "low" }
                });
            }

            using var reply = await SendAsync(job, "v1/chat/completions", new Dictionary<string, object>
            {
                ["messages"] = new[] { new { role = "user", content } },
                ["response_format"] = new
                {
                    type = "json_schema",
                    json_schema = new { name = schemaName, strict = true, schema }
                },
                ["reasoning"] = new { effort = "low" },
                // A cost ceiling, not a target: the longest answer in testing used about 3,200.
                ["max_tokens"] = 16000
            }, ct);

            var choice = Items(reply.RootElement, "choices").FirstOrDefault();
            var finish = Text(choice, "finish_reason");
            var text = choice.ValueKind == JsonValueKind.Object && choice.TryGetProperty("message", out var message)
                ? Text(message, "content") : null;

            // An answer cut off at the ceiling is JSON broken part-way, not a short answer.
            if (string.IsNullOrWhiteSpace(text) || finish is "length" or "content_filter")
            {
                _logger.LogWarning("AI {Job}: no usable answer (finished with {Finish})", job, finish);
                return null;
            }

            return JsonSerializer.Deserialize<QcAiVisionResult>(text, AnyCase);
        }

        // One try, one half-price try, and all tries together. The last stays under the 230
        // seconds after which Azure ends a page's request, so the page still hears the reason.
        private static readonly TimeSpan TryLimit = TimeSpan.FromSeconds(120);
        private static readonly TimeSpan HalfPriceLimit = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan TotalLimit = TimeSpan.FromSeconds(210);
        private const int MaxAttempts = 4;

        /// <summary>
        /// Sends one request and returns the reply. A refusal that is only for the moment (too
        /// many requests, a host down or too slow) is tried again; anything else throws, with
        /// its status, and OpenRouter's own words for the log.
        /// </summary>
        private async Task<JsonDocument> SendAsync(
            AiJob job, string path, Dictionary<string, object> request, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(_apiKey))
                throw new InvalidOperationException(
                    "OpenRouter is not configured. Set `OpenRouter:ApiKey` in appsettings.Development.json " +
                    "or the `OpenRouter__ApiKey` environment variable.");

            var model = _models[job];

            // These are customers' vehicles: only hosts that neither train on what they are sent
            // nor keep it. require_parameters skips a host that would ignore the answer format.
            var hosts = new Dictionary<string, object>
            {
                ["data_collection"] = "deny",
                ["zdr"] = true,
                ["require_parameters"] = true
            };
            if (model.Hosts.Length > 0) hosts["only"] = model.Hosts;

            request["model"] = model.Name;
            request["provider"] = hosts;

            var sinceStart = Stopwatch.StartNew();
            for (var attempt = 1; ; attempt++)
            {
                // Half price is for work the host fits in when it has room. It is asked for once,
                // and whatever goes wrong there, the next try pays the normal price.
                var halfPrice = model.HalfPriceFirst && attempt == 1;
                if (halfPrice) request["service_tier"] = "flex";
                else request.Remove("service_tier");

                using var body = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(request, AsIs));
                body.Headers.ContentType = new MediaTypeHeaderValue("application/json");

                var limit = halfPrice ? HalfPriceLimit : TryLimit;
                var left = TotalLimit - sinceStart.Elapsed;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(limit < left ? limit : left);

                var sinceSent = Stopwatch.StartNew();
                TimeSpan? askedToWait = null;
                try
                {
                    using var response = await _client.PostAsync(path, body, timeout.Token);
                    askedToWait = AskedToWait(response.Headers);
                    var reply = Answer(job, response.StatusCode, await response.Content.ReadAsStringAsync(timeout.Token));
                    LogCost(job, model, reply.RootElement, sinceSent.Elapsed);
                    return reply;
                }
                catch (Exception ex) when (attempt < MaxAttempts && !ct.IsCancellationRequested
                                        && (halfPrice || OnlyForTheMoment(ex)))
                {
                    var wait = askedToWait ?? TimeSpan.FromSeconds(attempt switch { 1 => 2, 2 => 5, _ => 10 });
                    if (TotalLimit - sinceStart.Elapsed - wait < TimeSpan.FromSeconds(10)) throw;   // no time left for an answer

                    _logger.LogWarning("AI {Job}: try {Attempt} failed after {Seconds:0.0} s, next one in {Wait:0} s: {Reason}",
                        job, attempt, sinceSent.Elapsed.TotalSeconds, wait.TotalSeconds, ex.Message);
                    await Task.Delay(wait, ct);
                }
            }
        }

        /// <summary>The reply as JSON, or an exception carrying the status it was refused with.</summary>
        private static JsonDocument Answer(AiJob job, HttpStatusCode status, string raw)
        {
            JsonDocument? reply = null;
            try { reply = JsonDocument.Parse(raw); }
            catch (JsonException) when (status != HttpStatusCode.OK) { /* an error page; the status says enough */ }

            // A host that fails after it has started is reported inside a normal 200 reply.
            var error = reply is null ? default : ErrorIn(reply.RootElement);
            if (status == HttpStatusCode.OK && error.ValueKind != JsonValueKind.Object) return reply!;

            var code = status != HttpStatusCode.OK ? (int)status
                     : error.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out var n) && n is >= 400 and <= 599 ? n
                     : (int)HttpStatusCode.BadGateway;

            // While requests run, OpenRouter holds back what they may cost at most, and answers
            // 402 when a small balance is all held. That passes by itself, like a 429; an account
            // that is really empty does not.
            if (code == 402 && raw.Contains("openrouter_in_flight_budget", StringComparison.Ordinal)) code = 429;

            reply?.Dispose();
            throw new HttpRequestException($"OpenRouter answered {code} for {job}: {Shorten(raw)}", null, (HttpStatusCode)code);
        }

        private static JsonElement ErrorIn(JsonElement reply)
        {
            if (reply.ValueKind != JsonValueKind.Object) return default;
            if (reply.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object) return error;
            var choice = Items(reply, "choices").FirstOrDefault();
            return choice.ValueKind == JsonValueKind.Object && choice.TryGetProperty("error", out error) ? error : default;
        }

        private static bool OnlyForTheMoment(Exception ex) => ex switch
        {
            HttpRequestException { StatusCode: null } => true,   // no connection
            HttpRequestException { StatusCode: HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests } => true,
            HttpRequestException { StatusCode: >= (HttpStatusCode)500 } => true,
            OperationCanceledException or JsonException => true,   // too slow, or a reply broken off
            _ => false
        };

        /// <summary>How long OpenRouter wants us to wait, when it says so and it is a minute at most.</summary>
        private static TimeSpan? AskedToWait(HttpResponseHeaders headers)
        {
            var wait = headers.RetryAfter?.Delta;
            if (wait is null && headers.TryGetValues("X-RateLimit-Reset", out var reset)
                             && long.TryParse(reset.First(), out var milliseconds))
                wait = DateTimeOffset.FromUnixTimeMilliseconds(milliseconds) - DateTimeOffset.UtcNow;
            return wait is { TotalSeconds: > 0 and <= 60 } ? wait : null;
        }

        /// <summary>What a request cost goes to the log, never into anything a reviewer sees.</summary>
        private void LogCost(AiJob job, JobModel model, JsonElement reply, TimeSpan took)
        {
            if (reply.ValueKind != JsonValueKind.Object || !reply.TryGetProperty("usage", out var usage)
                || usage.ValueKind != JsonValueKind.Object) return;

            double Number(string name) =>
                usage.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;

            _logger.LogInformation(
                "AI {Job}: {Model} at {Host}, ${Cost:0.00000}, {Seconds:0.0} s, {Input} tokens in, {Output} out, tier {Tier}",
                job, model.Name, Text(reply, "provider") ?? "-", Number("cost"), took.TotalSeconds,
                Number("prompt_tokens") + Number("input_tokens"), Number("completion_tokens") + Number("output_tokens"),
                Text(reply, "service_tier") ?? "-");
        }

        private static string? Text(JsonElement o, string name) =>
            o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() : null;

        private static IEnumerable<JsonElement> Items(JsonElement o, string name) =>
            o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
                ? v.EnumerateArray() : Enumerable.Empty<JsonElement>();

        private static string? Shorten(string? text) => text is { Length: > 600 } ? text[..600] + "..." : text;

        private static readonly JsonSerializerOptions AnyCase = new() { PropertyNameCaseInsensitive = true };

        // Photos travel as base64, where the default encoder would spell every "+" with six letters.
        private static readonly JsonSerializerOptions AsIs = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        private static string BuildIdentityPrompt(IEnumerable<string> photoKeys, bool odometerInHours = false)
        {
            var sb = new StringBuilder();
            sb.AppendLine("You are reading photographs from a vehicle inspection in India.");
            sb.AppendLine("Report ONLY what is legible in the images. Do not infer, complete or guess.");
            sb.AppendLine("If something is unreadable, blurred or absent, return null for it.");
            sb.AppendLine("Returning null is always better than returning a plausible-looking value.");
            sb.AppendLine();
            sb.AppendLine("Read, where visible:");
            sb.AppendLine("- registrationPlate: the number plate characters (e.g. TS15UD1953), no spaces.");
            sb.AppendLine("- chassisNumber: characters on the chassis/VIN plate.");
            sb.AppendLine("- chassisStencil: characters in the stencil or punch imprint on the metal.");
            sb.AppendLine("  This is usually a pencil rubbing on paper and is very often photographed");
            sb.AppendLine("  sideways or upside down — work out the orientation first and read it that");
            sb.AppendLine("  way. Rubbings are faint and easy to get wrong: if you cannot make out every");
            sb.AppendLine("  character with confidence, return null rather than a partial reading.");
            sb.AppendLine("  Read chassisNumber and chassisStencil independently — do NOT copy one to");
            sb.AppendLine("  the other. They are compared against each other to detect tampering.");
            sb.AppendLine("- vinPlate: the VIN, usually the line labelled VIN or Chassis No. on the");
            sb.AppendLine("  manufacturer's data plate. On most Indian vehicles this is the same plate");
            sb.AppendLine("  as chassisNumber — fill both from it rather than leaving vinPlate null.");
            sb.AppendLine("  A VIN never contains the letters I, O or Q, so read those shapes as 1 and 0.");
            sb.AppendLine("  A zero is often struck through; that slash is not a character.");
            if (odometerInHours)
            {
                // Tractors and cranes log engine hours, not km. Their hour meter shows a
                // tenths digit after a point (386.0), which the km rules below would
                // dismiss as a trip meter — JH13N8259's Eicher reads exactly that way.
                sb.AppendLine("- odometerKm: this machine records use on an HOUR METER, not in km. Return the");
                sb.AppendLine("  engine-hours total in whole hours, digits only, in this field.");
                sb.AppendLine("  The hour meter usually shows one digit after a decimal point (386.0) and may");
                sb.AppendLine("  be marked h, hrs or with an hourglass. Drop the digit after the point: 386.0");
                sb.AppendLine("  is 386, 1523.7 is 1523. It is often a small LCD under or inside the RPM");
                sb.AppendLine("  gauge; an RPM needle or a value like 01:53 (the clock) is not it. If the");
                sb.AppendLine("  reading is glared out, dirty or partly hidden, return null — do NOT");
                sb.AppendLine("  substitute another number from the display.");
            }
            else
            {
                sb.AppendLine("- odometerKm: the lifetime odometer total in km, digits only.");
                sb.AppendLine("  A cluster shows several numbers. The total is the longest run of digits and");
                sb.AppendLine("  has no decimal point. Anything with a decimal point is a trip meter or a fuel");
                sb.AppendLine("  average, a value like 01:53 is the clock, and a bare 0 or 0.0 is never the");
                sb.AppendLine("  total on a vehicle being valued. If the total is glared out, dirty or partly");
                sb.AppendLine("  hidden, return null — do NOT substitute another number from the display.");
                sb.AppendLine("  Read the total right to the last digit. A used vehicle reads five or six");
                sb.AppendLine("  digits, so 156 where the dial shows 156361 is a truncated read, not a low");
                sb.AppendLine("  reading. If glare hides the trailing digits, return null for the whole value");
                sb.AppendLine("  rather than the part you could make out.");
            }
            sb.AppendLine();
            sb.AppendLine("Judge:");
            sb.AppendLine("- daylight: 'pass' if photos are bright and clear enough to inspect, else 'fail'.");
            sb.AppendLine("- plateLegible: 'pass' if the number plate is unobstructed and readable in both");
            sb.AppendLine("  the front and rear shots, else 'fail'.");
            sb.AppendLine("- chassisPunch: 'original', 'repunched' or 'tampered' from the stamped characters —");
            sb.AppendLine("  look for uneven spacing, mixed fonts, grinding or overstamping. Use null when");
            sb.AppendLine("  no punch is visible.");
            sb.AppendLine("For EVERY photo that shows a chassis or VIN number \u2014 stamped into metal, on a");
            sb.AppendLine("rivetted plate, or rubbed onto paper \u2014 return a chassisReadings entry with that");
            sb.AppendLine("photo's key and the characters you read from THAT photo alone. Do not copy a");
            sb.AppendLine("value between photos and do not fill one in from another: if two photos show");
            sb.AppendLine("different characters, that difference is the point of this list. Use null for");
            sb.AppendLine("characters you cannot make out, and omit photos showing no number at all.");
            sb.AppendLine();
            sb.AppendLine("Each image is preceded by a [photo: KEY] label. Use those keys verbatim.");
            sb.AppendLine("The key says what the slot is MEANT to hold and is only a hint \u2014 slots are");
            sb.AppendLine("sometimes filled with the wrong picture. Read what is actually in the image.");
            sb.AppendLine("Photo keys in this case: " + string.Join(", ", photoKeys));
            return sb.ToString();
        }

        /// <summary>
        /// Strict structured-output schema. Strict mode requires every property to be
        /// listed in "required" and every object to set additionalProperties:false, so
        /// nullable fields are typed as ["string","null"] rather than being optional.
        /// An open dictionary cannot be expressed here at all.
        /// </summary>
        private static object IdentitySchema()
        {
            static object Nullable(string t) => new { type = new[] { t, "null" } };

            return new
            {
                type = "object",
                additionalProperties = false,
                required = new[]
                {
                    "registrationPlate", "chassisNumber", "chassisStencil", "vinPlate",
                    "odometerKm", "daylight", "plateLegible", "chassisPunch",
                    "chassisReadings", "observations"
                },
                properties = new Dictionary<string, object>
                {
                    ["registrationPlate"] = Nullable("string"),
                    ["chassisNumber"]     = Nullable("string"),
                    ["chassisStencil"]    = Nullable("string"),
                    ["vinPlate"]          = Nullable("string"),
                    ["odometerKm"]        = Nullable("integer"),
                    ["daylight"]          = new { type = new[] { "string", "null" }, @enum = new object?[] { "pass", "fail", null } },
                    ["plateLegible"]      = new { type = new[] { "string", "null" }, @enum = new object?[] { "pass", "fail", null } },
                    ["chassisPunch"]      = new { type = new[] { "string", "null" }, @enum = new object?[] { "original", "repunched", "tampered", null } },
                    ["chassisReadings"] = new
                    {
                        type = "array",
                        items = new
                        {
                            type = "object",
                            additionalProperties = false,
                            required = new[] { "photoKey", "characters" },
                            properties = new Dictionary<string, object>
                            {
                                ["photoKey"]   = new { type = "string" },
                                ["characters"] = Nullable("string"),
                            }
                        }
                    },
                    ["observations"] = new { type = "array", items = new { type = "string" } }
                }
            };
        }

        /// <summary>
        /// The Pass 3 prompt. Nothing but provenance, and that is the whole point: asked
        /// alongside the identity readings this same instruction returned 2 stamps out of
        /// 20, and on its own it returns 17 — same photos, same low detail. Enumerating
        /// every photo is the first thing the model drops when a request has other work.
        ///
        /// The wording below is carried over unchanged because it is already validated:
        /// it stopped the reader taking landmark labels out of the map thumbnail, and
        /// stopped it inventing coordinates for camera apps that print none.
        /// </summary>
        private static string BuildProvenancePrompt(IEnumerable<string> photoKeys)
        {
            var sb = new StringBuilder();
            sb.AppendLine("You are reading the burned-in camera overlay on photographs from a vehicle");
            sb.AppendLine("inspection in India. That is the only thing you are being asked to do: do not");
            sb.AppendLine("read number plates or chassis numbers, and do not judge the vehicle.");
            sb.AppendLine();
            sb.AppendLine("Report ONLY what is printed into the image itself. Never infer a place, a");
            sb.AppendLine("coordinate or a date from the scenery, the buildings, the vegetation, the");
            sb.AppendLine("language on a signboard, or the vehicle. If a photo carries no overlay, omit it");
            sb.AppendLine("rather than guessing where it was taken.");
            sb.AppendLine();
            sb.AppendLine("Work through the photos ONE AT A TIME, in the order given, and do not stop");
            sb.AppendLine("early: a case has as many stamps as it has stamped photos, and a photo left out");
            sb.AppendLine("is read as one with no overlay. Every entry must name the photoKey it came from,");
            sb.AppendLine("copied verbatim from that photo's [photo: KEY] label.");
            sb.AppendLine();
            sb.AppendLine("Many photos carry a burned-in camera overlay showing a place, sometimes");
            sb.AppendLine("latitude/longitude, and a capture date/time. For every photo that has one,");
            sb.AppendLine("return a photoStamps entry with its photoKey and what the overlay states.");
            sb.AppendLine("Omit photos with no overlay.");
            sb.AppendLine();
            sb.AppendLine("The overlay's TEXT BLOCK is a run of consecutive lines sitting together with the");
            sb.AppendLine("date, the compass bearing, the altitude and the speed. Everything below is read");
            sb.AppendLine("from that block.");
            sb.AppendLine();
            sb.AppendLine("Some overlays ALSO embed a small map thumbnail: a rectangular picture of a map,");
            sb.AppendLine("with a pin, carrying its own printed labels for nearby landmarks \u2014 a school, a");
            sb.AppendLine("junction, a shop. Those labels are places NEAR the location, not the capture");
            sb.AppendLine("location itself. Never read anything from inside the map thumbnail.");
            sb.AppendLine();
            sb.AppendLine("placeName: the place named in the TEXT BLOCK, e.g. \"Nizamabad, Telangana\".");
            sb.AppendLine("latitude/longitude: ONLY if the TEXT BLOCK literally prints a coordinate line such");
            sb.AppendLine("  as \"16.79186°N, 81.1212°E\". Copy those digits. If you cannot point at such");
            sb.AppendLine("  a line, return null for both. Many camera apps print a place, an altitude and a");
            sb.AppendLine("  speed but no coordinates at all \u2014 that is normal, and null is the right answer.");
            sb.AppendLine("  Do NOT derive them from the place name, the scenery, or the map thumbnail: a");
            sb.AppendLine("  number here is taken as fact by the checks that follow.");
            sb.AppendLine("capturedAt: the date and the time from the TEXT BLOCK. They are often on separate");
            sb.AppendLine("  lines, and there may be both a local and a GMT time \u2014 combine the date with the");
            sb.AppendLine("  LOCAL time. Copy the digits exactly. Do NOT add a weekday and do not work one");
            sb.AppendLine("  out; if the overlay prints one, copy it, otherwise leave it out.");
            sb.AppendLine();
            sb.AppendLine("Each image is preceded by a [photo: KEY] label. Use those keys verbatim.");
            sb.AppendLine("Photo keys in this case: " + string.Join(", ", photoKeys));
            return sb.ToString();
        }

        /// <summary>Pass 3's schema: the provenance fields of QcAiVisionResult, nothing else.</summary>
        private static object ProvenanceSchema()
        {
            static object Nullable(string t) => new { type = new[] { t, "null" } };

            return new
            {
                type = "object",
                additionalProperties = false,
                required = new[] { "photoStamps", "observations" },
                properties = new Dictionary<string, object>
                {
                    ["photoStamps"] = new
                    {
                        type = "array",
                        items = new
                        {
                            type = "object",
                            additionalProperties = false,
                            required = new[] { "photoKey", "latitude", "longitude", "placeName", "capturedAt" },
                            properties = new Dictionary<string, object>
                            {
                                ["photoKey"]   = Nullable("string"),
                                ["latitude"]   = Nullable("number"),
                                ["longitude"]  = Nullable("number"),
                                ["placeName"]  = Nullable("string"),
                                ["capturedAt"] = Nullable("string")
                            }
                        }
                    },
                    ["observations"] = new { type = "array", items = new { type = "string" } }
                }
            };
        }

        /// <summary>
        /// The Pass 2 prompt. Short and single-purpose on purpose: the corrosion
        /// instruction below was first tried inside the identity prompt and measurably
        /// did not survive there.
        /// </summary>
        private static string BuildConditionPrompt(IEnumerable<string> photoKeys)
        {
            var sb = new StringBuilder();
            sb.AppendLine("You are inspecting the exterior of a used vehicle in India from inspection photographs.");
            sb.AppendLine("That is the only thing you are being asked to do. Do not read number plates, chassis");
            sb.AppendLine("numbers or odometers, and do not comment on the camera overlay: separate passes handle");
            sb.AppendLine("those, and attending to them here costs you attention the bodywork needs.");
            sb.AppendLine();
            sb.AppendLine("Look at every photograph and examine the body panels, the load body or cargo bed, the");
            sb.AppendLine("tailgate, the doors, the cab, the bumpers, the wheel arches, the sills, and the lower");
            sb.AppendLine("edges and rails.");
            sb.AppendLine();
            sb.AppendLine("Report what you can actually see, and keep these five things SEPARATE. Do not merge");
            sb.AppendLine("them and do not substitute one for another:");
            sb.AppendLine();
            sb.AppendLine("1. RUST / CORROSION \u2014 oxidised metal. Reddish-brown, orange-brown or dark brown");
            sb.AppendLine("   staining, flaking, scaling, pitting, bubbling under paint, or corroded fasteners,");
            sb.AppendLine("   hinges, latches, rails and edges.");
            sb.AppendLine("2. FADED PAINT \u2014 paint that has lost colour, gone chalky or sun-bleached, but where");
            sb.AppendLine("   the metal underneath is still sound.");
            sb.AppendLine("3. DIRT \u2014 mud, dust, grime or stains that would wash off.");
            sb.AppendLine("4. SCRATCHES \u2014 lines, scuffs or abrasions through the surface.");
            sb.AppendLine("5. PAINT DAMAGE \u2014 chipped, peeling, flaking or missing paint that is not rust.");
            sb.AppendLine();
            sb.AppendLine("IMPORTANT \u2014 you MUST report visible rust or corrosion whenever it is present, INCLUDING");
            sb.AppendLine("when the vehicle is brightly painted and the corrosion sits on a yellow, red, orange,");
            sb.AppendLine("blue or otherwise coloured surface. Rust on a yellow or a red panel is still rust. Do");
            sb.AppendLine("not dismiss reddish-brown or orange-brown corrosion as \"faded paint\", as \"paint damage\",");
            sb.AppendLine("as \"dirt\" or as part of the vehicle's decoration or colour scheme simply because it is a");
            sb.AppendLine("similar colour to the paint around it. Judge by texture and by where it sits \u2014 corrosion");
            sb.AppendLine("gathers on edges, seams, welds, rails, hinges, latches, the bottoms of panels and around");
            sb.AppendLine("fasteners, and it streaks downward with rain.");
            sb.AppendLine();
            sb.AppendLine("Equally, do not invent rust that is not there. If the metal is sound, say so.");
            sb.AppendLine();
            sb.AppendLine("Work through the five categories in turn and, for each, note the specific locations you");
            sb.AppendLine("can see it, naming the panel or part. A category you cannot see at all simply has no");
            sb.AppendLine("entries \u2014 never invent one to fill it.");
            sb.AppendLine();
            sb.AppendLine("Then report what you found:");
            sb.AppendLine();
            sb.AppendLine("- damageFound: every location you noted above, one entry each, written as");
            sb.AppendLine("  \"part - what is wrong\", e.g. \"load body - rust along the lower rails\",");
            sb.AppendLine("  \"rear bumper - cracked\". Name which of the five categories it is. Nothing you noted");
            sb.AppendLine("  may be left out, and an empty list is the right answer for a sound, clean body.");
            sb.AppendLine("- missingParts: parts a photo shows to be ABSENT, e.g. \"left wing mirror\" where the");
            sb.AppendLine("  mounting point is visibly empty. Externally visible parts only: mirrors, lights,");
            sb.AppendLine("  bumpers, wheels, handles, badges, wipers. A part merely out of frame, or hidden by");
            sb.AppendLine("  angle or shadow, is NOT missing.");
            sb.AppendLine("- exteriorCondition: 'good', 'average' or 'poor' for the body as a whole, not its worst");
            sb.AppendLine("  square inch. good = straight panels and even paint; average = scratches, small dents,");
            sb.AppendLine("  faded or mismatched paint, surface rust; poor = crumpled or holed panels, rust");
            sb.AppendLine("  through, or a missing panel.");
            sb.AppendLine("- exteriorReason: one short line naming the panels and defects the band rests on.");
            sb.AppendLine("- tyreCondition: 'good', 'average' or 'poor' for the WORST tyre you can see. good =");
            sb.AppendLine("  clear tread depth; average = visibly worn but tread still present; poor = bald, cord");
            sb.AppendLine("  showing, cracked sidewall or a cut. Null if no tyre is legible.");
            sb.AppendLine("- engineCondition: the VISIBLE state of the engine bay, from the bay shot only. These");
            sb.AppendLine("  are still images and you cannot hear anything, so judge nothing about whether the");
            sb.AppendLine("  engine starts or how it runs. good = dry and tidy; average = oil film, grime or");
            sb.AppendLine("  perished hoses; poor = active leaks, heavy corrosion or missing components. Null if");
            sb.AppendLine("  no engine bay photo is legible.");
            sb.AppendLine("- observations: anything else a reviewer should go and look at themselves.");
            sb.AppendLine();
            sb.AppendLine("Judge only what a photo actually shows. Never infer mechanical or hidden damage, and");
            sb.AppendLine("return null for any band the images cannot support. These drive a report a lender");
            sb.AppendLine("relies on.");
            sb.AppendLine();
            sb.AppendLine("Each image is preceded by a [photo: KEY] label. The key says what the slot is MEANT to");
            sb.AppendLine("hold and is only a hint: slots are sometimes filled with the wrong picture. Trust the");
            sb.AppendLine("image over its key and judge what is actually in front of you.");
            sb.AppendLine("Photo keys in this case: " + string.Join(", ", photoKeys));
            return sb.ToString();
        }

        /// <summary>
        /// Pass 2's schema: only the condition fields of QcAiVisionResult. Everything
        /// else deserialises to its default and is filled from Pass 1 by the caller.
        /// </summary>
        private static object ConditionSchema()
        {
            static object Nullable(string t) => new { type = new[] { t, "null" } };

            return new
            {
                type = "object",
                additionalProperties = false,
                required = new[]
                {
                    "exteriorCondition", "engineCondition", "tyreCondition",
                    "exteriorReason", "damageFound", "missingParts", "observations"
                },
                properties = new Dictionary<string, object>
                {
                    ["exteriorCondition"] = new { type = new[] { "string", "null" }, @enum = new object?[] { "good", "average", "poor", null } },
                    ["engineCondition"]   = new { type = new[] { "string", "null" }, @enum = new object?[] { "good", "average", "poor", null } },
                    ["tyreCondition"]     = new { type = new[] { "string", "null" }, @enum = new object?[] { "good", "average", "poor", null } },
                    ["exteriorReason"]    = Nullable("string"),
                    ["damageFound"]       = new { type = "array", items = new { type = "string" } },
                    ["missingParts"]      = new { type = "array", items = new { type = "string" } },
                    ["observations"]      = new { type = "array", items = new { type = "string" } }
                }
            };
        }

        /// <summary>
        /// The wheel check's prompt. Each rule in it answers a measured failure: the
        /// per-type wheel counts and the fork, swingarm, tractor-hub and dual-rim cases
        /// are the ones every earlier wording missed, and the evidence rule is there
        /// because a bare "look for missing wheels" reported all four wheels gone on old,
        /// dark and black-and-white photos of complete vehicles.
        /// </summary>
        private static string BuildWheelsPrompt(IEnumerable<string> photoKeys)
        {
            var sb = new StringBuilder();
            sb.AppendLine("You are checking inspection photographs of a used vehicle in India for ONE thing only:");
            sb.AppendLine("wheels or tyres that are missing. Ignore paint, rust, damage, number plates and the");
            sb.AppendLine("camera overlay: other checks handle those.");
            sb.AppendLine();
            sb.AppendLine("First work out what kind of vehicle each photo shows and how many wheels it should have:");
            sb.AppendLine("a motorcycle or scooter has 2 (front and rear); an auto-rickshaw has 3 (one front, two");
            sb.AppendLine("rear); a car, SUV, van, pickup or tractor has 4; a truck, bus or trailer has 4 or more,");
            sb.AppendLine("often with two tyres side by side at each end of a rear axle.");
            sb.AppendLine();
            sb.AppendLine("Then look at every wheel position each photo shows. A wheel or tyre is MISSING when a");
            sb.AppendLine("photo shows any of these:");
            sb.AppendLine("- a bare hub, brake disc, brake drum, wheel studs or axle end with no wheel mounted on it;");
            sb.AppendLine("- on a motorcycle or scooter, an empty front fork or an empty rear swingarm, or the bike");
            sb.AppendLine("  propped on a stand, block or jack with no wheel at that end;");
            sb.AppendLine("- on a tractor, a bare hub where one of the big rear wheels or a front wheel belongs;");
            sb.AppendLine("- a bare steel rim with no tyre on it — including one rim of a dual pair standing next");
            sb.AppendLine("  to a tyre that is still there — or a tyre that has come off its rim;");
            sb.AppendLine("- the vehicle standing on jack stands, a jack, blocks, bricks or wood with a wheel position");
            sb.AppendLine("  empty;");
            sb.AppendLine("- a wheel lying on the ground beside the vehicle while one of its wheel positions is empty.");
            sb.AppendLine();
            sb.AppendLine("A wheel you can see with a tyre on it is mounted, however old, rusty, dirty, flat or bald");
            sb.AppendLine("it is and however old or abandoned the vehicle is. A flat tyre still on its rim is NOT");
            sb.AppendLine("missing. Never report a wheel missing because a photo is dark, black-and-white, blurred");
            sb.AppendLine("or taken from far away: report it only where you can point to the bare hub, empty fork or");
            sb.AppendLine("swingarm, bare rim or support that shows it. A position no photo shows is not missing");
            sb.AppendLine("either — say nothing about it, and do not assume the side you cannot see matches the");
            sb.AppendLine("side you can.");
            sb.AppendLine();
            sb.AppendLine("Report:");
            sb.AppendLine("- wheelsMissing: one entry per missing wheel or tyre, with photoKey (the [photo: KEY]");
            sb.AppendLine("  label of the photo that shows it most clearly), position (e.g. \"rear right\",");
            sb.AppendLine("  \"front\", \"outer rear left\") and evidence (what is at that position instead, e.g.");
            sb.AppendLine("  \"bare brake drum, resting on bricks\", \"empty fork\", \"bare rim\"). An empty list is");
            sb.AppendLine("  the right answer when every wheel the photos show is mounted.");
            sb.AppendLine("- observations: anything about the wheels a reviewer should look at themselves, such as");
            sb.AppendLine("  a wheel position hidden behind something in the frame.");
            sb.AppendLine();
            sb.AppendLine("These findings go into a report a lender relies on: a vehicle standing without its wheels");
            sb.AppendLine("must never be passed as complete, and a complete vehicle must never be reported as");
            sb.AppendLine("missing one.");
            sb.AppendLine();
            sb.AppendLine("Each image is preceded by a [photo: KEY] label. The key says what the slot is MEANT to");
            sb.AppendLine("hold and is only a hint: slots are sometimes filled with the wrong picture. Trust the");
            sb.AppendLine("image over its key and judge what is actually in front of you.");
            sb.AppendLine("Photo keys in this case: " + string.Join(", ", photoKeys));
            return sb.ToString();
        }

        /// <summary>The wheel check's schema: WheelsMissing and Observations only.</summary>
        private static object WheelsSchema() => new
        {
            type = "object",
            additionalProperties = false,
            required = new[] { "wheelsMissing", "observations" },
            properties = new Dictionary<string, object>
            {
                ["wheelsMissing"] = new
                {
                    type = "array",
                    items = new
                    {
                        type = "object",
                        additionalProperties = false,
                        required = new[] { "photoKey", "position", "evidence" },
                        properties = new Dictionary<string, object>
                        {
                            ["photoKey"] = new { type = "string" },
                            ["position"] = new { type = "string" },
                            ["evidence"] = new { type = "string" }
                        }
                    }
                },
                ["observations"] = new { type = "array", items = new { type = "string" } }
            }
        };
    }
}
