using System.Text;
using Agent.Config;
using Agent.Utilities;

namespace Agent.Tests.AgentTests
{
    [TestClass]
    public sealed class UtilitiesAndConfigTests
    {
        [TestMethod]
        public void GetSleep_NegativeSleepOrZeroJitter_ClampsToExpectedRange()
        {
            Assert.AreEqual(0, Misc.GetSleep(-10, 50));
            Assert.AreEqual(30, Misc.GetSleep(30, 0));
            Assert.AreEqual(30, Misc.GetSleep(30, -25));
        }

        [TestMethod]
        public void GetSleep_WithJitter_StaysWithinClampedBounds()
        {
            for (int i = 0; i < 50; i++)
            {
                int value = Misc.GetSleep(100, 20);
                Assert.IsTrue(value >= 80 && value <= 120, $"Expected [80, 120], got {value}");
            }

            for (int i = 0; i < 20; i++)
            {
                int value = Misc.GetSleep(10, 500); // jitter clamped to 100%
                Assert.IsTrue(value >= 0 && value <= 20, $"Expected [0, 20], got {value}");
            }
        }

        [TestMethod]
        public void SplitCommandLine_PreservesQuotedArgumentsAndHandlesWhitespace()
        {
            CollectionAssert.AreEqual(Array.Empty<string>(), Misc.SplitCommandLine("   "));
            CollectionAssert.AreEqual(
                new[] { "arg1", "\"hello world\"", "'single quoted'", "arg4" },
                Misc.SplitCommandLine("  arg1   \"hello world\" 'single quoted'  arg4 "));
        }

        [TestMethod]
        public void Base64EncodeAndDecode_RoundTripsUtf8AndHandlesInvalidInput()
        {
            const string input = "Athena — UTF8 ✓ payload";
            string encoded = Misc.Base64Encode(input);

            Assert.AreEqual(Convert.ToBase64String(Encoding.UTF8.GetBytes(input)), encoded);
            Assert.AreEqual(input, Misc.Base64Decode(encoded));
            Assert.AreEqual(string.Empty, Misc.Base64Encode(string.Empty));
            Assert.AreEqual(string.Empty, Misc.Base64Encode(Array.Empty<byte>()));
            Assert.AreEqual(string.Empty, Misc.Base64Decode("not@valid!base64"));
            Assert.AreEqual(0, Misc.Base64DecodeToByteArray("not@valid!base64").Length);
        }

        [TestMethod]
        public void CreateMD5_MatchesKnownRfc1321Vector()
        {
            Assert.AreEqual("900150983CD24FB0D6963F7D28E17F72", Misc.CreateMD5("abc"));
        }

        [TestMethod]
        public void SplitByLength_SplitsExactAndRemainderChunks()
        {
            CollectionAssert.AreEqual(
                new[] { "abc", "def", "g" },
                "abcdefg".SplitByLength(3).ToArray());
        }

        [TestMethod]
        public void ConvertJsonStringToDict_ParsesValidObjectAndRejectsInvalidOrNonObjectJson()
        {
            Dictionary<string, string> parsed = Misc.ConvertJsonStringToDict("{\"path\":\"/tmp/a\",\"count\":5,\"flag\":true}");
            Assert.AreEqual(3, parsed.Count);
            Assert.AreEqual("/tmp/a", parsed["path"]);
            Assert.AreEqual("5", parsed["count"]);
            Assert.AreEqual("True", parsed["flag"]);

            Assert.AreEqual(0, Misc.ConvertJsonStringToDict(string.Empty).Count);
            Assert.AreEqual(0, Misc.ConvertJsonStringToDict("[1,2,3]").Count);
            Assert.AreEqual(0, Misc.ConvertJsonStringToDict("{broken json").Count);
        }

