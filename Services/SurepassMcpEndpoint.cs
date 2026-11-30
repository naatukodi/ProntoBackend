using System.Net;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Features;

namespace Valuation.Api.Services
{
    /// <summary>
    /// The claude.ai custom connector for Surepass RC lookups: a small remote MCP server
    /// (Streamable HTTP, stateless, JSON replies) with one tool, <c>lookup_vehicle_rc</c>.
    /// It exists for the report QC plugin's "online RC details" step, so Claude can read
    /// tax, insurance, fitness, permit and PUC validity for any state without a CAPTCHA.
    ///
    /// Access is a secret link (claude.ai connectors cannot send our own API key):
    ///
    ///   https://&lt;vehgaprd host&gt;/mcp/&lt;SurepassMcp__Secret&gt;
    ///
    ///   SurepassMcp__Secret          at least 32 letters/digits. Unset = the endpoint does
    ///                                not exist. Changing it kills the old link.
    ///   SurepassMcp__AllowedIpRanges callers allowed in, ";"-separated CIDRs. Default:
    ///                                Anthropic's outbound ranges. "*" lets anyone with the
    ///                                link in.
    ///   SurepassMcp__DailyLookupLimit see <see cref="SurepassRcLookup"/>.
    ///
    /// The path holds the secret, so it is kept out of Swagger (served publicly at the
    /// root) and out of our own logs; Microsoft.AspNetCore request logging is at Warning.
    /// </summary>
    public static class SurepassMcpEndpoint
    {
        public const string SecretKey = "SurepassMcp:Secret";
        public const string AllowedIpRangesKey = "SurepassMcp:AllowedIpRanges";

        /// <summary>
        /// Anthropic's published outbound addresses for MCP tool calls
        /// (platform.claude.com/docs/en/api/ip-addresses, checked 2026-11-24).
        /// </summary>
        public const string AnthropicOutboundRanges = "160.79.104.0/21;153.61.208.0/20";

        public const string ToolName = "lookup_vehicle_rc";

        // Newest first; claude.ai speaks all three. An unknown request gets the newest.
        private static readonly string[] ProtocolVersions = { "2025-11-25", "2025-06-18", "2025-03-26" };

        private const long MaxRequestBytes = 1_000_000;

        private static readonly JsonSerializerOptions JsonOut = new()
        {
            // Served as application/json, never as HTML, so readable text is safe here.
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        public static WebApplication MapSurepassMcp(this WebApplication app)
        {
            var log = app.Logger;
            var secret = (app.Configuration[SecretKey] ?? "").Trim();
            if (secret.Length == 0)
            {
                log.LogInformation("Surepass connector: off (no SurepassMcp__Secret setting)");
                return app;
            }
            // Routes match case-insensitively, so only letters and digits count; 32 of
            // them is well past guessable even then.
            if (secret.Length < 32 || !secret.All(char.IsAsciiLetterOrDigit))
            {
                log.LogError("Surepass connector: off, SurepassMcp__Secret must be at least 32 letters or digits");
                return app;
            }

            var allowed = ParseRanges(app.Configuration[AllowedIpRangesKey], log);
            var path = "/mcp/" + secret;

            app.MapPost(path, (RequestDelegate)(ctx => HandlePostAsync(ctx, allowed)))
               .ExcludeFromDescription();
            // No server-to-client stream and no sessions: the transport's answer to
            // GET and DELETE is then 405.
            app.MapMethods(path, new[] { "GET", "DELETE" }, (RequestDelegate)(ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                ctx.Response.Headers.Allow = "POST";
                return Task.CompletedTask;
            })).ExcludeFromDescription();

            log.LogInformation("Surepass connector: on, callers allowed from {Ranges}",
                allowed is null ? "anywhere" : string.Join(", ", allowed));
            return app;
        }

