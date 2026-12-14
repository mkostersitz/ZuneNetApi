namespace Zune.DB.Models
{
    /// <summary>
    /// What this server keeps of a card added in the Zune software, only so Account >
    /// Billing can list it. Nothing can be charged here, so the full card number and
    /// security code are never stored: only the last four digits, when they can be read.
    /// </summary>
    public class StoredCreditCard
    {
        public string PaymentId { get; set; }
        public string CardType { get; set; }
        public string AccountHolderName { get; set; }
        public string LastFourDigits { get; set; }
        public string ExpirationDate { get; set; }
        public string Street1 { get; set; }
        public string Street2 { get; set; }
        public string City { get; set; }
        public string District { get; set; }
        public string State { get; set; }
        public string PostalCode { get; set; }
        public string PhoneNumber { get; set; }
    }
}
