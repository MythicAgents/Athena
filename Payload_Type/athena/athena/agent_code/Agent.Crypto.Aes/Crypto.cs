using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Agent.Interfaces;

//Credit: Dwight Hohnstein from Apollo
//https://github.com/djhohnstein
//https://twitter.com/djhohnstein
//https://github.com/MythicAgents/Apollo/

namespace Agent.Crypto
{
    /// <summary>
    /// Encryption handler for the Default profile type.
    /// </summary>
    public class AgentCrypto : ICryptoManager
    {
        private const int IvSize = 16;
        private const int HmacSize = 32;
        private const int AesBlockSize = 16;

        private sealed record CryptoState(byte[] Psk, byte[] Uuid);

        private CryptoState _state = new(Array.Empty<byte>(), Array.Empty<byte>());
        private readonly IAgentConfig config;
        private readonly ILogger logger;

        public AgentCrypto(IAgentConfig config, ILogger logger)
        {
            this.logger = logger;
            this.config = config;
            RefreshState();

            if (this.config is not null)
            {
                this.config.SetAgentConfigUpdated += OnAgentConfigUpdated;
            }
        }

        private void OnAgentConfigUpdated(object? sender, EventArgs e)
        {
            RefreshState();
        }

        private void RefreshState()
        {
            if (config is null)
            {
                return;
            }

            try
            {
                byte[] psk = string.IsNullOrEmpty(config.psk)
                    ? Array.Empty<byte>()
                    : Convert.FromBase64String(config.psk);
                byte[] uuid = string.IsNullOrEmpty(config.uuid)
                    ? Array.Empty<byte>()
                    : Encoding.ASCII.GetBytes(config.uuid);

                Volatile.Write(ref _state, new CryptoState(psk, uuid));
            }
            catch (Exception ex)
            {
                logger?.Debug($"Failed to update crypto state: {ex.Message}");
            }
        }

        /// <summary>
        /// Encrypt any given plaintext with the PSK given to the agent.
        /// </summary>
        /// <param name="plaintext">Plaintext to encrypt.</param>
        /// <returns>Base64-encoded encrypted payload, or an empty string on error.</returns>
        public string Encrypt(string plaintext)
        {
            plaintext ??= string.Empty;
            CryptoState state = Volatile.Read(ref _state);
            if (state.Psk.Length == 0)
            {
                return string.Empty;
            }

            try
            {
                using var aes = Aes.Create();
                aes.Key = state.Psk;
                aes.GenerateIV();

                byte[] ciphertext = aes.EncryptCbc(Encoding.UTF8.GetBytes(plaintext), aes.IV, PaddingMode.PKCS7);

                int uuidLen = state.Uuid.Length;
                int ivAndCipherLen = IvSize + ciphertext.Length;
                byte[] final = new byte[uuidLen + ivAndCipherLen + HmacSize];
                Span<byte> finalSpan = final.AsSpan();

                state.Uuid.AsSpan().CopyTo(finalSpan.Slice(0, uuidLen));
                aes.IV.AsSpan().CopyTo(finalSpan.Slice(uuidLen, IvSize));
                ciphertext.AsSpan().CopyTo(finalSpan.Slice(uuidLen + IvSize, ciphertext.Length));

                HMACSHA256.HashData(
                    state.Psk,
                    finalSpan.Slice(uuidLen, ivAndCipherLen),
                    finalSpan.Slice(uuidLen + ivAndCipherLen, HmacSize));

                return Convert.ToBase64String(final);
            }
            catch (Exception ex)
            {
                logger?.Debug($"Encryption failed: {ex.Message}");
                return string.Empty;
            }
        }

        /// <summary>
        /// Decrypt a string which has been encrypted with the PSK.
        /// </summary>
        /// <param name="encrypted">The Base64-encoded encrypted string.</param>
        /// <returns>The decrypted plaintext, or an empty string on failure.</returns>
        public string Decrypt(string encrypted)
        {
            if (string.IsNullOrEmpty(encrypted))
            {
                return string.Empty;
            }

            CryptoState state = Volatile.Read(ref _state);
            if (state.Psk.Length == 0)
            {
                return string.Empty;
            }

            try
            {
                byte[] input = Convert.FromBase64String(encrypted);
                int uuidLen = state.Uuid.Length;
                int minLength = uuidLen + IvSize + HmacSize;
                if (input.Length < minLength)
                {
                    return string.Empty;
                }

                int ciphertextLen = input.Length - minLength;
                if (ciphertextLen == 0 || (ciphertextLen % AesBlockSize) != 0)
                {
                    return string.Empty;
                }

                ReadOnlySpan<byte> inputSpan = input.AsSpan();
                int ivAndCipherLen = IvSize + ciphertextLen;
                ReadOnlySpan<byte> ivAndCipher = inputSpan.Slice(uuidLen, ivAndCipherLen);
                ReadOnlySpan<byte> providedHmac = inputSpan.Slice(input.Length - HmacSize, HmacSize);

                Span<byte> expectedHmac = stackalloc byte[HmacSize];
                HMACSHA256.HashData(state.Psk, ivAndCipher, expectedHmac);

                if (!CryptographicOperations.FixedTimeEquals(expectedHmac, providedHmac))
                {
                    return string.Empty;
                }

                ReadOnlySpan<byte> ivSpan = inputSpan.Slice(uuidLen, IvSize);
                ReadOnlySpan<byte> ciphertextSpan = inputSpan.Slice(uuidLen + IvSize, ciphertextLen);

                using var aes = Aes.Create();
                aes.Key = state.Psk;
                byte[] plaintext = aes.DecryptCbc(ciphertextSpan, ivSpan, PaddingMode.PKCS7);
                return Encoding.UTF8.GetString(plaintext);
            }
            catch (Exception ex)
            {
                logger?.Debug($"Decryption failed: {ex.Message}");
                return string.Empty;
            }
        }
    }
}
