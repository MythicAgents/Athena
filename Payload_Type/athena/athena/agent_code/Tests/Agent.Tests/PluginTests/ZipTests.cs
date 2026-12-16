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
            Assert.AreEqual("Source folder doesn't exist", response.user_output);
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
                Assert.AreEqual("Destination already exists", response.user_output);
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
        public async Task ZipDl_InMemory_StreamsValidZipArchiveAndCompletes()
        {
            // Arrange
            var (plugin, mm) = LoadPlugin("zip-dl", chunkSize: 512);
            var zipDl = (IFilePlugin)plugin;
            string sourcePath = Utilities.CreateTempDirectoryWithFiles(fileCount: 3);

            try
            {
                using var job = MakeJob("zip-dl", new Dictionary<string, object>
                {
                    ["source"] = sourcePath,
                    ["write"] = false,
                });

                // Act
                await zipDl.Execute(job);
                DownloadTaskResponse? init = JsonSerializer.Deserialize<DownloadTaskResponse>(mm.GetRecentOutput());
                Assert.IsNotNull(init?.download);
                Assert.IsTrue(init.download.total_chunks >= 1);
                StringAssert.EndsWith(init.download.full_path, ".zip");

                var zipBytes = new List<byte>();
                DownloadTaskResponse? last = null;
                for (int i = 1; i <= init.download.total_chunks; i++)
                {
                    await zipDl.HandleNextMessage(new ServerTaskingResponse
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
        public async Task ZipDl_WriteToDisk_CreatesArchiveAndStreamsAllChunks()
        {
            // Arrange
            var (plugin, mm) = LoadPlugin("zip-dl", chunkSize: 1024);
            var zipDl = (IFilePlugin)plugin;
            string sourcePath = Utilities.CreateTempDirectoryWithFiles(fileCount: 2);
            string destZip = Path.Combine(Path.GetTempPath(), $"athena_zipdl_{Guid.NewGuid():N}.zip");

            try
            {
                using var job = MakeJob("zip-dl", new Dictionary<string, object>
                {
                    ["source"] = sourcePath,
                    ["destination"] = destZip,
                    ["write"] = true,
                });

                // Act
                await zipDl.Execute(job);
                DownloadTaskResponse? init = JsonSerializer.Deserialize<DownloadTaskResponse>(mm.GetRecentOutput());
                Assert.IsNotNull(init?.download);
                Assert.IsTrue(File.Exists(destZip));

                var downloaded = new List<byte>();
                for (int i = 1; i <= init.download.total_chunks; i++)
                {
                    await zipDl.HandleNextMessage(new ServerTaskingResponse
                    {
                        task_id = "1",
                        file_id = "zip-disk-1",
                        status = "success",
                    });

                    DownloadTaskResponse? chunk = JsonSerializer.Deserialize<DownloadTaskResponse>(mm.GetRecentOutput());
                    Assert.IsNotNull(chunk?.download);
                    downloaded.AddRange(Misc.Base64DecodeToByteArray(chunk.download.chunk_data));
                }

                // Assert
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
        public async Task ZipDl_WriteTrueWithoutDestination_ReturnsValidationError()
        {
            // Arrange
            var (zipDl, mm) = LoadPlugin("zip-dl");
            using var job = MakeJob("zip-dl", new Dictionary<string, object>
            {
                ["source"] = Path.GetTempPath(),
                ["write"] = true,
            });

            // Act
            await zipDl.Execute(job);
            TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(response);
            Assert.AreEqual("error", response.status);
            Assert.AreEqual("Destination path is required when write=true.", response.user_output);
        }

        [TestMethod]
        public async Task ZipDl_DirectoryNotExists_ReturnsError()
        {
            // Arrange
            var (zipDl, mm) = LoadPlugin("zip-dl");
            string missingDir = Path.Combine(Path.GetTempPath(), $"athena_zipdl_missing_{Guid.NewGuid():N}");
            using var job = MakeJob("zip-dl", new Dictionary<string, string>
            {
                ["source"] = missingDir,
            });

            // Act
            await zipDl.Execute(job);
            TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(response);
            Assert.AreEqual("error", response.status);
            Assert.AreEqual("Directory doesn't exist.", response.user_output);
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
                for (int i = 1; i <= 6; i++)
                {
                    StringAssert.Contains(response.user_output, $"RandomFile_{i}.txt");
                }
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
            StringAssert.Contains(response.user_output, "Zipfile does not exist");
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
                Assert.AreEqual("Only zip supported right now.", response.user_output);
            }
            finally
            {
                if (File.Exists(tempTxt))
                {
                    File.Delete(tempTxt);
                }
            }
        }
    }
}
