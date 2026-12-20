using System.Text;
using Agent.Utilities;

namespace Agent.Tests.AgentTests
{
    [TestClass]
    public sealed class UtilitiesAndConfigTests
    {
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
    }
}
