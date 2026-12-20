using System.IO.Compression;
using System.Text.Json;
using Agent.Utilities;

namespace Agent.Tests.PluginTests
{
    [TestClass]
    public sealed class ZipTests
    {
        private static (IPlugin Plugin, TestMessageManager MessageManager) LoadPlugin(string name, int chunkSize = 512000)
        {
            var mm = new TestMessageManager();
            var config = new TestAgentConfig { chunk_size = chunkSize };
            IPlugin? plugin = new PluginLoader(mm, config).LoadPluginFromDisk(name);
            Assert.IsNotNull(plugin, $"Failed to load {name} plugin.");
            return (plugin, mm);
        }

        private static ServerJob MakeJob(string command, object parameters, string taskId = "1")
        {
            return new ServerJob(new ServerTask
            {
                id = taskId,
                command = command,
                parameters = JsonSerializer.Serialize(parameters),
            });
        }

        [TestMethod]
        public async Task Zip_ExistingFolder_CreatesValidArchiveContainingAllFiles()
        {
            // Arrange
            var (zipPlugin, mm) = LoadPlugin("zip");
            string sourcePath = Utilities.CreateTempDirectoryWithFiles(fileCount: 4);
            string destinationPath = Path.Combine(Path.GetTempPath(), $"athena_zip_{Guid.NewGuid():N}.zip");

            try
            {
                using var job = MakeJob("zip", new Dictionary<string, string>
                {
                    ["source"] = sourcePath,
                    ["destination"] = destinationPath,
                });

                // Act
                await zipPlugin.Execute(job);
                TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

                // Assert
                Assert.IsNotNull(response);
                Assert.IsTrue(response.completed);
                Assert.IsTrue(File.Exists(destinationPath));

                using JsonDocument doc = JsonDocument.Parse(response.user_output);
                Assert.AreEqual(sourcePath, doc.RootElement.GetProperty("source").GetString());
                Assert.AreEqual(destinationPath, doc.RootElement.GetProperty("destination").GetString());
                Assert.IsTrue(doc.RootElement.GetProperty("created").GetBoolean());

                using ZipArchive archive = ZipFile.OpenRead(destinationPath);
                string[] entryNames = archive.Entries.Select(e => e.Name).OrderBy(n => n).ToArray();
                CollectionAssert.AreEqual(
                    new[] { "RandomFile_1.txt", "RandomFile_2.txt", "RandomFile_3.txt", "RandomFile_4.txt" },
                    entryNames);
            }
            finally
            {
                if (File.Exists(destinationPath))
                {
                    File.Delete(destinationPath);
                }

                if (Directory.Exists(sourcePath))
                {
                    Directory.Delete(sourcePath, recursive: true);
                }
            }
        }

        [TestMethod]
        public async Task ZipDownload_InMemory_StreamsValidZipArchiveAndCompletes()
        {
            // Arrange
            var (plugin, mm) = LoadPlugin("zip-download", chunkSize: 512);
            var zipDownload = (IFilePlugin)plugin;
            string sourcePath = Utilities.CreateTempDirectoryWithFiles(fileCount: 3);

            try
            {
                using var job = MakeJob("zip-download", new Dictionary<string, object>
                {
                    ["source"] = sourcePath,
                    ["write"] = false,
                });

                // Act
                await zipDownload.Execute(job);
                DownloadTaskResponse? init = JsonSerializer.Deserialize<DownloadTaskResponse>(mm.GetRecentOutput());
                Assert.IsNotNull(init?.download);
                Assert.IsTrue(init.download.total_chunks >= 1);
                StringAssert.EndsWith(init.download.full_path, ".zip");
                using (JsonDocument initDoc = JsonDocument.Parse(init.user_output))
                {
                    Assert.AreEqual("started", initDoc.RootElement.GetProperty("status").GetString());
                    Assert.AreEqual(0, initDoc.RootElement.GetProperty("chunk_num").GetInt32());
                    Assert.AreEqual(init.download.total_chunks, initDoc.RootElement.GetProperty("total_chunks").GetInt32());
                    StringAssert.EndsWith(initDoc.RootElement.GetProperty("path").GetString(), ".zip");
                }

                var zipBytes = new List<byte>();
                DownloadTaskResponse? last = null;
                for (int i = 1; i <= init.download.total_chunks; i++)
                {
                    await zipDownload.HandleNextMessage(new ServerTaskingResponse
                    {
                        task_id = "1",
                        file_id = "zip-mem-1",
                        status = "success",
                    });

                    last = JsonSerializer.Deserialize<DownloadTaskResponse>(mm.GetRecentOutput());
                    Assert.IsNotNull(last?.download);
                    zipBytes.AddRange(Misc.Base64DecodeToByteArray(last.download.chunk_data));
                }

                // Assert
                Assert.IsNotNull(last);
                Assert.IsTrue(last.completed);
                using (JsonDocument finalDoc = JsonDocument.Parse(last.user_output))
                {
                    Assert.AreEqual("completed", finalDoc.RootElement.GetProperty("status").GetString());
                    Assert.AreEqual("zip-mem-1", finalDoc.RootElement.GetProperty("file_id").GetString());
                    Assert.AreEqual(init.download.total_chunks, finalDoc.RootElement.GetProperty("chunk_num").GetInt32());
                }

                using var ms = new MemoryStream(zipBytes.ToArray());
                using var archive = new ZipArchive(ms, ZipArchiveMode.Read);
                CollectionAssert.AreEquivalent(
                    new[] { "RandomFile_1.txt", "RandomFile_2.txt", "RandomFile_3.txt" },
                    archive.Entries.Select(e => e.Name).ToArray());
            }
            finally
            {
                if (Directory.Exists(sourcePath))
                {
                    Directory.Delete(sourcePath, recursive: true);
                }
            }
        }

