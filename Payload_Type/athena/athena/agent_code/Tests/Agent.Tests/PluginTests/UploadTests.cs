using System.Security.Cryptography;
using System.Text.Json;
using Agent.Utilities;

namespace Agent.Tests.PluginTests
{
    [TestClass]
    public sealed class UploadTests
    {
        private static (IFilePlugin Plugin, TestMessageManager MessageManager, TestAgentConfig Config) CreateHarness(int chunkSize = 512000)
        {
            var mm = new TestMessageManager();
            var config = new TestAgentConfig { chunk_size = chunkSize };
            IPlugin? loaded = new PluginLoader(mm, config).LoadPluginFromDisk("upload");
            Assert.IsNotNull(loaded, "Failed to load upload plugin.");
            return ((IFilePlugin)loaded, mm, config);
        }

        private static ServerJob MakeUploadJob(object parameters, string taskId = "123")
        {
            return new ServerJob(new ServerTask
            {
                id = taskId,
                command = "upload",
                token = 0,
                parameters = JsonSerializer.Serialize(parameters),
            });
        }

        private static string ComputeSha256Hex(string filePath) =>
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(filePath)));

        private static string ReadChunkBase64(string path, int chunkNumber, int chunkSize)
        {
            long offset = (long)chunkSize * (chunkNumber - 1);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read);
            int toRead = (int)Math.Min(chunkSize, stream.Length - offset);
            byte[] buffer = new byte[toRead];
            stream.Seek(offset, SeekOrigin.Begin);
            stream.ReadExactly(buffer);
            return Misc.Base64Encode(buffer);
        }

        [TestMethod]
        public async Task Execute_LocalFullPath_RequestsFirstChunkWithFullPath()
        {
            // Arrange
            var (plugin, mm, _) = CreateHarness();
            string tempDir = Path.Combine(Path.GetTempPath(), $"athena_ul_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string fileName = "target.txt";
            string expectedPath = Path.Combine(tempDir, fileName);

            try
            {
                using var job = MakeUploadJob(new Dictionary<string, string>
                {
                    ["path"] = tempDir,
                    ["filename"] = fileName,
                    ["file"] = "file-id-1",
                });

                // Act
                await plugin.Execute(job);
                UploadTaskResponse? response = JsonSerializer.Deserialize<UploadTaskResponse>(mm.GetRecentOutput());

                // Assert
                Assert.IsNotNull(response?.upload);
                Assert.AreEqual(expectedPath, response.upload.full_path);
                Assert.AreEqual(1, response.upload.chunk_num);
                Assert.AreEqual("file-id-1", response.upload.file_id);
            }
            finally
            {
                // Ensure stream handle is closed before deleting directory
                await plugin.HandleNextMessage(new ServerTaskingResponse { task_id = "123", total_chunks = 0 });
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        [TestMethod]
        public async Task Execute_EmptyPath_ResolvesAgainstCurrentDirectory()
        {
            // Arrange
            var (plugin, mm, _) = CreateHarness();
            string tempDir = Path.Combine(Path.GetTempPath(), $"athena_ul_rel_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string originalCwd = Directory.GetCurrentDirectory();

            try
            {
                Directory.SetCurrentDirectory(tempDir);
                using var job = MakeUploadJob(new Dictionary<string, string>
                {
                    ["path"] = string.Empty,
                    ["filename"] = "myfile.txt",
                    ["file"] = "file-id-rel",
                });

                // Act
                await plugin.Execute(job);
                UploadTaskResponse? response = JsonSerializer.Deserialize<UploadTaskResponse>(mm.GetRecentOutput());

                // Assert
                Assert.IsNotNull(response?.upload);
                Assert.AreEqual(Path.Combine(Directory.GetCurrentDirectory(), "myfile.txt"), response.upload.full_path);
            }
            finally
            {
                await plugin.HandleNextMessage(new ServerTaskingResponse { task_id = "123", total_chunks = 0 });
                Directory.SetCurrentDirectory(originalCwd);
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        [TestMethod]
        public async Task SingleChunkUpload_WritesExactContentAndMarksCompleted()
        {
            // Arrange
            const int chunkSize = 32 * 1024;
            var (plugin, mm, _) = CreateHarness(chunkSize);
            string tempDir = Path.Combine(Path.GetTempPath(), $"athena_ul_single_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string sourcePath = Path.Combine(tempDir, "source.txt");
            string destPath = Path.Combine(tempDir, "uploaded.txt");
            Utilities.CreateTemporaryFileWithText(sourcePath, 16 * 1024);

            try
            {
                using var job = MakeUploadJob(new Dictionary<string, string>
                {
                    ["path"] = tempDir,
                    ["filename"] = "uploaded.txt",
                    ["file"] = "file-single",
                });

                // Act
                await plugin.Execute(job);
                await plugin.HandleNextMessage(new ServerTaskingResponse
                {
                    task_id = "123",
                    file_id = "file-single",
                    total_chunks = 1,
                    chunk_num = 1,
                    chunk_data = ReadChunkBase64(sourcePath, 1, chunkSize),
                });

                UploadTaskResponse? final = JsonSerializer.Deserialize<UploadTaskResponse>(mm.GetRecentOutput());

                // Assert
                Assert.IsNotNull(final?.upload);
                Assert.IsTrue(final.completed);
                Assert.AreEqual(destPath, final.upload.full_path);
                Assert.AreEqual(ComputeSha256Hex(sourcePath), ComputeSha256Hex(destPath));
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        [TestMethod]
        public async Task MultiChunkUpload_WritesAllChunksInOrderAndMatchesSourceHash()
        {
            // Arrange
            const int chunkSize = 16 * 1024;
            const int totalSize = (chunkSize * 3) + 1000;
            const int totalChunks = 4;

            var (plugin, mm, _) = CreateHarness(chunkSize);
            string tempDir = Path.Combine(Path.GetTempPath(), $"athena_ul_multi_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string sourcePath = Path.Combine(tempDir, "source.bin");
            string destPath = Path.Combine(tempDir, "dest.bin");
            Utilities.CreateTemporaryFileWithText(sourcePath, totalSize);

            try
            {
                using var job = MakeUploadJob(new Dictionary<string, string>
                {
                    ["path"] = tempDir,
                    ["filename"] = "dest.bin",
                    ["file"] = "file-multi",
                });

                // Act
                await plugin.Execute(job);
                UploadTaskResponse? init = JsonSerializer.Deserialize<UploadTaskResponse>(mm.GetRecentOutput());
                Assert.IsNotNull(init?.upload);
                Assert.AreEqual(destPath, init.upload.full_path);

                UploadTaskResponse? last = null;
                for (int chunk = 1; chunk <= totalChunks; chunk++)
                {
                    await plugin.HandleNextMessage(new ServerTaskingResponse
                    {
                        task_id = "123",
                        file_id = "file-multi",
                        total_chunks = totalChunks,
                        chunk_num = chunk,
                        chunk_data = ReadChunkBase64(sourcePath, chunk, chunkSize),
                    });

                    last = JsonSerializer.Deserialize<UploadTaskResponse>(mm.GetRecentOutput());
                    Assert.IsNotNull(last);
                    if (chunk < totalChunks)
                    {
                        Assert.IsFalse(last.completed);
                        Assert.AreEqual(chunk + 1, last.upload.chunk_num);
                    }
                }

                // Assert
                Assert.IsNotNull(last);
                Assert.IsTrue(last.completed);
                Assert.AreEqual(totalSize, new FileInfo(destPath).Length);
                Assert.AreEqual(ComputeSha256Hex(sourcePath), ComputeSha256Hex(destPath));
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }

        [TestMethod]
        public async Task Execute_NonExistentDirectoryOrMissingFilename_ReturnsError()
        {
            // Arrange
            var (plugin, mm, _) = CreateHarness();
            string missingDir = Path.Combine(Path.GetTempPath(), $"athena_missing_dir_{Guid.NewGuid():N}");

            using var missingDirJob = MakeUploadJob(new Dictionary<string, string>
            {
                ["path"] = missingDir,
                ["filename"] = "a.txt",
            }, taskId: "err-1");
            using var missingFileJob = MakeUploadJob(new Dictionary<string, string>
            {
                ["path"] = Path.GetTempPath(),
            }, taskId: "err-2");

            // Act
            await plugin.Execute(missingDirJob);
            TaskResponse? res1 = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            await plugin.Execute(missingFileJob);
            TaskResponse? res2 = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(res1);
            Assert.AreEqual("error", res1.status);
            StringAssert.Contains(res1.user_output, "Directory doesn't exist");

            Assert.IsNotNull(res2);
            Assert.AreEqual("error", res2.status);
            Assert.AreEqual("No filename specified", res2.user_output);
        }

        [TestMethod]
        public async Task HandleNextMessage_EmptyChunkOrUnknownJob_ReturnsError()
        {
            // Arrange
            var (plugin, mm, _) = CreateHarness();
            string tempDir = Path.Combine(Path.GetTempPath(), $"athena_ul_err_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            try
            {
                // Unknown job
                await plugin.HandleNextMessage(new ServerTaskingResponse { task_id = "missing", total_chunks = 1, chunk_num = 1 });
                TaskResponse? unknownRes = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
                Assert.IsNotNull(unknownRes);
                Assert.AreEqual("error", unknownRes.status);
                Assert.AreEqual("Failed to get job", unknownRes.user_output);

                // Empty chunk data on active job
                using var job = MakeUploadJob(new Dictionary<string, string>
                {
                    ["path"] = tempDir,
                    ["filename"] = "empty_chunk.txt",
                    ["file"] = "f-err",
                });
                await plugin.Execute(job);
                await plugin.HandleNextMessage(new ServerTaskingResponse
                {
                    task_id = "123",
                    total_chunks = 1,
                    chunk_num = 1,
                    chunk_data = string.Empty,
                });

                TaskResponse? emptyChunkRes = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
                Assert.IsNotNull(emptyChunkRes);
                Assert.AreEqual("error", emptyChunkRes.status);
                Assert.AreEqual("chunk data was empty.", emptyChunkRes.user_output);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
        }
    }
}
