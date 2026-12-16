using System.Security.Cryptography;
using System.Text;
using Agent.Crypto;

namespace Agent.Tests.EncryptionTests
{
    [TestClass]
    public sealed class AesCryptoTests
    {
        private const int IvLength = 16;
        private const int HmacLength = 32;
        private const int AesBlockSize = 16;

        [TestMethod]
        public void EncryptDecrypt_NonEmptyPlaintext_RoundTripsAndMatchesWireFormat()
        {
            // Arrange
            var config = new TestAgentConfig();
            ICryptoManager crypto = new AgentCrypto(config, new TestLogger());
            const string plaintext = "I could not bring myself to fight my Father's brother, Poseidon, quaking with anger at you, still enraged";

            // Act
            string encrypted = crypto.Encrypt(plaintext);
            string decrypted = crypto.Decrypt(encrypted);

            // Assert round-trip
            Assert.AreEqual(plaintext, decrypted);

            // Assert independent wire format: Base64(UUID || IV(16) || AES-CBC(block-aligned) || HMAC-SHA256(32))
            byte[] raw = Convert.FromBase64String(encrypted);
            byte[] expectedUuid = Encoding.ASCII.GetBytes(config.uuid!);
            Assert.IsTrue(raw.Length >= expectedUuid.Length + IvLength + AesBlockSize + HmacLength);
            CollectionAssert.AreEqual(expectedUuid, raw.Take(expectedUuid.Length).ToArray());

            int cipherLength = raw.Length - expectedUuid.Length - IvLength - HmacLength;
            Assert.AreEqual(0, cipherLength % AesBlockSize);

            byte[] pskBytes = Convert.FromBase64String(config.psk!);
            byte[] expectedHmac = HMACSHA256.HashData(pskBytes, raw.AsSpan(expectedUuid.Length, IvLength + cipherLength));
            CollectionAssert.AreEqual(expectedHmac, raw.Skip(raw.Length - HmacLength).ToArray());
        }

        [TestMethod]
        public void EncryptDecrypt_EmptyString_RoundTripsToEmptyString()
        {
            // Arrange
            ICryptoManager crypto = new AgentCrypto(new TestAgentConfig(), new TestLogger());

            // Act
            string encrypted = crypto.Encrypt(string.Empty);
            string decrypted = crypto.Decrypt(encrypted);

            // Assert
            Assert.IsFalse(string.IsNullOrEmpty(encrypted));
            Assert.AreEqual(string.Empty, decrypted);
        }

        [TestMethod]
        public void Encrypt_SamePlaintextTwice_ProducesDistinctCiphertextsDueToRandomIv()
        {
            // Arrange
            ICryptoManager crypto = new AgentCrypto(new TestAgentConfig(), new TestLogger());

            // Act
            string first = crypto.Encrypt("identical payload");
            string second = crypto.Encrypt("identical payload");

            // Assert
            Assert.AreNotEqual(first, second);
            Assert.AreEqual("identical payload", crypto.Decrypt(first));
            Assert.AreEqual("identical payload", crypto.Decrypt(second));
        }

        [TestMethod]
        public void Decrypt_TamperedCiphertextOrHmac_ReturnsEmptyString()
        {
            // Arrange
            var config = new TestAgentConfig();
            ICryptoManager crypto = new AgentCrypto(config, new TestLogger());
            byte[] validRaw = Convert.FromBase64String(crypto.Encrypt("sensitive payload"));

            // Tamper with ciphertext byte
            byte[] tamperedCipher = (byte[])validRaw.Clone();
            int uuidLen = Encoding.ASCII.GetBytes(config.uuid!).Length;
            tamperedCipher[uuidLen + IvLength] ^= 0xFF;

            // Tamper with HMAC byte
            byte[] tamperedHmac = (byte[])validRaw.Clone();
            tamperedHmac[^1] ^= 0x01;

            // Act & Assert
            Assert.AreEqual(string.Empty, crypto.Decrypt(Convert.ToBase64String(tamperedCipher)));
            Assert.AreEqual(string.Empty, crypto.Decrypt(Convert.ToBase64String(tamperedHmac)));
        }

        [TestMethod]
        public void Decrypt_WrongKey_ReturnsEmptyString()
        {
            // Arrange
            var senderConfig = new TestAgentConfig();
            var receiverConfig = new TestAgentConfig
            {
                uuid = senderConfig.uuid,
                psk = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            };
            ICryptoManager sender = new AgentCrypto(senderConfig, new TestLogger());
            ICryptoManager receiver = new AgentCrypto(receiverConfig, new TestLogger());

            string encrypted = sender.Encrypt("secret message");

            // Act & Assert
            Assert.AreEqual(string.Empty, receiver.Decrypt(encrypted));
        }

        [TestMethod]
        [DataRow("")]
        [DataRow("!!!not-base64!!!")]
        [DataRow("AAAA")]
        public void Decrypt_MalformedOrTruncatedInput_ReturnsEmptyString(string badInput)
        {
            // Arrange
            ICryptoManager crypto = new AgentCrypto(new TestAgentConfig(), new TestLogger());

            // Act & Assert
            Assert.AreEqual(string.Empty, crypto.Decrypt(badInput));
        }

        [TestMethod]
        public void EncryptAndDecrypt_EmptyPsk_ReturnEmptyString()
        {
            // Arrange
            var config = new TestAgentConfig { psk = string.Empty };
            ICryptoManager crypto = new AgentCrypto(config, new TestLogger());

            // Act & Assert
            Assert.AreEqual(string.Empty, crypto.Encrypt("hello"));
            Assert.AreEqual(string.Empty, crypto.Decrypt("aGVsbG8="));
        }

        [TestMethod]
        public void ConfigUpdate_RefreshesUuidAndPskForSubsequentOperations()
        {
            // Arrange
            var config = new TestAgentConfig();
            ICryptoManager crypto = new AgentCrypto(config, new TestLogger());
            string encryptedWithOldKey = crypto.Encrypt("before rotation");

            // Act — rotate UUID and PSK (triggers SetAgentConfigUpdated)
            string newUuid = Guid.NewGuid().ToString();
            string newPsk = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            config.uuid = newUuid;
            config.psk = newPsk;

            string encryptedWithNewKey = crypto.Encrypt("after rotation");

            // Assert
            Assert.AreEqual(string.Empty, crypto.Decrypt(encryptedWithOldKey));
            Assert.AreEqual("after rotation", crypto.Decrypt(encryptedWithNewKey));
            byte[] rawNew = Convert.FromBase64String(encryptedWithNewKey);
            CollectionAssert.AreEqual(
                Encoding.ASCII.GetBytes(newUuid),
                rawNew.Take(Encoding.ASCII.GetByteCount(newUuid)).ToArray());
        }
    }
}
