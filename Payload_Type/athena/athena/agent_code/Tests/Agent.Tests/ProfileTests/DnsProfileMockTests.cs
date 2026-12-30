using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Agent.Crypto;
using Agent.Managers;
using Agent.Profiles;

namespace Agent.Tests.ProfileTests
{
    [TestClass]
    public sealed class DnsProfileMockTests
    {
        private sealed class FakeDnsTransport : IDnsTransport
        {
            private readonly Func<string, DnsRecordType, DnsWireResponse?> _handler;
            public List<(string Fqdn, DnsRecordType QType)> Queries { get; } = new();

            public FakeDnsTransport(Func<string, DnsRecordType, DnsWireResponse?> handler)
            {
                _handler = handler;
            }

            public Task<DnsWireResponse?> ExchangeAsync(string fqdn, DnsRecordType qType, CancellationToken ct)
            {
                Queries.Add((fqdn, qType));
                return Task.FromResult(_handler(fqdn, qType));
            }

            public void Dispose()
            {
            }
        }

        private sealed class FakeMythicDnsServer
        {
            private readonly AgentCrypto _crypto;
            private readonly DnsRecordType _recordType;
            private readonly string _domain;
            private readonly Func<string, string> _onMythicJson;
            private readonly Dictionary<uint, Dictionary<uint, byte[]>> _incoming = new();
            private readonly Dictionary<uint, byte[]> _outgoing = new();
            private readonly int _serverChunkSize;
            private bool _retransmitUploadOnce;
            private bool _retransmitDownloadOnce;
            private bool _loseMessage;

            public FakeMythicDnsServer(
                AgentCrypto crypto,
                DnsRecordType recordType,
                string domain,
                Func<string, string> onMythicJson,
                bool retransmitUploadOnce = false,
                bool retransmitDownloadOnce = false,
                bool loseMessage = false)
            {
                _crypto = crypto;
                _recordType = recordType;
                _domain = domain.Trim('.');
                _onMythicJson = onMythicJson;
                _retransmitUploadOnce = retransmitUploadOnce;
                _retransmitDownloadOnce = retransmitDownloadOnce;
                _loseMessage = loseMessage;
                _serverChunkSize = recordType switch
                {
                    DnsRecordType.A => 128,
                    DnsRecordType.AAAA => 630,
                    _ => 220,
                };
            }

            public DnsWireResponse? Handle(string fqdn, DnsRecordType qType)
            {
                string trimmed = fqdn.TrimEnd('.');
                string suffix = "." + _domain;
                Assert.IsTrue(trimmed.EndsWith(suffix, StringComparison.OrdinalIgnoreCase), $"Unexpected domain in query: {fqdn}");
                string sub = trimmed[..^suffix.Length].Replace(".", string.Empty);

                Assert.IsTrue(DnsPacketCodec.TryDecodeBase32NoPadding(sub, out byte[] protoBytes));
                Assert.IsTrue(DnsPacketCodec.TryUnmarshal(protoBytes, out DnsPacket? packet) && packet is not null);

                return packet.Action == DnsAction.AgentToServer
                    ? HandleUpload(fqdn, qType, packet)
                    : HandleDownload(fqdn, qType, packet);
            }

            private DnsWireResponse HandleUpload(string fqdn, DnsRecordType qType, DnsPacket packet)
            {
                if (!_incoming.TryGetValue(packet.MessageId, out var chunks))
                {
                    chunks = new Dictionary<uint, byte[]>();
                    _incoming[packet.MessageId] = chunks;
                }

                if (_retransmitUploadOnce && packet.CurrentChunk == packet.TotalChunks - 1)
                {
                    _retransmitUploadOnce = false;
                    _incoming.Remove(packet.MessageId);
                    return BuildActionOnlyResponse(fqdn, qType, DnsAction.ReTransmit);
                }

                chunks[packet.CurrentChunk] = packet.Data;
                if (chunks.Count < packet.TotalChunks)
                {
                    return BuildActionOnlyResponse(fqdn, qType, DnsAction.AgentToServer);
                }

                byte[] rawPayload = Combine(chunks, packet.TotalChunks);
                _incoming.Remove(packet.MessageId);

                // Verify DNS wire carried raw non-Base64 bytes matching Mythic's dnsserver contract.
                string plaintext = _crypto.Decrypt(Convert.ToBase64String(rawPayload));
                Assert.IsFalse(string.IsNullOrEmpty(plaintext), "Expected valid raw Mythic encrypted payload inside DnsPacket.Data.");

                string replyJson = _onMythicJson(plaintext);
                byte[] replyRaw = Convert.FromBase64String(_crypto.Encrypt(replyJson));
                _outgoing[packet.MessageId] = replyRaw;

                return BuildActionOnlyResponse(fqdn, qType, DnsAction.ServerToAgent);
            }

