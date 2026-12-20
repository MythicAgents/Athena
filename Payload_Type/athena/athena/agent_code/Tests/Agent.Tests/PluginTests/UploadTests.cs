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

                using JsonDocument doc = JsonDocument.Parse(last.user_output);
                JsonElement root = doc.RootElement;
                Assert.AreEqual(destPath, root.GetProperty("path").GetString());
                Assert.IsFalse(string.IsNullOrWhiteSpace(root.GetProperty("host").GetString()));
                Assert.AreEqual("file-multi", root.GetProperty("file_id").GetString());
                Assert.AreEqual((long)totalSize, root.GetProperty("bytes_written").GetInt64());
                Assert.IsTrue(root.GetProperty("uploaded").GetBoolean());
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
        public async Task MultiChunkUpload_DuplicateChunkIsIdempotentAndOutOfOrderFailsWithoutCorruptingExistingFile()
        {
            // Arrange
            const int chunkSize = 1024;
            const int totalSize = (chunkSize * 2) + 250;
            var (plugin, mm, _) = CreateHarness(chunkSize);
            string tempDir = Path.Combine(Path.GetTempPath(), $"athena_ul_dup_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string sourcePath = Path.Combine(tempDir, "source.bin");
            string destPath = Path.Combine(tempDir, "dest.bin");
            Utilities.CreateTemporaryFileWithText(sourcePath, totalSize);
            File.WriteAllText(destPath, "original-content");

            try
            {
                using var job = MakeUploadJob(new Dictionary<string, string>
                {
                    ["path"] = tempDir,
                    ["filename"] = "dest.bin",
                    ["file"] = "file-dup",
                }, taskId: "ul-dup");

                // Act — send chunk 1, then duplicate chunk 1, then chunks 2 & 3
                await plugin.Execute(job);
                string c1 = ReadChunkBase64(sourcePath, 1, chunkSize);
                string c2 = ReadChunkBase64(sourcePath, 2, chunkSize);
                string c3 = ReadChunkBase64(sourcePath, 3, chunkSize);

                await plugin.HandleNextMessage(new ServerTaskingResponse { task_id = "ul-dup", total_chunks = 3, chunk_num = 1, chunk_data = c1 });
                // Destination still untouched until completion!
                Assert.AreEqual("original-content", File.ReadAllText(destPath));

                // Retransmitted chunk 1 must NOT be written again
                await plugin.HandleNextMessage(new ServerTaskingResponse { task_id = "ul-dup", total_chunks = 3, chunk_num = 1, chunk_data = c1 });
                UploadTaskResponse? afterDup = JsonSerializer.Deserialize<UploadTaskResponse>(mm.GetRecentOutput());
                Assert.IsNotNull(afterDup?.upload);
                Assert.AreEqual(2, afterDup.upload.chunk_num);

                await plugin.HandleNextMessage(new ServerTaskingResponse { task_id = "ul-dup", total_chunks = 3, chunk_num = 2, chunk_data = c2 });
                await plugin.HandleNextMessage(new ServerTaskingResponse { task_id = "ul-dup", total_chunks = 3, chunk_num = 3, chunk_data = c3 });

                string finalRaw = mm.GetRecentOutput();
                UploadTaskResponse? final = JsonSerializer.Deserialize<UploadTaskResponse>(finalRaw);

                // Assert — exact byte match and SHA-256 reported, and no leftover temp files
                Assert.IsNotNull(final);
                Assert.IsTrue(final.completed);
                Assert.AreEqual(ComputeSha256Hex(sourcePath), ComputeSha256Hex(destPath));
                using (JsonDocument doc = JsonDocument.Parse(final.user_output))
                {
                    Assert.AreEqual(ComputeSha256Hex(sourcePath).ToLowerInvariant(), doc.RootElement.GetProperty("sha256").GetString());
                }
                Assert.AreEqual(2, Directory.GetFiles(tempDir).Length); // source.bin + dest.bin only

                // Out-of-order chunk on a second upload fails cleanly and preserves existing dest.bin
                using var oooJob = MakeUploadJob(new Dictionary<string, string>
                {
                    ["path"] = tempDir,
                    ["filename"] = "dest.bin",
                    ["file"] = "file-ooo",
                }, taskId: "ul-ooo");
                await plugin.Execute(oooJob);
                await plugin.HandleNextMessage(new ServerTaskingResponse { task_id = "ul-ooo", total_chunks = 3, chunk_num = 2, chunk_data = c2 });
                TaskResponse? oooErr = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
                Assert.IsNotNull(oooErr);
                Assert.AreEqual("error", oooErr.status);
                using (JsonDocument oooDoc = JsonDocument.Parse(oooErr.user_output))
                {
                    Assert.AreEqual("unexpected_chunk", oooDoc.RootElement.GetProperty("code").GetString());
                }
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
    }
}
