namespace Agent.Tests.TestClasses
{
    internal sealed class TestAgentConfig : IAgentConfig
    {
        private string? _uuid;
        private string? _psk;

        public string? uuid
        {
            get => _uuid;
            set
            {
                _uuid = value;
                SetAgentConfigUpdated?.Invoke(this, EventArgs.Empty);
            }
        }

        public int sleep { get; set; }
        public int jitter { get; set; }

        public string? psk
        {
            get => _psk;
            set
            {
                _psk = value;
                SetAgentConfigUpdated?.Invoke(this, EventArgs.Empty);
            }
        }

        public DateTime killDate { get; set; }
        public int chunk_size { get; set; }
        public bool prettyOutput { get; set; }
        public bool debug { get; set; }
        public int inject { get; set; }

        public event EventHandler? SetAgentConfigUpdated;

        public TestAgentConfig()
        {
            _uuid = Guid.NewGuid().ToString();
            sleep = 10;
            jitter = 10;
            chunk_size = 512000;
            _psk = "FNOUq5pAqNs0FwoPCOk0YMZIkyGOi1FOMBEoluRdiF0=";
            killDate = DateTime.Now.AddYears(1);
        }
    }
}