            private DnsWireResponse HandleDownload(string fqdn, DnsRecordType qType, DnsPacket packet)
            {
                if (_loseMessage || !_outgoing.TryGetValue(packet.MessageId, out byte[]? fullReply))
                {
                    return BuildActionOnlyResponse(fqdn, qType, DnsAction.MessageLost);
                }

                if (_retransmitDownloadOnce)
                {
                    _retransmitDownloadOnce = false;
                    return BuildActionOnlyResponse(fqdn, qType, DnsAction.ReTransmit);
                }

                uint totalChunks = (uint)(((fullReply.Length - 1) / _serverChunkSize) + 1);
                int offset = checked((int)(packet.CurrentChunk * _serverChunkSize));
                int len = Math.Min(_serverChunkSize, fullReply.Length - offset);
                byte[] slice = new byte[len];
                Buffer.BlockCopy(fullReply, offset, slice, 0, len);

                var respPacket = new DnsPacket
                {
                    Action = DnsAction.ServerToAgent,
                    AgentSessionId = packet.AgentSessionId,
                    MessageId = packet.MessageId,
                    TotalChunks = totalChunks,
                    CurrentChunk = packet.CurrentChunk,
                    Data = slice,
                };
                byte[] marshaled = DnsPacketCodec.Marshal(respPacket);
                var answers = BuildChunkAnswers(fqdn, qType, marshaled);
                return new DnsWireResponse(1, 0, Truncated: false, answers);
            }

            private static List<DnsResourceRecord> BuildChunkAnswers(string fqdn, DnsRecordType qType, byte[] marshaled)
            {
                var answers = new List<DnsResourceRecord>();
                if (qType == DnsRecordType.TXT)
                {
                    answers.Add(new DnsResourceRecord(fqdn, qType, [], [((uint)DnsAction.ServerToAgent).ToString()]));
                    string b64 = Convert.ToBase64String(marshaled);
                    var segments = new List<string>();
                    for (int i = 0; i < b64.Length; i += 255)
                    {
                        segments.Add(b64.Substring(i, Math.Min(255, b64.Length - i)));
                    }

                    answers.Add(new DnsResourceRecord(fqdn, qType, [], segments));
                    return answers;
                }

                int dataSize = qType == DnsRecordType.A ? 3 : 15;
                int fullLen = dataSize + 1;
                byte[] actionBuf = new byte[fullLen];
                actionBuf[^1] = (byte)DnsAction.ServerToAgent;
                answers.Add(new DnsResourceRecord(fqdn, qType, actionBuf));

                List<byte[]> chunks = BuildAddressChunks(marshaled, dataSize);
                // Reverse payload chunk order to verify out-of-order reassembly.
                for (int i = chunks.Count - 1; i >= 0; i--)
                {
                    answers.Add(new DnsResourceRecord(fqdn, qType, chunks[i]));
                }

                return answers;
            }

            private static List<byte[]> BuildAddressChunks(byte[] data, int chunkSize)
            {
                var chunks = new List<byte[]>();
                int index = 0;
                int remaining = chunkSize;
                bool endReached = false;

                for (int i = 0; i < data.Length; i += chunkSize)
                {
                    int end = i + chunkSize;
                    if (end > data.Length)
                    {
                        endReached = true;
                        remaining = end - data.Length;
                        end = data.Length;
                    }

                    byte[] chunk = new byte[chunkSize + 1];
                    chunk[0] = (byte)(index + 1);
                    Buffer.BlockCopy(data, i, chunk, 1, end - i);
                    if (endReached)
                    {
                        for (int j = chunk.Length - 1; j > chunkSize - remaining; j--)
                        {
                            chunk[j] = (byte)remaining;
                        }
                    }

                    chunks.Add(chunk);
                    if (!endReached && i + chunkSize >= data.Length)
                    {
                        byte[] padChunk = new byte[chunkSize + 1];
                        padChunk[0] = (byte)(index + 2);
                        for (int j = 1; j <= chunkSize; j++)
                        {
                            padChunk[j] = (byte)remaining;
                        }

                        chunks.Add(padChunk);
                    }

                    index++;
                }

                return chunks;
            }

