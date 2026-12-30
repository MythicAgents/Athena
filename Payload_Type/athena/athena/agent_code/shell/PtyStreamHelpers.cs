using System.Text;

namespace Agent.ShellInternal
{
    internal static class PtyStreamHelpers
    {
        private const byte CarriageReturn = 0x0D;
        private const byte LineFeed = 0x0A;
        private const int MaxUtf8TrailInspectionBytes = 3;

        public static byte[] NormalizeInput(ReadOnlySpan<byte> input, bool isPty, bool isWindows)
        {
            if (input.IsEmpty)
            {
                return Array.Empty<byte>();
            }

            if (isPty)
            {
                return NormalizeForPty(input);
            }

            return NormalizeForPipe(input, isWindows);
        }

        public static int GetCompleteUtf8Length(ReadOnlySpan<byte> buffer)
        {
            if (buffer.IsEmpty)
            {
                return 0;
            }

            int maxLookback = Math.Min(buffer.Length, MaxUtf8TrailInspectionBytes);
            for (int back = 1; back <= maxLookback; back++)
            {
                int index = buffer.Length - back;
                byte value = buffer[index];

                if (value < 0x80)
                {
                    return buffer.Length;
                }

                if (IsUtf8Continuation(value))
                {
                    continue;
                }

                int expectedLength = GetUtf8SequenceLength(value);
                if (expectedLength == 0 || !AllContinuations(buffer.Slice(index + 1)))
                {
                    return buffer.Length;
                }

                return back < expectedLength ? index : buffer.Length;
            }

            return buffer.Length;
        }

        public static string[] ParsePosixCommandLine(string commandLine)
        {
            string trimmed = (commandLine ?? string.Empty).Trim();
            if (trimmed.Length == 0)
            {
                return Array.Empty<string>();
            }

            if (File.Exists(trimmed))
            {
                return new[] { trimmed };
            }

            return TokenizePosix(trimmed);
        }

        public static string FormatWindowsCommandLine(string command)
        {
            string trimmed = (command ?? string.Empty).Trim();
            if (trimmed.Length == 0)
            {
                return string.Empty;
            }

            if (File.Exists(trimmed) && trimmed.Contains(' ') && !trimmed.StartsWith('"'))
            {
                return $"\"{trimmed}\"";
            }

            return trimmed;
        }

        public static string ResolveDefaultShell()
        {
            if (OperatingSystem.IsWindows())
            {
                string? comSpec = Environment.GetEnvironmentVariable("ComSpec");
                return !string.IsNullOrWhiteSpace(comSpec) && File.Exists(comSpec)
                    ? comSpec
                    : "cmd.exe";
            }

            string? envShell = Environment.GetEnvironmentVariable("SHELL");
            if (!string.IsNullOrWhiteSpace(envShell) && File.Exists(envShell))
            {
                return envShell;
            }

            string[] candidates = OperatingSystem.IsMacOS()
                ? new[] { "/bin/zsh", "/bin/bash", "/bin/sh" }
                : new[] { "/bin/bash", "/usr/bin/bash", "/bin/sh" };

            foreach (string candidate in candidates)
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }

            return "/bin/sh";
        }

        public static (int EmittedLength, int RemainingLength) FlushUtf8Chunk(
            Span<byte> buffer,
            int totalBytes,
            Action<ReadOnlySpan<byte>> onOutput)
        {
            int emitLength = GetCompleteUtf8Length(buffer.Slice(0, totalBytes));
            if (emitLength > 0)
            {
                onOutput(buffer.Slice(0, emitLength));
            }

            int remaining = totalBytes - emitLength;
            if (remaining > 0)
            {
                buffer.Slice(emitLength, remaining).CopyTo(buffer);
            }

            return (emitLength, remaining);
        }

        private static byte[] NormalizeForPty(ReadOnlySpan<byte> input)
        {
            var output = new List<byte>(input.Length);
            for (int i = 0; i < input.Length; i++)
            {
                byte b = input[i];
                if (b == CarriageReturn)
                {
                    output.Add(CarriageReturn);
                    if (i + 1 < input.Length && input[i + 1] == LineFeed)
                    {
                        i++;
                    }
                    continue;
                }

                output.Add(b == LineFeed ? CarriageReturn : b);
            }

            return output.ToArray();
        }

        private static byte[] NormalizeForPipe(ReadOnlySpan<byte> input, bool isWindows)
        {
            var output = new List<byte>(input.Length);
            for (int i = 0; i < input.Length; i++)
            {
                byte b = input[i];
                if (b == CarriageReturn)
                {
                    if (i + 1 < input.Length && input[i + 1] == LineFeed)
                    {
                        i++;
                    }
                    AppendPipeNewLine(output, isWindows);
                    continue;
                }

                if (b == LineFeed)
                {
                    AppendPipeNewLine(output, isWindows);
                    continue;
                }

                output.Add(b);
            }

            return output.ToArray();
        }

        private static void AppendPipeNewLine(List<byte> output, bool isWindows)
        {
            if (isWindows)
            {
                output.Add(CarriageReturn);
            }

            output.Add(LineFeed);
        }

        private static bool IsUtf8Continuation(byte value) => (value & 0xC0) == 0x80;

        private static int GetUtf8SequenceLength(byte lead)
        {
            if (lead is >= 0xC2 and <= 0xDF)
            {
                return 2;
            }

            if (lead is >= 0xE0 and <= 0xEF)
            {
                return 3;
            }

            if (lead is >= 0xF0 and <= 0xF4)
            {
                return 4;
            }

            return 0;
        }

        private static bool AllContinuations(ReadOnlySpan<byte> slice)
        {
            for (int i = 0; i < slice.Length; i++)
            {
                if (!IsUtf8Continuation(slice[i]))
                {
                    return false;
                }
            }

            return true;
        }

        private static string[] TokenizePosix(string commandLine)
        {
            var tokens = new List<string>();
            var current = new StringBuilder();
            bool inSingleQuote = false;
            bool inDoubleQuote = false;
            bool tokenStarted = false;

            for (int i = 0; i < commandLine.Length; i++)
            {
                char c = commandLine[i];

                if (inSingleQuote)
                {
                    if (c == '\'')
                    {
                        inSingleQuote = false;
                    }
                    else
                    {
                        current.Append(c);
                    }
                    continue;
                }

                if (inDoubleQuote)
                {
                    if (c == '"')
                    {
                        inDoubleQuote = false;
                    }
                    else if (c == '\\' && i + 1 < commandLine.Length && (commandLine[i + 1] == '"' || commandLine[i + 1] == '\\'))
                    {
                        current.Append(commandLine[++i]);
                    }
                    else
                    {
                        current.Append(c);
                    }
                    continue;
                }

                if (char.IsWhiteSpace(c))
                {
                    if (tokenStarted)
                    {
                        tokens.Add(current.ToString());
                        current.Clear();
                        tokenStarted = false;
                    }
                    continue;
                }

                tokenStarted = true;
                if (c == '\'')
                {
                    inSingleQuote = true;
                }
                else if (c == '"')
                {
                    inDoubleQuote = true;
                }
                else if (c == '\\' && i + 1 < commandLine.Length)
                {
                    current.Append(commandLine[++i]);
                }
                else
                {
                    current.Append(c);
                }
            }

            if (tokenStarted)
            {
                tokens.Add(current.ToString());
            }

            return tokens.ToArray();
        }
    }
}
