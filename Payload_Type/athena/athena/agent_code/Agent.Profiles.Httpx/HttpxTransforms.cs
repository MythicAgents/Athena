using System.Text;

namespace Agent.Profiles
{
    /// <summary>
    /// Byte-compatible transform pipeline for MythicC2Profiles/httpx.
    /// </summary>
    internal static class HttpxTransforms
    {
        public static byte[] ApplyClientTransforms(byte[] data, ReadOnlySpan<HttpxTransformStep> steps)
        {
            ArgumentNullException.ThrowIfNull(data);
            byte[] current = data;
            for (int i = 0; i < steps.Length; i++)
            {
                current = ApplyForward(current, steps[i]);
            }

            return current;
        }

        public static byte[] ReverseServerTransforms(byte[] data, ReadOnlySpan<HttpxTransformStep> steps)
        {
            ArgumentNullException.ThrowIfNull(data);
            byte[] current = data;
            for (int i = steps.Length - 1; i >= 0; i--)
            {
                current = ApplyReverse(current, steps[i]);
            }

            return current;
        }

        private static byte[] ApplyForward(byte[] data, HttpxTransformStep step)
        {
            string action = step.Action?.Trim().ToLowerInvariant() ?? string.Empty;
            string value = step.Value ?? string.Empty;
            return action switch
            {
                "base64" => Encoding.ASCII.GetBytes(Convert.ToBase64String(data)),
                "base64url" => EncodeBase64UrlPadded(data),
                "prepend" => Concat(Encoding.UTF8.GetBytes(value), data),
                "append" => Concat(data, Encoding.UTF8.GetBytes(value)),
                "xor" => ApplyXor(data, value),
                "netbios" => EncodeNetbios(data, 'a'),
                "netbiosu" => EncodeNetbios(data, 'A'),
                _ => throw new InvalidOperationException($"Unsupported httpx transform action: '{step.Action}'."),
            };
        }

        private static byte[] ApplyReverse(byte[] data, HttpxTransformStep step)
        {
            string action = step.Action?.Trim().ToLowerInvariant() ?? string.Empty;
            string value = step.Value ?? string.Empty;
            return action switch
            {
                "base64" => Convert.FromBase64String(Encoding.ASCII.GetString(data)),
                "base64url" => DecodeBase64UrlPadded(data),
                "prepend" => StripPrefix(data, Encoding.UTF8.GetBytes(value)),
                "append" => StripSuffix(data, Encoding.UTF8.GetBytes(value)),
                "xor" => ApplyXor(data, value),
                "netbios" => DecodeNetbios(data, 'a'),
                "netbiosu" => DecodeNetbios(data, 'A'),
                _ => throw new InvalidOperationException($"Unsupported httpx transform action: '{step.Action}'."),
            };
        }

        private static byte[] EncodeBase64UrlPadded(byte[] data)
        {
            // Go's base64.URLEncoding preserves '=' padding and expects it on decode.
            string b64 = Convert.ToBase64String(data).Replace('+', '-').Replace('/', '_');
            return Encoding.ASCII.GetBytes(b64);
        }

        private static byte[] DecodeBase64UrlPadded(byte[] data)
        {
            string text = Encoding.ASCII.GetString(data).Replace('-', '+').Replace('_', '/');
            int remainder = text.Length % 4;
            if (remainder != 0)
            {
                text = text.PadRight(text.Length + (4 - remainder), '=');
            }

            return Convert.FromBase64String(text);
        }

        private static byte[] Concat(byte[] first, byte[] second)
        {
            byte[] combined = new byte[first.Length + second.Length];
            Buffer.BlockCopy(first, 0, combined, 0, first.Length);
            Buffer.BlockCopy(second, 0, combined, first.Length, second.Length);
            return combined;
        }

        private static byte[] StripPrefix(byte[] data, byte[] prefix)
        {
            if (prefix.Length > data.Length)
            {
                throw new FormatException("httpx prepend reverse failed: payload shorter than prepend value.");
            }

            byte[] result = new byte[data.Length - prefix.Length];
            Buffer.BlockCopy(data, prefix.Length, result, 0, result.Length);
            return result;
        }

        private static byte[] StripSuffix(byte[] data, byte[] suffix)
        {
            if (suffix.Length > data.Length)
            {
                throw new FormatException("httpx append reverse failed: payload shorter than append value.");
            }

            byte[] result = new byte[data.Length - suffix.Length];
            Buffer.BlockCopy(data, 0, result, 0, result.Length);
            return result;
        }

        private static byte[] ApplyXor(byte[] data, string key)
        {
            if (string.IsNullOrEmpty(key))
            {
                throw new ArgumentException("httpx xor transform requires a non-empty key.", nameof(key));
            }

            byte[] keyBytes = Encoding.UTF8.GetBytes(key);
            byte[] output = new byte[data.Length];
            for (int i = 0; i < data.Length; i++)
            {
                output[i] = (byte)(data[i] ^ keyBytes[i % keyBytes.Length]);
            }

            return output;
        }

        private static byte[] EncodeNetbios(byte[] data, char baseChar)
        {
            byte[] output = new byte[data.Length * 2];
            byte baseByte = (byte)baseChar;
            for (int i = 0; i < data.Length; i++)
            {
                output[i * 2] = (byte)(((data[i] & 0xF0) >> 4) + baseByte);
                output[(i * 2) + 1] = (byte)((data[i] & 0x0F) + baseByte);
            }

            return output;
        }

        private static byte[] DecodeNetbios(byte[] data, char baseChar)
        {
            if ((data.Length & 1) != 0)
            {
                throw new FormatException("httpx netbios reverse failed: odd byte length.");
            }

            byte baseByte = (byte)baseChar;
            byte maxByte = (byte)(baseByte + 15);
            byte[] output = new byte[data.Length / 2];
            for (int i = 0; i < output.Length; i++)
            {
                byte high = data[i * 2];
                byte low = data[(i * 2) + 1];
                if (high < baseByte || high > maxByte || low < baseByte || low > maxByte)
                {
                    throw new FormatException("httpx netbios reverse failed: invalid character.");
                }

                output[i] = (byte)(((high - baseByte) << 4) | (low - baseByte));
            }

            return output;
        }
    }
}
