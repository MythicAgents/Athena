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
        public async Task Zip_FolderDoesNotExist_ReturnsError()
        {
            // Arrange
            var (zipPlugin, mm) = LoadPlugin("zip");
            string sourcePath = Path.Combine(Path.GetTempPath(), $"athena_missing_{Guid.NewGuid():N}");
            string destinationPath = Path.Combine(Path.GetTempPath(), $"athena_missing_{Guid.NewGuid():N}.zip");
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
            Assert.AreEqual("error", response.status);
            Assert.IsTrue(response.completed);
            using JsonDocument doc = JsonDocument.Parse(response.user_output);
            Assert.AreEqual("Source folder doesn't exist", doc.RootElement.GetProperty("error").GetString());
            Assert.AreEqual("not_found", doc.RootElement.GetProperty("code").GetString());
            Assert.IsFalse(File.Exists(destinationPath));
        }

        [TestMethod]
        public async Task Zip_DestinationAlreadyExists_ReturnsError()
        {
            // Arrange
            var (zipPlugin, mm) = LoadPlugin("zip");
            string sourcePath = Utilities.CreateTempDirectoryWithFiles(fileCount: 1);
            string destinationPath = Path.GetTempFileName();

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
                Assert.AreEqual("error", response.status);
                using JsonDocument doc = JsonDocument.Parse(response.user_output);
                Assert.AreEqual("Destination already exists", doc.RootElement.GetProperty("error").GetString());
                Assert.AreEqual("already_exists", doc.RootElement.GetProperty("code").GetString());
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
        public async Task ZipDownload_WriteTrueWithoutDestination_ReturnsValidationError()
        {
            // Arrange
            var (zipDownload, mm) = LoadPlugin("zip-download");
            using var job = MakeJob("zip-download", new Dictionary<string, object>
            {
                ["source"] = Path.GetTempPath(),
                ["write"] = true,
            });

            // Act
            await zipDownload.Execute(job);
            TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(response);
            Assert.AreEqual("error", response.status);
            using JsonDocument doc = JsonDocument.Parse(response.user_output);
            Assert.AreEqual("Destination path is required when write=true.", doc.RootElement.GetProperty("error").GetString());
            Assert.AreEqual("invalid_arguments", doc.RootElement.GetProperty("code").GetString());
        }

        [TestMethod]
        public async Task ZipDownload_DirectoryNotExists_ReturnsError()
        {
            // Arrange
            var (zipDownload, mm) = LoadPlugin("zip-download");
            string missingDir = Path.Combine(Path.GetTempPath(), $"athena_zipdownload_missing_{Guid.NewGuid():N}");
            using var job = MakeJob("zip-download", new Dictionary<string, string>
            {
                ["source"] = missingDir,
            });

            // Act
            await zipDownload.Execute(job);
            TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(response);
            Assert.AreEqual("error", response.status);
            using JsonDocument doc = JsonDocument.Parse(response.user_output);
            Assert.AreEqual("Directory doesn't exist.", doc.RootElement.GetProperty("error").GetString());
            Assert.AreEqual("not_found", doc.RootElement.GetProperty("code").GetString());
        }

        [TestMethod]
        public async Task ZipInspect_ValidZipFile_ListsAllArchiveEntries()
        {
            // Arrange
            var (zipInspect, mm) = LoadPlugin("zip-inspect");
            string zipPath = Path.Combine(Path.GetTempPath(), $"athena_inspect_{Guid.NewGuid():N}.zip");
            Utilities.CreateZipFile(zipPath, numberOfFiles: 6);

            try
            {
                using var job = MakeJob("zip-inspect", new Dictionary<string, string>
                {
                    ["path"] = zipPath,
                });

                // Act
                await zipInspect.Execute(job);
                TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

                // Assert
                Assert.IsNotNull(response);
                Assert.IsTrue(response.completed);

                using JsonDocument doc = JsonDocument.Parse(response.user_output);
                JsonElement root = doc.RootElement;
                Assert.AreEqual(zipPath, root.GetProperty("path").GetString());

                JsonElement entries = root.GetProperty("entries");
                Assert.AreEqual(JsonValueKind.Array, entries.ValueKind);
                Assert.AreEqual(6, entries.GetArrayLength());

                string[] names = entries.EnumerateArray().Select(e => e.GetProperty("name").GetString()!).ToArray();
                for (int i = 1; i <= 6; i++)
                {
                    CollectionAssert.Contains(names, $"RandomFile_{i}.txt");
                }

                JsonElement firstEntry = entries[0];
                Assert.IsFalse(string.IsNullOrEmpty(firstEntry.GetProperty("full_name").GetString()));
                Assert.IsTrue(firstEntry.GetProperty("length").GetInt64() >= 0);
                Assert.IsTrue(firstEntry.GetProperty("compressed_length").GetInt64() >= 0);
                Assert.IsFalse(string.IsNullOrEmpty(firstEntry.GetProperty("last_write_time").GetString()));
                Assert.IsFalse(firstEntry.GetProperty("is_directory").GetBoolean());
            }
            finally
            {
                if (File.Exists(zipPath))
                {
                    File.Delete(zipPath);
                }
            }
        }

        [TestMethod]
        public async Task ZipInspect_FileNotExists_ReturnsNotFoundMessage()
        {
            // Arrange
            var (zipInspect, mm) = LoadPlugin("zip-inspect");
            string missingZip = Path.Combine(Path.GetTempPath(), $"athena_inspect_missing_{Guid.NewGuid():N}.zip");
            using var job = MakeJob("zip-inspect", new Dictionary<string, string>
            {
                ["path"] = missingZip,
            });

            // Act
            await zipInspect.Execute(job);
            TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(response);
            Assert.IsTrue(response.completed);
            Assert.AreEqual("error", response.status);
            using JsonDocument doc = JsonDocument.Parse(response.user_output);
            StringAssert.Contains(doc.RootElement.GetProperty("error").GetString(), "Zipfile does not exist");
            Assert.AreEqual("not_found", doc.RootElement.GetProperty("code").GetString());
        }

        [TestMethod]
        public async Task ZipInspect_NonZipExtension_ReturnsUnsupportedMessage()
        {
            // Arrange
            var (zipInspect, mm) = LoadPlugin("zip-inspect");
            string tempTxt = Path.Combine(Path.GetTempPath(), $"athena_inspect_{Guid.NewGuid():N}.txt");
            File.WriteAllText(tempTxt, "not a zip");

            try
            {
                using var job = MakeJob("zip-inspect", new Dictionary<string, string>
                {
                    ["path"] = tempTxt,
                });

                // Act
                await zipInspect.Execute(job);
                TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

                // Assert
                Assert.IsNotNull(response);
                Assert.IsTrue(response.completed);
                Assert.AreEqual("error", response.status);
                using JsonDocument doc = JsonDocument.Parse(response.user_output);
                Assert.AreEqual("Only zip supported right now.", doc.RootElement.GetProperty("error").GetString());
                Assert.AreEqual("unsupported_format", doc.RootElement.GetProperty("code").GetString());
            }
            finally
            {
                if (File.Exists(tempTxt))
                {
                    File.Delete(tempTxt);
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

        [TestMethod]
        public async Task ZipInspect_CorruptEmbeddedZip_RecordsInspectErrorWithoutFailingOuterArchive()
        {
            // Arrange
            var (zipInspect, mm) = LoadPlugin("zip-inspect");
            string outerZip = Path.Combine(Path.GetTempPath(), $"athena_inspect_corrupt_{Guid.NewGuid():N}.zip");

            try
            {
                using (var outer = ZipFile.Open(outerZip, ZipArchiveMode.Create))
                {
                    WriteZipTextEntry(outer, "good.txt", "still readable");
                    WriteZipTextEntry(outer, "broken.zip", "definitely not a valid zip archive");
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
                var byFullName = doc.RootElement.GetProperty("entries")
                    .EnumerateArray()
                    .ToDictionary(e => e.GetProperty("full_name").GetString()!);

                Assert.IsTrue(byFullName.ContainsKey("good.txt"));
                Assert.IsTrue(byFullName.ContainsKey("broken.zip"));
                Assert.IsTrue(byFullName["broken.zip"].GetProperty("is_archive").GetBoolean());
                Assert.IsFalse(string.IsNullOrWhiteSpace(byFullName["broken.zip"].GetProperty("inspect_error").GetString()));
            }
            finally
            {
                if (File.Exists(outerZip))
                {
                    File.Delete(outerZip);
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
