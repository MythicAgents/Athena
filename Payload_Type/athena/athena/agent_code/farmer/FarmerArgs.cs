using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace farmer
{
    public class FarmerArgs
    {
        public int port { get; set; } = 0;
        public bool ssl { get; set; } = false;
        public string? thumbprint { get; set; } = null;
        public string auth { get; set; } = "ntlm";
    }
}
