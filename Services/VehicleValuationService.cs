using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Azure.Cosmos;
using Valuation.Api.Models;
using Valuation.Api.Repositories;

namespace Valuation.Api.Services
{
    public class VehicleValuationService : IVehicleValuationService
    {
        private readonly Container _container;
        private readonly IOpenRouterRepository _ai;
        private readonly ILogger<VehicleValuationService> _logger;

        /// <summary>How long "nothing on sale" stands before a page that needs the range searches again.</summary>
        private static readonly TimeSpan NothingFoundStands = TimeSpan.FromDays(1);

        /// <summary>
        /// Searches running now, by case. AVO submit starts one and opens QC straight away, and
        /// QC asks for the range too: it joins the running search instead of paying for a second.
        /// Static because the service is created anew for every use.
        /// </summary>
        private static readonly ConcurrentDictionary<string, Task<VehicleValuation?>> InFlight = new();

        public VehicleValuationService(
            CosmosClient cosmosClient,
            IOpenRouterRepository ai,
            IConfiguration configuration,
            ILogger<VehicleValuationService> logger)
        {
            // Read the same configuration keys as every other service. This used to read
            // the bare environment variables "DatabaseId"/"ContainerId": the defaults
            // happened to match, so it worked, but any environment that overrode
            // Cosmos:ContainerId sent this service to a different container than the
            // approval page reads from.
            var databaseName = configuration["Cosmos:DatabaseId"] ?? "ValuationsDb";
            var containerName = configuration["Cosmos:ContainerId"] ?? "Valuations";
            _container = cosmosClient.GetContainer(databaseName, containerName);
            _ai = ai;
            _logger = logger;
        }

        private PartitionKey GetPk(string vehicleNumber, string applicantContact) =>
            new PartitionKey($"{vehicleNumber}|{applicantContact}");

        public Task<VehicleValuation?> GetVehicleValuationAsync(
            string id, string vehicleNumber, string applicantContact) =>
            EnsureAsync(id, vehicleNumber, applicantContact, force: false);

        /// <summary>
        /// The stored market range, generating one on first use.
        ///
        /// Previously every call hit the model, which is why the one caller that existed
        /// was a fire-and-forget on the AVO submit path — nobody wanted a page to wait
        /// on it. Returning what is already stored makes the endpoint cheap enough to
        /// call from the approval page itself, so a case whose warm-up failed is no
        /// longer stuck with no range for good.
        /// </summary>
        public async Task<VehicleValuation?> EnsureAsync(
            string id, string vehicleNumber, string applicantContact,
            bool force = false, CancellationToken ct = default)
        {
            // The search does not take ct: a caller that gives up must not stop the search
            // another one is waiting for, and an abandoned one still stores its answer.
            var key = $"{id}|{vehicleNumber}|{applicantContact}";
            var search = InFlight.GetOrAdd(key, _ =>
                RunAsync(id, vehicleNumber, applicantContact, force, CancellationToken.None));

            try { return await search; }
            finally { InFlight.TryRemove(KeyValuePair.Create(key, search)); }
        }

