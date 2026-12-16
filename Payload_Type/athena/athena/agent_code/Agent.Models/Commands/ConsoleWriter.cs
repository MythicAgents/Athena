using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Agent.Models
{
    public class ConsoleWriterEventArgs : EventArgs
    {
        public string Value { get; private set; }
        public ConsoleWriterEventArgs(string value)
        {
            Value = value;
        }
    }
    public class ConsoleWriter : TextWriter
    {
        public override Encoding Encoding { get { return Encoding.UTF8; } }
        private readonly TextWriter originalOutput;
        private readonly TextWriter originalError;
        private bool disposed;

        public ConsoleWriter()
        {
            originalOutput = Console.Out;
            originalError = Console.Error;
            Console.SetOut(this);
            Console.SetError(this);
        }

        public override void Write(char value)
        {
            WriteEvent?.Invoke(this, new ConsoleWriterEventArgs(value.ToString()));
        }

        public override void Write(char[] buffer, int index, int count)
        {
            if (buffer is null || count <= 0 || index < 0 || index + count > buffer.Length)
            {
                return;
            }

            WriteEvent?.Invoke(this, new ConsoleWriterEventArgs(new string(buffer, index, count)));
        }

        public override void Write(string? value)
        {
            if (value is null)
            {
                return;
            }

            WriteEvent?.Invoke(this, new ConsoleWriterEventArgs(value));
        }

        public override void WriteLine(string? value)
        {
            WriteLineEvent?.Invoke(this, new ConsoleWriterEventArgs(value ?? string.Empty));
        }

        public event EventHandler<ConsoleWriterEventArgs>? WriteEvent;
        public event EventHandler<ConsoleWriterEventArgs>? WriteLineEvent;

        protected override void Dispose(bool disposing)
        {
            if (!disposed)
            {
                if (disposing)
                {
                    Console.SetOut(originalOutput);
                    Console.SetError(originalError);
                }

                disposed = true;
            }

            base.Dispose(disposing);
        }
    }
}
