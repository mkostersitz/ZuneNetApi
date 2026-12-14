namespace Zune.DB.Models
{
    /// <summary>
    /// The account's contact information, as shown and edited on the Zune software's
    /// Account > Contact Information page (commerce account/user and account/update).
    /// Kept only on this server; never sent anywhere else.
    /// </summary>
    public class ContactDetails
    {
        public string FirstName { get; set; }
        public string LastName { get; set; }
        public string Email { get; set; }
        public string Street1 { get; set; }
        public string Street2 { get; set; }
        public string City { get; set; }
        public string District { get; set; }
        public string State { get; set; }
        public string PostalCode { get; set; }
        public string CountryCode { get; set; }
        public string Phone { get; set; }
        public string Mobile { get; set; }
        public string BirthDate { get; set; }

        public string EmailFormat { get; set; }
        public bool ZuneEmailFlag { get; set; }
        public bool ZunePartnerEmailFlag { get; set; }
    }
}
