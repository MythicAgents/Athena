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
        public async Task Execute_LocalFullPath_ReturnsDownloadMetadataWithFullPath()
        {
            // Arrange
            var (plugin, mm, _) = CreateHarness();
            string fullPath = Path.Combine(Path.GetTempPath(), $"athena_dl_{Guid.NewGuid():N}.txt");
            Utilities.CreateTemporaryFileWithText(fullPath, 64 * 1024);

            try
            {
                using var job = MakeDownloadJob(new Dictionary<string, string>
                {
                    ["host"] = Dns.GetHostName(),
                    ["path"] = fullPath,
                });

                // Act
                await plugin.Execute(job);
                DownloadTaskResponse? response = JsonSerializer.Deserialize<DownloadTaskResponse>(mm.GetRecentOutput());

                // Assert
                Assert.IsNotNull(response);
                Assert.AreEqual("processed", response.status);
                Assert.IsFalse(response.completed);
                Assert.IsNotNull(response.download);
                Assert.AreEqual(fullPath, response.download.full_path);
                Assert.AreEqual(1, response.download.total_chunks);

                using JsonDocument doc = JsonDocument.Parse(response.user_output);
                JsonElement root = doc.RootElement;
                Assert.AreEqual(fullPath, root.GetProperty("path").GetString());
                Assert.AreEqual(Dns.GetHostName(), root.GetProperty("host").GetString());
                Assert.AreEqual(1, root.GetProperty("total_chunks").GetInt32());
                Assert.AreEqual(0, root.GetProperty("chunk_num").GetInt32());
                Assert.AreEqual("started", root.GetProperty("status").GetString());
                Assert.IsFalse(root.TryGetProperty("file_id", out _));
            }
            finally
            {
                // Release stream handle if still open
                await plugin.HandleNextMessage(new ServerTaskingResponse { task_id = "123", status = "failed" });
                if (File.Exists(fullPath))
                {
                    File.Delete(fullPath);
                }
            }
        }

        [TestMethod]
        public async Task Execute_RelativePath_ResolvesAgainstCurrentDirectory()
        {
            // Arrange
            var (plugin, mm, _) = CreateHarness();
            string tempDir = Path.Combine(Path.GetTempPath(), $"athena_dl_rel_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string fileName = "relative_sample.txt";
            string fullPath = Path.Combine(tempDir, fileName);
            Utilities.CreateTemporaryFileWithText(fullPath, 16 * 1024);
            string originalCwd = Directory.GetCurrentDirectory();

            try
            {
                Directory.SetCurrentDirectory(tempDir);
                using var job = MakeDownloadJob(new Dictionary<string, string>
                {
                    ["host"] = Dns.GetHostName(),
                    ["path"] = fileName,
                });

                // Act
                await plugin.Execute(job);
                DownloadTaskResponse? response = JsonSerializer.Deserialize<DownloadTaskResponse>(mm.GetRecentOutput());

                // Assert
                Assert.IsNotNull(response);
                Assert.AreEqual("processed", response.status);
                Assert.IsNotNull(response.download);
                Assert.AreEqual(fileName, response.download.full_path);

                using JsonDocument doc = JsonDocument.Parse(response.user_output);
                Assert.AreEqual(fileName, doc.RootElement.GetProperty("path").GetString());
                Assert.AreEqual("started", doc.RootElement.GetProperty("status").GetString());
            }
            finally
            {
                await plugin.HandleNextMessage(new ServerTaskingResponse { task_id = "123", status = "failed" });
                Directory.SetCurrentDirectory(originalCwd);
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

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

                    using JsonDocument progressDoc = JsonDocument.Parse(lastResponse.user_output);
                    JsonElement progressRoot = progressDoc.RootElement;
                    Assert.AreEqual("file-abc", progressRoot.GetProperty("file_id").GetString());
                    Assert.AreEqual(chunkIndex, progressRoot.GetProperty("chunk_num").GetInt32());
                    Assert.AreEqual(init.download.total_chunks, progressRoot.GetProperty("total_chunks").GetInt32());

                    reassembled.AddRange(Misc.Base64DecodeToByteArray(lastResponse.download.chunk_data));

                    if (chunkIndex < init.download.total_chunks)
                    {
                        Assert.IsFalse(lastResponse.completed);
                        Assert.AreEqual("in_progress", progressRoot.GetProperty("status").GetString());
                    }
                    else
                    {
                        Assert.AreEqual("completed", progressRoot.GetProperty("status").GetString());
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
        public async Task SingleChunkDownload_ReassemblesExactFileBytesAndCompletes()
        {
            // Arrange
            const int fileSize = 32 * 1024;
            var (plugin, mm, _) = CreateHarness(chunkSize: fileSize);
            string filePath = Path.Combine(Path.GetTempPath(), $"athena_dl_single_{Guid.NewGuid():N}.txt");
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
                Assert.AreEqual(1, init.download.total_chunks);

                await plugin.HandleNextMessage(new ServerTaskingResponse
                {
                    task_id = "123",
                    file_id = "file-single",
                    total_chunks = 1,
                    chunk_num = 1,
                    status = "success",
                });

                DownloadTaskResponse? chunk = JsonSerializer.Deserialize<DownloadTaskResponse>(mm.GetRecentOutput());

                // Assert
                Assert.IsNotNull(chunk?.download);
                Assert.IsTrue(chunk.completed);
                byte[] decoded = Misc.Base64DecodeToByteArray(chunk.download.chunk_data);
                Assert.AreEqual(fileSize, decoded.Length);
                Assert.AreEqual(ComputeSha256Hex(filePath), ComputeSha256Hex(decoded));

                using JsonDocument doc = JsonDocument.Parse(chunk.user_output);
                Assert.AreEqual("file-single", doc.RootElement.GetProperty("file_id").GetString());
                Assert.AreEqual("completed", doc.RootElement.GetProperty("status").GetString());
                Assert.AreEqual(1, doc.RootElement.GetProperty("chunk_num").GetInt32());
                Assert.AreEqual(1, doc.RootElement.GetProperty("total_chunks").GetInt32());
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
        public async Task HandleNextMessage_CancelledJob_ReportsCancelledAndReleasesFile()
        {
            // Arrange
            var (plugin, mm, _) = CreateHarness();
            string filePath = Path.Combine(Path.GetTempPath(), $"athena_dl_cancel_{Guid.NewGuid():N}.txt");
            Utilities.CreateTemporaryFileWithText(filePath, 4096);

            try
            {
                using var job = MakeDownloadJob(new Dictionary<string, string>
                {
                    ["host"] = Dns.GetHostName(),
                    ["path"] = filePath,
                });
                await plugin.Execute(job);
                job.cancellationtokensource.Cancel();

                // Act
                await plugin.HandleNextMessage(new ServerTaskingResponse
                {
                    task_id = "123",
                    file_id = "file-cancel",
                    status = "success",
                });

                TaskResponse? cancelResponse = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

                // Assert
                Assert.IsNotNull(cancelResponse);
                Assert.AreEqual("error", cancelResponse.status);
                Assert.IsTrue(cancelResponse.completed);
                using JsonDocument doc = JsonDocument.Parse(cancelResponse.user_output);
                Assert.AreEqual("cancelled", doc.RootElement.GetProperty("status").GetString());
                Assert.AreEqual(filePath, doc.RootElement.GetProperty("path").GetString());
                Assert.AreEqual(0, doc.RootElement.GetProperty("chunk_num").GetInt32());
                Assert.AreEqual(1, doc.RootElement.GetProperty("total_chunks").GetInt32());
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
        public async Task Execute_NonExistentFile_ReturnsError()
        {
            // Arrange
            var (plugin, mm, _) = CreateHarness();
            string missingPath = Path.Combine(Path.GetTempPath(), $"athena_missing_{Guid.NewGuid():N}.txt");
            using var job = MakeDownloadJob(new Dictionary<string, string>
            {
                ["path"] = missingPath,
            });

            // Act
            await plugin.Execute(job);
            TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(response);
            Assert.AreEqual("error", response.status);
            Assert.IsTrue(response.completed);
            using JsonDocument doc = JsonDocument.Parse(response.user_output);
            StringAssert.Contains(doc.RootElement.GetProperty("error").GetString(), "File doesn't exist:");
            Assert.AreEqual("not_found", doc.RootElement.GetProperty("code").GetString());
        }

        [TestMethod]
        public async Task HandleNextMessage_UnknownJobId_ReportsError()
        {
            // Arrange
            var (plugin, mm, _) = CreateHarness();

            // Act
            await plugin.HandleNextMessage(new ServerTaskingResponse
            {
                task_id = "does-not-exist",
                status = "success",
            });

            TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(response);
            Assert.AreEqual("error", response.status);
            Assert.IsTrue(response.completed);
            using JsonDocument doc = JsonDocument.Parse(response.user_output);
            Assert.AreEqual("Failed to get download job.", doc.RootElement.GetProperty("error").GetString());
            Assert.AreEqual("not_found", doc.RootElement.GetProperty("code").GetString());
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
    }
}