        private async Task<VehicleValuation?> RunAsync(
            string id, string vehicleNumber, string applicantContact,
            bool force, CancellationToken ct)
        {
            var pk = GetPk(vehicleNumber, applicantContact);

            ValuationDocument doc;
            try
            {
                var resp = await _container.ReadItemAsync<ValuationDocument>(id, pk, cancellationToken: ct);
                doc = resp.Resource;
            }
            catch (CosmosException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            var stored = doc.ValuationResponse;
            if (!force && stored is { MidRange: > 0 })
                return ToResult(stored);

            var vd = doc.VehicleDetails;

            // A model asked to value an unnamed vehicle will still return a number, and
            // structured output makes that invention look authoritative. Refuse instead.
            if (string.IsNullOrWhiteSpace(vd?.Make) && string.IsNullOrWhiteSpace(vd?.Model))
            {
                _logger.LogInformation(
                    "No make or model on {Valuation}; skipping the market-range call.", id);
                return null;
            }

            var registration = string.IsNullOrWhiteSpace(vd?.RegistrationNumber) ||
                               vd.RegistrationNumber.Equals("null", StringComparison.OrdinalIgnoreCase)
                ? doc.VehicleNumber
                : vd.RegistrationNumber;

            var (mfgYear, mfgMonth) = vd?.ResolveManufacture() ?? (null, null);
            var detailsDto = new VehicleDetailsAIDto
            {
                Segment = VehicleType(doc.Stakeholder?.VehicleSegment ?? doc.VehicleSegment),
                ClassOfVehicle = vd?.ClassOfVehicle,
                BodyType = vd?.BodyType,
                Make = vd?.Make ?? string.Empty,
                Model = vd?.Model ?? string.Empty,
                Variant = vd?.MakerVariant,
                MonthOfMfg = mfgMonth,
                YearOfMfg = mfgYear,
                Fuel = vd?.Fuel,
                EngineCC = vd?.EngineCC,
                ExShowroomPrice = vd?.ExShowroomPrice,
                DateOfRegistration = vd?.DateOfRegistration,
                OwnerSerialNo = vd?.OwnerSerialNo,
                Odometer = doc.InspectionDetails?.Odometer,
                OdometerInHours = doc.InspectionDetails?.OdometerInHours() == true,
                City = PlaceName(doc.InspectionDetails?.InspectionLocation) ?? PlaceName(vd?.Rto),
                StateCode = registration is { Length: >= 2 } && char.IsLetter(registration[0]) && char.IsLetter(registration[1])
                    ? registration[..2].ToUpperInvariant()
                    : null,
                Condition = ConditionSummary(doc.InspectionDetails)
            };

            // Nothing was on sale for exactly these details a short while ago. The same search
            // would cost the same and find the same; a corrected detail is a new search.
            var detailsHash = Fingerprint(detailsDto);
            if (!force && stored?.DetailsHash == detailsHash &&
                stored.GeneratedAt > DateTime.UtcNow - NothingFoundStands)
                return ToResult(stored);

            var ai = await _ai.GetVehicleValuationAsync(detailsDto, ct);
            if (ai is null)
            {
                _logger.LogWarning("The valuation model returned nothing for {Valuation}.", id);
                return null;
            }

            if (!IsPlausible(ai, out var why))
            {
                var foundNothing = ai is { LowRange: null, MidRange: null, HighRange: null };
                if (foundNothing)
                    _logger.LogInformation("No listings found for {Valuation}, so it has no market range.", id);
                else
                    _logger.LogWarning("Discarding market range for {Valuation}: {Reason}", id, why);

                // Keep the raw answer so the failure is inspectable, but leave the numbers
                // null. A wrong range that looks right is worse than no range: the old
                // regex at least failed loudly to 0, whereas typed output has no tell.
                // The model's explanation is kept only when it found nothing, because the
                // one that comes with a discarded range repeats the discarded numbers.
                doc.ValuationResponse = new ValuationResponse
                {
                    RawResponse = ai.Raw ?? string.Empty,
                    Rationale = foundNothing ? ai.Rationale : null,
                    GeneratedAt = DateTime.UtcNow,
                    DetailsHash = detailsHash
                };
                await SaveAsync(doc, pk, ct);
                return ToResult(doc.ValuationResponse);
            }

            doc.ValuationResponse = new ValuationResponse
            {
                RawResponse = ai.Raw ?? string.Empty,
                LowRange = ai.LowRange,
                MidRange = ai.MidRange,
                HighRange = ai.HighRange,
                Rationale = ai.Rationale,
                Comparables = ai.Comparables,
                GeneratedAt = DateTime.UtcNow
            };
            await SaveAsync(doc, pk, ct);

            return ToResult(doc.ValuationResponse);
        }

        private static VehicleValuation ToResult(ValuationResponse r) => new()
        {
            RawResponse = r.RawResponse,
            LowRange = r.LowRange,
            MidRange = r.MidRange,
            HighRange = r.HighRange,
            Rationale = r.Rationale,
            Comparables = r.Comparables,
            GeneratedAt = r.GeneratedAt
        };

        private static string Fingerprint(VehicleDetailsAIDto details) =>
            Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(details)))[..16];

