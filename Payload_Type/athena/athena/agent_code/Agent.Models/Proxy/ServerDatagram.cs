using System.Text.Json.Serialization;

namespace Agent.Models
{
    // Shared datagram envelope for SOCKS5 and RPortFwd.
    [Serializable]
    public class ServerDatagram
    {
        public bool exit { get; set; }
        public int server_id { get; set; }
        public string data { get; set; } = string.Empty;
        [JsonIgnore]
        public byte[]? bdata { get; set; }
        [JsonIgnore]
        public DatagramSource source { get; set; }

        [JsonConstructor]
        public ServerDatagram()
        {
        }

        public ServerDatagram(int server_id, byte[]? bdata, bool exit)
        {
            this.exit = exit;
            this.server_id = server_id;
            this.bdata = bdata;
            this.data = string.Empty;
        }

        public ServerDatagram(int server_id, string data, bool exit)
        {
            this.exit = exit;
            this.server_id = server_id;
            this.data = data ?? string.Empty;
        }
    }
}
