using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Agent.Utilities;

namespace Agent.Tests.PluginTests
{
    [TestClass]
    public sealed class DownloadTests
    {
        private static (IFilePlugin Plugin, TestMessageManager MessageManager, TestAgentConfig Config) CreateHarness(int chunkSize = 512000)
        {
            var mm = new TestMessageManager();
            var config = new TestAgentConfig { chunk_size = chunkSize };
            IPlugin? loaded = new PluginLoader(mm, config).LoadPluginFromDisk("download");
            Assert.IsNotNull(loaded, "Failed to load download plugin.");
            return ((IFilePlugin)loaded, mm, config);
        }

        private static ServerJob MakeDownloadJob(object parameters, string taskId = "123")
        {
            return new ServerJob(new ServerTask
            {
                id = taskId,
                command = "download",
                token = 0,
                parameters = JsonSerializer.Serialize(parameters),
            });
        }

        private static string ComputeSha256Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
        private static string ComputeSha256Hex(string filePath) => ComputeSha256Hex(File.ReadAllBytes(filePath));

        [TestMethod]
        public async Task MultiChunkDownload_ReassemblesExactFileBytesAndCompletesOnFinalChunk()
        {
            // Arrange
            const int chunkSize = 16 * 1024;
            const int fileSize = (chunkSize * 3) + 123;
            var (plugin, mm, _) = CreateHarness(chunkSize);
            string filePath = Path.Combine(Path.GetTempPath(), $"athena_dl_multi_{Guid.NewGuid():N}.txt");
            Utilities.CreateTemporaryFileWithText(filePath, fileSize);

            try
            {
                using var job = MakeDownloadJob(new Dictionary<string, string>
                {
                    ["host"] = Dns.GetHostName(),
                    ["path"] = filePath,
                });

                // Act
                await plugin.Execute(job);
                DownloadTaskResponse? init = JsonSerializer.Deserialize<DownloadTaskResponse>(mm.GetRecentOutput());
                Assert.IsNotNull(init?.download);
                Assert.AreEqual(4, init.download.total_chunks);

                var reassembled = new List<byte>(fileSize);
                DownloadTaskResponse? lastResponse = null;

                for (int chunkIndex = 1; chunkIndex <= init.download.total_chunks; chunkIndex++)
                {
                    await plugin.HandleNextMessage(new ServerTaskingResponse
                    {
                        task_id = "123",
                        file_id = "file-abc",
                        total_chunks = init.download.total_chunks,
                        chunk_num = chunkIndex,
                        status = "success",
                    });

                    lastResponse = JsonSerializer.Deserialize<DownloadTaskResponse>(mm.GetRecentOutput());
                    Assert.IsNotNull(lastResponse?.download);
                    Assert.AreEqual(chunkIndex, lastResponse.download.chunk_num);
                    Assert.AreEqual("file-abc", lastResponse.download.file_id);
                    Assert.IsFalse(string.IsNullOrEmpty(lastResponse.download.chunk_data));

                    reassembled.AddRange(Misc.Base64DecodeToByteArray(lastResponse.download.chunk_data));

                    if (chunkIndex < init.download.total_chunks)
                    {
                        Assert.IsFalse(lastResponse.completed);
                        Assert.AreEqual(string.Empty, lastResponse.user_output);
                        StringAssert.Contains(lastResponse.status, "%");
                    }
                    else
                    {
                        using JsonDocument progressDoc = JsonDocument.Parse(lastResponse.user_output);
                        JsonElement progressRoot = progressDoc.RootElement;
                        Assert.AreEqual("file-abc", progressRoot.GetProperty("file_id").GetString());
                        Assert.AreEqual(chunkIndex, progressRoot.GetProperty("chunk_num").GetInt32());
                        Assert.AreEqual(init.download.total_chunks, progressRoot.GetProperty("total_chunks").GetInt32());
                        Assert.AreEqual("completed", progressRoot.GetProperty("status").GetString());
                        Assert.AreEqual((long)fileSize, progressRoot.GetProperty("bytes_read").GetInt64());
                        Assert.AreEqual(ComputeSha256Hex(filePath).ToLowerInvariant(), progressRoot.GetProperty("sha256").GetString());
                    }
                }

                // Assert
                Assert.IsNotNull(lastResponse);
                Assert.IsTrue(lastResponse.completed);
                Assert.AreEqual(fileSize, reassembled.Count);
                Assert.AreEqual(ComputeSha256Hex(filePath), ComputeSha256Hex(reassembled.ToArray()));
            }
            finally
            {
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                }
            }
        }

