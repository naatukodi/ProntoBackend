using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Valuation.Api.Services
{
    /// <summary>
    /// Plain RC lookups for the claude.ai Surepass connector (<see cref="SurepassMcpEndpoint"/>).
    ///
    /// Unlike <c>ValuationService.GetVehicleInfoAsync</c>, this is not tied to a case: it
    /// never reads or writes Cosmos, and it keeps Surepass's whole <c>data</c> object
    /// (challans, NOC, non-use and so on) instead of the fields our model maps.
    ///
    /// Every new lookup is billed by Surepass, so two guards sit in front of it:
    ///   - a same-day cache: the same number again on the same India day is answered
    ///     from memory, never re-billed;
    ///   - a daily cap on calls to Surepass (<c>SurepassMcp__DailyLookupLimit</c>, default 50),
    ///     so a leaked connector link cannot run up an unlimited bill.
    /// Both live in memory and reset when the app restarts.
    ///
    /// Surepass's answers, as their support put them in writing (ticket #15872):
    /// HTTP 500 = the government source failed, not billed, worth one retry later;
    /// HTTP 422 = no such record, treated as billed, never retried.
    /// </summary>
    public sealed class SurepassRcLookup
    {
        public const string HttpClientName = "SurepassConnector";
        public const string DailyLimitKey = "SurepassMcp:DailyLookupLimit";
        public const int DefaultDailyLimit = 50;

        private static readonly TimeSpan IndiaOffset = TimeSpan.FromHours(5.5);

        private readonly IHttpClientFactory _http;
        private readonly TimeProvider _clock;
        private readonly ILogger<SurepassRcLookup> _log;
        private readonly string _url;
        private readonly string _token;

        private readonly ConcurrentDictionary<string, CachedLookup> _cache = new();
        // One lookup per number at a time, so two calls for the same vehicle that arrive
        // together are billed once: the second waits and is answered from the cache.
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _numberLocks = new();
        private readonly object _counterLock = new();
        private DateOnly _counterDay;
        private int _callsToday;

        public int DailyLimit { get; }

        public SurepassRcLookup(
            IHttpClientFactory http,
            IConfiguration configuration,
            TimeProvider clock,
            ILogger<SurepassRcLookup> log)
        {
            _http = http;
            _clock = clock;
            _log = log;
            // The same settings the case flow uses: on vehgaprd these are the production
            // rc-full URL and token (Surepass__Url, Surepass__Token).
            _url = configuration["Surepass:Url"] ?? "";
            _token = configuration["Surepass:Token"] ?? "";
            DailyLimit = int.TryParse(configuration[DailyLimitKey], out var limit) && limit >= 0
                ? limit
                : DefaultDailyLimit;
        }

        /// <summary>Today's date in India, which is when the cache and the cap roll over.</summary>
        public DateOnly IndiaToday => DateOnly.FromDateTime(IndiaNow.DateTime);

        public DateTimeOffset IndiaNow => _clock.GetUtcNow().ToOffset(IndiaOffset);

        /// <summary>
        /// Upper-cases the number and drops spaces, dashes and dots ("ts 07-gw 9712" →
        /// "TS07GW9712"). Returns null when the result does not look like a registration
        /// number, so a chassis number, Aadhaar or name never reaches Surepass and gets billed.
        /// </summary>
        public static string? NormalizeRegistration(string? input)
        {
            if (string.IsNullOrWhiteSpace(input)) return null;
            var sb = new StringBuilder(input.Length);
            foreach (var ch in input)
            {
                if (ch is ' ' or '-' or '.' or '/' or '\t') continue;
                sb.Append(char.ToUpperInvariant(ch));
            }
            var reg = sb.ToString();
            return RegistrationPattern.IsMatch(reg) ? reg : null;
        }

        // State series (TG04E9417, AP39UM0018, DL3CAB1234, old three-letter series) start
        // with two letters and run 5–11 characters with at least one digit; Bharat series
        // is YY BH #### X(X). Chassis numbers (17 characters) and Aadhaar (12 digits) fail.
        private static readonly System.Text.RegularExpressions.Regex RegistrationPattern = new(
            @"^(?:(?=[A-Z0-9]*[0-9])[A-Z]{2}[A-Z0-9]{3,9}|[0-9]{2}BH[0-9]{4}[A-Z]{1,2})$",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        public async Task<SurepassLookupResult> LookupAsync(string registration)
        {
            var today = IndiaToday;
            if (TryFromCache(registration, today, out var cached)) return cached;

            var gate = _numberLocks.GetOrAdd(registration, _ => new SemaphoreSlim(1, 1));
            await gate.WaitAsync();
            try
            {
                today = IndiaToday;
                if (TryFromCache(registration, today, out cached)) return cached;

                if (string.IsNullOrWhiteSpace(_url) || string.IsNullOrWhiteSpace(_token))
                    return Result(SurepassLookupOutcome.NotConfigured, null, null,
                        "Surepass URL or token is not set on the server.", false);

                if (!TryReserveCall(today, out var used))
                {
                    _log.LogWarning("Surepass connector: daily limit of {Limit} reached, {Reg} not looked up",
                        DailyLimit, registration);
                    return Result(SurepassLookupOutcome.LimitReached, null, null, null, false);
                }

                var result = await CallSurepassAsync(registration);
                _log.LogInformation(
                    "Surepass connector: {Reg} -> {Outcome} (HTTP {Status}), Surepass calls today {Used}/{Limit}",
                    registration, result.Outcome, result.HttpStatus?.ToString() ?? "-", used, DailyLimit);

                // Only answers Surepass would bill again are kept: a found record and a
                // "no record". Outages and key problems are worth asking again.
                if (result.Outcome is SurepassLookupOutcome.Found or SurepassLookupOutcome.NoRecord)
                {
                    PruneOldEntries(today);
                    _cache[registration] = new CachedLookup(today, result);
                }
                return result;
            }
            finally
            {
                gate.Release();
            }
        }

        private bool TryFromCache(string registration, DateOnly today, out SurepassLookupResult result)
        {
            if (_cache.TryGetValue(registration, out var entry) && entry.Day == today)
            {
                result = entry.Result with { FromCache = true, CallsToday = CallsToday(today) };
                return true;
            }
            result = null!;
            return false;
        }

        private bool TryReserveCall(DateOnly today, out int usedAfter)
        {
            lock (_counterLock)
            {
                if (_counterDay != today)
                {
                    _counterDay = today;
                    _callsToday = 0;
                }
                if (_callsToday >= DailyLimit)
                {
                    usedAfter = _callsToday;
                    return false;
                }
                // Counted before the call, so calls that run at once cannot pass the cap.
                usedAfter = ++_callsToday;
                return true;
            }
        }

        private int CallsToday(DateOnly today)
        {
            lock (_counterLock) return _counterDay == today ? _callsToday : 0;
        }

        private void PruneOldEntries(DateOnly today)
        {
            // The per-number locks are left alone: one may be held right now, and they are
            // tiny (one per vehicle looked up since the last restart).
            foreach (var (key, entry) in _cache)
            {
                if (entry.Day != today) _cache.TryRemove(key, out _);
            }
        }

        private async Task<SurepassLookupResult> CallSurepassAsync(string registration)
        {
            var client = _http.CreateClient(HttpClientName);
            using var request = new HttpRequestMessage(HttpMethod.Post, _url)
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new { id_number = registration }),
                    Encoding.UTF8,
                    "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            HttpResponseMessage response;
            string body;
            try
            {
                // Deliberately not cancelled when Claude's request goes away: Surepass may
                // already be billing it, and finishing lets the cache keep the answer.
                response = await client.SendAsync(request, CancellationToken.None);
                body = await response.Content.ReadAsStringAsync();
            }
            catch (TaskCanceledException)
            {
                return Result(SurepassLookupOutcome.Failed, null, null,
                    $"Surepass did not answer within {client.Timeout.TotalSeconds:0} seconds.", false);
            }
            catch (HttpRequestException ex)
            {
                return Result(SurepassLookupOutcome.Failed, null, null,
                    $"Could not reach Surepass: {ex.Message}", false);
            }

            using (response)
            {
                var status = (int)response.StatusCode;
                JsonElement? data = null;
                string? message = null;
                var success = false;
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    var root = doc.RootElement;
                    if (root.ValueKind == JsonValueKind.Object)
                    {
                        success = root.TryGetProperty("success", out var s) && s.ValueKind == JsonValueKind.True;
                        if (root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
                            message = m.GetString();
                        if (root.TryGetProperty("data", out var d) && d.ValueKind == JsonValueKind.Object)
                            data = d.Clone();
                    }
                }
                catch (JsonException)
                {
                    message = "Surepass sent a reply that is not JSON.";
                }

                if (response.IsSuccessStatusCode && success && data is not null)
                    return Result(SurepassLookupOutcome.Found, status, data, message, false);

                var outcome = response.StatusCode switch
                {
                    HttpStatusCode.UnprocessableEntity => SurepassLookupOutcome.NoRecord,
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => SurepassLookupOutcome.KeyRejected,
                    _ when status >= 500 => SurepassLookupOutcome.SourceDown,
                    _ => SurepassLookupOutcome.Failed,
                };
                return Result(outcome, status, null, message, false);
            }
        }

        private SurepassLookupResult Result(
            SurepassLookupOutcome outcome, int? status, JsonElement? data, string? message, bool fromCache) =>
            new(outcome, status, data, message, fromCache, IndiaNow, CallsToday(IndiaToday), DailyLimit);

        private sealed record CachedLookup(DateOnly Day, SurepassLookupResult Result);
    }

    public enum SurepassLookupOutcome
    {
        /// <summary>Surepass returned the RC record.</summary>
        Found,
        /// <summary>HTTP 422: Vahan has no such record. Billed; do not retry.</summary>
        NoRecord,
        /// <summary>HTTP 5xx: Surepass or the government source is down. Not billed.</summary>
        SourceDown,
        /// <summary>HTTP 401/403: Surepass rejected our token.</summary>
        KeyRejected,
        /// <summary>The connector's own daily cap is used up; Surepass was not called.</summary>
        LimitReached,
        /// <summary>The server has no Surepass URL or token.</summary>
        NotConfigured,
        /// <summary>Anything else: timeouts, network errors, unexpected replies.</summary>
        Failed,
    }

    /// <param name="Data">Surepass's <c>data</c> object, only when <see cref="Outcome"/> is Found.</param>
    /// <param name="LookedUpAt">When Surepass was asked (India time); for a cached answer, the original time.</param>
    /// <param name="CallsToday">Calls made to Surepass so far today, against <paramref name="DailyLimit"/>.</param>
    public sealed record SurepassLookupResult(
        SurepassLookupOutcome Outcome,
        int? HttpStatus,
        JsonElement? Data,
        string? Message,
        bool FromCache,
        DateTimeOffset LookedUpAt,
        int CallsToday,
        int DailyLimit);
}
