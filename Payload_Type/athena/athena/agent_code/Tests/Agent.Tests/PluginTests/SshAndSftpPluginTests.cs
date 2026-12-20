using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Agent.Utilities;
using Renci.SshNet;
using sftp;

namespace Agent.Tests.PluginTests
{
    [TestClass]
    public sealed class SshAndSftpPluginTests
    {
        private sealed class FakeSshSession : ISshSession
        {
            public bool IsConnected { get; set; }
            public bool ConnectCalled { get; private set; }
            public bool OpenShellCalled { get; private set; }
            public bool Disposed { get; private set; }
            public Exception? ConnectException { get; set; }
            public List<string> WrittenText { get; } = new();
            public List<byte> WrittenBytes { get; } = new();

            public event Action<byte[]>? DataReceived;
            public event Action<Exception>? ErrorOccurred;

            public void Connect()
            {
                ConnectCalled = true;
                if (ConnectException is not null)
                {
                    throw ConnectException;
                }

                IsConnected = true;
            }

            public void OpenShell() => OpenShellCalled = true;
            public void Write(string text) => WrittenText.Add(text);
            public void WriteByte(byte value) => WrittenBytes.Add(value);
            public void RaiseData(string text) => DataReceived?.Invoke(Encoding.ASCII.GetBytes(text));
            public void RaiseError(Exception ex) => ErrorOccurred?.Invoke(ex);

            public void Dispose()
            {
                Disposed = true;
                IsConnected = false;
            }
        }

        private sealed class FakeSftpSession : ISftpSession
        {
            public bool IsConnected { get; set; }
            public bool Disposed { get; private set; }
            public string Host { get; set; } = "sftp.example.local";
            public string Username { get; set; } = "alice";
            public string WorkingDirectory { get; set; } = "/home/alice";
            public Exception? ConnectException { get; set; }
            public Dictionary<string, IEnumerable<SftpFileEntry>> Directories { get; } = new();
            public Dictionary<string, byte[]> Files { get; } = new();
            public Dictionary<string, MemoryStream> UploadedStreams { get; } = new();
            public List<string> CreatedDirectories { get; } = new();
            public List<string> DeletedPaths { get; } = new();

            public Task ConnectAsync(CancellationToken ct)
            {
                if (ConnectException is not null)
                {
                    throw ConnectException;
                }

                IsConnected = true;
                return Task.CompletedTask;
            }

            public IEnumerable<SftpFileEntry> ListDirectory(string path) =>
                Directories.TryGetValue(path, out var entries) ? entries : Array.Empty<SftpFileEntry>();

            public void ChangeDirectory(string path) => WorkingDirectory = path;
            public void CreateDirectory(string path) => CreatedDirectories.Add(path);
            public void Delete(string path) => DeletedPaths.Add(path);

            public Stream OpenRead(string path)
            {
                if (!Files.TryGetValue(path, out byte[]? data))
                {
                    throw new FileNotFoundException($"Remote file not found: {path}");
                }

                return new MemoryStream(data, writable: false);
            }

            public Stream OpenWrite(string path)
            {
                var ms = new MemoryStream();
                UploadedStreams[path] = ms;
                return ms;
            }

            public void Dispose()
            {
                Disposed = true;
                IsConnected = false;
            }
        }

        private static Type GetPluginType(string assemblyName)
        {
            Assembly asm = Assembly.Load($"{assemblyName}, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null");
            return asm.GetTypes().Single(t => !t.IsAbstract && typeof(IPlugin).IsAssignableFrom(t));
        }

        private static (IInteractivePlugin Plugin, TestMessageManager MessageManager) CreateMockedSshPlugin(
            Func<ConnectionInfo, PrivateKeyFile?, ISshSession> factory)
        {
            var mm = new TestMessageManager();
            var plugin = (IInteractivePlugin)Activator.CreateInstance(
                GetPluginType("ssh"),
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                binder: null,
                args: new object[] { mm, factory },
                culture: null)!;
            return (plugin, mm);
        }

        private static (IInteractivePlugin Interactive, IFilePlugin FilePlugin, TestMessageManager MessageManager) CreateMockedSftpPlugin(
            Func<ConnectionInfo, PrivateKeyFile?, ISftpSession> factory,
            int chunkSize = 4)
        {
            var mm = new TestMessageManager();
            var config = new TestAgentConfig { chunk_size = chunkSize };
            var plugin = Activator.CreateInstance(
                GetPluginType("sftp"),
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
                binder: null,
                args: new object[] { mm, config, factory },
                culture: null)!;
            return ((IInteractivePlugin)plugin, (IFilePlugin)plugin, mm);
        }

