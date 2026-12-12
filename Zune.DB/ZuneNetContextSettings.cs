namespace Zune.DB
{
    public class ZuneNetContextSettings
    {
        public string ConnectionString { get; set; } = null!;

        public string DatabaseName { get; set; } = null!;

        public string MemberCollectionName { get; set; } = "Members";

        public string AuthCollectionName { get; set; } = "Auth";

        public string ImageCollectionName { get; set; } = "Images";

        public string AccountCollectionName { get; set; } = "LocalAccounts";

        /// <summary>
        /// Secret (at least 32 characters) used to encrypt sign-in secrets such as DA session keys
        /// before they are stored. Empty stores them unencrypted, as before.
        /// </summary>
        public string? DataKey { get; set; }
    }
}