        /// <summary>
        /// The case's vehicle type in words. The portal stores short codes, and without this
        /// line a truck whose class was typed by hand was searched for among cars.
        /// </summary>
        private static string? VehicleType(string? segment) => segment?.Trim().ToLowerInvariant() switch
        {
            "cv" => "commercial vehicle (truck, tipper, trailer, pickup or other goods vehicle)",
            "ce" => "construction equipment (excavator, loader, crane or similar)",
            "four-wheeler" => "car, SUV or van",
            "two-wheeler" => "motorcycle or scooter",
            "three-wheeler" => "three-wheeler (passenger or cargo)",
            var other => other
        };

        /// <summary>
        /// A place to search listings near, or null. The inspection location can be a full
        /// street address, and that has no place in a web search: anything long or with
        /// digits in it (door numbers, pincodes, "AP16") is dropped.
        /// </summary>
        private static string? PlaceName(string? text) =>
            !string.IsNullOrWhiteSpace(text) && text.Trim().Length <= 40 && !text.Any(char.IsDigit)
                ? text.Trim()
                : null;

        /// <summary>The inspector's condition bands, e.g. "exterior good, engine average, tyres poor".</summary>
        private static string? ConditionSummary(InspectionDetails? i)
        {
            if (i is null) return null;

            var parts = new List<string>();
            void Add(string label, string? value)
            {
                if (!string.IsNullOrWhiteSpace(value)) parts.Add($"{label} {value.Trim().ToLowerInvariant()}");
            }

            Add("exterior", i.ExteriorCondition);
            Add("body", i.BodyCondition);
            Add("engine", i.EngineCondition);
            Add("tyres", i.OverallTyreCondition);
            if (i.RoadWorthyCondition is bool roadworthy)
                parts.Add(roadworthy ? "roadworthy" : "not roadworthy");

            return parts.Count > 0 ? string.Join(", ", parts) : null;
        }

        /// <summary>
        /// Whether a returned range is worth storing.
        ///
        /// The bands must be present, positive and in order, and the spread must be
        /// credible — a high more than five times the low is a decimal-place slip or a
        /// different vehicle, not a market range.
        /// </summary>
        private static bool IsPlausible(VehicleValuationAi ai, out string why)
        {
            if (ai.LowRange is not > 0 || ai.MidRange is not > 0 || ai.HighRange is not > 0)
            {
                why = "one or more bands missing or not positive";
                return false;
            }
            if (ai.LowRange < 1000)
            {
                // No vehicle sells for this little: the answer was in thousands or lakhs.
                why = $"amounts not in rupees ({ai.LowRange}/{ai.MidRange}/{ai.HighRange})";
                return false;
            }
            if (ai.LowRange > ai.MidRange || ai.MidRange > ai.HighRange)
            {
                why = $"bands out of order ({ai.LowRange}/{ai.MidRange}/{ai.HighRange})";
                return false;
            }
            if (ai.HighRange > ai.LowRange * 5m)
            {
                why = $"spread implausible ({ai.LowRange} to {ai.HighRange})";
                return false;
            }
            why = string.Empty;
            return true;
        }

        /// <summary>
        /// Writes the range back without taking the rest of the document with it.
        ///
        /// This can run from a background warm-up while a reviewer is saving the QC form,
        /// and an unconditional replace of a document read seconds earlier would put the
        /// stale copy back over their work.
        /// </summary>
        private async Task SaveAsync(ValuationDocument doc, PartitionKey pk, CancellationToken ct)
        {
            await _container.PatchItemAsync<ValuationDocument>(
                doc.id, pk,
                new[] { PatchOperation.Set("/ValuationResponse", doc.ValuationResponse) },
                cancellationToken: ct);
        }
    }
}
