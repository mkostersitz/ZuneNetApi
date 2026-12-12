using System;
using System.Security.Cryptography;
using System.Text;

namespace Zune.DB
{
    /// <summary>
    /// Encrypts secret fields (such as DA session keys) before they are written to MongoDB,
    /// with AES-256-GCM under a key from configuration (<c>ZuneNetContext__DataKey</c>).
    /// Encrypted values look like <c>enc1:&lt;base64 nonce|ciphertext|tag&gt;</c>; values without
    /// the prefix are legacy plaintext and are still read, so turning encryption on is not breaking.
    /// </summary>
    public sealed class FieldProtector
    {
        const string Prefix = "enc1:";
        const int NonceSize = 12, TagSize = 16;

        readonly byte[]? _key;

        /// <param name="keyMaterial">Any string of at least 32 characters (it is hashed to a 256-bit key),
        /// or null/empty to store fields unencrypted, as before.</param>
        public FieldProtector(string? keyMaterial)
        {
            if (string.IsNullOrEmpty(keyMaterial))
                return;
            if (keyMaterial.Length < 32)
                throw new ZuneNetConfigurationException("ZuneNetContext DataKey must be at least 32 characters.");
            _key = SHA256.HashData(Encoding.UTF8.GetBytes(keyMaterial));
        }

        public bool Enabled => _key != null;

        public static bool IsProtected(string? value) => value != null && value.StartsWith(Prefix, StringComparison.Ordinal);

        /// <param name="context">Binds the ciphertext to its record (e.g. the document id), so a value
        /// copied into another document does not decrypt.</param>
        public string? Protect(string? plaintext, string context)
        {
            if (plaintext == null || _key == null || IsProtected(plaintext))
                return plaintext;

            byte[] data = Encoding.UTF8.GetBytes(plaintext);
            byte[] output = new byte[NonceSize + data.Length + TagSize];
            Span<byte> nonce = output.AsSpan(0, NonceSize);
            RandomNumberGenerator.Fill(nonce);
            using var aes = new AesGcm(_key, TagSize);
            aes.Encrypt(nonce, data, output.AsSpan(NonceSize, data.Length), output.AsSpan(NonceSize + data.Length), Encoding.UTF8.GetBytes(context));
            return Prefix + Convert.ToBase64String(output);
        }

        public string? Unprotect(string? stored, string context)
        {
            if (!IsProtected(stored))
                return stored;
            if (_key == null)
                throw new ZuneNetConfigurationException("Found an encrypted field in MongoDB but no ZuneNetContext DataKey is configured.");

            byte[] input = Convert.FromBase64String(stored![Prefix.Length..]);
            if (input.Length < NonceSize + TagSize)
                throw new CryptographicException("Encrypted field is too short.");
            int length = input.Length - NonceSize - TagSize;
            byte[] data = new byte[length];
            using var aes = new AesGcm(_key, TagSize);
            aes.Decrypt(input.AsSpan(0, NonceSize), input.AsSpan(NonceSize, length), input.AsSpan(NonceSize + length), data, Encoding.UTF8.GetBytes(context));
            return Encoding.UTF8.GetString(data);
        }
    }
}
