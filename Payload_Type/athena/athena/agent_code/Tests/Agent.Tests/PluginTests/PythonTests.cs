using System.Reflection;
using System.Text.Json;
using Agent.Managers;
using Agent.Utilities;

namespace Agent.Tests.PluginTests
{
    [TestClass]
    public sealed class PythonTests
    {
        private static byte[] ExtractEmbeddedZip(string resourceSuffix)
        {
            Assembly asm = Assembly.GetExecutingAssembly();
            string? resourceName = asm.GetManifestResourceNames()
                .FirstOrDefault(name => name.EndsWith(resourceSuffix, StringComparison.OrdinalIgnoreCase));
            Assert.IsNotNull(resourceName, $"Embedded resource '{resourceSuffix}' not found.");

            using Stream? stream = asm.GetManifestResourceStream(resourceName);
            Assert.IsNotNull(stream);
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return ms.ToArray();
        }

        private static (IPlugin PythonExec, IFilePlugin PythonLoad, TestMessageManager MessageManager) CreateHarness()
        {
            var mm = new TestMessageManager();
            var sharedPythonManager = new PythonManager();
            var loader = new PluginLoader(mm, pyManager: sharedPythonManager);

            IPlugin? execPlugin = loader.LoadPluginFromDisk("python-exec");
            IPlugin? loadPlugin = loader.LoadPluginFromDisk("python-load");
            Assert.IsNotNull(execPlugin, "Failed to load python-exec plugin.");
            Assert.IsNotNull(loadPlugin, "Failed to load python-load plugin.");

            return (execPlugin, (IFilePlugin)loadPlugin, mm);
        }

        [TestMethod]
        public async Task PythonLoad_ValidZipChunk_LoadsLibraryAndReportsLoaded()
        {
            // Arrange
            var (_, pythonLoad, mm) = CreateHarness();
            string embeddedZip = Misc.Base64Encode(ExtractEmbeddedZip("python313.zip"));
            Assert.IsFalse(string.IsNullOrEmpty(embeddedZip));

            using var job = new ServerJob(new ServerTask
            {
                id = "py-load-1",
                command = "python-load",
                parameters = JsonSerializer.Serialize(new Dictionary<string, object> { ["file"] = "123" }),
            });

            // Act
            await pythonLoad.Execute(job);
            UploadTaskResponse? init = JsonSerializer.Deserialize<UploadTaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(init?.upload);
            Assert.AreEqual("123", init.upload.file_id);

            await pythonLoad.HandleNextMessage(new ServerTaskingResponse
            {
                task_id = "py-load-1",
                file_id = "123",
                total_chunks = 1,
                chunk_num = 1,
                chunk_data = embeddedZip,
            });

            UploadTaskResponse? loaded = JsonSerializer.Deserialize<UploadTaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(loaded);
            Assert.IsTrue(loaded.completed);
            using JsonDocument loadedDoc = JsonDocument.Parse(loaded.user_output);
            Assert.IsTrue(loadedDoc.RootElement.GetProperty("loaded").GetBoolean());
            Assert.AreEqual("123", loadedDoc.RootElement.GetProperty("file_id").GetString());
            Assert.IsTrue(loadedDoc.RootElement.GetProperty("bytes").GetInt32() > 0);
        }

        [TestMethod]
        public async Task PythonExec_ScriptWithQuotedArgs_PassesSysArgvCorrectly()
        {
            // Arrange
            var (pythonExec, _, mm) = CreateHarness();
            const string script = """
import sys
print('|'.join(sys.argv))
""";

            using var job = new ServerJob(new ServerTask
            {
                id = "py-exec-1",
                command = "python-exec",
                parameters = JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["file"] = Misc.Base64Encode(script),
                    ["args"] = "myarg1 myarg3 \"my arg 4\"",
                }),
            });

            // Act
            await pythonExec.Execute(job);
            TaskResponse? response = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());

            // Assert
            Assert.IsNotNull(response);
            Assert.IsTrue(response.completed);
            using JsonDocument outputDoc = JsonDocument.Parse(response.user_output);
            string output = outputDoc.RootElement.GetProperty("output").GetString() ?? string.Empty;
            StringAssert.Contains(output, "myarg1");
            StringAssert.Contains(output, "myarg3");
            StringAssert.Contains(output, "my arg 4");
        }

        [TestMethod]
        public async Task PythonLoad_InvalidChunkErrors_CleanUpTrackedUploadJob()
        {
            // Arrange
            var (_, pythonLoad, mm) = CreateHarness();

            using var zeroChunksJob = new ServerJob(new ServerTask
            {
                id = "py-err-1",
                command = "python-load",
                parameters = JsonSerializer.Serialize(new Dictionary<string, object> { ["file"] = "f1" }),
            });
            await pythonLoad.Execute(zeroChunksJob);

            // Act — total_chunks == 0 cleans up upload job
            await pythonLoad.HandleNextMessage(new ServerTaskingResponse
            {
                task_id = "py-err-1",
                file_id = "f1",
                total_chunks = 0,
                chunk_num = 1,
                chunk_data = Misc.Base64Encode("x"),
            });

            TaskResponse? r1 = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(r1);
            Assert.AreEqual("error", r1.status);
            Assert.IsTrue(r1.completed);
            using (JsonDocument d1 = JsonDocument.Parse(r1.user_output))
            {
                Assert.AreEqual("invalid_chunks", d1.RootElement.GetProperty("code").GetString());
            }

            await pythonLoad.HandleNextMessage(new ServerTaskingResponse
            {
                task_id = "py-err-1",
                file_id = "f1",
                total_chunks = 1,
                chunk_num = 1,
                chunk_data = Misc.Base64Encode("x"),
            });
            TaskResponse? r1After = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(r1After);
            Assert.AreEqual("error", r1After.status);
            Assert.IsTrue(r1After.completed);
            using (JsonDocument d1After = JsonDocument.Parse(r1After.user_output))
            {
                Assert.AreEqual("job_not_found", d1After.RootElement.GetProperty("code").GetString());
            }

            // Empty chunk_data cleans up upload job
            using var emptyChunkJob = new ServerJob(new ServerTask
            {
                id = "py-err-2",
                command = "python-load",
                parameters = JsonSerializer.Serialize(new Dictionary<string, object> { ["file"] = "f2" }),
            });
            await pythonLoad.Execute(emptyChunkJob);
            await pythonLoad.HandleNextMessage(new ServerTaskingResponse
            {
                task_id = "py-err-2",
                file_id = "f2",
                total_chunks = 1,
                chunk_num = 1,
                chunk_data = string.Empty,
            });

            TaskResponse? r2 = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(r2);
            Assert.AreEqual("error", r2.status);
            Assert.IsTrue(r2.completed);
            using (JsonDocument d2 = JsonDocument.Parse(r2.user_output))
            {
                Assert.AreEqual("missing_chunk_data", d2.RootElement.GetProperty("code").GetString());
            }

            await pythonLoad.HandleNextMessage(new ServerTaskingResponse
            {
                task_id = "py-err-2",
                file_id = "f2",
                total_chunks = 1,
                chunk_num = 1,
                chunk_data = Misc.Base64Encode("x"),
            });
            TaskResponse? r2After = JsonSerializer.Deserialize<TaskResponse>(mm.GetRecentOutput());
            Assert.IsNotNull(r2After);
            Assert.AreEqual("error", r2After.status);
            Assert.IsTrue(r2After.completed);
            using (JsonDocument d2After = JsonDocument.Parse(r2After.user_output))
            {
                Assert.AreEqual("job_not_found", d2After.RootElement.GetProperty("code").GetString());
            }
        }
    }
}
