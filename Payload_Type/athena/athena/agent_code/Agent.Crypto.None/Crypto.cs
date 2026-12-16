using System;
using Agent.Interfaces;
using Agent.Utilities;

//Credit: Dwight Hohnstein from Apollo
//https://github.com/djhohnstein
//https://twitter.com/djhohnstein
//https://github.com/MythicAgents/Apollo/

namespace Agent.Crypto
{
    /// <summary>
    /// No-encryption (Base64-only) handler for the Default profile type.
    /// </summary>
    public class AgentCrypto : ICryptoManager
    {
        private readonly IAgentConfig config;
        private readonly ILogger logger;

        public AgentCrypto(IAgentConfig config, ILogger logger)
        {
            this.logger = logger;
            this.config = config;
        }

        /// <summary>
        /// Encode the plaintext prefixed with the agent UUID.
        /// </summary>
        /// <param name="plaintext">Plaintext to encode.</param>
        /// <returns>Base64-encoded string, or an empty string if the agent UUID is not configured.</returns>
        public string Encrypt(string plaintext)
        {
            string? uuid = config?.uuid;
            if (string.IsNullOrEmpty(uuid))
            {
                return string.Empty;
            }

            return Misc.Base64Encode(uuid + (plaintext ?? string.Empty));
        }

        /// <summary>
        /// Decode a Base64-encoded payload and strip the agent UUID prefix.
        /// </summary>
        /// <param name="encrypted">The encoded string.</param>
        /// <returns>The decoded plaintext, or an empty string on failure.</returns>
        public string Decrypt(string encrypted)
        {
            string? uuid = config?.uuid;
            if (string.IsNullOrEmpty(encrypted) || string.IsNullOrEmpty(uuid))
            {
                return string.Empty;
            }

            try
            {
                string decoded = Misc.Base64Decode(encrypted);
                if (decoded.Length < uuid.Length)
                {
                    return string.Empty;
                }

                return decoded.Substring(uuid.Length);
            }
            catch (Exception ex)
            {
                logger?.Debug($"Decryption failed: {ex.Message}");
                return string.Empty;
            }
        }
    }
}