        [TestMethod]
        public async Task HandleNextMessage_ServerErrorStatus_ReportsErrorAndCleansUpJob()
        {
            // Arrange
            var (plugin, mm, _) = CreateHarness();
            string filePath = Path.Combine(Path.GetTempPath(), $"athena_dl_err_{Guid.NewGuid():N}.txt");
            Utilities.CreateTemporaryFileWithText(filePath, 1024);

            try
            {
                using var job = MakeDownloadJob(new Dictionary<string, string>
                {
                    ["host"] = Dns.GetHostName(),
                    ["path"] = filePath,
                });
                await plugin.Execute(job);

                // Act
                await plugin.HandleNextMessage(new ServerTaskingResponse
                {
                    task_id = "123",
                    file_id = "file-err",
                    status = "failed",
                });

                TaskResponse? errorResponse = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

                // Assert
                Assert.IsNotNull(errorResponse);
                Assert.AreEqual("error", errorResponse.status);
                Assert.IsTrue(errorResponse.completed);
                using JsonDocument doc = JsonDocument.Parse(errorResponse.user_output);
                Assert.AreEqual("An error occurred while communicating with the server.", doc.RootElement.GetProperty("error").GetString());
                Assert.AreEqual("server_error", doc.RootElement.GetProperty("code").GetString());
            }
            finally
            {
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                }
            }
        }

        [TestMethod]
        public void DownloadArgs_UncPathConstruction_CombinesHostPathAndOptionalFile()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.Inconclusive("UNC backslash path formatting applies to Windows.");
                return;
            }

            // Arrange — use a deterministic nonexistent UNC path so validation tests path construction
            // without requiring elevated access to an administrative share like \\127.0.0.1\C$.
            var pathOnly = new DownloadArgs
            {
                host = "fileserver.local",
                path = @"share\folder\missing.txt",
            };
            var pathWithFile = new DownloadArgs
            {
                host = "fileserver.local",
                path = @"share\folder",
                file = "missing.txt",
            };

            // Act
            bool valid1 = pathOnly.Validate(out string msg1);
            bool valid2 = pathWithFile.Validate(out string msg2);

            // Assert
            Assert.IsFalse(valid1);
            Assert.AreEqual(@"\\fileserver.local\share\folder\missing.txt", pathOnly.path);
            StringAssert.Contains(msg1, @"\\fileserver.local\share\folder\missing.txt");

            Assert.IsFalse(valid2);
            Assert.AreEqual(@"\\fileserver.local\share\folder\missing.txt", pathWithFile.path);
            StringAssert.Contains(msg2, @"\\fileserver.local\share\folder\missing.txt");
        }

        [TestMethod]
        public async Task CancellationToken_ImmediatelyClosesFileStreamBeforeNextServerMessage()
        {
            // Arrange
            var (plugin, mm, _) = CreateHarness(chunkSize: 1024);
            string filePath = Path.Combine(Path.GetTempPath(), $"athena_dl_lock_{Guid.NewGuid():N}.txt");
            Utilities.CreateTemporaryFileWithText(filePath, 4096);

            try
            {
                using var job = MakeDownloadJob(new Dictionary<string, string> { ["path"] = filePath }, taskId: "dl-kill");
                await plugin.Execute(job);

                // Act — cancel job without invoking HandleNextMessage first
                job.cancellationtokensource.Cancel();

                // Assert — file handle must already be released so exclusive open/delete succeeds immediately
                File.Delete(filePath);
                Assert.IsFalse(File.Exists(filePath));

                // Subsequent HandleNextMessage still reports structured cancellation including file_id
                await plugin.HandleNextMessage(new ServerTaskingResponse
                {
                    task_id = "dl-kill",
                    file_id = "file-kill-1",
                    status = "success",
                });
                TaskResponse? cancelResponse = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
                Assert.IsNotNull(cancelResponse);
                Assert.IsTrue(cancelResponse.completed);
                using JsonDocument doc = JsonDocument.Parse(cancelResponse.user_output);
                Assert.AreEqual("cancelled", doc.RootElement.GetProperty("status").GetString());
                Assert.AreEqual("file-kill-1", doc.RootElement.GetProperty("file_id").GetString());
            }
            finally
            {
                if (File.Exists(filePath))
                {
                    File.Delete(filePath);
                }
            }
        }
    }
}
