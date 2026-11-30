using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Valuation.Api.Services
{
    /// <summary>
    /// Turns a <see cref="SurepassRcLookup"/> answer into the text the Surepass connector
    /// hands Claude. It is laid out for the report QC plugin: the cross-check fields under
    /// the plugin's own names, validity dates as dd/mm/yyyy (the report site's format) with
    /// valid/EXPIRED as of today, then Surepass's whole data object so nothing is lost.
    ///
    /// Values are reported, never guessed: a missing field says so (the plugin turns that
    /// into NA), and an impossible Vahan date such as 2099-09-00 is shown as sent rather
    /// than repaired.
    /// </summary>
    public static class SurepassRcSummary
    {
        private const string Missing = "not in the online record";
        private const int MaxFullReplyChars = 100_000;

        private static readonly string[] DateFormats =
            { "yyyy-MM-dd", "dd-MM-yyyy", "dd/MM/yyyy", "dd-MMM-yyyy", "yyyy-MM-ddTHH:mm:ss" };

        private static readonly JsonSerializerOptions FullReplyJson = new()
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        public static string Format(string registration, SurepassLookupResult r, DateOnly today)
        {
            var calls = $"Surepass calls today: {r.CallsToday} of {r.DailyLimit}.";
            var surepassSaid = r.Message is { Length: > 0 } ? $": \"{r.Message}\"" : "";
            const string fallBack =
                "Use the state transport portal or mParivahan screenshots for this case's online RC.";

            return r.Outcome switch
            {
                SurepassLookupOutcome.Found => FormatRecord(registration, r, today),

                SurepassLookupOutcome.NoRecord =>
                    $"No RC record found for {registration} (Surepass HTTP 422{surepassSaid}). " +
                    $"Check the number against the RC card. Don't look it up again. {fallBack}" +
                    (r.FromCache ? " (Answered from today's cache, not billed again.)" : "") + $"\n{calls}",

                SurepassLookupOutcome.SourceDown =>
                    $"Surepass couldn't get {registration} from Vahan right now (HTTP {r.HttpStatus}{surepassSaid}). " +
                    "Surepass doesn't bill these. Don't retry now. " +
                    $"{fallBack} At most one more try later in the day.\n{calls}",

                SurepassLookupOutcome.KeyRejected =>
                    $"Surepass rejected our API key (HTTP {r.HttpStatus}{surepassSaid}). This needs fixing on the " +
                    $"server (Surepass__Token on vehgaprd); tell the user. {fallBack}\n{calls}",

                SurepassLookupOutcome.LimitReached =>
                    $"The connector's daily limit of {r.DailyLimit} Surepass lookups is used up, so {registration} " +
                    "was not looked up (it resets at midnight India time; the limit is the SurepassMcp__DailyLookupLimit " +
                    $"setting on vehgaprd). {fallBack}",

                SurepassLookupOutcome.NotConfigured =>
                    $"Surepass isn't set up on the server (Surepass__Url / Surepass__Token on vehgaprd); tell the " +
                    $"user. {fallBack}",

                _ =>
                    $"The Surepass lookup for {registration} failed" +
                    (r.HttpStatus is null ? "" : $" (HTTP {r.HttpStatus})") +
                    (r.Message is { Length: > 0 } ? $": {r.Message}" : ".") +
                    $" {fallBack}\n{calls}",
            };
        }

        private static string FormatRecord(string registration, SurepassLookupResult r, DateOnly today)
        {
            var d = r.Data!.Value;
            var sb = new StringBuilder();
            string V(string field) => Text(d, field) ?? Missing;

            sb.AppendLine($"ONLINE RC — Vahan via Surepass — {Text(d, "rc_number") ?? registration}");
            sb.AppendLine(r.FromCache
                ? $"Fetched {Dmy(r.LookedUpAt)} IST, answered from today's cache (not billed again). " +
                  $"Surepass calls today: {r.CallsToday} of {r.DailyLimit}."
                : $"Fetched {Dmy(r.LookedUpAt)} IST (new lookup). " +
                  $"Surepass calls today: {r.CallsToday} of {r.DailyLimit}.");

            sb.AppendLine();
            sb.AppendLine("CROSS-CHECK FIELDS (RC card vs online RC vs inspection)");
            sb.AppendLine($"Regn no: {Text(d, "rc_number") ?? registration}");
            sb.AppendLine($"Regn date: {DateText(Text(d, "registration_date"))}");
            sb.AppendLine($"Registering authority: {V("registered_at")}");
            sb.AppendLine($"RC status: {V("rc_status")}");
            sb.AppendLine($"Blacklist status: {V("blacklist_status")}");
            sb.AppendLine($"Owner: {V("owner_name")}");
            sb.AppendLine($"Father / husband: {V("father_name")}");
            sb.AppendLine($"Owner serial no: {V("owner_number")}");
            sb.AppendLine($"Present address: {V("present_address")}");
            sb.AppendLine($"Permanent address: {V("permanent_address")}");
            sb.AppendLine($"Mobile: {V("mobile_number")}");
            var category = Text(d, "vehicle_category");
            var categoryText = Text(d, "vehicle_category_description");
            var classText = (categoryText, category) switch
            {
                (null, null) => Missing,
                (not null, not null) => $"{categoryText} ({category})",
                _ => categoryText ?? category!,
            };
            sb.AppendLine($"Class: {classText}");
            sb.AppendLine($"Maker: {V("maker_description")}");
            sb.AppendLine($"Model: {V("maker_model")}");
            sb.AppendLine($"Variant: {V("variant")}");
            sb.AppendLine($"Body: {V("body_type")}");
            sb.AppendLine($"Colour: {V("color")}");
            sb.AppendLine($"Fuel: {V("fuel_type")}");
            sb.AppendLine($"Emission norm: {V("norms_type")}");
            sb.AppendLine($"Mfg month-year: {Text(d, "manufacturing_date_formatted") ?? V("manufacturing_date")}");
            var chassis = Text(d, "vehicle_chasi_number");
            sb.AppendLine(chassis is null
                ? $"Chassis: {Missing}"
                : chassis.Length >= 5 ? $"Chassis: {chassis} (last 5: {chassis[^5..]})" : $"Chassis: {chassis}");
            sb.AppendLine($"Engine: {V("vehicle_engine_number")}");
            var financier = Text(d, "financer");
            var financed = Text(d, "financed");
            sb.AppendLine($"Financier: {financier ?? "none in the online record"}" +
                          (financed is null ? "" : $" (financed: {financed})"));
            sb.AppendLine("Previous regn no: not given by Surepass");

            sb.AppendLine();
            sb.AppendLine("SPECIFICATIONS (as Vahan sends them)");
            sb.AppendLine($"GVW: {V("vehicle_gross_weight")}");
            sb.AppendLine($"ULW: {V("unladen_weight")}");
            sb.AppendLine($"Cubic capacity: {V("cubic_capacity")}");
            sb.AppendLine($"Seats: {V("seat_capacity")}" +
                          Optional(d, "sleeper_capacity", ", sleeper ") + Optional(d, "standing_capacity", ", standing "));
            sb.AppendLine($"Wheelbase: {V("wheelbase")}");
            sb.AppendLine($"Cylinders: {V("no_cylinders")}");

            sb.AppendLine();
            sb.AppendLine($"VALIDITY (checked against {Dmy(today)})");
            sb.AppendLine($"Tax up to: {Validity(Text(d, "tax_upto"), today)}" +
                          Optional(d, "tax_paid_upto", "; tax paid up to ", DateText));
            sb.AppendLine($"Insurance up to: {Validity(Text(d, "insurance_upto"), today)}" +
                          Optional(d, "insurance_company", "; company ") +
                          Optional(d, "insurance_policy_number", "; policy no "));
            sb.AppendLine($"Fitness up to: {Validity(Text(d, "fit_up_to"), today)}");

            var permitNo = Text(d, "permit_number");
            var permitUpto = Text(d, "permit_valid_upto");
            sb.AppendLine(permitNo is null && permitUpto is null
                ? $"Permit: {Missing}"
                : $"Permit: no {permitNo ?? Missing}" +
                  Optional(d, "permit_type", "; type ") +
                  Optional(d, "permit_issue_date", "; issued ", DateText) +
                  Optional(d, "permit_valid_from", "; valid from ", DateText) +
                  $"; valid up to {Validity(permitUpto, today)}");

            var nationalNo = Text(d, "national_permit_number");
            var nationalUpto = Text(d, "national_permit_upto");
            sb.AppendLine(nationalNo is null && nationalUpto is null
                ? $"National permit: {Missing}"
                : $"National permit: no {nationalNo ?? Missing}; valid up to {Validity(nationalUpto, today)}" +
                  Optional(d, "national_permit_issued_by", "; issued by "));

            sb.AppendLine($"PUC up to: {Validity(Text(d, "pucc_upto"), today)}" +
                          Optional(d, "pucc_number", "; PUC no "));
            sb.AppendLine("Registration validity: not given separately by Surepass; take Regn. Validity from the RC card.");

            // Present only on some records; listed so the QC sheet doesn't miss them.
            var extras = new StringBuilder();
            var nonUse = Text(d, "non_use_status");
            if (nonUse is not null)
                extras.AppendLine($"Non-use: {nonUse}" + Optional(d, "non_use_from", " from ", DateText) +
                                  Optional(d, "non_use_to", " to ", DateText));
            AppendIfPresent(extras, d, "noc_details", "NOC");
            AppendIfPresent(extras, d, "challan_details", "Challans");
            var latest = Text(d, "latest_by");
            if (latest is not null) extras.AppendLine($"Vahan record last updated: {DateText(latest)}");
            if (extras.Length > 0)
            {
                sb.AppendLine();
                sb.AppendLine("OTHER RECORDS");
                sb.Append(extras);
            }

            sb.AppendLine();
            sb.AppendLine("FULL SUREPASS REPLY (data object, includes owner contact details: use them only for this case)");
            var full = JsonSerializer.Serialize(d, FullReplyJson);
            if (full.Length > MaxFullReplyChars)
                full = full[..MaxFullReplyChars] + "\n… (cut here: the reply is longer than the connector passes on)";
            sb.Append(full);
            return sb.ToString();
        }

        /// <summary>A field as text: strings trimmed, numbers and true/false as written; null when absent or empty.</summary>
        private static string? Text(JsonElement data, string field)
        {
            if (!data.TryGetProperty(field, out var value)) return null;
            var text = value.ValueKind switch
            {
                JsonValueKind.String => value.GetString()?.Trim(),
                JsonValueKind.Number => value.GetRawText(),
                JsonValueKind.True => "yes",
                JsonValueKind.False => "no",
                _ => null,
            };
            return string.IsNullOrEmpty(text) ? null : text;
        }

        private static string Optional(JsonElement data, string field, string prefix, Func<string?, string>? format = null)
        {
            var text = Text(data, field);
            return text is null ? "" : prefix + (format is null ? text : format(text));
        }

        private static void AppendIfPresent(StringBuilder sb, JsonElement data, string field, string label)
        {
            if (!data.TryGetProperty(field, out var value)) return;
            switch (value.ValueKind)
            {
                case JsonValueKind.Array when value.GetArrayLength() > 0:
                    sb.AppendLine($"{label}: {value.GetArrayLength()} on record (details in the full reply below)");
                    break;
                case JsonValueKind.Object when value.EnumerateObject().Any():
                    sb.AppendLine($"{label}: on record (details in the full reply below)");
                    break;
                case JsonValueKind.String when !string.IsNullOrWhiteSpace(value.GetString()):
                    sb.AppendLine($"{label}: {value.GetString()!.Trim()}");
                    break;
            }
        }

        // "/" in a .NET date format is the machine's date separator ("-" on en-IN), so the
        // report site's dd/mm/yyyy is spelled out literally.
        private static string Dmy(DateOnly date) =>
            date.ToString("dd'/'MM'/'yyyy", CultureInfo.InvariantCulture);

        private static string Dmy(DateTimeOffset time) =>
            time.ToString("dd'/'MM'/'yyyy HH':'mm", CultureInfo.InvariantCulture);

        private static DateOnly? ParseDate(string? raw) =>
            raw is not null && DateTime.TryParseExact(raw, DateFormats, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var parsed)
                ? DateOnly.FromDateTime(parsed)
                : null;

        private static string DateText(string? raw)
        {
            if (raw is null) return Missing;
            var date = ParseDate(raw);
            return date is null ? $"as sent: {raw} (not a valid date)" : Dmy(date.Value);
        }

        private static string Validity(string? raw, DateOnly today)
        {
            if (raw is null) return Missing;
            if (raw.Equals("LTT", StringComparison.OrdinalIgnoreCase)) return "LTT (lifetime tax) — valid";
            var date = ParseDate(raw);
            if (date is null) return $"as sent: {raw} (not a valid date)";

            var days = date.Value.DayNumber - today.DayNumber;
            var status = days < 0
                ? $"EXPIRED {-days} day{(days == -1 ? "" : "s")} ago"
                : days <= 30
                    ? $"valid, expires in {days} day{(days == 1 ? "" : "s")}"
                    : "valid";
            return $"{Dmy(date.Value)} — {status}";
        }
    }
}
