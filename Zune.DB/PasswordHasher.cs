using System;
using System.Security.Cryptography;
using System.Text;
using Zune.DB.Models;

namespace Zune.DB
{
    /// <summary>
    /// PBKDF2-SHA256 password hashing for local sign-in accounts. Lives in Zune.DB so the
    /// login service and the Linked Accounts page check passwords the same way.
    /// </summary>
    public static class PasswordHasher
    {
        const int Iterations = 210_000;
        const int SaltBytes = 16;
        const int HashBytes = 32;

        public static LocalAccount CreateAccount(string userName, string password)
        {
            byte[] salt = RandomNumberGenerator.GetBytes(SaltBytes);
            string normalized = ZuneNetContext.NormalizeUserName(userName);
            string idHex = Zune.DB.Helpers.Hash(normalized)[..16];
            return new LocalAccount
            {
                UserName = normalized,
                PasswordSalt = Convert.ToHexString(salt),
                PasswordIterations = Iterations,
                PasswordHash = Convert.ToHexString(Derive(password, salt, Iterations)),
                Cid = idHex,
                Puid = Zune.DB.Helpers.Hash("puid:" + normalized)[..16],
            };
        }

        public static void SetPassword(LocalAccount account, string password)
        {
            byte[] salt = RandomNumberGenerator.GetBytes(SaltBytes);
            account.PasswordSalt = Convert.ToHexString(salt);
            account.PasswordIterations = Iterations;
            account.PasswordHash = Convert.ToHexString(Derive(password, salt, Iterations));
        }

        public static bool Verify(LocalAccount account, string password)
        {
            byte[] salt = Convert.FromHexString(account.PasswordSalt);
            byte[] expected = Convert.FromHexString(account.PasswordHash);
            byte[] actual = Derive(password, salt, account.PasswordIterations);
            return CryptographicOperations.FixedTimeEquals(expected, actual);
        }

        static byte[] Derive(string password, byte[] salt, int iterations) =>
            Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, HashBytes);
    }
}