            private static DnsWireResponse BuildActionOnlyResponse(string fqdn, DnsRecordType qType, DnsAction action)
            {
                DnsResourceRecord rr = qType switch
                {
                    DnsRecordType.TXT => new DnsResourceRecord(fqdn, qType, [], [((uint)action).ToString()]),
                    DnsRecordType.AAAA => new DnsResourceRecord(fqdn, qType, MakeActionBytes(16, action)),
                    _ => new DnsResourceRecord(fqdn, qType, MakeActionBytes(4, action)),
                };
                return new DnsWireResponse(1, 0, Truncated: false, [rr]);
            }

            private static byte[] MakeActionBytes(int size, DnsAction action)
            {
                byte[] buf = new byte[size];
                buf[^1] = (byte)action;
                return buf;
            }

            private static byte[] Combine(Dictionary<uint, byte[]> chunks, uint total)
            {
                using var ms = new MemoryStream();
                for (uint i = 0; i < total; i++)
                {
                    ms.Write(chunks[i]);
                }

                return ms.ToArray();
            }
        }

        [TestMethod]
        public void PacketCodec_RoundTripsProto3AndRespectsFqdnAndLabelLimits()
        {
            // Arrange
            const string domain = "dns.c2.example";
            int maxData = DnsPacketCodec.CalculateMaxDataBytes(domain, maxQueryLength: 254, maxSubdomainLength: 63);
            Assert.IsTrue(maxData > 10);

            var packet = new DnsPacket
            {
                Action = DnsAction.AgentToServer,
                AgentSessionId = uint.MaxValue,
                MessageId = 0x12345678,
                TotalChunks = 9,
                CurrentChunk = 4,
                Data = Enumerable.Range(0, maxData).Select(i => (byte)i).ToArray(),
            };

            // Act
            byte[] encoded = DnsPacketCodec.Marshal(packet);
            bool parsedOk = DnsPacketCodec.TryUnmarshal(encoded, out DnsPacket? decoded);
            string fqdn = DnsPacketCodec.BuildQueryFqdn(packet, domain, maxSubdomainLength: 63);

            // Assert
            Assert.IsTrue(parsedOk);
            Assert.IsNotNull(decoded);
            Assert.AreEqual(packet.Action, decoded.Action);
            Assert.AreEqual(packet.AgentSessionId, decoded.AgentSessionId);
            Assert.AreEqual(packet.MessageId, decoded.MessageId);
            Assert.AreEqual(packet.TotalChunks, decoded.TotalChunks);
            Assert.AreEqual(packet.CurrentChunk, decoded.CurrentChunk);
            CollectionAssert.AreEqual(packet.Data, decoded.Data);
            Assert.IsTrue(fqdn.Length <= 254, $"FQDN exceeded 254 chars: {fqdn.Length}");
            foreach (string label in fqdn.TrimEnd('.').Split('.'))
            {
                Assert.IsTrue(label.Length is >= 1 and <= 63, $"Label length invalid: {label.Length}");
            }
        }

