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

        public string MessageCollectionName { get; set; } = "Messages";

        public string CommentCollectionName { get; set; } = "Comments";

        /// <summary>
        /// Base64 AES-256 key that encrypts sign-in secrets (password hashes, salts and DA
        /// session keys) in MongoDB. Only the login service needs it. See <see cref="FieldProtector"/>.
        /// </summary>
        public string DataKey { get; set; }
    }
}
