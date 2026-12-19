using System.Text.Json;
using Agent.Utilities;
using rm;
using upload;

namespace Agent.Tests.PluginTests
{
    [TestClass]
    public sealed class PathHandlingTests
    {
        [TestMethod]
        public void PathHelper_StripEnclosingQuotes_PreservesEmbeddedQuotes()
        {
            Assert.AreEqual("/tmp/file name.txt", PathHelper.StripEnclosingQuotes("  \"/tmp/file name.txt\"  "));
            Assert.AreEqual("/tmp/file name.txt", PathHelper.StripEnclosingQuotes("'/tmp/file name.txt'"));
            Assert.AreEqual("/tmp/weird\"name.txt", PathHelper.StripEnclosingQuotes("/tmp/weird\"name.txt"));
            Assert.AreEqual(string.Empty, PathHelper.StripEnclosingQuotes("  \"\"  "));
        }

        [TestMethod]
        public void PathHelper_ExpandPath_ExpandsLeadingTilde()
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            Assert.AreEqual(home, PathHelper.ExpandPath("~"));
            Assert.AreEqual(Path.Combine(home, "docs", "note.txt"), PathHelper.ExpandPath("~/docs/note.txt"));
            Assert.AreEqual("~other/file", PathHelper.ExpandPath("~other/file"));
        }