        [TestMethod]
        [DataRow("A")]
        [DataRow("AAAA")]
        [DataRow("TXT")]
        public async Task CheckinAndBeacon_AcrossAllRecordTypes_HandlesChunkingAndOutOfOrderAnswers(string recordType)
        {
            // Arrange
            const string domain = "d.test";
            DnsRecordType qType = DnsWireCodec.ParseRecordType(recordType);
            var config = new TestAgentConfig { sleep = 0, jitter = 0 };
            var logger = new TestLogger();
            var crypto = new AgentCrypto(config, logger);
            var mm = new MessageManager(logger);
            string largeTaskParam = new string('X', 800);

            var server = new FakeMythicDnsServer(crypto, qType, domain, plain =>
            {
                if (plain.Contains("\"action\":\"checkin\"", StringComparison.Ordinal))
                {
                    return JsonSerializer.Serialize(new CheckinResponse { status = "success", action = "checkin", id = "dns-cb-1" });
                }

                return JsonSerializer.Serialize(new GetTaskingResponse
                {
                    action = "get_tasking",
                    tasks = [new ServerTask { id = "dns-t1", command = "echo", parameters = largeTaskParam }],
                });
            });

            using var transport = new FakeDnsTransport(server.Handle);
            var profile = new DnsProfile(
                config,
                crypto,
                logger,
                mm,
                new DnsProfileConfig
                {
                    Domains = [domain],
                    RecordType = recordType,
                    MaxQueryLength = 255,
                    MaxSubdomainLength = 64,
                },
                transport,
                retryDelayMs: 1);

            // Act
            CheckinResponse checkinResp = await profile.Checkin(new Checkin { action = "checkin", uuid = config.uuid! });
            Assert.AreEqual("success", checkinResp.status);
            Assert.AreEqual("dns-cb-1", checkinResp.id);

            GetTaskingResponse? tasking = null;
            profile.SetTaskingReceived += (_, args) =>
            {
                tasking = args.tasking_response;
                profile.StopBeacon();
            };
            await profile.StartBeacon().WaitAsync(TimeSpan.FromSeconds(5));

            // Assert
            Assert.IsNotNull(tasking);
            Assert.AreEqual(1, tasking.tasks.Count);
            Assert.AreEqual(largeTaskParam, tasking.tasks[0].parameters);
        }

        [TestMethod]
        public async Task SendAsync_HandlesRetransmitAndMessageLost()
        {
            // Arrange
            const string domain = "r.test";
            var config = new TestAgentConfig { sleep = 0, jitter = 0 };
            var logger = new TestLogger();
            var crypto = new AgentCrypto(config, logger);
            var mm = new MessageManager(logger);

            var retransmitServer = new FakeMythicDnsServer(
                crypto,
                DnsRecordType.TXT,
                domain,
                _ => "{\"recovered\":true}",
                retransmitUploadOnce: true,
                retransmitDownloadOnce: true);

            using var retransmitTransport = new FakeDnsTransport(retransmitServer.Handle);
            var retransmitProfile = new DnsProfile(
                config,
                crypto,
                logger,
                mm,
                new DnsProfileConfig { Domains = [domain], RecordType = "TXT" },
                retransmitTransport,
                retryDelayMs: 1);

            // Act 1
            string recovered = await retransmitProfile.SendAsync("{\"ping\":1}");

            // Assert 1
            Assert.AreEqual("{\"recovered\":true}", recovered);

            // Act 2 — MessageLost aborts immediately
            var lostServer = new FakeMythicDnsServer(crypto, DnsRecordType.A, domain, _ => "{}", loseMessage: true);
            using var lostTransport = new FakeDnsTransport(lostServer.Handle);
            var lostProfile = new DnsProfile(
                config,
                crypto,
                logger,
                mm,
                new DnsProfileConfig { Domains = [domain], RecordType = "A" },
                lostTransport,
                retryDelayMs: 1);

            string lostResult = await lostProfile.SendAsync("{\"ping\":2}");
            Assert.AreEqual(string.Empty, lostResult);
        }

        [TestMethod]
        public async Task SocketDnsTransport_TruncatedUdpResponse_FallsBackToTcp()
        {
            // Arrange — bind UDP and TCP on the same loopback ephemeral port. Windows
            // excludes port ranges per protocol (Hyper-V/winnat), so a port allocated
            // by one protocol's allocator can be unbindable for the other: let TCP
            // pick a port it can bind (its allocator respects TCP exclusions), then
            // force UDP onto it, retrying past UDP's own exclusion ranges.
            UdpClient? udp = null;
            TcpListener? tcp = null;
            for (int attempt = 0; attempt < 20 && tcp is null; attempt++)
            {
                var candidateTcp = new TcpListener(IPAddress.Loopback, 0);
                try
                {
                    candidateTcp.Start();
                }
                catch (SocketException)
                {
                    continue;
                }

                int candidatePort = ((IPEndPoint)candidateTcp.LocalEndpoint!).Port;
                try
                {
                    udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, candidatePort));
                    tcp = candidateTcp;
                }
                catch (SocketException)
                {
                    // UDP cannot use this port (excluded or in use): release the TCP
                    // port and draw a fresh one.
                    candidateTcp.Stop();
                }
            }

            Assert.IsNotNull(udp, "Failed to bind a loopback port usable by both UDP and TCP.");
            Assert.IsNotNull(tcp, "Failed to bind a loopback port usable by both UDP and TCP.");
            using var udpServer = udp;
            using var tcpListener = tcp;
            int port = ((IPEndPoint)udpServer.Client.LocalEndPoint!).Port;