        [TestMethod]
        public async Task ZipDownload_WriteToDisk_CreatesArchiveAndStreamsAllChunks()
        {
            // Arrange
            var (plugin, mm) = LoadPlugin("zip-download", chunkSize: 1024);
            var zipDownload = (IFilePlugin)plugin;
            string sourcePath = Utilities.CreateTempDirectoryWithFiles(fileCount: 2);
            string destZip = Path.Combine(Path.GetTempPath(), $"athena_zipdownload_{Guid.NewGuid():N}.zip");

            try
            {
                using var job = MakeJob("zip-download", new Dictionary<string, object>
                {
                    ["source"] = sourcePath,
                    ["destination"] = destZip,
                    ["write"] = true,
                });

                // Act
                await zipDownload.Execute(job);
                DownloadTaskResponse? init = JsonSerializer.Deserialize<DownloadTaskResponse>(mm.GetRecentOutput());
                Assert.IsNotNull(init?.download);
                Assert.IsTrue(File.Exists(destZip));
                using (JsonDocument initDoc = JsonDocument.Parse(init.user_output))
                {
                    Assert.AreEqual("started", initDoc.RootElement.GetProperty("status").GetString());
                }

                var downloaded = new List<byte>();
                DownloadTaskResponse? lastChunk = null;
                for (int i = 1; i <= init.download.total_chunks; i++)
                {
                    await zipDownload.HandleNextMessage(new ServerTaskingResponse
                    {
                        task_id = "1",
                        file_id = "zip-disk-1",
                        status = "success",
                    });

                    lastChunk = JsonSerializer.Deserialize<DownloadTaskResponse>(mm.GetRecentOutput());
                    Assert.IsNotNull(lastChunk?.download);
                    downloaded.AddRange(Misc.Base64DecodeToByteArray(lastChunk.download.chunk_data));
                }

                // Assert
                Assert.IsNotNull(lastChunk);
                Assert.IsTrue(lastChunk.completed);
                using (JsonDocument finalDoc = JsonDocument.Parse(lastChunk.user_output))
                {
                    Assert.AreEqual("completed", finalDoc.RootElement.GetProperty("status").GetString());
                    Assert.AreEqual("zip-disk-1", finalDoc.RootElement.GetProperty("file_id").GetString());
                }
                CollectionAssert.AreEqual(File.ReadAllBytes(destZip), downloaded.ToArray());
            }
            finally
            {
                if (File.Exists(destZip))
                {
                    File.Delete(destZip);
                }

                if (Directory.Exists(sourcePath))
                {
                    Directory.Delete(sourcePath, recursive: true);
                }
            }
        }