        [TestMethod]
        public void PathHelper_ResolveRemoteUncPath_HandlesLeadingSlashAndAlreadyUncPaths()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.AreEqual("/etc/passwd", PathHelper.ResolveRemoteUncPath("/etc/passwd", "otherhost"));
                return;
            }

            Assert.AreEqual(@"\\dc01\C$\Users\alice.txt", PathHelper.ResolveRemoteUncPath(@"\C$\Users\alice.txt", "dc01"));
            Assert.AreEqual(@"\\dc01\share\file.txt", PathHelper.ResolveRemoteUncPath(@"share\file.txt", "dc01"));
            Assert.AreEqual(@"\\dc01\C$\Users", PathHelper.ResolveRemoteUncPath(@"\\dc01\C$\Users", "dc01"));
        }

        [TestMethod]
        public void SplitCommandLine_HandlesApostropheInsideDoubleQuotes()
        {
            string[] parts = Misc.SplitCommandLine("get \"/Users/O'Brien/my file.txt\" extra");
            CollectionAssert.AreEqual(new[] { "get", "\"/Users/O'Brien/my file.txt\"", "extra" }, parts);
            Assert.AreEqual("/Users/O'Brien/my file.txt", PathHelper.StripEnclosingQuotes(parts[1]));
        }

        [TestMethod]
        public async Task Ls_SingleFile_ReturnsFileBrowserEntryInsteadOfNotFound()
        {
            var mm = new TestMessageManager();
            IPlugin? plugin = new PluginLoader(mm).LoadPluginFromDisk("ls");
            Assert.IsNotNull(plugin);

            string tempDir = Path.Combine(Path.GetTempPath(), $"athena_ls_file_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string sampleFile = Path.Combine(tempDir, "single.txt");
            File.WriteAllText(sampleFile, "12345");

            try
            {
                using var job = new ServerJob(new ServerTask
                {
                    id = "ls-single",
                    command = "ls",
                    parameters = JsonSerializer.Serialize(new Dictionary<string, string> { ["path"] = sampleFile }),
                });

                await plugin.Execute(job);
                FileBrowserTaskResponse? response = JsonSerializer.Deserialize<FileBrowserTaskResponse>(mm.GetRecentOutput());

                Assert.IsNotNull(response);
                Assert.IsTrue(response.completed);
                Assert.IsNotNull(response.file_browser);
                Assert.IsTrue(response.file_browser.is_file);
                Assert.AreEqual("single.txt", response.file_browser.name);
                Assert.AreEqual(tempDir.TrimEnd(Path.DirectorySeparatorChar), response.file_browser.parent_path);
                Assert.AreEqual(5L, response.file_browser.size);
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
        public void DownloadAndRmArgs_UncLeadingSlashDoesNotDropHost()
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            var dl = new DownloadArgs { host = "fileserver.local", path = @"\C$\missing.txt" };
            Assert.IsFalse(dl.Validate(out _));
            Assert.AreEqual(@"\\fileserver.local\C$\missing.txt", dl.path);

            var rmArgs = new RmArgs { host = "fileserver.local", path = @"\C$\missing.txt" };
            Assert.IsFalse(rmArgs.Validate(out _));
            Assert.AreEqual(@"\\fileserver.local\C$\missing.txt", rmArgs.path);
        }

        [TestMethod]
        public void UploadArgs_RejectsFilenameWithPathSeparators()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"athena_ul_sec_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                var rooted = new UploadArgs { path = tempDir, filename = "/etc/passwd" };
                Assert.IsFalse(rooted.Validate(out string msg1));
                StringAssert.Contains(msg1, "Invalid filename");

                var nested = new UploadArgs { path = tempDir, filename = @"sub\file.bin" };
                Assert.IsFalse(nested.Validate(out string msg2));
                StringAssert.Contains(msg2, "Invalid filename");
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
        public void PathHelper_CombineDirectoryAndFile_NormalizesBareWindowsDriveRoot()
        {
            if (!OperatingSystem.IsWindows())
            {
                Assert.AreEqual("/etc/passwd", PathHelper.CombineDirectoryAndFile("/", "etc/passwd"));
                return;
            }

            Assert.AreEqual(@"C:\Users", PathHelper.CombineDirectoryAndFile("C:", "Users"));
            Assert.AreEqual(@"C:\boot.ini", PathHelper.CombineDirectoryAndFile("C:", "boot.ini"));
            Assert.AreEqual(@"C:\Temp\a.txt", PathHelper.CombineDirectoryAndFile(@"C:\Temp", "a.txt"));
        }

        [TestMethod]
        public async Task Ls_DirectoryEntriesUseChildTimestampsInsteadOfParentTimestamps()
        {
            var mm = new TestMessageManager();
            IPlugin? plugin = new PluginLoader(mm).LoadPluginFromDisk("ls");
            Assert.IsNotNull(plugin);

            string tempDir = Path.Combine(Path.GetTempPath(), $"athena_ls_ts_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string childFile = Path.Combine(tempDir, "aged.txt");
            File.WriteAllText(childFile, "data");

            DateTime oldTime = new DateTime(2020, 6, 15, 12, 0, 0, DateTimeKind.Utc);
            File.SetLastWriteTimeUtc(childFile, oldTime);

            try
            {
                using var job = new ServerJob(new ServerTask
                {
                    id = "ls-ts",
                    command = "ls",
                    parameters = JsonSerializer.Serialize(new Dictionary<string, string> { ["path"] = tempDir }),
                });

                await plugin.Execute(job);
                FileBrowserTaskResponse? response = JsonSerializer.Deserialize<FileBrowserTaskResponse>(mm.GetRecentOutput());

                Assert.IsNotNull(response?.file_browser);
                FileBrowserFile entry = response.file_browser.files.Single(f => f.name == "aged.txt");
                ulong expectedMs = (ulong)new DateTimeOffset(oldTime).ToUnixTimeMilliseconds();
                Assert.AreEqual(expectedMs, entry.modify_time);
                Assert.AreNotEqual(response.file_browser.modify_time, entry.modify_time);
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
        public async Task Rm_ReturnsFileDeletedTaskResponseWithRemovedFiles()
        {
            var mm = new TestMessageManager();
            IPlugin? plugin = new PluginLoader(mm).LoadPluginFromDisk("rm");
            Assert.IsNotNull(plugin);

            string tempDir = Path.Combine(Path.GetTempPath(), $"athena_rm_fb_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            string targetFile = Path.Combine(tempDir, "gone.txt");
            File.WriteAllText(targetFile, "bye");

            try
            {
                using var job = new ServerJob(new ServerTask
                {
                    id = "rm-fb",
                    command = "rm",
                    parameters = JsonSerializer.Serialize(new Dictionary<string, string> { ["path"] = targetFile }),
                });

                await plugin.Execute(job);
                FileDeletedTaskResponse? response = JsonSerializer.Deserialize<FileDeletedTaskResponse>(mm.GetRecentOutput());

                Assert.IsNotNull(response);
                Assert.IsTrue(response.completed);
                Assert.IsFalse(File.Exists(targetFile));
                Assert.AreEqual(1, response.removed_files.Count);
                Assert.AreEqual(Path.GetFullPath(targetFile), response.removed_files[0].path);
                Assert.IsFalse(string.IsNullOrEmpty(response.removed_files[0].host));

                using JsonDocument rmDoc = JsonDocument.Parse(response.user_output);
                Assert.AreEqual(Path.GetFullPath(targetFile), rmDoc.RootElement.GetProperty("path").GetString());
                Assert.AreEqual(response.removed_files[0].host, rmDoc.RootElement.GetProperty("host").GetString());
                Assert.IsTrue(rmDoc.RootElement.GetProperty("removed").GetBoolean());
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
        public void UploadArgs_RemoteHostResolvesUncPathAndRejectsTraversalFilename()
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            var remote = new UploadArgs
            {
                host = "fileserver.local",
                path = @"C$\missing_dir",
                filename = "drop.bin",
            };
            Assert.IsFalse(remote.Validate(out string msg));
            StringAssert.Contains(msg, @"\\fileserver.local\C$\missing_dir");
        }

        [TestMethod]
        public async Task CpAndMv_FileIntoExistingDirectory_PreservesFileName()
        {
            string root = Path.Combine(Path.GetTempPath(), $"athena_cpmv_{Guid.NewGuid():N}");
            string destDir = Path.Combine(root, "dest");
            Directory.CreateDirectory(destDir);
            string srcFile = Path.Combine(root, "hello.txt");
            File.WriteAllText(srcFile, "content");

            try
            {
                var cpMm = new TestMessageManager();
                IPlugin? cp = new PluginLoader(cpMm).LoadPluginFromDisk("cp");
                Assert.IsNotNull(cp);

                using (var cpJob = new ServerJob(new ServerTask
                {
                    id = "cp-1",
                    command = "cp",
                    parameters = JsonSerializer.Serialize(new Dictionary<string, string>
                    {
                        ["source"] = srcFile,
                        ["destination"] = destDir,
                    }),
                }))
                {
                    await cp.Execute(cpJob);
                }

                string copiedFile = Path.Combine(destDir, "hello.txt");
                Assert.IsTrue(File.Exists(copiedFile));
                TaskResponse? cpRes = JsonSerializer.Deserialize<TaskResponse>(cpMm.GetRecentOutput());
                Assert.IsNotNull(cpRes);
                using (JsonDocument cpDoc = JsonDocument.Parse(cpRes.user_output))
                {
                    Assert.AreEqual(srcFile, cpDoc.RootElement.GetProperty("source").GetString());
                    Assert.AreEqual(copiedFile, cpDoc.RootElement.GetProperty("destination").GetString());
                    Assert.IsTrue(cpDoc.RootElement.GetProperty("copied").GetBoolean());
                }

                string moveDir = Path.Combine(root, "moved");
                Directory.CreateDirectory(moveDir);
                var mvMm = new TestMessageManager();
                IPlugin? mv = new PluginLoader(mvMm).LoadPluginFromDisk("mv");
                Assert.IsNotNull(mv);

                using (var mvJob = new ServerJob(new ServerTask
                {
                    id = "mv-1",
                    command = "mv",
                    parameters = JsonSerializer.Serialize(new Dictionary<string, string>
                    {
                        ["source"] = copiedFile,
                        ["destination"] = moveDir,
                    }),
                }))
                {
                    await mv.Execute(mvJob);
                }

                string movedFile = Path.Combine(moveDir, "hello.txt");
                Assert.IsFalse(File.Exists(copiedFile));
                Assert.IsTrue(File.Exists(movedFile));
                TaskResponse? mvRes = JsonSerializer.Deserialize<TaskResponse>(mvMm.GetRecentOutput());
                Assert.IsNotNull(mvRes);
                using (JsonDocument mvDoc = JsonDocument.Parse(mvRes.user_output))
                {
                    Assert.AreEqual(copiedFile, mvDoc.RootElement.GetProperty("source").GetString());
                    Assert.AreEqual(movedFile, mvDoc.RootElement.GetProperty("destination").GetString());
                    Assert.IsTrue(mvDoc.RootElement.GetProperty("moved").GetBoolean());
                }
            }
            finally
            {
                if (Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
        }
    }
}
