using System;
using System.Security.Cryptography;
using System.Text;

namespace AnnaHub.Core.Storage
{
    public sealed class SecretBox
    {
        private const int NonceSize = 12;
        private const int TagSize = 16;
        private readonly byte[] _key;

        public SecretBox(byte[] masterKey)
        {
            if (masterKey == null || masterKey.Length == 0)
            {
                throw new ArgumentException("Master key cannot be null or empty.", nameof(masterKey));
            }

            if (masterKey.Length == 32)
            {
                _key = new byte[32];
                Buffer.BlockCopy(masterKey, 0, _key, 0, 32);
            }
            else
            {
                _key = SHA256.HashData(masterKey);
            }
        }

        public SecretBox(string passphrase)
        {
            if (string.IsNullOrEmpty(passphrase))
            {
                throw new ArgumentException("Passphrase cannot be null or empty.", nameof(passphrase));
            }

            _key = SHA256.HashData(Encoding.UTF8.GetBytes(passphrase));
        }

        public string Encrypt(string plaintext)
        {
            ArgumentNullException.ThrowIfNull(plaintext);

            byte[] nonce = RandomNumberGenerator.GetBytes(NonceSize);
            byte[] plainBytes = Encoding.UTF8.GetBytes(plaintext);
            byte[] cipherBytes = new byte[plainBytes.Length];
            byte[] tag = new byte[TagSize];

            using var aes = new AesGcm(_key, TagSize);
            aes.Encrypt(nonce, plainBytes, cipherBytes, tag);

            byte[] combined = new byte[NonceSize + TagSize + cipherBytes.Length];
            Buffer.BlockCopy(nonce, 0, combined, 0, NonceSize);
            Buffer.BlockCopy(tag, 0, combined, NonceSize, TagSize);
            Buffer.BlockCopy(cipherBytes, 0, combined, NonceSize + TagSize, cipherBytes.Length);

            return Convert.ToBase64String(combined);
        }

        public string Decrypt(string cipherText)
        {
            ArgumentNullException.ThrowIfNull(cipherText);

            byte[] combined = Convert.FromBase64String(cipherText);
            if (combined.Length < NonceSize + TagSize)
            {
                throw new CryptographicException("Invalid ciphertext length.");
            }

            ReadOnlySpan<byte> span = combined.AsSpan();
            ReadOnlySpan<byte> nonce = span.Slice(0, NonceSize);
            ReadOnlySpan<byte> tag = span.Slice(NonceSize, TagSize);
            ReadOnlySpan<byte> cipherBytes = span.Slice(NonceSize + TagSize);

            byte[] plainBytes = new byte[cipherBytes.Length];
            using var aes = new AesGcm(_key, TagSize);
            aes.Decrypt(nonce, cipherBytes, tag, plainBytes);

            return Encoding.UTF8.GetString(plainBytes);
        }
    }
}