        private static ServerJob MakeJob(string command, object parameters, string taskId)
        {
            return new ServerJob(new ServerTask
            {
                id = taskId,
                command = command,
                parameters = JsonSerializer.Serialize(parameters),
            });
        }

        private static InteractMessage MakeCommandInteract(string taskId, string command)
        {
            return new InteractMessage
            {
                task_id = taskId,
                data = Misc.Base64Encode(command),
                message_type = InteractiveMessageType.Input,
            };
        }

        private static string DecodeLastInteract(TestMessageManager mm)
        {
            Assert.IsTrue(mm.interactMessages.Count > 0, "Expected at least one InteractMessage.");
            return Misc.Base64Decode(mm.interactMessages[^1].data);
        }

        [TestMethod]
        public async Task SshPlugin_ConnectInteractControlKeysOutputAndExit_WorkEndToEnd()
        {
            // Arrange
            ConnectionInfo? capturedInfo = null;
            var session = new FakeSshSession();
            var (plugin, mm) = CreateMockedSshPlugin((ci, _) =>
            {
                capturedInfo = ci;
                return session;
            });

            // Connect with custom port
            using var job = MakeJob("ssh", new Dictionary<string, string>
            {
                ["hostname"] = "10.0.0.5:2222",
                ["username"] = "ops",
                ["password"] = "hunter2",
            }, "ssh-1");
            await plugin.Execute(job);

            Assert.IsNotNull(capturedInfo);
            Assert.AreEqual("10.0.0.5", capturedInfo.Host);
            Assert.AreEqual(2222, capturedInfo.Port);
            Assert.AreEqual("ops", capturedInfo.Username);
            Assert.IsTrue(session.ConnectCalled);
            Assert.IsTrue(session.OpenShellCalled);

            // Duplicate task_id is rejected and disposed
            var dupSession = new FakeSshSession();
            var (dupPlugin, dupMm) = CreateMockedSshPlugin((_, _) => dupSession);
            using var firstJob = MakeJob("ssh", new Dictionary<string, string> { ["hostname"] = "host1", ["username"] = "u", ["password"] = "p" }, "dup-1");
            using var secondJob = MakeJob("ssh", new Dictionary<string, string> { ["hostname"] = "host1", ["username"] = "u", ["password"] = "p" }, "dup-1");
            await dupPlugin.Execute(firstJob);
            await dupPlugin.Execute(secondJob);
            TaskResponse? dupResp = JsonSerializer.Deserialize<TaskResponse>(dupMm.GetRecentOutput());
            Assert.IsNotNull(dupResp);
            Assert.AreEqual("error", dupResp.status);
            using (JsonDocument dupDoc = JsonDocument.Parse(dupResp.user_output))
            {
                StringAssert.Contains(dupDoc.RootElement.GetProperty("error").GetString(), "Session already exists");
            }

            // Stream data & error events forward as base64 InteractMessages
            session.RaiseData("welcome\n");
            session.RaiseError(new InvalidOperationException("stream-err"));
            Assert.AreEqual(2, mm.interactMessages.Count);
            Assert.AreEqual(InteractiveMessageType.Output, mm.interactMessages[0].message_type);
            Assert.AreEqual("welcome\n", Misc.Base64Decode(mm.interactMessages[0].data));
            Assert.AreEqual(InteractiveMessageType.Error, mm.interactMessages[1].message_type);
            StringAssert.Contains(Misc.Base64Decode(mm.interactMessages[1].data), "stream-err");

            // Input & control keys
            plugin.Interact(MakeCommandInteract("ssh-1", "id\n"));
            plugin.Interact(new InteractMessage { task_id = "ssh-1", message_type = InteractiveMessageType.CtrlC });
            plugin.Interact(new InteractMessage { task_id = "ssh-1", message_type = InteractiveMessageType.Escape });
            plugin.Interact(new InteractMessage { task_id = "ssh-1", message_type = InteractiveMessageType.Tab });
            CollectionAssert.AreEqual(new[] { "id\n" }, session.WrittenText);
            CollectionAssert.AreEqual(new byte[] { 0x03, 0x1B, 0x09 }, session.WrittenBytes);

            // Exit disposes session, emits Exit interactive message, and completes task; subsequent interact emits Exit
            plugin.Interact(new InteractMessage { task_id = "ssh-1", message_type = InteractiveMessageType.Exit });
            Assert.IsTrue(session.Disposed);
            Assert.AreEqual(InteractiveMessageType.Exit, mm.interactMessages[^1].message_type);
            StringAssert.Contains(DecodeLastInteract(mm), "Session exited.");
            TaskResponse? exitResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(exitResp);
            Assert.IsTrue(exitResp.completed);
            Assert.AreEqual("ssh-1", exitResp.task_id);

            plugin.Interact(MakeCommandInteract("ssh-1", "whoami\n"));
            Assert.AreEqual(InteractiveMessageType.Exit, mm.interactMessages[^1].message_type);
            StringAssert.Contains(DecodeLastInteract(mm), "Session exited.");
        }