        [TestMethod]
        public async Task ZipInspect_NestedFoldersAndEmbeddedZips_ListsInnerEntriesWithArchivePath()
        {
            // Arrange
            var (zipInspect, mm) = LoadPlugin("zip-inspect");
            string workDir = Path.Combine(Path.GetTempPath(), $"athena_inspect_nested_{Guid.NewGuid():N}");
            string outerZip = Path.Combine(workDir, "outer.zip");
            Directory.CreateDirectory(workDir);

            try
            {
                byte[] innerZipBytes = CreateInMemoryZip(archive =>
                {
                    archive.CreateEntry("inner_folder/");
                    WriteZipTextEntry(archive, "inner_folder/inner_secret.txt", "inside embedded zip");
                    archive.CreateEntry("inner_folder/deep/");
                    WriteZipTextEntry(archive, "inner_folder/deep/deep.txt", "two folders deep");
                });

                using (var outer = ZipFile.Open(outerZip, ZipArchiveMode.Create))
                {
                    WriteZipTextEntry(outer, "root.txt", "top-level");
                    outer.CreateEntry("nested/");
                    WriteZipTextEntry(outer, "nested/sub_file.txt", "in folder");
                    ZipArchiveEntry embeddedEntry = outer.CreateEntry("nested/embedded.zip");
                    using Stream embeddedStream = embeddedEntry.Open();
                    embeddedStream.Write(innerZipBytes, 0, innerZipBytes.Length);
                }

                using var job = MakeJob("zip-inspect", new Dictionary<string, string>
                {
                    ["path"] = outerZip,
                });

                // Act
                await zipInspect.Execute(job);
                TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

                // Assert
                Assert.IsNotNull(response);
                Assert.IsTrue(response.completed);
                Assert.AreNotEqual("error", response.status);

                using JsonDocument doc = JsonDocument.Parse(response.user_output);
                JsonElement entries = doc.RootElement.GetProperty("entries");
                var byFullName = entries.EnumerateArray().ToDictionary(e => e.GetProperty("full_name").GetString()!);

                Assert.IsTrue(byFullName.ContainsKey("root.txt"));
                Assert.IsTrue(byFullName.ContainsKey("nested/"));
                Assert.IsTrue(byFullName["nested/"].GetProperty("is_directory").GetBoolean());
                Assert.IsTrue(byFullName.ContainsKey("nested/sub_file.txt"));

                Assert.IsTrue(byFullName.ContainsKey("nested/embedded.zip"));
                JsonElement embeddedMeta = byFullName["nested/embedded.zip"];
                Assert.IsTrue(embeddedMeta.GetProperty("is_archive").GetBoolean());
                Assert.IsFalse(embeddedMeta.TryGetProperty("inspect_error", out _));

                const string expectedInnerFile = "nested/embedded.zip!/inner_folder/inner_secret.txt";
                Assert.IsTrue(byFullName.ContainsKey(expectedInnerFile));
                JsonElement innerFile = byFullName[expectedInnerFile];
                Assert.AreEqual("inner_secret.txt", innerFile.GetProperty("name").GetString());
                Assert.AreEqual("nested/embedded.zip", innerFile.GetProperty("archive_path").GetString());
                Assert.AreEqual(1, innerFile.GetProperty("depth").GetInt32());
                Assert.IsFalse(innerFile.GetProperty("is_directory").GetBoolean());
                Assert.AreEqual("inside embedded zip".Length, innerFile.GetProperty("length").GetInt64());

                const string expectedInnerDir = "nested/embedded.zip!/inner_folder/";
                Assert.IsTrue(byFullName.ContainsKey(expectedInnerDir));
                Assert.IsTrue(byFullName[expectedInnerDir].GetProperty("is_directory").GetBoolean());

                const string expectedDeepFile = "nested/embedded.zip!/inner_folder/deep/deep.txt";
                Assert.IsTrue(byFullName.ContainsKey(expectedDeepFile));
                Assert.AreEqual("nested/embedded.zip", byFullName[expectedDeepFile].GetProperty("archive_path").GetString());
            }
            finally
            {
                if (Directory.Exists(workDir))
                {
                    Directory.Delete(workDir, recursive: true);
                }
            }
        }

        private static byte[] CreateInMemoryZip(Action<ZipArchive> populate)
        {
            using var ms = new MemoryStream();
            using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                populate(archive);
            }

            return ms.ToArray();
        }

        private static void WriteZipTextEntry(ZipArchive archive, string entryPath, string content)
        {
            ZipArchiveEntry entry = archive.CreateEntry(entryPath);
            using var writer = new StreamWriter(entry.Open());
            writer.Write(content);
        }
    }
}
