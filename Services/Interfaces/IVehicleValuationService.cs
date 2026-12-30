using Valuation.Api.Models;

namespace Valuation.Api.Services
{
    public interface IVehicleValuationService
    {
        Task<VehicleValuation?> GetVehicleValuationAsync(
            string id,
            string vehicleNumber,
            string applicantContact);

        /// <summary>
        /// The stored market range, generating one on first use. Pass force to discard
        /// what is stored and ask again.
        ///
        /// Without amounts, but with GeneratedAt and usually a Rationale, when the search
        /// found nothing to price from. Null when there was no search to speak of: no such
        /// case, no make or model, or the model could not be reached.
        /// </summary>
        Task<VehicleValuation?> EnsureAsync(
            string id,
            string vehicleNumber,
            string applicantContact,
            bool force = false,
            CancellationToken ct = default);
    }
}