        [TestMethod]
        public async Task SftpPlugin_ValidationAndInteractiveCommands_WorkEndToEnd()
        {
            // Arrange
            ConnectionInfo? capturedInfo = null;
            var session = new FakeSftpSession
            {
                Host = "files.corp.local",
                Username = "bob",
                WorkingDirectory = "/home/bob",
            };
            session.Directories["/home/bob"] = new[]
            {
                new SftpFileEntry("notes.txt", 42, new DateTime(2026, 1, 2, 3, 4, 5), false, false, true, true, false, true, false, false, true, false, false),
                new SftpFileEntry("docs", 0, new DateTime(2026, 1, 2, 3, 4, 5), false, true, true, true, true, true, false, true, true, false, true),
            };
            session.Files["/home/bob/notes.txt"] = Encoding.UTF8.GetBytes("top-secret-notes");

            var (interactive, _, mm) = CreateMockedSftpPlugin((ci, _) =>
            {
                capturedInfo = ci;
                return session;
            });

            // Malformed JSON and missing required params emit structured TaskResponse errors
            using var badJob = new ServerJob(new ServerTask { id = "sftp-bad", command = "sftp", parameters = "{bad" });
            await interactive.Execute(badJob);
            TaskResponse? badResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(badResp);
            Assert.AreEqual("error", badResp.status);
            Assert.IsTrue(badResp.completed);
            using (JsonDocument badDoc = JsonDocument.Parse(badResp.user_output))
            {
                Assert.AreEqual("invalid_arguments", badDoc.RootElement.GetProperty("code").GetString());
                StringAssert.Contains(badDoc.RootElement.GetProperty("error").GetString(), "Failed to parse parameters");
            }

            using var incomplete = MakeJob("sftp", new Dictionary<string, string> { ["hostname"] = "host-only" }, "sftp-inc");
            await interactive.Execute(incomplete);
            TaskResponse? incResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(incResp);
            Assert.AreEqual("error", incResp.status);
            Assert.IsTrue(incResp.completed);
            using (JsonDocument incDoc = JsonDocument.Parse(incResp.user_output))
            {
                Assert.AreEqual("invalid_arguments", incDoc.RootElement.GetProperty("code").GetString());
                StringAssert.Contains(incDoc.RootElement.GetProperty("error").GetString(), "Hostname and username are required");
            }

            // Connection failure emits structured TaskResponse error so task never hangs
            var (failingSftp, _, failingMm) = CreateMockedSftpPlugin((_, _) =>
                new FakeSftpSession { ConnectException = new SocketException((int)SocketError.ConnectionRefused) });
            using var failConn = MakeJob("sftp", new Dictionary<string, string>
            {
                ["hostname"] = "files.corp.local:2222",
                ["username"] = "bob",
                ["password"] = "pw",
            }, "sftp-fail");
            await failingSftp.Execute(failConn);
            TaskResponse? failResp = JsonSerializer.Deserialize<TaskResponse>(failingMm.GetRecentOutput());
            Assert.IsNotNull(failResp);
            Assert.AreEqual("error", failResp.status);
            Assert.IsTrue(failResp.completed);
            using (JsonDocument failDoc = JsonDocument.Parse(failResp.user_output))
            {
                Assert.AreEqual("sftp_error", failDoc.RootElement.GetProperty("code").GetString());
                Assert.IsFalse(string.IsNullOrEmpty(failDoc.RootElement.GetProperty("error").GetString()));
            }

            // Interact before connect
            interactive.Interact(MakeCommandInteract("sftp-1", "pwd"));
            StringAssert.Contains(DecodeLastInteract(mm), "Session is no longer valid");

            // Connect with custom port
            using var conn = MakeJob("sftp", new Dictionary<string, string>
            {
                ["hostname"] = "files.corp.local:2222",
                ["username"] = "bob",
                ["password"] = "pw",
            }, "sftp-1");
            await interactive.Execute(conn);
            Assert.IsNotNull(capturedInfo);
            Assert.AreEqual("files.corp.local", capturedInfo.Host);
            Assert.AreEqual(2222, capturedInfo.Port);
            StringAssert.Contains(DecodeLastInteract(mm), "Successfully initiated session bob@files.corp.local");

            // pwd
            interactive.Interact(MakeCommandInteract("sftp-1", "pwd"));
            StringAssert.Contains(DecodeLastInteract(mm), "/home/bob");

            // ls (checks permission formatting & entries)
            interactive.Interact(MakeCommandInteract("sftp-1", "ls"));
            string lsOut = DecodeLastInteract(mm);
            StringAssert.Contains(lsOut, "-rw-r--r--");
            StringAssert.Contains(lsOut, "notes.txt");
            StringAssert.Contains(lsOut, "drwxr-xr-x");
            StringAssert.Contains(lsOut, "docs");

            // cat
            interactive.Interact(MakeCommandInteract("sftp-1", "cat /home/bob/notes.txt"));
            StringAssert.Contains(DecodeLastInteract(mm), "top-secret-notes");

            // mkdir, cd, delete, help
            interactive.Interact(MakeCommandInteract("sftp-1", "mkdir /tmp/newdir"));
            CollectionAssert.Contains(session.CreatedDirectories, "/tmp/newdir");
            StringAssert.Contains(DecodeLastInteract(mm), "Successfully created directory");

            interactive.Interact(MakeCommandInteract("sftp-1", "cd /tmp/newdir"));
            Assert.AreEqual("/tmp/newdir", session.WorkingDirectory);
            StringAssert.Contains(DecodeLastInteract(mm), "/tmp/newdir");

            interactive.Interact(MakeCommandInteract("sftp-1", "delete /tmp/newdir"));
            CollectionAssert.Contains(session.DeletedPaths, "/tmp/newdir");
            StringAssert.Contains(DecodeLastInteract(mm), "Successfully deleted /tmp/newdir");

            interactive.Interact(MakeCommandInteract("sftp-1", "unknowncmd"));
            StringAssert.Contains(DecodeLastInteract(mm), "Available SFTP commands:");

            // bye disposes session, emits Exit interactive message, and completes the task
            interactive.Interact(MakeCommandInteract("sftp-1", "bye"));
            Assert.IsTrue(session.Disposed);
            Assert.AreEqual(InteractiveMessageType.Exit, mm.interactMessages[^1].message_type);
            StringAssert.Contains(DecodeLastInteract(mm), "Goodbye.");
            TaskResponse? exitResp = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(exitResp);
            Assert.IsTrue(exitResp.completed);
            Assert.AreEqual("sftp-1", exitResp.task_id);
        }

