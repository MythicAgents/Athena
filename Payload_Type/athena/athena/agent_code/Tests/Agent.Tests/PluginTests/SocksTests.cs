using Agent.Interfaces;
using Agent.Managers;
using Agent.Models;
using Agent.Tests.TestClasses;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Agent.Tests.PluginTests
{
    [TestClass]
    public class SocksTests
    {
        private static byte[] BuildIPv4ConnectRequest(IPAddress ip, ushort port, byte[]? trailingBytes = null)
        {
            byte[] ipBytes = ip.GetAddressBytes();
            int extra = trailingBytes?.Length ?? 0;
            byte[] packet = new byte[10 + extra];
            packet[0] = 0x05;
            packet[1] = 0x01;
            packet[2] = 0x00;
            packet[3] = (byte)AddressType.IPv4;
            ipBytes.CopyTo(packet, 4);
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(8, 2), port);
            trailingBytes?.CopyTo(packet, 10);
            return packet;
        }

        private static byte[] BuildIPv6ConnectRequest(IPAddress ip, ushort port, byte[]? trailingBytes = null)
        {
            byte[] ipBytes = ip.GetAddressBytes();
            int extra = trailingBytes?.Length ?? 0;
            byte[] packet = new byte[22 + extra];
            packet[0] = 0x05;
            packet[1] = 0x01;
            packet[2] = 0x00;
            packet[3] = (byte)AddressType.IPv6;
            ipBytes.CopyTo(packet, 4);
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(20, 2), port);
            trailingBytes?.CopyTo(packet, 22);
            return packet;
        }

        private static byte[] BuildDomainConnectRequest(string domain, ushort port)
        {
            byte[] domainBytes = Encoding.UTF8.GetBytes(domain);
            byte[] packet = new byte[5 + domainBytes.Length + 2];
            packet[0] = 0x05;
            packet[1] = 0x01;
            packet[2] = 0x00;
            packet[3] = (byte)AddressType.DomainName;
            packet[4] = (byte)domainBytes.Length;
            domainBytes.CopyTo(packet, 5);
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(5 + domainBytes.Length, 2), port);
            return packet;
        }

        private static (TaskManager TaskManager, MessageManager MessageManager, IProxyPlugin Plugin) CreateSocksHarness()
        {
            var logger = new TestLogger();
            var mm = new MessageManager(logger);
            IPlugin? loaded = new PluginLoader(mm).LoadPluginFromDisk("socks");
            Assert.IsNotNull(loaded, "Failed to load socks plugin");
            var proxyPlugin = (IProxyPlugin)loaded;

            var asm = new StubAssemblyManager();
            asm.Register("socks", proxyPlugin);
            var tm = new TaskManager(logger, asm, mm, new TestTokenManager());
            return (tm, mm, proxyPlugin);
        }

        private static async Task<(byte[] Data, bool Exit)> DrainUntilAsync(
            MessageManager mm,
            int serverId,
            Func<MemoryStream, bool, bool> stopCondition,
            TimeSpan timeout)
        {
            using var ms = new MemoryStream();
            bool sawExit = false;
            DateTime deadline = DateTime.UtcNow + timeout;

            while (DateTime.UtcNow < deadline)
            {
                if (mm.HasResponses())
                {
                    string json = mm.GetAgentResponseString();
                    var gt = JsonSerializer.Deserialize<GetTasking>(json);
                    if (gt?.socks is not null)
                    {
                        foreach (ServerDatagram dg in gt.socks)
                        {
                            if (dg.server_id != serverId)
                            {
                                continue;
                            }

                            if (!string.IsNullOrEmpty(dg.data))
                            {
                                byte[] bytes = Convert.FromBase64String(dg.data);
                                ms.Write(bytes, 0, bytes.Length);
                            }

                            sawExit |= dg.exit;
                        }
                    }

                    if (stopCondition(ms, sawExit))
                    {
                        return (ms.ToArray(), sawExit);
                    }
                }
                else
                {
                    TimeSpan remaining = deadline - DateTime.UtcNow;
                    if (remaining <= TimeSpan.Zero)
                    {
                        break;
                    }

                    await mm.WaitForResponsesAsync(remaining, CancellationToken.None);
                }
            }

            return (ms.ToArray(), sawExit);
        }

        private static async Task RunEchoServerAsync(TcpListener listener, CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    Socket client = await listener.AcceptSocketAsync(ct);
                    _ = Task.Run(async () =>
                    {
                        using (client)
                        {
                            byte[] buf = new byte[32768];
                            while (true)
                            {
                                int read = await client.ReceiveAsync(buf, SocketFlags.None, ct);
                                if (read <= 0)
                                {
                                    break;
                                }

                                int offset = 0;
                                while (offset < read)
                                {
                                    offset += await client.SendAsync(buf.AsMemory(offset, read - offset), SocketFlags.None, ct);
                                }
                            }
                        }
                    }, ct);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (SocketException)
            {
            }
        }

        [TestMethod]
        public void ConnectionOptions_ValidatesRfc1928AndTrailingBytes()
        {
            byte[] ipv4WithTrailing = BuildIPv4ConnectRequest(IPAddress.Loopback, 8080, new byte[] { 0xDE, 0xAD });
            Assert.IsTrue(ConnectionOptions.TryParse(ipv4WithTrailing, 1, out var ipv4, out var err1));
            Assert.AreEqual(ConnectResponseStatus.Success, err1);
            Assert.AreEqual(IPAddress.Loopback, ipv4!.ip);
            Assert.AreEqual(8080, ipv4.port);

            byte[] ipv6WithTrailing = BuildIPv6ConnectRequest(IPAddress.IPv6Loopback, 443, new byte[] { 0xAA, 0xBB });
            Assert.IsTrue(ConnectionOptions.TryParse(ipv6WithTrailing, 2, out var ipv6, out var err2));
            Assert.AreEqual(ConnectResponseStatus.Success, err2);
            Assert.AreEqual(IPAddress.IPv6Loopback, ipv6!.ip);
            Assert.AreEqual(443, ipv6.port);

            byte[] fqdn = BuildDomainConnectRequest("example.com", 8443);
            Assert.IsTrue(ConnectionOptions.TryParse(fqdn, 3, out var dom, out var err3));
            Assert.AreEqual(ConnectResponseStatus.Success, err3);
            Assert.AreEqual("example.com", dom!.host);
            Assert.AreEqual(8443, dom.port);
            Assert.IsNull(dom.ip);

            // Wrong version (0x04)
            Assert.IsFalse(ConnectionOptions.TryParse(new byte[] { 0x04, 0x01, 0x00, 0x01, 127, 0, 0, 1, 0, 80 }, 4, out _, out var errVer));
            Assert.AreEqual(ConnectResponseStatus.ProtocolError, errVer);

            // Unsupported CMD (BIND = 0x02)
            Assert.IsFalse(ConnectionOptions.TryParse(new byte[] { 0x05, 0x02, 0x00, 0x01, 127, 0, 0, 1, 0, 80 }, 5, out _, out var errCmd));
            Assert.AreEqual(ConnectResponseStatus.ProtocolError, errCmd);

            // Unsupported ATYP (0x09)
            Assert.IsFalse(ConnectionOptions.TryParse(new byte[] { 0x05, 0x01, 0x00, 0x09, 1, 2, 3, 4 }, 6, out _, out var errAtyp));
            Assert.AreEqual(ConnectResponseStatus.AddressTypeNotSupported, errAtyp);

            // Truncated IPv4
            Assert.IsFalse(ConnectionOptions.TryParse(new byte[] { 0x05, 0x01, 0x00, 0x01, 127, 0 }, 7, out _, out var errTrunc));
            Assert.AreEqual(ConnectResponseStatus.ProtocolError, errTrunc);
        }

        [TestMethod]
        public void ConnectResponse_UsesCorrectLoopbackByteOrder()
        {
            byte[] reply = new ConnectResponse { status = ConnectResponseStatus.Success }.ToByte();
            CollectionAssert.AreEqual(
                new byte[] { 0x05, 0x00, 0x00, 0x01, 0x7F, 0x00, 0x00, 0x01, 0x00, 0x00 },
                reply);
        }

        [TestMethod]
        public async Task Socks_IPv4_LoopbackEcho_Succeeds()
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            ushort port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;
            Task serverTask = RunEchoServerAsync(listener, cts.Token);

            try
            {
                var (tm, mm, _) = CreateSocksHarness();
                const int id = 101;
                byte[] connectReq = BuildIPv4ConnectRequest(IPAddress.Loopback, port);
                byte[] payload = Encoding.UTF8.GetBytes("ping-ipv4");

                await tm.HandleProxyResponses("socks", new List<ServerDatagram>
                {
                    new ServerDatagram(id, Convert.ToBase64String(connectReq), false),
                    new ServerDatagram(id, Convert.ToBase64String(payload), false),
                    new ServerDatagram(id, string.Empty, true)
                });

                var (data, exit) = await DrainUntilAsync(mm, id, (ms, ex) => ex && ms.Length >= 10 + payload.Length, TimeSpan.FromSeconds(5));
                Assert.IsTrue(exit);
                Assert.AreEqual(0x05, data[0]);
                Assert.AreEqual((byte)ConnectResponseStatus.Success, data[1]);
                CollectionAssert.AreEqual(payload, data.Skip(10).ToArray());
            }
            finally
            {
                cts.Cancel();
                listener.Stop();
                await serverTask;
            }
        }

        [TestMethod]
        public async Task Socks_IPv6_LoopbackEcho_Succeeds()
        {
            if (!Socket.OSSupportsIPv6)
            {
                Assert.Inconclusive("IPv6 not supported on host.");
                return;
            }

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var listener = new TcpListener(IPAddress.IPv6Loopback, 0);
            listener.Start();
            ushort port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;
            Task serverTask = RunEchoServerAsync(listener, cts.Token);

            try
            {
                var (tm, mm, _) = CreateSocksHarness();
                const int id = 102;
                byte[] connectReq = BuildIPv6ConnectRequest(IPAddress.IPv6Loopback, port);
                byte[] payload = Encoding.UTF8.GetBytes("ping-ipv6");

                await tm.HandleProxyResponses("socks", new List<ServerDatagram>
                {
                    new ServerDatagram(id, Convert.ToBase64String(connectReq), false),
                    new ServerDatagram(id, Convert.ToBase64String(payload), false),
                    new ServerDatagram(id, string.Empty, true)
                });

                // IPv6 ConnectResponse header is 22 bytes (4 + 16 + 2)
                var (data, exit) = await DrainUntilAsync(mm, id, (ms, ex) => ex && ms.Length >= 22 + payload.Length, TimeSpan.FromSeconds(5));
                Assert.IsTrue(exit);
                Assert.AreEqual(0x05, data[0]);
                Assert.AreEqual((byte)ConnectResponseStatus.Success, data[1]);
                Assert.AreEqual((byte)AddressType.IPv6, data[3]);
                CollectionAssert.AreEqual(payload, data.Skip(22).ToArray());
            }
            finally
            {
                cts.Cancel();
                listener.Stop();
                await serverTask;
            }
        }

        [TestMethod]
        public async Task Socks_Fqdn_Localhost_Succeeds()
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            TcpListener listener = Socket.OSSupportsIPv6 ? TcpListener.Create(0) : new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            ushort port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;
            Task serverTask = RunEchoServerAsync(listener, cts.Token);

            try
            {
                var (tm, mm, _) = CreateSocksHarness();
                const int id = 103;
                byte[] connectReq = BuildDomainConnectRequest("localhost", port);
                byte[] payload = Encoding.UTF8.GetBytes("ping-fqdn");

                await tm.HandleProxyResponses("socks", new List<ServerDatagram>
                {
                    new ServerDatagram(id, Convert.ToBase64String(connectReq), false),
                    new ServerDatagram(id, Convert.ToBase64String(payload), false),
                    new ServerDatagram(id, string.Empty, true)
                });

                var (data, exit) = await DrainUntilAsync(mm, id, (ms, ex) => ex && ms.Length > 10, TimeSpan.FromSeconds(5));
                Assert.IsTrue(exit);
                Assert.AreEqual(0x05, data[0]);
                Assert.AreEqual((byte)ConnectResponseStatus.Success, data[1]);
                int headerLen = data[3] == (byte)AddressType.IPv6 ? 22 : 10;
                CollectionAssert.AreEqual(payload, data.Skip(headerLen).ToArray());
            }
            finally
            {
                cts.Cancel();
                listener.Stop();
                await serverTask;
            }
        }

        [TestMethod]
        public async Task Socks_NxDomain_ReturnsHostUnreachableAndExit()
        {
            var (tm, mm, _) = CreateSocksHarness();
            const int id = 104;
            byte[] connectReq = BuildDomainConnectRequest("nonexistent.invalid", 80);

            await tm.HandleProxyResponses("socks", new List<ServerDatagram>
            {
                new ServerDatagram(id, Convert.ToBase64String(connectReq), false)
            });

            var (data, exit) = await DrainUntilAsync(mm, id, (ms, ex) => ex && ms.Length >= 10, TimeSpan.FromSeconds(10));
            Assert.IsTrue(exit);
            Assert.AreEqual(0x05, data[0]);
            Assert.AreEqual((byte)ConnectResponseStatus.HostUnreachable, data[1]);
        }

        [TestMethod]
        public async Task Socks_ConnectionRefused_ReturnsRefusedStatusAndExit()
        {
            // Bind and immediately release an ephemeral port so connections to it are refused.
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            ushort closedPort = (ushort)((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            var (tm, mm, _) = CreateSocksHarness();
            const int id = 105;
            byte[] connectReq = BuildIPv4ConnectRequest(IPAddress.Loopback, closedPort);

            await tm.HandleProxyResponses("socks", new List<ServerDatagram>
            {
                new ServerDatagram(id, Convert.ToBase64String(connectReq), false)
            });

            var (data, exit) = await DrainUntilAsync(mm, id, (ms, ex) => ex && ms.Length >= 10, TimeSpan.FromSeconds(5));
            Assert.IsTrue(exit);
            Assert.AreEqual(0x05, data[0]);
            Assert.AreEqual((byte)ConnectResponseStatus.ConnectionRefused, data[1]);
        }

        [TestMethod]
        public async Task Socks_ConnectTimeout_ReturnsTtlExpiredAndExit()
        {
            var (tm, mm, plugin) = CreateSocksHarness();
            // Force immediate connect timeout deterministically without relying on external routing.
            plugin.GetType().GetProperty("ConnectTimeout")!.SetValue(plugin, TimeSpan.Zero);

            const int id = 106;
            byte[] connectReq = BuildIPv4ConnectRequest(IPAddress.Loopback, 65000);

            await tm.HandleProxyResponses("socks", new List<ServerDatagram>
            {
                new ServerDatagram(id, Convert.ToBase64String(connectReq), false)
            });

            var (data, exit) = await DrainUntilAsync(mm, id, (ms, ex) => ex && ms.Length >= 10, TimeSpan.FromSeconds(5));
            Assert.IsTrue(exit);
            Assert.AreEqual(0x05, data[0]);
            Assert.AreEqual((byte)ConnectResponseStatus.TTLExpired, data[1]);
        }

        [TestMethod]
        public async Task Socks_SingleBatchOrderingAndHalfClose_PreservesExactBytes()
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            ushort port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;

            byte[]? serverReceived = null;
            byte[] serverReply = Encoding.UTF8.GetBytes("HALF-CLOSE-RESPONSE-OK");

            Task serverTask = Task.Run(async () =>
            {
                using Socket client = await listener.AcceptSocketAsync(cts.Token);
                using var ms = new MemoryStream();
                byte[] buf = new byte[1024];
                while (true)
                {
                    int n = await client.ReceiveAsync(buf, SocketFlags.None, cts.Token);
                    if (n == 0)
                    {
                        break; // Client sent TCP FIN via Shutdown(Send)
                    }

                    ms.Write(buf, 0, n);
                }

                serverReceived = ms.ToArray();
                // Send reply AFTER receiving client's FIN to validate half-close support.
                await client.SendAsync(serverReply, SocketFlags.None, cts.Token);
                client.Shutdown(SocketShutdown.Both);
            }, cts.Token);

            try
            {
                var (tm, mm, _) = CreateSocksHarness();
                const int id = 107;
                byte[] connectReq = BuildIPv4ConnectRequest(IPAddress.Loopback, port);
                string part1 = "CHUNK_01|";
                string part2 = "CHUNK_02|";
                string part3 = "CHUNK_03";

                await tm.HandleProxyResponses("socks", new List<ServerDatagram>
                {
                    new ServerDatagram(id, Convert.ToBase64String(connectReq), false),
                    new ServerDatagram(id, Convert.ToBase64String(Encoding.UTF8.GetBytes(part1)), false),
                    new ServerDatagram(id, Convert.ToBase64String(Encoding.UTF8.GetBytes(part2)), false),
                    new ServerDatagram(id, Convert.ToBase64String(Encoding.UTF8.GetBytes(part3)), true)
                });

                await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.IsNotNull(serverReceived);
                Assert.AreEqual(part1 + part2 + part3, Encoding.UTF8.GetString(serverReceived));

                var (data, exit) = await DrainUntilAsync(mm, id, (ms, ex) => ex && ms.Length >= 10 + serverReply.Length, TimeSpan.FromSeconds(5));
                Assert.IsTrue(exit);
                Assert.AreEqual((byte)ConnectResponseStatus.Success, data[1]);
                CollectionAssert.AreEqual(serverReply, data.Skip(10).ToArray());
            }
            finally
            {
                cts.Cancel();
                listener.Stop();
            }
        }

        [TestMethod]
        public async Task Socks_MultiMegabyteTransfer_PreservesIntegrity()
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            ushort port = (ushort)((IPEndPoint)listener.LocalEndpoint).Port;
            Task serverTask = RunEchoServerAsync(listener, cts.Token);

            try
            {
                var (tm, mm, _) = CreateSocksHarness();
                const int id = 108;
                const int totalBytes = 4 * 1024 * 1024; // 4 MiB
                const int chunkSize = 32768;

                byte[] original = new byte[totalBytes];
                Random.Shared.NextBytes(original);
                byte[] expectedHash = SHA256.HashData(original);

                byte[] connectReq = BuildIPv4ConnectRequest(IPAddress.Loopback, port);
                await tm.HandleProxyResponses("socks", new List<ServerDatagram>
                {
                    new ServerDatagram(id, Convert.ToBase64String(connectReq), false)
                });

                // Concurrently drain outbound datagrams while pumping 4 MiB inbound so backpressure exercises end-to-end.
                Task<(byte[] Data, bool Exit)> drainTask = DrainUntilAsync(
                    mm,
                    id,
                    (ms, ex) => ex && ms.Length >= 10 + totalBytes,
                    TimeSpan.FromSeconds(15));

                for (int offset = 0; offset < totalBytes; offset += chunkSize)
                {
                    int len = Math.Min(chunkSize, totalBytes - offset);
                    bool isLast = offset + len >= totalBytes;
                    await tm.HandleProxyResponses("socks", new List<ServerDatagram>
                    {
                        new ServerDatagram(id, Convert.ToBase64String(original, offset, len), isLast)
                    });
                }

                var (received, exit) = await drainTask;
                Assert.IsTrue(exit);
                Assert.AreEqual(10 + totalBytes, received.Length);
                Assert.AreEqual((byte)ConnectResponseStatus.Success, received[1]);

                byte[] actualHash = SHA256.HashData(received.AsSpan(10));
                CollectionAssert.AreEqual(expectedHash, actualHash);
            }
            finally
            {
                cts.Cancel();
                listener.Stop();
                await serverTask;
            }
        }
    }
}
