using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using Agent.Interfaces;
using Agent.Models;
using Agent.Utilities;

namespace Agent
{
    public class Plugin : IPlugin
    {
        private const int ConnectTimeoutMs = 3000;
        private const int MinPort = 1;
        private const int MaxPort = 65535;

        public string Name => "test-port";
        private IMessageManager messageManager { get; set; }

        public Plugin(IMessageManager messageManager, IAgentConfig config, ILogger logger, ITokenManager tokenManager, ISpawner spawner, IPythonManager pythonManager)
        {
            this.messageManager = messageManager;
        }
        public async Task Execute(ServerJob job)
        {
            try
            {
                Dictionary<string, string> args = Misc.ConvertJsonStringToDict(job.task.parameters);
                string[] hosts;

                if (args.TryGetValue("targetlist", out var targetList))
                {
                    if (string.IsNullOrWhiteSpace(targetList))
                    {
                        messageManager.AddTaskResponse(new TaskResponse
                        {
                            completed = true,
                            user_output = "A file was provided but contained no data",
                            task_id = job.task.id,
                            status = "error",
                        });
                        return;
                    }

                    hosts = GetTargetsFromFile(Convert.FromBase64String(targetList))
                        .Where(h => !string.IsNullOrWhiteSpace(h))
                        .ToArray();
                }
                else if (args.TryGetValue("hosts", out var hostsArg) && !string.IsNullOrWhiteSpace(hostsArg))
                {
                    hosts = hostsArg.Split(',', StringSplitOptions.RemoveEmptyEntries);
                }
                else
                {
                    messageManager.WriteLine("No targets provided!", job.task.id, true, "error");
                    return;
                }

                if (hosts.Length < 1)
                {
                    messageManager.WriteLine("No targets provided!", job.task.id, true, "error");
                    return;
                }

                if (!args.TryGetValue("ports", out var portsArg) || string.IsNullOrWhiteSpace(portsArg))
                {
                    messageManager.WriteLine("No ports provided!", job.task.id, true, "error");
                    return;
                }

                string[] ports = portsArg.Split(',', StringSplitOptions.RemoveEmptyEntries);
                CancellationToken jobToken = job.cancellationtokensource?.Token ?? CancellationToken.None;

                await Parallel.ForEachAsync(hosts, jobToken, async (rawHost, ct) =>
                {
                    string host = rawHost.Trim();
                    if (string.IsNullOrEmpty(host))
                    {
                        return;
                    }

                    StringBuilder sb = new StringBuilder();
                    sb.AppendLine("Host: " + host);
                    sb.AppendLine("---------------------------");
                    foreach (var rawPort in ports)
                    {
                        string portStr = rawPort.Trim();
                        if (!int.TryParse(portStr, out int portNum) || portNum < MinPort || portNum > MaxPort)
                        {
                            sb.AppendLine($"{portStr} - Invalid port");
                            continue;
                        }

                        try
                        {
                            using var tcpClient = new TcpClient();
                            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            cts.CancelAfter(ConnectTimeoutMs);

                            try
                            {
                                await tcpClient.ConnectAsync(host, portNum, cts.Token);

                                if (tcpClient.Connected)
                                {
                                    sb.AppendLine($"{portNum} - Open");
                                }
                                else
                                {
                                    sb.AppendLine($"{portNum} - Closed");
                                }
                            }
                            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                            {
                                sb.AppendLine($"{portNum} - Closed");
                            }
                            catch (Exception e)
                            {
                                sb.AppendLine($"{portNum} - {e.GetType()}");
                            }
                        }
                        catch (Exception e)
                        {
                            sb.AppendLine(e.ToString());
                        }
                    }

                    messageManager.WriteLine(sb.ToString(), job.task.id, false);
                });

                messageManager.WriteLine("", job.task.id, true);
            }
            catch (Exception e)
            {
                messageManager.WriteLine(e.ToString(), job.task.id, true, "error");
            }
        }
        private IEnumerable<string> GetTargetsFromFile(byte[] b)
        {
            string allData = Misc.GetEncoding(b).GetString(b);

            return allData.Split(Environment.NewLine);
        }
    }
}

