using YamlDotNet.Serialization;

namespace ESPresense.Models
{
    public partial class ConfigAntenna
    {
        [YamlMember(Alias = "g_max_db")]
        public double GMaxDb { get; set; }

        [YamlMember(Alias = "pattern_exponent")]
        public double PatternExponent { get; set; } = 2.0;

        [YamlMember(Alias = "back_loss_db")]
        public double BackLoss { get; set; } = 15.0;

        public ConfigAntenna Clone() => (ConfigAntenna)MemberwiseClone();

        public static readonly Dictionary<string, ConfigAntenna> BuiltInAntennas = new(StringComparer.OrdinalIgnoreCase)
        {
            ["pcb_ifa"] = new ConfigAntenna { GMaxDb = 3.4, PatternExponent = 0.28, BackLoss = 14.3 },
            ["dev_board"] = new ConfigAntenna { GMaxDb = 2.5, PatternExponent = 0.25, BackLoss = 12 },
            ["3d_pifa"] = new ConfigAntenna { GMaxDb = 2.0, PatternExponent = 0.03, BackLoss = 5.5 },
            ["3d_pifa_pro"] = new ConfigAntenna { GMaxDb = 2.0, PatternExponent = 0.03, BackLoss = 5.5 },
            ["external_dipole"] = new ConfigAntenna { GMaxDb = 4.0, PatternExponent = 0.2, BackLoss = 2 },
        };
    }

    public partial class Config
    {
        [YamlMember(Alias = "antennas")]
        public Dictionary<string, ConfigAntenna>? Antennas { get; set; }

        public ConfigAntenna? ResolveAntenna(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            if (Antennas != null && Antennas.TryGetValue(name, out var profile)) return profile;
            return ConfigAntenna.BuiltInAntennas.GetValueOrDefault(name);
        }
    }
    public partial class ConfigNode
    {
        [YamlMember(Alias = "antenna", DefaultValuesHandling = DefaultValuesHandling.OmitNull)]
        public string? Antenna { get; set; }
    }
}
