using System.Reflection;

namespace execute_module
{
    public class AthenaModule
    {
        public string name { get; set; } = string.Empty;
        public string entrypoint { get; set; } = string.Empty;
        public byte[] fContent { get; set; } = Array.Empty<byte>();
        public Assembly? asm { get; set; }
    }
}
