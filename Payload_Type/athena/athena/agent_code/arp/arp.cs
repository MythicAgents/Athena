using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;
using System.Net;
using System.Runtime.InteropServices;

namespace Agent
{
    public class Plugin : IPlugin
    {
        private const int MacAddressByteLength = 6;
        private const string EmptyMacAddress = "00-00-00-00-00-00";

        public string Name => "arp";
        private IMessageManager messageManager { get; set; }

        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        private static extern int SendARP(int DestIP, int SrcIP, byte[] pMacAddr, ref uint PhyAddrLen);

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
        }

        public async Task Execute(ServerJob job)
        {
            try
            {
                Dictionary<string, string> args = Misc.ConvertJsonStringToDict(job.task.parameters);
                if (!args.TryGetValue("cidr", out var cidr) || !IPNetwork.TryParse(cidr, out var ipnetwork))
                {
                    messageManager.Write("Invalid or missing CIDR parameter.", job.task.id, true, "error");
                    return;
                }

                if (args.TryGetValue("timeout", out var timeoutStr) &&
                    !string.IsNullOrWhiteSpace(timeoutStr) &&
                    !int.TryParse(timeoutStr, out _))
                {
                    messageManager.Write("Invalid timeout parameter.", job.task.id, true, "error");
                    return;
                }

                System.Net.IPAddressCollection iac = ipnetwork.ListIPAddress();
                await CheckStatusAsync(iac, job.task.id);
                messageManager.Write("Finished Executing", job.task.id, true);
            }
            catch (Exception e)
            {
                messageManager.Write(e.ToString(), job.task.id, true, "error");
            }
        }

        private static string MacAddresstoString(byte[] macAdrr)
        {
            string macString = BitConverter.ToString(macAdrr);
            return macString.ToUpper();
        }

        private string ThreadedARPRequest(string ipString)
        {
            byte[] macAddr = new byte[MacAddressByteLength];
            uint macAddrLen = MacAddressByteLength;

            try
            {
                if (!IPAddress.TryParse(ipString, out IPAddress? ipAddress))
                {
                    return $"{ipString} - Invalid";
                }

                int result = SendARP(BitConverter.ToInt32(ipAddress.GetAddressBytes(), 0), 0, macAddr, ref macAddrLen);
                if (result == 0)
                {
                    string macString = MacAddresstoString(macAddr);
                    if (macString != EmptyMacAddress)
                    {
                        return $"{ipString} - {macString} - Alive";
                    }
                }
            }
            catch
            {
                return $"{ipString} - Invalid";
            }

            return string.Empty;
        }

        private Task CheckStatusAsync(System.Net.IPAddressCollection ipList, string task_id)
        {
            return Task.Run(() =>
            {
                Parallel.ForEach(ipList, ipAddress =>
                {
                    string response = ThreadedARPRequest(ipAddress.ToString());
                    if (!string.IsNullOrEmpty(response))
                    {
                        messageManager.WriteLine(response, task_id, false);
                    }
                });
            });
        }
    }
}
