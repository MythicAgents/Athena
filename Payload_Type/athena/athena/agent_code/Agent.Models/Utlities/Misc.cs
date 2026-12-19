
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace Agent.Utilities
{
    public static class Misc
    {
        private const int MinJitterPercent = 0;
        private const int MaxJitterPercent = 100;
        private const double PercentToFraction = 0.01;
        private const int SmallRandomExclusiveUpperBound = 15;

        /// <summary>
        /// Calculate the current sleep time until next check-in
        /// </summary>
        /// <param name="sleep">Time to sleep in seconds</param>
        /// <param name="jitter">Jitter percentage</param>
        public static int GetSleep(int sleep, int jitter)
        {
            sleep = Math.Max(0, sleep);
            jitter = Math.Clamp(jitter, MinJitterPercent, MaxJitterPercent);

            long delta = (long)Math.Round(sleep * (jitter * PercentToFraction));
            int min = (int)Math.Clamp((long)sleep - delta, 0, int.MaxValue);
            int max = (int)Math.Clamp((long)sleep + delta, min, int.MaxValue);
            return Random.Shared.Next(min, max);
        }

        /// <summary>
        /// Get the architecture of the host
        /// </summary>
        public static string GetArch()
        {
            if (Environment.Is64BitOperatingSystem)
                return "x64";
            else
                return "x86";
        }

        /// <summary>
        /// Split command line string into a proper args array
        /// Credit @daniel-earwicker https://stackoverflow.com/users/27423/daniel-earwicker
        /// https://stackoverflow.com/questions/298830/split-string-containing-command-line-parameters-into-string-in-c-sharp
        /// </summary>
        /// <param name="str">Command line string to split</param>
        public static string[] SplitCommandLine(string str)
        {
            var retval = new List<string>();
            if (string.IsNullOrWhiteSpace(str))
            {
                return retval.ToArray();
            }

            var current = new StringBuilder();
            bool insideDoubleQuote = false;
            bool insideSingleQuote = false;

            for (int ndx = 0; ndx < str.Length; ndx++)
            {
                if (str[ndx] == ' ' && !insideDoubleQuote && !insideSingleQuote)
                {
                    string trimmed = current.ToString().Trim();
                    if (!string.IsNullOrWhiteSpace(trimmed))
                    {
                        retval.Add(trimmed);
                    }
                    current.Clear();
                }

                if (str[ndx] == '"' && !insideSingleQuote) insideDoubleQuote = !insideDoubleQuote;
                if (str[ndx] == '\'' && !insideDoubleQuote) insideSingleQuote = !insideSingleQuote;
                current.Append(str[ndx]);
            }

            string remaining = current.ToString().Trim();
            if (!string.IsNullOrWhiteSpace(remaining))
            {
                retval.Add(remaining);
            }

            return retval.ToArray();
        }

        /// <summary>
        /// Base64 encode a string and return the encoded string
        /// </summary>
        /// <param name="plainText">String to encode</param>
        public static string Base64Encode(string plainText)
        {
            if (string.IsNullOrEmpty(plainText))
            {
                return string.Empty;
            }

            var plainTextBytes = Encoding.UTF8.GetBytes(plainText);
            return Convert.ToBase64String(plainTextBytes);
        }

        /// <summary>
        /// Base64 encode a byte array and return the encoded string
        /// </summary>
        /// <param name="bytes">Byte array to encode</param>
        public static string Base64Encode(byte[] bytes)
        {
            if (bytes is null || bytes.Length == 0)
            {
                return string.Empty;
            }

            return Convert.ToBase64String(bytes);
        }

        /// <summary>
        /// Base64 decode a string and return the decoded string
        /// </summary>
        /// <param name="base64EncodedData">String to decode</param>
        public static string Base64Decode(string base64EncodedData)
        {
            byte[] decoded = Base64DecodeToByteArray(base64EncodedData);
            if (decoded.Length == 0)
            {
                return string.Empty;
            }

            return Encoding.UTF8.GetString(decoded);
        }

        /// <summary>
        /// Base64 decode a string and return it as a byte array
        /// </summary>
        /// <param name="base64EncodedData">String to decode</param>
        public static byte[] Base64DecodeToByteArray(string base64EncodedData)
        {
            if (string.IsNullOrEmpty(base64EncodedData))
            {
                return Array.Empty<byte>();
            }

            try
            {
                return Convert.FromBase64String(base64EncodedData);
            }
            catch (FormatException)
            {
                return Array.Empty<byte>();
            }
        }

        /// <summary>
        /// Append bytes to a file
        /// </summary>
        /// <param name="path">Path to write to</param>
        /// <param name="bytes">Bytes to write</param>
        public static async Task AppendAllBytes(string path, byte[] bytes)
        {
            using (var stream = new FileStream(path, FileMode.Append))
            {
                await stream.WriteAsync(bytes, 0, bytes.Length);
            }
        }

        public static string CreateMD5(string input)
        {
            // Use input string to calculate MD5 hash
            using (System.Security.Cryptography.MD5 md5 = System.Security.Cryptography.MD5.Create())
            {
                byte[] inputBytes = Encoding.ASCII.GetBytes(input);
                byte[] hashBytes = md5.ComputeHash(inputBytes);

                return Convert.ToHexString(hashBytes);
            }
        }

        public static IEnumerable<string> SplitByLength(this string str, int maxLength)
        {
            for (int index = 0; index < str.Length; index += maxLength)
            {
                yield return str.Substring(index, Math.Min(maxLength, str.Length - index));
            }
        }

        public static Dictionary<string, string> ConvertJsonStringToDict(string json)
        {
            Dictionary<string, string> parameters = new();
            if (string.IsNullOrWhiteSpace(json))
            {
                return parameters;
            }

            try
            {
                using JsonDocument jdoc = JsonDocument.Parse(json);
                if (jdoc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return parameters;
                }

                foreach (var node in jdoc.RootElement.EnumerateObject())
                {
                    parameters[node.Name] = node.Value.ToString() ?? string.Empty;
                }
            }
            catch (JsonException)
            {
                return new Dictionary<string, string>();
            }

            return parameters;
        }
        public static void CheckExpiration(DateTime killdate)
        {
            if (killdate < DateTime.Now)
            {
                Debug.WriteLine($"[{DateTime.Now}] Killdate reached, exiting.");
                Environment.Exit(0);
            }
        }

        public static int GenerateRandomNumber()
        {
            return Random.Shared.Next();
        }
        public static int GenerateSmallerRandomNumber()
        {
            return Random.Shared.Next(0, SmallRandomExclusiveUpperBound);
        }

        public static string RandomString(int length)
        {
            if (length <= 0)
            {
                return string.Empty;
            }

            const string chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
            return new string(Enumerable.Repeat(chars, length)
                .Select(s => s[Random.Shared.Next(s.Length)]).ToArray());
        }
        public static byte[] CombineByteArraysOld(byte[] array1, byte[] array2)
        {
            return CombineByteArrays(array1, array2);
        }
        public static byte[] CombineByteArrays(byte[] array1, byte[] array2)
        {
            if (array1 is null || array1.Length == 0)
                return array2 ?? Array.Empty<byte>();
            if (array2 is null || array2.Length == 0)
                return array1;

            byte[] result = GC.AllocateUninitializedArray<byte>(array1.Length + array2.Length);

            var span = result.AsSpan();
            array1.AsSpan().CopyTo(span);
            array2.AsSpan().CopyTo(span.Slice(array1.Length));

            return result;
        }
        public static bool CheckListValues<T>(List<T> list1, List<T> list2)
        {
            // Use LINQ to check if all values from list2 are present in list1
            return list2.All(value => list1.Contains(value));
        }
        public static byte[] CombineArrays(byte[] array1, byte[] array2)
        {
            return CombineByteArrays(array1, array2);
        }
        public static Encoding GetEncoding(byte[] fileContents)
        {
            if (fileContents is null || fileContents.Length == 0)
            {
                return Encoding.ASCII;
            }

            ReadOnlySpan<byte> bom = fileContents;

            // Analyze the BOM
            if (bom.Length >= 3 && bom[0] == 0xef && bom[1] == 0xbb && bom[2] == 0xbf) return Encoding.UTF8;
            if (bom.Length >= 4 && bom[0] == 0xff && bom[1] == 0xfe && bom[2] == 0 && bom[3] == 0) return Encoding.UTF32; //UTF-32LE
            if (bom.Length >= 2 && bom[0] == 0xff && bom[1] == 0xfe) return Encoding.Unicode; //UTF-16LE
            if (bom.Length >= 2 && bom[0] == 0xfe && bom[1] == 0xff) return Encoding.BigEndianUnicode; //UTF-16BE
            if (bom.Length >= 4 && bom[0] == 0 && bom[1] == 0 && bom[2] == 0xfe && bom[3] == 0xff) return new UTF32Encoding(true, true);  //UTF-32BE

            // Default to ASCII when no known BOM is present
            return Encoding.ASCII;
        }
    }
}
