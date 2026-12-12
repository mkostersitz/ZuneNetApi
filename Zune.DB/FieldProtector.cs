#nullable enable
using System;
using System.Security.Cryptography;
using System.Text;

namespace Zune.DB
{
    /// <summary>
    /// Encrypts individual sign-in fields (password hashes and salts, DA session keys)
    /// before they are stored in MongoDB, with AES-256-GCM and a key that only the login
    /// service is given (<c>ZuneNetContext__DataKey</c>, 32 bytes, base64).
    /// </summary>
    /// <remarks>
    /// Stored values look like <c>enc:v1:&lt;base64 nonce|ciphertext|tag&gt;</c>. Each value
    /// is bound to its document and field through the associated data, so a value copied
    /// into another account or token doesn't decrypt. Values without the prefix are
    /// legacy plaintext and are returned unchanged, so existing databases keep working
    /// until they are re-encrypted.
    /// </remarks>
    public sealed class FieldProtector
    {
        public const string Prefix = "enc:v1:";
        const int NonceBytes = 12;
        const int TagBytes = 16;

        private readonly byte[] _key;

        private FieldProtector(byte[] key) => _key = key;

        /// <summary>
        /// Creates a protector from a base64 key, or returns <see langword="null"/> when no key is configured.
        /// </summary>
        public static FieldProtector? FromBase64(string? base64Key)
        {
            if (string.IsNullOrWhiteSpace(base64Key))
                return null;

            byte[] key;
            try
            {
                key = Convert.FromBase64String(base64Key.Trim());
            }
            catch (FormatException)
            {
                throw new ZuneNetConfigurationException("ZuneNetContext DataKey is not valid base64. Generate one with: openssl rand -base64 32");
            }
            if (key.Length != 32)
                throw new ZuneNetConfigurationException($"ZuneNetContext DataKey must be 32 bytes (got {key.Length}). Generate one with: openssl rand -base64 32");
            return new FieldProtector(key);
        }

        public static bool IsProtected(string? value) =>
            value != null && value.StartsWith(Prefix, StringComparison.Ordinal);

        public string? Protect(string? plaintext, string context)
        {
            if (plaintext == null || IsProtected(plaintext))
                return plaintext;

            byte[] nonce = RandomNumberGenerator.GetBytes(NonceBytes);
            byte[] data = Encoding.UTF8.GetBytes(plaintext);
            byte[] output = new byte[NonceBytes + data.Length + TagBytes];
            using (var aes = new AesGcm(_key, TagBytes))
            {
                aes.Encrypt(nonce, data,
                    output.AsSpan(NonceBytes, data.Length),
                    output.AsSpan(NonceBytes + data.Length, TagBytes),
                    Encoding.UTF8.GetBytes(context));
            }
            nonce.CopyTo(output, 0);
            return Prefix + Convert.ToBase64String(output);
        }

        public string? Unprotect(string? value, string context)
        {
            if (!IsProtected(value))
                return value;

            byte[] input = Convert.FromBase64String(value![Prefix.Length..]);
            if (input.Length < NonceBytes + TagBytes)
                throw new CryptographicException("Encrypted field is too short.");

            int dataLength = input.Length - NonceBytes - TagBytes;
            byte[] data = new byte[dataLength];
            using (var aes = new AesGcm(_key, TagBytes))
            {
                aes.Decrypt(input.AsSpan(0, NonceBytes),
                    input.AsSpan(NonceBytes, dataLength),
                    input.AsSpan(NonceBytes + dataLength, TagBytes),
                    data,
                    Encoding.UTF8.GetBytes(context));
            }
            return Encoding.UTF8.GetString(data);
        }
    }
}
