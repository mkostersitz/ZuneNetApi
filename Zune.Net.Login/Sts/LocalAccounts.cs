using System;
using System.Threading.Tasks;
using Zune.DB;
using Zune.DB.Models;

namespace Zune.Net.Login.Sts
{
    /// <summary>
    /// Creates local sign-in accounts and changes their passwords. Shared by the
    /// <c>account</c> command line and the admin endpoint (<see cref="Controllers.AdminController"/>).
    /// </summary>
    public static class LocalAccounts
    {
        public enum CreateResult { Created, AlreadyExists, Invalid }

        public const int MinPasswordLength = 6;

        public static string? Validate(string? userName, string? zuneTag, string? password)
        {
            if (string.IsNullOrWhiteSpace(userName))
                return "A sign-in name is required.";
            if (userName.Trim().Length > 254 || userName.Trim().Contains(' '))
                return "The sign-in name can't contain spaces or be longer than 254 characters.";
            if (zuneTag != null && !IsValidZuneTag(zuneTag))
                return "A Zune tag is 1 to 15 letters, digits, spaces, hyphens or underscores, and must start with a letter.";
            if (string.IsNullOrEmpty(password) || password.Length < MinPasswordLength)
                return $"The password must be at least {MinPasswordLength} characters.";
            return null;
        }

        public static bool IsValidZuneTag(string zuneTag)
        {
            if (zuneTag.Length is < 1 or > 15 || !char.IsAsciiLetter(zuneTag[0]))
                return false;
            foreach (char c in zuneTag)
                if (!char.IsAsciiLetterOrDigit(c) && c is not (' ' or '-' or '_'))
                    return false;
            return true;
        }

        public static async Task<CreateResult> CreateAsync(ZuneNetContext db, string userName, string zuneTag, string password)
        {
            if (Validate(userName, zuneTag, password) != null)
                return CreateResult.Invalid;

            userName = ZuneNetContext.NormalizeUserName(userName);
            if (await db.GetLocalAccountAsync(userName) != null)
                return CreateResult.AlreadyExists;

            await db.UpsertLocalAccountAsync(PasswordHasher.CreateAccount(userName, password));
            await EnsureMemberAsync(db, userName, zuneTag);
            return CreateResult.Created;
        }

        /// <returns><see langword="false"/> if there is no such account.</returns>
        public static async Task<bool> SetPasswordAsync(ZuneNetContext db, string userName, string password)
        {
            var account = await db.GetLocalAccountAsync(userName);
            if (account == null)
                return false;
            PasswordHasher.SetPassword(account, password);
            await db.UpsertLocalAccountAsync(account);
            return true;
        }

        static async Task EnsureMemberAsync(ZuneNetContext db, string userName, string zuneTag)
        {
            var id = Member.GetGuidFromUserName(userName);
            if (await db.GetAsync(id) != null)
                return;

            // Existing members (e.g. ones created for Escargot sign-in) may use other casing.
            if (await db.GetSingleAsync(m => m.ZuneTag == zuneTag) is { } existing)
            {
                existing.UserName = userName;
                await db.UpdateAsync(existing.Id, existing);
                return;
            }

            await db.CreateAsync(new Member
            {
                Id = id,
                UserName = userName,
                ZuneTag = zuneTag,
                DisplayName = zuneTag,
                Xuid = Member.GetXuidFromUserName(userName),
                Updated = DateTime.UtcNow,
                Locale = "en-US",
                AcceptedTermsOfService = true,
                BillingUnavailable = true,
                SubscriptionLapsed = true,
                UserReadID = Guid.NewGuid(),
                UserWriteID = Guid.NewGuid(),
                SongCreditRenewalDate = DateTime.UtcNow.AddMonths(1).ToString("O"),
                TunerRegisterInfo = new Tuner { Id = Guid.NewGuid().ToString() },
            });
        }
    }
}