        [TestMethod]
        public async Task SftpPlugin_ChunkedDownloadAndUpload_TransferCompletePayload()
        {
            // Arrange — 10-byte file with 4-byte chunks -> 3 chunks (4, 4, 2)
            byte[] remoteBytes = Encoding.UTF8.GetBytes("0123456789");
            var session = new FakeSftpSession();
            session.Files["/data.bin"] = remoteBytes;
            session.Files["/empty.bin"] = Array.Empty<byte>();

            var (interactive, filePlugin, mm) = CreateMockedSftpPlugin((_, _) => session, chunkSize: 4);

            using var conn = MakeJob("sftp", new Dictionary<string, string>
            {
                ["hostname"] = "sftp.local",
                ["username"] = "alice",
                ["password"] = "pw",
            }, "sftp-xfer");
            await interactive.Execute(conn);

            // Empty file download succeeds with 1 empty chunk
            interactive.Interact(MakeCommandInteract("sftp-xfer", "get /empty.bin"));
            DownloadTaskResponse? initEmpty = JsonSerializer.Deserialize<DownloadTaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(initEmpty?.download);
            Assert.AreEqual(1, initEmpty.download.total_chunks);
            Assert.AreEqual("sftp.example.local", initEmpty.download.host);
            await filePlugin.HandleNextMessage(new ServerTaskingResponse
            {
                task_id = "sftp-xfer",
                status = "success",
                file_id = "file-dl-empty",
            });
            DownloadTaskResponse? emptyChunk = JsonSerializer.Deserialize<DownloadTaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(emptyChunk?.download);
            Assert.AreEqual(string.Empty, emptyChunk.download.chunk_data);
            Assert.AreEqual("sftp.example.local", emptyChunk.download.host);

            // Start chunked download
            interactive.Interact(MakeCommandInteract("sftp-xfer", "get /data.bin"));
            DownloadTaskResponse? initDownload = JsonSerializer.Deserialize<DownloadTaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(initDownload);
            Assert.AreEqual(3, initDownload.download.total_chunks);
            Assert.AreEqual("/data.bin", initDownload.download.full_path);

            using var reassembled = new MemoryStream();
            for (int i = 1; i <= 3; i++)
            {
                await filePlugin.HandleNextMessage(new ServerTaskingResponse
                {
                    task_id = "sftp-xfer",
                    status = "success",
                    file_id = "file-dl-1",
                });

                DownloadTaskResponse? chunkResp = JsonSerializer.Deserialize<DownloadTaskResponse>(mm.GetRecentOutput());
                Assert.IsNotNull(chunkResp);
                Assert.AreEqual(i, chunkResp.download.chunk_num);
                Assert.IsFalse(chunkResp.completed);
                if (i == 3)
                {
                    using JsonDocument dlDoc = JsonDocument.Parse(chunkResp.user_output);
                    Assert.AreEqual("download", dlDoc.RootElement.GetProperty("action").GetString());
                    Assert.AreEqual("/data.bin", dlDoc.RootElement.GetProperty("path").GetString());
                    Assert.AreEqual(3, dlDoc.RootElement.GetProperty("chunks").GetInt32());
                    Assert.IsTrue(dlDoc.RootElement.GetProperty("completed").GetBoolean());
                }
                byte[] chunkBytes = Convert.FromBase64String(chunkResp.download.chunk_data);
                reassembled.Write(chunkBytes, 0, chunkBytes.Length);
            }

            CollectionAssert.AreEqual(remoteBytes, reassembled.ToArray());

            // Start chunked upload (2 chunks: "HELLO" + "WORLD")
            interactive.Interact(MakeCommandInteract("sftp-xfer", "put file-up-1 /remote/out.txt"));
            UploadTaskResponse? initUpload = JsonSerializer.Deserialize<UploadTaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(initUpload);
            Assert.AreEqual("file-up-1", initUpload.upload.file_id);
            Assert.AreEqual(1, initUpload.upload.chunk_num);

            await filePlugin.HandleNextMessage(new ServerTaskingResponse
            {
                task_id = "sftp-xfer",
                total_chunks = 2,
                chunk_num = 1,
                chunk_data = Misc.Base64Encode("HELLO"),
            });
            UploadTaskResponse? afterChunk1 = JsonSerializer.Deserialize<UploadTaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(afterChunk1);
            Assert.IsFalse(afterChunk1.completed);
            Assert.AreEqual(2, afterChunk1.upload.chunk_num);

            await filePlugin.HandleNextMessage(new ServerTaskingResponse
            {
                task_id = "sftp-xfer",
                total_chunks = 2,
                chunk_num = 2,
                chunk_data = Misc.Base64Encode("WORLD"),
            });
            UploadTaskResponse? afterChunk2 = JsonSerializer.Deserialize<UploadTaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(afterChunk2);
            Assert.IsFalse(afterChunk2.completed);
            using (JsonDocument ulDoc = JsonDocument.Parse(afterChunk2.user_output))
            {
                Assert.AreEqual("upload", ulDoc.RootElement.GetProperty("action").GetString());
                Assert.AreEqual("/remote/out.txt", ulDoc.RootElement.GetProperty("path").GetString());
                Assert.AreEqual("file-up-1", ulDoc.RootElement.GetProperty("file_id").GetString());
                Assert.AreEqual(2, ulDoc.RootElement.GetProperty("chunks").GetInt32());
                Assert.IsTrue(ulDoc.RootElement.GetProperty("completed").GetBoolean());
            }
            Assert.AreEqual("HELLOWORLD", Encoding.UTF8.GetString(session.UploadedStreams["/remote/out.txt"].ToArray()));

            // Session remains active after completed transfers
            interactive.Interact(MakeCommandInteract("sftp-xfer", "pwd"));
            StringAssert.Contains(DecodeLastInteract(mm), "/home/alice");
        }
    }
}
