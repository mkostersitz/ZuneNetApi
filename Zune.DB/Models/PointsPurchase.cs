using System;

namespace Zune.DB.Models
{
    /// <summary>
    /// A Microsoft Points bundle bought in the Zune software. The purchase is simulated:
    /// nothing is charged, the points are simply added to the member's balance.
    /// </summary>
    public class PointsPurchase
    {
        public string TransactionId { get; set; }
        public string OfferId { get; set; }
        public int Points { get; set; }
        public string PriceText { get; set; }
        public string PaymentInstrumentId { get; set; }
        public DateTime PurchaseDate { get; set; }
    }
}