        /// <summary>Null means anyone may call; an empty list means nobody may.</summary>
        internal static IReadOnlyList<System.Net.IPNetwork>? ParseRanges(string? setting, ILogger log)
        {
            var value = string.IsNullOrWhiteSpace(setting) ? AnthropicOutboundRanges : setting.Trim();
            if (value == "*") return null;

            var ranges = new List<System.Net.IPNetwork>();
            foreach (var part in value.Split(new[] { ';', ',' },
                         StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (System.Net.IPNetwork.TryParse(part, out var network)) ranges.Add(network);
                else log.LogError("Surepass connector: ignored {Range} in SurepassMcp__AllowedIpRanges (not a CIDR range)", part);
            }
            if (ranges.Count == 0)
                log.LogError("Surepass connector: no usable range in SurepassMcp__AllowedIpRanges, every call will be refused");
            return ranges;
        }

        /// <summary>
        /// The caller's address. On App Service the front end appends the caller to
        /// X-Forwarded-For, so only its LAST entry is trusted; earlier ones are whatever the
        /// caller sent. If ASP.NET's forwarded-headers handling already ran (App Service can
        /// switch it on), it has consumed that entry into RemoteIpAddress and left
        /// X-Original-For behind, and RemoteIpAddress is the caller.
        /// </summary>
        internal static IPAddress? CallerAddress(HttpContext ctx)
        {
            var headers = ctx.Request.Headers;
            if (!headers.ContainsKey("X-Original-For"))
            {
                var forwarded = headers["X-Forwarded-For"].ToString();
                if (!string.IsNullOrWhiteSpace(forwarded))
                    return ParseAddress(forwarded.Split(',')[^1].Trim());
            }
            return Unmap(ctx.Connection.RemoteIpAddress);
        }

        // "1.2.3.4", "1.2.3.4:5678", "2001:db8::1" or "[2001:db8::1]:5678".
        private static IPAddress? ParseAddress(string value)
        {
            if (value.StartsWith('['))
            {
                var end = value.IndexOf(']');
                if (end > 1) value = value[1..end];
            }
            else if (value.Count(c => c == ':') == 1)
            {
                value = value[..value.IndexOf(':')];
            }
            return IPAddress.TryParse(value, out var ip) ? Unmap(ip) : null;
        }

        private static IPAddress? Unmap(IPAddress? ip) =>
            ip is { IsIPv4MappedToIPv6: true } ? ip.MapToIPv4() : ip;

        private static async Task HandlePostAsync(HttpContext ctx, IReadOnlyList<System.Net.IPNetwork>? allowed)
        {
            var log = ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("SurepassConnector");

            if (allowed is not null)
            {
                var caller = CallerAddress(ctx);
                if (caller is null || !allowed.Any(range => range.Contains(caller)))
                {
                    // The address is logged so a new Anthropic range (or a Claude app that
                    // calls from elsewhere) can be added to the setting.
                    log.LogWarning("Surepass connector: refused a call from {Caller} (outside SurepassMcp__AllowedIpRanges)",
                        caller?.ToString() ?? "an unreadable address");
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
            }

            var bodyLimit = ctx.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (bodyLimit is { IsReadOnly: false }) bodyLimit.MaxRequestBodySize = MaxRequestBytes;

            JsonDocument doc;
            try
            {
                doc = await JsonDocument.ParseAsync(ctx.Request.Body, default, ctx.RequestAborted);
            }
            catch (JsonException)
            {
                await WriteAsync(ctx, StatusCodes.Status400BadRequest, Error(null, -32700, "Parse error"));
                return;
            }
            catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                ctx.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                return;
            }

            using (doc)
            {
                var lookup = ctx.RequestServices.GetRequiredService<SurepassRcLookup>();
                var root = doc.RootElement;
                JsonNode? reply;
                if (root.ValueKind == JsonValueKind.Array)
                {
                    // Batches exist only in the 2025-03-26 revision; answered for completeness.
                    var replies = new JsonArray();
                    foreach (var message in root.EnumerateArray())
                    {
                        var one = await HandleMessageAsync(message, lookup);
                        if (one is not null) replies.Add(one);
                    }
                    reply = replies.Count > 0 ? replies : null;
                }
                else
                {
                    reply = await HandleMessageAsync(root, lookup);
                }

                if (reply is null)
                {
                    // Only notifications (or client replies) arrived: nothing to answer.
                    ctx.Response.StatusCode = StatusCodes.Status202Accepted;
                    return;
                }
                await WriteAsync(ctx, StatusCodes.Status200OK, reply);
            }
        }

        private static async Task<JsonObject?> HandleMessageAsync(JsonElement message, SurepassRcLookup lookup)
        {
            if (message.ValueKind != JsonValueKind.Object)
                return Error(null, -32600, "Invalid request");

            // No method: a reply from the client. We never ask the client anything.
            if (!message.TryGetProperty("method", out var methodElement) ||
                methodElement.ValueKind != JsonValueKind.String)
                return null;

            // No id: a notification (notifications/initialized, notifications/cancelled, ...).
            if (!message.TryGetProperty("id", out var idElement) ||
                idElement.ValueKind is not (JsonValueKind.String or JsonValueKind.Number))
                return null;

            var id = JsonNode.Parse(idElement.GetRawText());
            message.TryGetProperty("params", out var parameters);

            return methodElement.GetString() switch
            {
                "initialize" => Ok(id, InitializeResult(parameters)),
                "ping" => Ok(id, new JsonObject()),
                "tools/list" => Ok(id, new JsonObject { ["tools"] = new JsonArray(ToolDefinition()) }),
                "tools/call" => await CallToolAsync(id, parameters, lookup),
                var other => Error(id, -32601, $"Method not found: {other}"),
            };
        }

        private static JsonObject InitializeResult(JsonElement parameters)
        {
            string? requested = null;
            if (parameters.ValueKind == JsonValueKind.Object &&
                parameters.TryGetProperty("protocolVersion", out var v) && v.ValueKind == JsonValueKind.String)
                requested = v.GetString();

            return new JsonObject
            {
                ["protocolVersion"] = ProtocolVersions.Contains(requested) ? requested : ProtocolVersions[0],
                ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                ["serverInfo"] = new JsonObject
                {
                    ["name"] = "vehga-surepass-rc",
                    ["title"] = "Surepass RC lookup (Vehga)",
                    ["version"] = "1.0.0",
                },
                ["instructions"] =
                    "Looks up an Indian vehicle's registration (RC) record from Vahan through Surepass, for any state, " +
                    "with no CAPTCHA. Use it for a valuation case's online RC check instead of state transport portals, " +
                    "Parivahan or mParivahan screenshots. Each new lookup is billed: look a vehicle up once per case.",
            };
        }

        private static JsonObject ToolDefinition() => new()
        {
            ["name"] = ToolName,
            ["title"] = "Look up a vehicle's RC (Vahan via Surepass)",
            ["description"] =
                "Fetch a vehicle's registration (RC) record from the government Vahan database through Surepass, " +
                "for any Indian state, with no CAPTCHA. Use it for the online RC check of a valuation case, instead " +
                "of state transport portals, Parivahan or mParivahan screenshots.\n\n" +
                "Returns: the fields for the RC card / online RC / inspection cross-check (owner, class, maker, " +
                "model, colour, fuel, dates, chassis, engine, financier, registering authority, status); tax, " +
                "insurance, fitness, permit, national permit and PUC validity as dd/mm/yyyy, each marked valid or " +
                "EXPIRED as of today; then Surepass's full reply as JSON, including the owner's address and phone " +
                "(use those only for the case).\n\n" +
                "Each new lookup is billed by Surepass, so call it once per vehicle per case; the same number again " +
                "on the same day is answered from a cache at no cost. If it reports no record (422) or that " +
                "Surepass/Vahan is down (5xx), use the portal or screenshot method for that case instead of " +
                "retrying.",
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["vehicle_number"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] =
                            "Registration number as on the RC, e.g. TG04E9417 or 22BH1234AA. Spaces and dashes are ignored.",
                    },
                },
                ["required"] = new JsonArray("vehicle_number"),
                ["additionalProperties"] = false,
            },
            ["annotations"] = new JsonObject
            {
                ["title"] = "Look up a vehicle's RC (Vahan via Surepass)",
                ["readOnlyHint"] = true,
                ["destructiveHint"] = false,
                ["idempotentHint"] = true,
                ["openWorldHint"] = true,
            },
        };

        private static async Task<JsonObject> CallToolAsync(JsonNode? id, JsonElement parameters, SurepassRcLookup lookup)
        {
            if (parameters.ValueKind != JsonValueKind.Object ||
                !parameters.TryGetProperty("name", out var nameElement) ||
                nameElement.ValueKind != JsonValueKind.String ||
                nameElement.GetString() != ToolName)
                return Error(id, -32602, $"Unknown tool. The only tool is {ToolName}.");

            string? input = null;
            if (parameters.TryGetProperty("arguments", out var args) && args.ValueKind == JsonValueKind.Object &&
                args.TryGetProperty("vehicle_number", out var number) && number.ValueKind == JsonValueKind.String)
                input = number.GetString();

            var registration = SurepassRcLookup.NormalizeRegistration(input);
            if (registration is null)
            {
                var shown = input is null ? "(nothing)" : input.Length > 40 ? input[..40] + "…" : input;
                return Ok(id, ToolResult(
                    $"\"{shown}\" doesn't look like a vehicle registration number (for example TG04E9417 or " +
                    "22BH1234AA), so Surepass was not asked and nothing was billed. Check the RC card and try again.",
                    isError: true));
            }

            var result = await lookup.LookupAsync(registration);
            return Ok(id, ToolResult(
                SurepassRcSummary.Format(registration, result, lookup.IndiaToday),
                isError: result.Outcome != SurepassLookupOutcome.Found));
        }

        private static JsonObject ToolResult(string text, bool isError) => new()
        {
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
            ["isError"] = isError,
        };

        private static JsonObject Ok(JsonNode? id, JsonNode result) => new()
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["result"] = result,
        };

        private static JsonObject Error(JsonNode? id, int code, string message) => new()
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
        };

        private static async Task WriteAsync(HttpContext ctx, int status, JsonNode body)
        {
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = "application/json; charset=utf-8";
            // Replies carry owners' names, addresses and phone numbers.
            ctx.Response.Headers.CacheControl = "no-store";
            await ctx.Response.WriteAsync(body.ToJsonString(JsonOut));
        }
    }
}
