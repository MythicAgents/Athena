using System.Globalization;
using Agent.Interfaces;
namespace Agent.Config
{
    public class AgentConfig : IAgentConfig
    {
        public int chunk_size { get; set; } = 512000;
        public int inject { get; set; } = 2;
        public string? uuid
        {
            get
            {
                return _uuid;
            }
            set
            {
                _uuid = value;
                SetAgentConfigUpdated?.Invoke(this, EventArgs.Empty);
            }
        }
        private string? _uuid;
        public int sleep { get; set; } = 60;
        public int jitter { get; set; } = 10;
        private string? _psk;
        public string? psk
        {
            get
            {
                return _psk;
            }
            set
            {
                _psk = value;
                SetAgentConfigUpdated?.Invoke(this, EventArgs.Empty);
            }
        }
        public DateTime killDate { get; set; }
        public bool prettyOutput { get; set; }
        public bool debug { get; set; }
        public AgentConfig()
            : this(AgentBuildConfig.Default)
        {
        }

        internal AgentConfig(AgentBuildConfig buildConfig)
        {
            ArgumentNullException.ThrowIfNull(buildConfig);
            prettyOutput = true;
#if CHECKYMANDERDEV
            sleep = 1;
            jitter = 1;
            uuid = "596f3789-09e3-4611-b36e-7714306a21e4";
            psk = "gmNjeu2myPnz8+ZDSIwzcSuFNSy+EyPifinos+OM5Bw=";
            killDate = DateTime.Now.AddYears(1);
#else
            uuid = buildConfig.Uuid;
            psk = buildConfig.Psk;
            sleep = buildConfig.Sleep;
            jitter = buildConfig.Jitter;
            killDate = ParseKillDate(buildConfig.KillDate);
#endif
        }

        private static DateTime ParseKillDate(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return DateTime.Now.AddYears(1);
            }

            if (DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime parsed)
                || DateTime.TryParse(value, out parsed))
            {
                return parsed;
            }

            return DateTime.Now.AddYears(1);
        }
        public event EventHandler? SetAgentConfigUpdated;
    }
}