            bool tcpFallbackHit = false;
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

            Task udpTask = Task.Run(async () =>
            {
                UdpReceiveResult req = await udpServer.ReceiveAsync(cts.Token);
                ushort txId = BinaryPrimitives.ReadUInt16BigEndian(req.Buffer.AsSpan(0, 2));
                byte[] truncatedResp = BuildMinimalWireResponse(txId, "test.local.", truncated: true, txtValue: null);
                await udpServer.SendAsync(truncatedResp, req.RemoteEndPoint, cts.Token);
            });

            Task tcpTask = Task.Run(async () =>
            {
                using TcpClient client = await tcpListener.AcceptTcpClientAsync(cts.Token);
                using NetworkStream stream = client.GetStream();
                byte[] lenBuf = new byte[2];
                await stream.ReadExactlyAsync(lenBuf, cts.Token);
                int queryLen = BinaryPrimitives.ReadUInt16BigEndian(lenBuf);
                byte[] query = new byte[queryLen];
                await stream.ReadExactlyAsync(query, cts.Token);

                tcpFallbackHit = true;
                ushort txId = BinaryPrimitives.ReadUInt16BigEndian(query.AsSpan(0, 2));
                byte[] fullResp = BuildMinimalWireResponse(txId, "test.local.", truncated: false, txtValue: "1");
                BinaryPrimitives.WriteUInt16BigEndian(lenBuf, (ushort)fullResp.Length);
                await stream.WriteAsync(lenBuf, cts.Token);
                await stream.WriteAsync(fullResp, cts.Token);
                await stream.FlushAsync(cts.Token);
            });

            using var transport = new SocketDnsTransport($"127.0.0.1:{port}");

            // Act
            DnsWireResponse? response = await transport.ExchangeAsync("test.local.", DnsRecordType.TXT, cts.Token);
            await Task.WhenAll(udpTask, tcpTask);

            // Assert
            Assert.IsTrue(tcpFallbackHit);
            Assert.IsNotNull(response);
            Assert.IsFalse(response.Truncated);
            Assert.IsTrue(DnsWireCodec.TryExtractServerAck(response, "test.local.", DnsRecordType.TXT, out DnsAction action));
            Assert.AreEqual(DnsAction.ServerToAgent, action);
        }

        private static byte[] BuildMinimalWireResponse(ushort txId, string fqdn, bool truncated, string? txtValue)
        {
            using var ms = new MemoryStream();
            Span<byte> header = stackalloc byte[12];
            ushort flags = (ushort)(0x8180 | (truncated ? 0x0200 : 0x0000));
            BinaryPrimitives.WriteUInt16BigEndian(header[..2], txId);
            BinaryPrimitives.WriteUInt16BigEndian(header.Slice(2, 2), flags);
            BinaryPrimitives.WriteUInt16BigEndian(header.Slice(4, 2), 1);
            BinaryPrimitives.WriteUInt16BigEndian(header.Slice(6, 2), (ushort)(txtValue is null ? 0 : 1));
            ms.Write(header);

            WriteName(ms, fqdn);
            WriteUInt16(ms, (ushort)DnsRecordType.TXT);
            WriteUInt16(ms, 1);

            if (txtValue is not null)
            {
                byte[] txtBytes = Encoding.UTF8.GetBytes(txtValue);
                WriteName(ms, fqdn);
                WriteUInt16(ms, (ushort)DnsRecordType.TXT);
                WriteUInt16(ms, 1);
                ms.Write(stackalloc byte[4]); // TTL
                WriteUInt16(ms, (ushort)(txtBytes.Length + 1));
                ms.WriteByte((byte)txtBytes.Length);
                ms.Write(txtBytes);
            }

            return ms.ToArray();
        }

        private static void WriteName(Stream stream, string fqdn)
        {
            foreach (string label in fqdn.Trim('.').Split('.'))
            {
                byte[] bytes = Encoding.ASCII.GetBytes(label);
                stream.WriteByte((byte)bytes.Length);
                stream.Write(bytes);
            }

            stream.WriteByte(0x00);
        }

        private static void WriteUInt16(Stream stream, ushort value)
        {
            Span<byte> buf = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(buf, value);
            stream.Write(buf);
        }
    }
}