        [TestMethod]
        public void CombineByteArrays_HandlesNullEmptyAndNonEmptyInputs()
        {
            CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 4 }, Misc.CombineByteArrays(new byte[] { 1, 2 }, new byte[] { 3, 4 }));
            CollectionAssert.AreEqual(new byte[] { 3, 4 }, Misc.CombineByteArrays(Array.Empty<byte>(), new byte[] { 3, 4 }));
            CollectionAssert.AreEqual(new byte[] { 1, 2 }, Misc.CombineByteArrays(new byte[] { 1, 2 }, null!));
            CollectionAssert.AreEqual(Array.Empty<byte>(), Misc.CombineByteArrays(null!, null!));
        }

        [TestMethod]
        public void GetEncoding_DetectsBomsAndDefaultsToAscii()
        {
            Assert.AreEqual(Encoding.UTF8, Misc.GetEncoding(new byte[] { 0xEF, 0xBB, 0xBF, 0x41 }));
            Assert.AreEqual(Encoding.UTF32, Misc.GetEncoding(new byte[] { 0xFF, 0xFE, 0x00, 0x00 }));
            Assert.AreEqual(Encoding.Unicode, Misc.GetEncoding(new byte[] { 0xFF, 0xFE, 0x41, 0x00 }));
            Assert.AreEqual(Encoding.BigEndianUnicode, Misc.GetEncoding(new byte[] { 0xFE, 0xFF, 0x00, 0x41 }));
            Assert.AreEqual(Encoding.ASCII, Misc.GetEncoding(Encoding.ASCII.GetBytes("plain")));
            Assert.AreEqual(Encoding.ASCII, Misc.GetEncoding(Array.Empty<byte>()));
        }

        [TestMethod]
        public void RandomString_ProducesRequestedLengthFromAlphanumericAlphabet()
        {
            Assert.AreEqual(string.Empty, Misc.RandomString(0));
            Assert.AreEqual(string.Empty, Misc.RandomString(-5));

            string value = Misc.RandomString(32);
            Assert.AreEqual(32, value.Length);
            Assert.IsTrue(value.All(c => (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')));
        }

        [TestMethod]
        public void AgentConfig_UpdatingUuidOrPsk_RaisesSetAgentConfigUpdatedEvent()
        {
            // Arrange
            var config = new AgentConfig();
            int eventCount = 0;
            config.SetAgentConfigUpdated += (_, _) => eventCount++;

            // Act
            config.uuid = "new-uuid";
            config.psk = "new-psk";

            // Assert
            Assert.AreEqual("new-uuid", config.uuid);
            Assert.AreEqual("new-psk", config.psk);
            Assert.AreEqual(2, eventCount);
        }

        [TestMethod]
        public void AgentConfig_AppliesTypedAgentBuildConfig()
        {
            // Arrange
            var buildConfig = new AgentBuildConfig
            {
                Uuid = "11111111-2222-3333-4444-555555555555",
                Psk = "test-psk==",
                Sleep = 15,
                Jitter = 25,
                KillDate = "2030-06-15",
            };

            // Act
            var config = new AgentConfig(buildConfig);

            // Assert
            Assert.AreEqual("11111111-2222-3333-4444-555555555555", config.uuid);
            Assert.AreEqual("test-psk==", config.psk);
            Assert.AreEqual(15, config.sleep);
            Assert.AreEqual(25, config.jitter);
            Assert.AreEqual(new DateTime(2030, 6, 15), config.killDate);
        }

        [TestMethod]
        public void ConsoleWriter_CapturesWritesAndRestoresStandardStreamsOnDispose()
        {
            // Arrange
            TextWriter originalOut = Console.Out;
            TextWriter originalErr = Console.Error;
            var writes = new List<string>();
            var lines = new List<string>();

            // Act
            using (var writer = new ConsoleWriter())
            {
                writer.WriteEvent += (_, e) => writes.Add(e.Value);
                writer.WriteLineEvent += (_, e) => lines.Add(e.Value);

                Console.Write("abc");
                Console.Error.WriteLine("err-line");
            }

            // Assert
            CollectionAssert.AreEqual(new[] { "abc" }, writes);
            CollectionAssert.AreEqual(new[] { "err-line" }, lines);
            Assert.AreSame(originalOut, Console.Out);
            Assert.AreSame(originalErr, Console.Error);
        }

        [TestMethod]
        public void ServerJob_GetStatusReflectsStartedState()
        {
            // Arrange
            using var job = new ServerJob(new ServerTask { id = "j-1", command = "ls" });

            // Act & Assert
            JobStatus queued = job.GetStatus();
            Assert.AreEqual("j-1", queued.id);
            Assert.AreEqual("ls", queued.command);
            Assert.AreEqual("queued", queued.status);

            job.started = true;
            Assert.AreEqual("started", job.GetStatus().status);
        }
    }
}
