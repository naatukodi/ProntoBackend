using Valuation.Api.Models;

namespace Valuation.Api.Repositories
{
    /// <summary>The AI jobs the backend runs every day. Each has a model of its own.</summary>
    public enum AiJob
    {
        /// <summary>QC pass 1: plate, chassis, VIN and odometer.</summary>
        Identity,

        /// <summary>QC pass 2: body, tyres, engine bay, damage and missing parts.</summary>
        Condition,

        /// <summary>QC pass 3: the place, date and time the camera app printed on each photo.</summary>
        Provenance,

        /// <summary>Missing wheels and tyres.</summary>
        Wheels,

        /// <summary>The market price range, and the Vehga Value page.</summary>
        Prices
    }

    public interface IOpenRouterRepository
    {
        /// <summary>
        /// The model a job runs on. Recorded with every stored reading, so a finding can be
        /// traced to the model that made it, and part of what a stored reading is matched on:
        /// changing a job's model reads a case again when its QC page is next opened.
        /// </summary>
        string ModelFor(AiJob job);

        /// <summary>
        /// Low, mid and high market values for a case, worked out from comparable
        /// listings found by searching Indian used-vehicle sites, with the listings used.
        /// Takes 15–80 seconds. Throws InvalidOperationException when OpenRouter is not configured.
        /// </summary>
        Task<VehicleValuationAi?> GetVehicleValuationAsync(
            VehicleDetailsAIDto details, CancellationToken ct = default);

        /// <summary>
        /// Single-paragraph market valuation for the "Vehga Value" screen, searched from
        /// listing sites like the case valuation, with the listings checked under it.
        /// Throws InvalidOperationException when OpenRouter is not configured.
        /// </summary>
        Task<string> GetMarketValueAsync(MarketValueRequestDto request);

        /// <summary>
        /// PASS 1 — reads a case's inspection photos and reports what is legible on
        /// them: plate, chassis, VIN and odometer.
        ///
        /// Returns readings, not verdicts — the comparison against the RC is done by
        /// the caller so a wrong answer cannot present itself as a pass.
        /// Throws InvalidOperationException when OpenRouter is not configured.
        /// </summary>
        /// <param name="photos">Photo slot key to the photo itself, as a data URL
        /// (see AiPhotos).</param>
        /// <param name="closeUpKeys">Slots to send at full detail because fine characters
        /// must be read. Everything else goes at low detail.</param>
        /// <param name="odometerInHours">The AVO recorded the reading in engine hours (a
        /// tractor's or crane's hour meter), so the dial is read as hours, not km.</param>
        Task<QcAiVisionResult?> ReadInspectionPhotosAsync(
            IReadOnlyDictionary<string, string> photos,
            IReadOnlySet<string> closeUpKeys,
            CancellationToken ct = default,
            bool odometerInHours = false);

        /// <summary>
        /// PASS 2 — judges vehicle condition from the body, tyre and engine-bay photos:
        /// exterior band and reason, visible damage, missing parts, tyres, engine bay.
        /// Only those fields are populated; the rest of the result stays at its default.
        ///
        /// A second request rather than more text in the Pass 1 prompt, because asking one
        /// request to do everything at once is what breaks it: a corrosion instruction that
        /// reliably finds rust on its own reported "faded paint" once it sat inside the
        /// identity prompt, on the same photos at the same detail.
        /// </summary>
        Task<QcAiVisionResult?> ReadVehicleConditionAsync(
            IReadOnlyDictionary<string, string> photos,
            IReadOnlySet<string> closeUpKeys,
            CancellationToken ct = default);

        /// <summary>
        /// PASS 3 — photo provenance. Reads the burned-in camera overlay on every photo:
        /// the place printed, coordinates where the overlay literally prints them, and the
        /// capture date and time. Only PhotoStamps is populated.
        ///
        /// Its own request for the same reason as Pass 2: per-photo listing is the first work
        /// a model drops when a request is also doing something else, and the location and
        /// timestamp checks are built on these stamps. Every photo is sent, always at low
        /// detail: the overlay is burned in large and reads as well there as at full detail.
        /// </summary>
        Task<QcAiVisionResult?> ReadPhotoProvenanceAsync(
            IReadOnlyDictionary<string, string> photos,
            CancellationToken ct = default);

        /// <summary>
        /// THE WHEEL CHECK — wheels and tyres the photos show to be missing: a bare hub,
        /// drum or disc, an empty fork or swingarm, a bare rim, a vehicle on blocks. Only
        /// WheelsMissing and Observations are populated.
        ///
        /// Its own request too: Pass 2, asked about wheels alongside the bodywork, caught 9 of
        /// 17 missing wheels hidden in a case. A model tried here before took the deep rim of
        /// a truck's outer rear wheel for a bare one, so try any new model on complete trucks
        /// as well as on missing wheels.
        /// </summary>
        Task<QcAiVisionResult?> ReadMissingWheelsAsync(
            IReadOnlyDictionary<string, string> photos,
            CancellationToken ct = default);
    }
}
